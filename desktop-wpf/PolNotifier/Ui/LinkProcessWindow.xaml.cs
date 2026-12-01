using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PolNotifier.Core;

namespace PolNotifier.Ui;

public partial class LinkProcessWindow : Window
{
    public sealed record OptionItem(long Id, string Name);
    public sealed record ContactItem(long Id, string Name, string Label);

    readonly PolClient _pol;
    readonly WatchedProcess _wp;
    ContactItem? _selectedContact;

    public WatchedProcess Result => _wp;

    public LinkProcessWindow(PolClient pol, WatchedProcess wp)
    {
        InitializeComponent();
        _pol = pol;
        _wp = wp;
        TxtCnj.Text = wp.LawsuitNumber;
        TxtTitle.Text = wp.Title;
        TxtSubject.Text = wp.Subject;
        TxtObservation.Text = wp.Observation;
        if (wp.IdMatter != null)
        {
            PanelMatterType.Visibility = Visibility.Collapsed;
            PanelMatterStatus.Visibility = Visibility.Collapsed;
        }
        Loaded += async (_, _) => await LoadMetadata();
    }

    static List<OptionItem> ToOptions(List<JsonObject> raw) =>
        raw.Select(o => (
            Id: o["id"] is JsonValue jv && jv.TryGetValue<long>(out var id) ? id : 0,
            Name: (string?)o["name"] ?? ""
        )).Where(x => x.Id > 0 && !string.IsNullOrWhiteSpace(x.Name))
          .Select(x => new OptionItem(x.Id, x.Name)).ToList();

    async Task LoadMetadata()
    {
        var partyTask = _pol.GetPartyTypes();
        var typeTask = _wp.IdMatter == null ? _pol.GetMatterTypes() : Task.FromResult<List<JsonObject>>([]);
        var statusTask = _wp.IdMatter == null ? _pol.GetMatterStatuses() : Task.FromResult<List<JsonObject>>([]);
        await Task.WhenAll(partyTask, typeTask, statusTask);

        CmbPartyType.ItemsSource = ToOptions(partyTask.Result);
        if (CmbPartyType.Items.Count > 0) CmbPartyType.SelectedIndex = 0;

        if (_wp.IdMatter == null)
        {
            var types = ToOptions(typeTask.Result);
            CmbMatterType.ItemsSource = types;
            if (types.Count > 0) CmbMatterType.SelectedIndex = 0;

            var statuses = ToOptions(statusTask.Result);
            CmbMatterStatus.ItemsSource = statuses;
            var ativoIdx = statuses.FindIndex(s => s.Name.Trim().Equals("Ativo", StringComparison.OrdinalIgnoreCase));
            CmbMatterStatus.SelectedIndex = ativoIdx >= 0 ? ativoIdx : (statuses.Count > 0 ? 0 : -1);
        }
    }

    void OnContactKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnSearchContacts(sender, e);
    }

    async void OnSearchContacts(object sender, RoutedEventArgs e)
    {
        BtnSearchContact.IsEnabled = false;
        try
        {
            var contacts = await _pol.SearchContacts(TxtContactSearch.Text.Trim());
            var items = contacts.Select(c =>
            {
                var id = c["id"] is JsonValue jv && jv.TryGetValue<long>(out var v) ? v : 0;
                var name = (string?)c["name"] ?? "";
                var email = (string?)c["primaryEmail"] ?? "";
                var lbl = string.IsNullOrWhiteSpace(email) ? name : $"{name} ({email})";
                return new ContactItem(id, name, lbl);
            }).Where(c => c.Id > 0 && !string.IsNullOrWhiteSpace(c.Name)).ToList();

            LstContacts.ItemsSource = items;
            LstContacts.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (items.Count == 0)
                Alert.Show(this, "Contatos", "Nenhum cliente/contato encontrado para essa busca.");
        }
        finally { BtnSearchContact.IsEnabled = true; }
    }

    void OnContactSelected(object sender, SelectionChangedEventArgs e)
    {
        if (LstContacts.SelectedItem is not ContactItem c) return;
        _selectedContact = c;
        LblSelectedContact.Text = $"Cliente selecionado: {c.Name}";
        BtnClearContact.Visibility = Visibility.Visible;
        PanelLinkMeta.Visibility = Visibility.Visible;
    }

    void OnClearContact(object sender, RoutedEventArgs e)
    {
        _selectedContact = null;
        LstContacts.SelectedItem = null;
        LblSelectedContact.Text = "Nenhum cliente selecionado (monitoramento apenas local)";
        BtnClearContact.Visibility = Visibility.Collapsed;
        PanelLinkMeta.Visibility = Visibility.Collapsed;
    }

    async void OnSave(object sender, RoutedEventArgs e)
    {
        var cnj = TxtCnj.Text.Trim();
        var title = TxtTitle.Text.Trim();
        var subject = TxtSubject.Text.Trim();
        var obs = TxtObservation.Text.Trim();
        if (string.IsNullOrEmpty(cnj) && string.IsNullOrEmpty(title))
        {
            Alert.Show(this, "Atenção", "Informe o número CNJ ou um título.", isError: true);
            return;
        }

        if (_selectedContact != null)
        {
            if (CmbPartyType.SelectedItem is not OptionItem party)
            {
                Alert.Show(this, "Atenção", "Selecione a relação com o processo.", isError: true);
                return;
            }
            BtnSave.IsEnabled = false;
            try
            {
                if (_wp.IdMatter == null)
                {
                    if (string.IsNullOrEmpty(cnj))
                    {
                        Alert.Show(this, "Atenção", "Para cadastrar o processo no cliente no POL ADV, informe o número CNJ.", isError: true);
                        return;
                    }
                    if (CmbMatterType.SelectedItem is not OptionItem mType || CmbMatterStatus.SelectedItem is not OptionItem mStatus)
                    {
                        Alert.Show(this, "Atenção", "Selecione o tipo e a situação do processo.", isError: true);
                        return;
                    }
                    var subj = !string.IsNullOrEmpty(subject) ? subject : (!string.IsNullOrEmpty(title) ? title : cnj);
                    var ttl = string.IsNullOrEmpty(title) ? subj : title;
                    var (ok, idMatter, err) = await _pol.CreateMatter(cnj, subj, ttl, mType.Id, mStatus.Id,
                        _selectedContact.Id, _selectedContact.Name, party.Id, party.Name);
                    if (!ok)
                    {
                        Alert.Show(this, "Erro ao cadastrar no POL", err, isError: true);
                        return;
                    }
                    if (idMatter is long idM)
                    {
                        _wp.IdMatter = idM;
                        _wp.Id = $"matter_{idM}";
                    }
                    _wp.LastStatus = mStatus.Name;
                }
                else
                {
                    var (ok, err) = await _pol.AddClientToMatter(_wp.IdMatter.Value,
                        _selectedContact.Id, _selectedContact.Name, party.Id, party.Name);
                    if (!ok)
                    {
                        Alert.Show(this, "Erro ao vincular no POL", err, isError: true);
                        return;
                    }
                }
                _wp.ClientPrimary = _selectedContact.Name;
            }
            finally { BtnSave.IsEnabled = true; }
        }

        _wp.LawsuitNumber = cnj;
        _wp.Title = string.IsNullOrEmpty(title) ? cnj : title;
        _wp.Subject = subject;
        _wp.Observation = obs;
        if (string.IsNullOrEmpty(_wp.Id))
        {
            var norm = SpecialMonitor.DigitsOnly(cnj);
            _wp.Id = !string.IsNullOrEmpty(norm)
                ? $"manual_{norm}"
                : $"manual_{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_wp.Title.ToLowerInvariant())))[..12]}";
        }
        DialogResult = true;
    }

    void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
