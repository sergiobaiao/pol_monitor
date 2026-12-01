using System.Diagnostics;
using System.Windows;
using PolNotifier.Core;

namespace PolNotifier.Ui;

/// <summary>Toast persistente (nunca fecha sozinho) para alertas de processos em acompanhamento especial.</summary>
public partial class SpecialToastWindow : Window
{
    static readonly List<SpecialToastWindow> OpenToasts = [];
    readonly Action? _onOpenPanel;

    SpecialToastWindow(string processLabel, string category, string detail, Action? onOpenPanel)
    {
        InitializeComponent();
        _onOpenPanel = onOpenPanel;
        LblProcess.Text = processLabel;
        LblCategory.Text = category;
        LblDetail.Text = detail;
        if (onOpenPanel == null) BtnOpen.Visibility = Visibility.Collapsed;
        Closed += (_, _) =>
        {
            OpenToasts.Remove(this);
            RepositionAll();
        };
    }

    public static void ShowAlerts(List<SpecialAlert> alerts, Action? onOpenPanel = null)
    {
        if (alerts.Count == 0) return;
        // Agrupa se houver muitos alertas de uma vez para não inundar a tela
        if (alerts.Count > 3)
        {
            var summary = string.Join("\n• ", alerts.Take(8).Select(a => $"[{a.Category}] {a.ProcessLabel}: {a.Summary}"));
            if (alerts.Count > 8) summary += $"\n...e mais {alerts.Count - 8} novidade(s).";
            ShowSingle($"{alerts.Count} novidades em processos monitorados", "Resumo do Acompanhamento Especial", "• " + summary, onOpenPanel);
            return;
        }
        foreach (var a in alerts)
            ShowSingle(a.ProcessLabel, a.Category, a.Detail, onOpenPanel);
    }

    public static void CloseAll()
    {
        foreach (var t in OpenToasts.ToList())
            t.Close();
    }

    static void ShowSingle(string processLabel, string category, string detail, Action? onOpenPanel)
    {
        var toast = new SpecialToastWindow(processLabel, category, detail, onOpenPanel);
        OpenToasts.Add(toast);
        toast.Show();
        toast.UpdateLayout();
        RepositionAll();
    }

    static void RepositionAll()
    {
        var wa = SystemParameters.WorkArea;
        double bottom = wa.Bottom - 8;
        foreach (var t in OpenToasts)
        {
            t.Left = wa.Right - t.ActualWidth - 8;
            t.Top = bottom - t.ActualHeight;
            bottom = t.Top - 6;
        }
    }

    void OnOpenPanel(object sender, RoutedEventArgs e) => _onOpenPanel?.Invoke();
    void OnDismiss(object sender, RoutedEventArgs e) => Close();
}
