using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PolNotifier.Core;

namespace PolNotifier.Ui;

public partial class MainWindow
{
    public void RefreshProcessesIfVisible()
    {
        if (ViewProcesses.Visibility == Visibility.Visible) RefreshProcesses();
    }

    void RefreshProcesses()
    {
        WatchedProcessesList.Children.Clear();
        var list = _db.GetWatchedProcesses();
        if (list.Count == 0)
        {
            WatchedProcessesList.Children.Add(new TextBlock
            {
                Text = "Nenhum processo no acompanhamento especial. Busque acima ou cadastre manualmente.",
                Foreground = Theme.Brush("#71717a"), FontSize = 12, Margin = new Thickness(0, 6, 0, 6)
            });
            return;
        }
        foreach (var p in list)
        {
            var dp = new DockPanel();
            var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(btns, Dock.Right);
            var rm = new Button
            {
                Content = "Remover", Style = (Style)FindResource("FlatButton"),
                Background = Theme.Brush("#7f1d1d"), Padding = new Thickness(10, 5, 10, 5), FontSize = 11
            };
            rm.Click += async (_, _) =>
            {
                await _scheduler.RemoveAndSyncSpecial(p.Id);
                RefreshProcesses();
            };
            btns.Children.Add(rm);
            dp.Children.Add(btns);

            var info = new StackPanel();
            info.Children.Add(new TextBlock
            {
                Text = p.DisplayLabel, FontSize = 13, FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap
            });
            var meta = string.Join(" • ", new[] { p.Subject, p.ClientPrimary, p.Court, p.LastStatus }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (!string.IsNullOrEmpty(meta))
                info.Children.Add(new TextBlock { Text = meta, FontSize = 11, Foreground = Theme.Brush("#a1a1aa"), Margin = new Thickness(0, 2, 0, 0) });
            if (!string.IsNullOrWhiteSpace(p.Observation))
                info.Children.Add(new TextBlock { Text = $"Obs: {p.Observation}", FontSize = 11, Foreground = Theme.Brush("#93c5fd"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            var checkInfo = string.IsNullOrWhiteSpace(p.LastCheckedAt)
                ? "Aguardando primeira verificação (capturará estado inicial sem alertar)"
                : $"Última verificação: {p.LastCheckedAt}" + (string.IsNullOrWhiteSpace(p.LastEventSummary) ? "" : $" • {p.LastEventSummary}");
            info.Children.Add(new TextBlock { Text = checkInfo, FontSize = 11, Foreground = Theme.Brush("#71717a"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            dp.Children.Add(info);

            WatchedProcessesList.Children.Add(new Border
            {
                Background = Theme.Brush("#121215"), BorderBrush = Theme.Brush("#27272a"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 8),
                Child = dp
            });
        }
    }

    void OnProcSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnSearchMatters(sender, e);
    }

    async void OnSearchMatters(object sender, RoutedEventArgs e)
    {
        var q = TxtProcSearch.Text.Trim();
        BtnSearchMatters.IsEnabled = false;
        MatterSearchResults.Children.Clear();
        MatterSearchResults.Children.Add(new TextBlock { Text = "Buscando no POL ADV...", Foreground = Theme.Brush("#a1a1aa"), FontSize = 12 });
        try
        {
            var matters = await _pol.SearchMatters(textSearch: string.IsNullOrEmpty(q) ? null : q, size: 20);
            var candidates = matters.Select(SpecialMonitor.FromMatter).ToList();

            // Fallback: se o endpoint de processos não achou (ex: tarefa avulsa sem processo vinculado), busca nas tarefas/agenda em cache
            if (candidates.Count == 0 && !string.IsNullOrEmpty(q))
            {
                var qDigits = SpecialMonitor.DigitsOnly(q);
                var seenIds = new HashSet<string>();
                foreach (var (type, rawJson) in _db.GetCachedItems())
                {
                    if (JsonNode.Parse(rawJson) is not JsonObject obj) continue;
                    var title = (string?)obj["name"] ?? (string?)obj["title"] ?? "";
                    var desc = (string?)obj["description"] ?? "";
                    var hay = $"{title} {desc}";
                    var match = hay.Contains(q, StringComparison.OrdinalIgnoreCase)
                                || (qDigits.Length >= 6 && SpecialMonitor.DigitsOnly(hay).Contains(qDigits, StringComparison.Ordinal));
                    if (!match) continue;

                    var cnjMatch = Regex.Match(hay, @"\d{7}-\d{2}\.\d{4}\.\d\.\d{2}\.\d{4}");
                    var cnj = cnjMatch.Success ? cnjMatch.Value : (qDigits.Length >= 10 ? q : "");
                    var norm = SpecialMonitor.DigitsOnly(cnj);
                    var id = !string.IsNullOrEmpty(norm)
                        ? $"manual_{norm}"
                        : $"manual_{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(title.ToLowerInvariant())))[..12]}";
                    if (!seenIds.Add(id)) continue;

                    candidates.Add(new WatchedProcess
                    {
                        Id = id,
                        LawsuitNumber = cnj,
                        Title = string.IsNullOrWhiteSpace(title) ? cnj : title.Trim(),
                        LastStatus = type == "TASK" ? "Encontrado em Tarefas" : "Encontrado na Agenda",
                    });
                }
            }

            MatterSearchResults.Children.Clear();
            if (candidates.Count == 0)
            {
                MatterSearchResults.Children.Add(new TextBlock { Text = "Nenhum processo encontrado.", Foreground = Theme.Brush("#71717a"), FontSize = 12 });
                return;
            }
            var existing = _db.GetWatchedProcesses().Select(w => w.Id).ToHashSet();
            foreach (var wp in candidates)
            {
                var dp = new DockPanel();
                var add = new Button
                {
                    Content = existing.Contains(wp.Id) ? "✓ Monitorado" : "+ Monitorar",
                    IsEnabled = !existing.Contains(wp.Id),
                    Style = (Style)FindResource("FlatButton"),
                    Background = existing.Contains(wp.Id) ? Theme.Brush("#27272a") : Theme.Brush("#1d4ed8"),
                    Padding = new Thickness(10, 4, 10, 4), FontSize = 11
                };
                DockPanel.SetDock(add, Dock.Right);
                add.Click += async (_, _) =>
                {
                    var dlg = new LinkProcessWindow(_pol, wp) { Owner = this };
                    if (dlg.ShowDialog() != true) return;
                    add.Content = "✓ Monitorado";
                    add.IsEnabled = false;
                    add.Background = Theme.Brush("#27272a");
                    await _scheduler.AddAndSyncSpecial(dlg.Result);
                    RefreshProcesses();
                };
                dp.Children.Add(add);

                var st = new StackPanel();
                st.Children.Add(new TextBlock { Text = wp.DisplayLabel, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis });
                var sub = string.Join(" • ", new[] { wp.ClientPrimary, wp.Court, wp.LastStatus }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (!string.IsNullOrEmpty(sub))
                    st.Children.Add(new TextBlock { Text = sub, FontSize = 11, Foreground = Theme.Brush("#a1a1aa"), TextTrimming = TextTrimming.CharacterEllipsis });
                dp.Children.Add(st);

                MatterSearchResults.Children.Add(new Border
                {
                    Background = Theme.Brush("#121215"), BorderBrush = Theme.Brush("#27272a"), BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 0, 4),
                    Child = dp
                });
            }
        }
        finally { BtnSearchMatters.IsEnabled = true; }
    }

    async void OnAddManualProcess(object sender, RoutedEventArgs e)
    {
        var cnj = TxtManualCnj.Text.Trim();
        var title = TxtManualTitle.Text.Trim();
        var subject = TxtManualSubject.Text.Trim();
        var obs = TxtManualObs.Text.Trim();
        var draft = new WatchedProcess
        {
            LawsuitNumber = cnj,
            Title = string.IsNullOrEmpty(title) ? cnj : title,
            Subject = subject,
            Observation = obs,
        };
        var dlg = new LinkProcessWindow(_pol, draft) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        await _scheduler.AddAndSyncSpecial(dlg.Result);
        TxtManualCnj.Text = "";
        TxtManualTitle.Text = "";
        TxtManualSubject.Text = "";
        TxtManualObs.Text = "";
        RefreshProcesses();
    }

    async void OnCheckProcessesNow(object sender, RoutedEventArgs e)
    {
        BtnCheckProcesses.IsEnabled = false;
        try
        {
            var alerts = await _scheduler.CheckSpecialNow();
            RefreshProcesses();
            if (alerts.Count == 0)
                Alert.Show(this, "Processos", "Verificação concluída. Nenhuma novidade desde a última checagem.");
        }
        finally { BtnCheckProcesses.IsEnabled = true; }
    }

    void OnTestSpecialToast(object sender, RoutedEventArgs e) =>
        SpecialToastWindow.ShowAlerts([
            new SpecialAlert("test", "0001234-56.2024.8.00.0001 — Processo de Teste", "Movimentação (Teste)",
                "Exemplo de toast persistente", "Este toast permanece visível na tela até que você clique em Dispensar.")
        ], ShowFromTray);
}
