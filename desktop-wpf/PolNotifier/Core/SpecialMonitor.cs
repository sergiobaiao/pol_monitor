using System.Text.Json;
using System.Text.Json.Nodes;

namespace PolNotifier.Core;

public sealed class WatchedProcess
{
    public string Id { get; set; } = "";
    public long? IdMatter { get; set; }
    public string LawsuitNumber { get; set; } = "";
    public string Title { get; set; } = "";
    public string ClientPrimary { get; set; } = "";
    public string Court { get; set; } = "";
    public string LastStatus { get; set; } = "";
    public bool BaselineDone { get; set; }
    public string LastCheckedAt { get; set; } = "";
    public string LastEventSummary { get; set; } = "";

    public string DisplayLabel => string.IsNullOrWhiteSpace(LawsuitNumber) ? Title
        : string.IsNullOrWhiteSpace(Title) ? LawsuitNumber : $"{LawsuitNumber} — {Title}";
}

public sealed record SpecialAlert(string ProcessId, string ProcessLabel, string Category, string Summary, string Detail);

/// <summary>Monitoramento especial de processos: andamentos, intimações, tarefas/agenda e mudança de status.</summary>
public static class SpecialMonitor
{
    const string Channel = "TOAST";
    const string Section = "SPECIAL";
    const string DedupDate = "ONCE";

    public static string DigitsOnly(string? s) =>
        string.IsNullOrEmpty(s) ? "" : new string(s.Where(char.IsDigit).ToArray());

    static string Str(JsonNode? n) => n switch
    {
        null => "",
        JsonValue jv when jv.TryGetValue<string>(out var s) => s ?? "",
        JsonValue jv => jv.ToString(),
        _ => ""
    };

    static string NameOrStr(JsonNode? n) => n is JsonObject o ? Str(o["name"]) : Str(n);

    static long? LongVal(JsonNode? n) => n is JsonValue jv && jv.TryGetValue<long>(out var v) ? v : null;

    static bool BoolVal(JsonNode? n) => n is JsonValue jv && jv.GetValueKind() == JsonValueKind.True;

    public static WatchedProcess FromMatter(JsonObject m)
    {
        var idMatter = LongVal(m["id"]);
        var num = Str(m["lawsuitNumber"]);
        if (string.IsNullOrEmpty(num)) num = Str(m["lawsuitLegacyNumber"]);
        var title = Str(m["title"]);
        if (string.IsNullOrEmpty(title)) title = Str(m["subject"]);
        if (string.IsNullOrEmpty(title)) title = "Processo sem título";
        return new WatchedProcess
        {
            Id = idMatter is long id ? $"matter_{id}" : $"manual_{DigitsOnly(num)}",
            IdMatter = idMatter,
            LawsuitNumber = num.Trim(),
            Title = title.Trim(),
            ClientPrimary = NameOrStr(m["clientPrimary"]).Trim(),
            Court = NameOrStr(m["court"]).Trim(),
            LastStatus = NameOrStr(m["matterStatus"]).Trim(),
        };
    }

    public static async Task<List<SpecialAlert>> CheckAll(Database db, PolClient pol, List<JsonObject> tasks, List<JsonObject> events)
    {
        var list = db.GetWatchedProcesses();
        if (list.Count == 0) return [];

        var alerts = new List<SpecialAlert>();
        foreach (var p in list)
        {
            var procAlerts = new List<SpecialAlert>();
            bool hadError = false;

            void HandleItem(string key, string category, string summary, string detail)
            {
                if (db.IsAlreadyNotified(key, Channel, Section, DedupDate)) return;
                db.RecordNotification(key, Channel, Section, p.DisplayLabel, DedupDate, "SUCCESS", summary);
                if (p.BaselineDone)
                    procAlerts.Add(new SpecialAlert(p.Id, p.DisplayLabel, category, summary, detail));
            }

            // 1. Tentar vincular idMatter se cadastrado só com número CNJ
            if (p.IdMatter == null && !string.IsNullOrWhiteSpace(p.LawsuitNumber))
            {
                var found = (await pol.SearchMatters(lawsuitNumber: p.LawsuitNumber, size: 1)).FirstOrDefault();
                if (found != null)
                {
                    var m = FromMatter(found);
                    p.IdMatter = m.IdMatter;
                    if (string.IsNullOrWhiteSpace(p.Title)) p.Title = m.Title;
                    if (string.IsNullOrWhiteSpace(p.ClientPrimary)) p.ClientPrimary = m.ClientPrimary;
                    if (string.IsNullOrWhiteSpace(p.Court)) p.Court = m.Court;
                    if (string.IsNullOrWhiteSpace(p.LastStatus)) p.LastStatus = m.LastStatus;
                }
            }

            // 2. Dados / status do processo + andamentos
            if (p.IdMatter is long idM)
            {
                var detail = await pol.GetMatterDetail(idM);
                if (detail == null) hadError = true;
                else
                {
                    var st = NameOrStr(detail["matterStatus"]).Trim();
                    var effectiveStatus = BoolVal(detail["isArchived"]) ? $"{st} (Arquivado)".Trim() : st;
                    if (!string.IsNullOrEmpty(effectiveStatus) && p.BaselineDone &&
                        !string.Equals(effectiveStatus, p.LastStatus, StringComparison.OrdinalIgnoreCase))
                    {
                        var key = $"proc_status_{p.Id}_{p.LastStatus}_{effectiveStatus}_{DateTime.Now:yyyyMMddHHmmss}";
                        HandleItem(key, "Status do Processo", $"Status alterado: {p.LastStatus} → {effectiveStatus}", $"Processo {p.DisplayLabel}");
                    }
                    if (!string.IsNullOrEmpty(effectiveStatus)) p.LastStatus = effectiveStatus;
                }

                var histories = await pol.GetMatterHistories(idM);
                if (histories == null) hadError = true;
                else
                {
                    foreach (var h in histories)
                    {
                        var hid = Str(h["id"]);
                        if (string.IsNullOrEmpty(hid)) continue;
                        var date = Formatter.ParseDateTime(h["createdAt"] ?? h["historyDate"])?.ToString("dd/MM/yyyy HH:mm") ?? "";
                        var content = Str(h["content"]).Trim();
                        if (string.IsNullOrEmpty(content)) content = "Nova movimentação registrada";
                        var domain = NameOrStr(h["historyDomain"]);
                        if (string.IsNullOrEmpty(domain)) domain = "Movimentação";
                        HandleItem($"proc_hist_{p.Id}_{hid}", domain, Trunc(content, 120), string.IsNullOrEmpty(date) ? content : $"{date} — {content}");
                    }
                }
            }

            // 3. Intimações / publicações
            if (!string.IsNullOrWhiteSpace(p.LawsuitNumber))
            {
                var subpoenas = await pol.GetSubpoenas(p.LawsuitNumber);
                if (subpoenas == null) hadError = true;
                else
                {
                    foreach (var s in subpoenas)
                    {
                        var sid = Str(s["id"]);
                        if (string.IsNullOrEmpty(sid)) continue;
                        var pub = Formatter.ParseDateTime(s["publicationDate"] ?? s["availabilityDate"])?.ToString("dd/MM/yyyy") ?? "";
                        var dl = Formatter.ParseDateTime(s["deadlineStart"])?.ToString("dd/MM/yyyy") ?? "";
                        var info = $"Publicação {pub}" + (string.IsNullOrEmpty(dl) ? "" : $" • Prazo {dl}");
                        HandleItem($"proc_subp_{p.Id}_{sid}", "Intimação / Publicação", info, $"Nova intimação para {p.LawsuitNumber} ({info})");
                    }
                }
            }

            // 4. Tarefas e eventos que mencionem o processo
            var numNorm = DigitsOnly(p.LawsuitNumber);
            bool Matches(JsonObject obj, string textField)
            {
                var hay = $"{Str(obj[textField])} {Str(obj["description"])}";
                if (!string.IsNullOrWhiteSpace(p.LawsuitNumber) && hay.Contains(p.LawsuitNumber, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (numNorm.Length >= 10 && DigitsOnly(hay).Contains(numNorm, StringComparison.Ordinal))
                    return true;
                return string.IsNullOrWhiteSpace(p.LawsuitNumber) && p.Title.Length >= 5 && hay.Contains(p.Title, StringComparison.OrdinalIgnoreCase);
            }

            foreach (var t in tasks.Where(t => Matches(t, "name")))
            {
                var tid = Str(t["id"]);
                if (string.IsNullOrEmpty(tid)) continue;
                var name = Str(t["name"]);
                if (string.IsNullOrEmpty(name)) name = "Tarefa";
                var dl = Formatter.ParseDateTime(t["deadline"])?.ToString("dd/MM/yyyy") ?? "Sem prazo";
                HandleItem($"proc_task_{p.Id}_{tid}", "Tarefa Vinculada", $"{name} ({dl})", $"Tarefa: {name} • Prazo: {dl}");
            }

            foreach (var ev in events.Where(ev => Matches(ev, "title")))
            {
                var eid = Str(ev["id"]);
                if (string.IsNullOrEmpty(eid)) continue;
                var title = Str(ev["title"]);
                if (string.IsNullOrEmpty(title)) title = "Compromisso";
                var dt = Formatter.ParseDateTime(ev["startDate"])?.ToString("dd/MM/yyyy HH:mm") ?? "";
                HandleItem($"proc_event_{p.Id}_{eid}", "Agenda Vinculada", $"{title} ({dt})", $"Compromisso: {title} • {dt}");
            }

            if (!hadError) p.BaselineDone = true;
            p.LastCheckedAt = DateTime.Now.ToString("dd/MM/yyyy HH:mm");
            if (procAlerts.Count > 0)
            {
                p.LastEventSummary = $"{procAlerts[0].Category}: {procAlerts[0].Summary}";
                alerts.AddRange(procAlerts);
            }
            if (db.WatchedProcessExists(p.Id)) db.UpsertWatchedProcess(p);
        }

        if (alerts.Count > 0)
            db.Log("INFO", $"Acompanhamento especial: {alerts.Count} novidade(s) detectada(s).");
        return alerts;
    }

    static string Trunc(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
