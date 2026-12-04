using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PolNotifier.Core;

public sealed class WatchedProcess
{
    public string Id { get; set; } = "";
    public long? IdMatter { get; set; }
    public string LawsuitNumber { get; set; } = "";
    public string Title { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Observation { get; set; } = "";
    public string ClientPrimary { get; set; } = "";
    public string Court { get; set; } = "";
    public string LastStatus { get; set; } = "";
    public bool BaselineDone { get; set; }
    public string LastCheckedAt { get; set; } = "";
    public string LastEventSummary { get; set; } = "";
    public long UpdatedAtMs { get; set; }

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
        var subject = Str(m["subject"]);
        if (string.IsNullOrEmpty(title)) title = subject;
        if (string.IsNullOrEmpty(title)) title = "Processo sem título";
        return new WatchedProcess
        {
            Id = idMatter is long id ? $"matter_{id}" : $"manual_{DigitsOnly(num)}",
            IdMatter = idMatter,
            LawsuitNumber = num.Trim(),
            Title = title.Trim(),
            Subject = subject.Trim(),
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
                if (p.BaselineDone && !procAlerts.Any(a => a.Category == category && a.Summary == summary && a.Detail == detail))
                    procAlerts.Add(new SpecialAlert(p.Id, p.DisplayLabel, category, summary, detail));
            }

            // 1. Tentar vincular idMatter se cadastrado só com número CNJ
            bool metaChanged = false;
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
                    metaChanged = true;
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
                    if (!string.IsNullOrEmpty(effectiveStatus) && !string.Equals(effectiveStatus, p.LastStatus, StringComparison.OrdinalIgnoreCase))
                    {
                        p.LastStatus = effectiveStatus;
                        metaChanged = true;
                    }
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
                        var subpKey = (!string.IsNullOrEmpty(pub) || !string.IsNullOrEmpty(dl))
                            ? $"proc_subp_{p.Id}_{pub}_{dl}"
                            : $"proc_subp_{p.Id}_{sid}";
                        HandleItem(subpKey, "Intimação / Publicação", info, $"Nova intimação para {p.LawsuitNumber} ({info})");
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
            if (metaChanged) p.UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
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

    public static async Task SyncWithWeb(Database db, PolClient pol, Config config)
    {
        var baseUrl = config.WebSyncUrl;
        if (string.IsNullOrWhiteSpace(baseUrl)) return;
        try
        {
            var token = await pol.GetLoginAccessToken();
            if (string.IsNullOrEmpty(token)) return;

            var payload = new
            {
                processes = db.GetWatchedProcesses().Select(p => new
                {
                    id = p.Id,
                    id_matter = p.IdMatter,
                    lawsuit_number = p.LawsuitNumber,
                    title = p.Title,
                    subject = p.Subject,
                    observation = p.Observation,
                    client_primary = p.ClientPrimary,
                    court = p.Court,
                    last_status = p.LastStatus,
                    updated_at_ms = p.UpdatedAtMs,
                }).ToList(),
                deleted = db.GetWatchedDeleted(),
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/watched-processes/sync");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await PolClient.Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
            {
                db.Log("WARNING", $"Sync Web (processos): HTTP {(int)resp.StatusCode}");
                return;
            }
            var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync()) as JsonObject;
            if (root?["processes"] is not JsonArray procsArr || root["deleted"] is not JsonObject delObj) return;

            var merged = procsArr.OfType<JsonObject>().Select(o => new WatchedProcess
            {
                Id = Str(o["id"]),
                IdMatter = LongVal(o["id_matter"]),
                LawsuitNumber = Str(o["lawsuit_number"]),
                Title = Str(o["title"]),
                Subject = Str(o["subject"]),
                Observation = Str(o["observation"]),
                ClientPrimary = Str(o["client_primary"]),
                Court = Str(o["court"]),
                LastStatus = Str(o["last_status"]),
                UpdatedAtMs = LongVal(o["updated_at_ms"]) ?? 0,
            }).Where(p => !string.IsNullOrEmpty(p.Id)).ToList();

            var del = new Dictionary<string, long>();
            foreach (var kv in delObj)
                if (LongVal(kv.Value) is long ts) del[kv.Key] = ts;
            db.ReplaceWatchedFromSync(merged, del);
        }
        catch (Exception e)
        {
            db.Log("WARNING", $"Sync Web (processos) falhou: {e.Message}");
        }
    }
}
