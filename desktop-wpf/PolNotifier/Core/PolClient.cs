using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PolNotifier.Core;

public sealed class LoginException(string message) : Exception(message);

public sealed record Tokens(string AccessToken, string? RefreshToken, int ExpiresIn);

/// <summary>Cliente do POL ADV (Keycloak + gateway), como app/pol_client.py.</summary>
public sealed class PolClient(Config config)
{
    const string KeycloakTokenUrl = "https://keycloak.pol.adv.br/auth/realms/pol-prod/protocol/openid-connect/token";
    const string GatewayUrl = "https://office-api.pol.adv.br";

    public static readonly HttpClient Http = CreateHttp();

    static HttpClient CreateHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        // O nginx do gateway responde 403 a requisições sem User-Agent (o HttpClient não envia nenhum)
        h.DefaultRequestHeaders.UserAgent.ParseAdd("PolNotifier/2.0");
        return h;
    }

    readonly Database _db = config.Db;
    readonly SemaphoreSlim _authLock = new(1, 1);
    // Tokens e senhas ficam só em memória; o login acontece a cada abertura do app
    string? _accessToken, _refreshToken;
    DateTime _expiry;
    // O login do app identifica o usuário/banco; a conta da API é quem de fato é consultado no POL.
    // Por padrão são a mesma, mas podem ser diferentes (Configurações → Conta da API).
    string _loginEmail = "", _loginPassword = "", _activeUser = "", _activePassword = "", _apiSub = "";
    string? _loginAccessToken;
    DateTime _loginExpiry;
    public const string ApiCredentialService = "POL ADV Notifier API";

    /// <summary>Usuário cuja conta a API está usando agora.</summary>
    public string ApiUser => _activeUser;
    public bool UsesLoginAccount => string.Equals(_activeUser, _loginEmail, StringComparison.OrdinalIgnoreCase);

    public async Task<string?> GetLoginAccessToken()
    {
        if (UsesLoginAccount) return await Authenticate() ? _accessToken : null;
        if (_loginAccessToken != null && DateTime.UtcNow < _loginExpiry) return _loginAccessToken;
        if (string.IsNullOrEmpty(_loginEmail) || string.IsNullOrEmpty(_loginPassword)) return null;
        try
        {
            var t = await KeycloakLogin(_loginEmail, _loginPassword);
            _loginAccessToken = t.AccessToken;
            _loginExpiry = DateTime.UtcNow.AddSeconds(t.ExpiresIn - 30);
            return _loginAccessToken;
        }
        catch { return null; }
    }

    static async Task<HttpResponseMessage> PostToken(Dictionary<string, string> form) =>
        await Http.PostAsync(KeycloakTokenUrl, new FormUrlEncodedContent(form));

    static Tokens ParseTokens(string json)
    {
        var o = JsonNode.Parse(json)!;
        return new((string)o["access_token"]!, (string?)o["refresh_token"], (int?)o["expires_in"] ?? 300);
    }

    /// <summary>Valida e-mail/senha direto no Keycloak (grant_type=password).</summary>
    public static async Task<Tokens> KeycloakLogin(string email, string password)
    {
        HttpResponseMessage resp;
        try
        {
            resp = await PostToken(new() { ["client_id"] = "web_app", ["grant_type"] = "password",
                                           ["username"] = email, ["password"] = password });
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            throw new LoginException($"Não foi possível conectar ao POL ADV: {e.Message}");
        }
        var body = await resp.Content.ReadAsStringAsync();
        if (resp.IsSuccessStatusCode) return ParseTokens(body);
        if (resp.StatusCode == HttpStatusCode.Unauthorized) throw new LoginException("E-mail ou senha incorretos.");
        string detail = body;
        try { detail = (string?)JsonNode.Parse(body)?["error_description"] ?? body; } catch (JsonException) { }
        throw new LoginException($"O POL ADV recusou o login (HTTP {(int)resp.StatusCode}): {detail}");
    }

    /// <summary>Payload do JWT (sem validar assinatura: veio direto do Keycloak via HTTPS).</summary>
    public static JsonNode JwtClaims(string token)
    {
        var p = token.Split('.')[1].Replace('-', '+').Replace('_', '/');
        p = p.PadRight(p.Length + (4 - p.Length % 4) % 4, '=');
        return JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(p)))!;
    }

    public async Task StartSession(Tokens tokens, string email, string password)
    {
        _loginEmail = _activeUser = email;
        _loginPassword = _activePassword = password;
        _loginAccessToken = tokens.AccessToken;
        _loginExpiry = DateTime.UtcNow.AddSeconds(tokens.ExpiresIn - 30);
        _refreshToken = null;
        Store(tokens);
        config.PolEmail = email;
        _apiSub = config.PolUserId = (string?)JwtClaims(_accessToken!)["sub"] ?? "";
        _db.Log("INFO", $"Login POL ADV realizado para {email}");
        await ApplySavedApiAccount();
        if (string.IsNullOrEmpty(config.PolOfficeId)) await LoadOffice();
    }

    /// <summary>Se o usuário configurou uma conta de API diferente do login, entra com ela (senha no Credential Manager).</summary>
    async Task ApplySavedApiAccount()
    {
        var api = config.PolApiUser;
        if (api == "" || string.Equals(api, _loginEmail, StringComparison.OrdinalIgnoreCase)) return;
        string? pw = null;
        try { pw = CredentialStore.GetPassword(api, ApiCredentialService); } catch (Exception) { }
        if (pw == null)
        {
            _db.Log("WARNING", $"Senha da conta da API ({api}) não encontrada no Gerenciador de Credenciais; usando a conta do login.");
            return;
        }
        try
        {
            SwitchTo(api, pw, await KeycloakLogin(api, pw));
            _db.Log("INFO", $"Conta da API: {api}");
        }
        catch (LoginException e) { _db.Log("ERROR", $"Conta da API ({api}) recusada ({e.Message}); usando a conta do login."); }
    }

    void SwitchTo(string user, string password, Tokens t)
    {
        _activeUser = user;
        _activePassword = password;
        _refreshToken = null;
        Store(t);
        _apiSub = (string?)JwtClaims(_accessToken!)["sub"] ?? "";
    }

    /// <summary>Define a conta usada na API (pode ser diferente do login). Valida no Keycloak antes de salvar;
    /// senha em branco reaproveita a salva (ou a do login, se for o mesmo usuário). Lança LoginException se recusada.</summary>
    public async Task SetApiAccount(string user, string password)
    {
        user = user.Trim();
        if (user == "") throw new LoginException("Informe o usuário da conta da API.");
        if (string.Equals(user, _loginEmail, StringComparison.OrdinalIgnoreCase) && (password == "" || password == _loginPassword))
        {
            await UseLoginAccount();
            return;
        }
        if (password == "")
        {
            password = (string.Equals(user, _activeUser, StringComparison.OrdinalIgnoreCase) ? _activePassword
                        : CredentialStore.GetPassword(user, ApiCredentialService)) ?? "";
            if (password == "") throw new LoginException("Informe a senha da conta da API.");
        }
        var tokens = await KeycloakLogin(user, password);
        SwitchTo(user, password, tokens);
        config.PolApiUser = user;
        CredentialStore.SetPassword(user, password, ApiCredentialService);
        await AfterAccountChange($"Conta da API alterada para {user}.");
    }

    public async Task UseLoginAccount()
    {
        var old = config.PolApiUser;
        if (UsesLoginAccount && old == "") return;
        SwitchTo(_loginEmail, _loginPassword, await KeycloakLogin(_loginEmail, _loginPassword));
        config.PolApiUser = "";
        if (old != "") { try { CredentialStore.DeletePassword(old, ApiCredentialService); } catch (Exception) { } }
        await AfterAccountChange("A API voltou a usar a conta do login.");
    }

    async Task AfterAccountChange(string message)
    {
        _db.ClearCachedItems(); // o cache era de outra conta
        await LoadOffice();     // o escritório pode ser outro
        _db.Log("INFO", message);
    }

    void Store(Tokens t)
    {
        _accessToken = t.AccessToken;
        _refreshToken = t.RefreshToken ?? _refreshToken;
        _expiry = DateTime.UtcNow.AddSeconds(t.ExpiresIn);
    }

    public async Task<bool> Authenticate()
    {
        await _authLock.WaitAsync();
        try
        {
            // Token válido com mais de 5 minutos de folga
            if (_accessToken != null && DateTime.UtcNow < _expiry.AddMinutes(-5)) return true;
            if (_refreshToken != null && await Refresh()) return true;
            // Refresh expirou: refaz o login com a senha da conta da API em uso
            if (_activePassword == "")
            {
                _db.Log("WARNING", "Sessão POL expirada. Faça login novamente.");
                return false;
            }
            try
            {
                Store(await KeycloakLogin(_activeUser, _activePassword));
                _db.Log("INFO", $"Sessão POL renovada para {_activeUser}");
                return true;
            }
            catch (LoginException e)
            {
                _db.Log("ERROR", $"Falha na autenticação POL: {e.Message}");
                return false;
            }
        }
        finally { _authLock.Release(); }
    }

    async Task<bool> Refresh()
    {
        try
        {
            var resp = await PostToken(new() { ["client_id"] = "web_app", ["grant_type"] = "refresh_token",
                                               ["refresh_token"] = _refreshToken! });
            if (resp.IsSuccessStatusCode)
            {
                Store(ParseTokens(await resp.Content.ReadAsStringAsync()));
                _db.Log("INFO", "Token POL ADV renovado com sucesso.");
                return true;
            }
        }
        catch (Exception e) { _db.Log("WARNING", $"Falha ao renovar token POL: {e.Message}"); }
        return false;
    }

    HttpRequestMessage Get(string path, bool tenant = true)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, GatewayUrl + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (tenant)
        {
            req.Headers.Add("x-officeid", config.PolOfficeId);
            req.Headers.Add("x-selecteduserid", _apiSub);
        }
        return req;
    }

    /// <summary>Primeiro login do usuário: usa o primeiro escritório ao qual ele pertence.</summary>
    async Task LoadOffice()
    {
        try
        {
            var resp = await Http.SendAsync(Get("/services/lawoffice/api/office/offices", tenant: false));
            if (resp.IsSuccessStatusCode && JsonNode.Parse(await resp.Content.ReadAsStringAsync()) is JsonArray { Count: > 0 } offices)
            {
                config.PolOfficeId = offices[0]!["id"]!.ToString();
                _db.Log("INFO", $"Escritório POL detectado: {offices[0]!["name"]} (#{config.PolOfficeId})");
            }
        }
        catch (Exception e) { _db.Log("WARNING", $"Não foi possível detectar o escritório do usuário: {e.Message}"); }
    }

    /// <summary>Busca todas as páginas (o Python parava nas 100 primeiras).</summary>
    async Task<List<JsonObject>?> FetchAll(string path, string label)
    {
        const int size = 100;
        var all = new List<JsonObject>();
        for (int page = 0; page < 50; page++)
        {
            var sep = path.Contains('?') ? '&' : '?';
            var resp = await Http.SendAsync(Get($"{path}{sep}size={size}&page={page}"));
            var body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                _db.Log("ERROR", $"Erro ao buscar {label} ({(int)resp.StatusCode}): {body}");
                return null;
            }
            var arr = (JsonNode.Parse(body) as JsonArray ?? []).OfType<JsonObject>().ToList();
            // Guarda contra um gateway que ignore "page" e devolva sempre a mesma página
            if (arr.Count > 0 && all.Any(o => o["id"]?.ToString() == arr[0]["id"]?.ToString())) break;
            all.AddRange(arr);
            if (arr.Count < size) break;
        }
        return all;
    }

    public async Task<List<JsonObject>> GetTasks()
    {
        if (!await Authenticate()) return [];
        try
        {
            var tasks = await FetchAll("/services/lawoffice/api/task/tasks?active=true&sort=deadline,asc", "tarefas");
            if (tasks == null) return [];
            foreach (var t in tasks)
                _db.UpsertCachedItem($"task_{t["id"]}", "TASK", (string?)t["name"] ?? "Tarefa sem título",
                    (string?)t["description"] ?? "", (string?)t["status"] ?? "PENDING",
                    t["priority"]?.ToString() ?? "MEDIUM", (string?)t["deadline"], t.ToJsonString());
            _db.Log("INFO", $"{tasks.Count} tarefas sincronizadas do POL ADV.");
            return tasks;
        }
        catch (Exception e)
        {
            _db.Log("ERROR", $"Exceção ao consultar tarefas: {e.Message}");
            return [];
        }
    }

    public async Task<List<JsonObject>> GetEvents()
    {
        if (!await Authenticate()) return [];
        try
        {
            var events = await FetchAll("/services/lawoffice/api/calendar/events?sort=startDate,asc", "eventos");
            if (events == null) return [];
            foreach (var ev in events)
                _db.UpsertCachedItem($"event_{ev["id"]}", "EVENT", (string?)ev["title"] ?? "Evento sem título",
                    (string?)ev["description"] ?? "", "SCHEDULED", "NORMAL", (string?)ev["startDate"], ev.ToJsonString());
            _db.Log("INFO", $"{events.Count} eventos de calendário sincronizados do POL ADV.");
            return events;
        }
        catch (Exception e)
        {
            _db.Log("ERROR", $"Exceção ao consultar eventos: {e.Message}");
            return [];
        }
    }

    async Task<JsonNode?> GetJson(string path)
    {
        try
        {
            if (!await Authenticate()) return null;
            var resp = await Http.SendAsync(Get(path));
            if (!resp.IsSuccessStatusCode)
            {
                _db.Log("WARNING", $"GET {path.Split('?')[0]} retornou HTTP {(int)resp.StatusCode}");
                return null;
            }
            return JsonNode.Parse(await resp.Content.ReadAsStringAsync());
        }
        catch (Exception e)
        {
            _db.Log("WARNING", $"GET {path.Split('?')[0]} falhou: {e.Message}");
            return null;
        }
    }

    static List<JsonObject> ExtractArray(JsonNode? node) =>
        (node as JsonArray ?? (node as JsonObject)?["content"] as JsonArray ?? (node as JsonObject)?["page"]?["content"] as JsonArray ?? [])
        .OfType<JsonObject>().ToList();

    public async Task<List<JsonObject>> SearchMatters(string? textSearch = null, string? lawsuitNumber = null, int size = 30)
    {
        try
        {
            async Task<List<JsonObject>> Query(string extra) =>
                ExtractArray(await GetJson($"/services/lawoffice/api/matter/matters?size={size}&page=0&isToShowArchived=true{extra}"));

            if (!string.IsNullOrWhiteSpace(lawsuitNumber))
                return await Query($"&lawsuitNumber.equals={Uri.EscapeDataString(lawsuitNumber.Trim())}");

            var q = textSearch?.Trim() ?? "";
            if (string.IsNullOrEmpty(q)) return await Query("");

            var res = await Query($"&textSearch={Uri.EscapeDataString(q)}");
            if (res.Count > 0) return res;

            var digits = SpecialMonitor.DigitsOnly(q);
            if (digits.Length >= 6)
            {
                res = await Query($"&lawsuitNumber.contains={Uri.EscapeDataString(q)}");
                if (res.Count > 0) return res;
                if (digits != q)
                {
                    res = await Query($"&lawsuitNumber.contains={Uri.EscapeDataString(digits)}");
                    if (res.Count > 0) return res;
                }
                res = await Query($"&textSearchOnlyLettersAndNumbers={Uri.EscapeDataString(digits)}");
            }
            return res;
        }
        catch (Exception e)
        {
            _db.Log("WARNING", $"Erro ao buscar processos no POL: {e.Message}");
            return [];
        }
    }

    public async Task<JsonObject?> GetMatterDetail(long idMatter)
    {
        try { return await GetJson($"/services/lawoffice/api/matter/matters/{idMatter}") as JsonObject; }
        catch { return null; }
    }

    public async Task<List<JsonObject>?> GetMatterHistories(long idMatter, int size = 20)
    {
        try
        {
            var node = await GetJson($"/services/lawoffice/api/matter/{idMatter}/histories?size={size}&page=0&sort=createdAt,desc")
                       ?? await GetJson($"/services/lawoffice/api/inbox/histories?idMatter.equals={idMatter}&size={size}&page=0");
            return node == null ? null : ExtractArray(node);
        }
        catch { return null; }
    }

    public async Task<List<JsonObject>?> GetSubpoenas(string lawsuitNumber, int size = 20)
    {
        if (string.IsNullOrWhiteSpace(lawsuitNumber)) return [];
        try
        {
            var q = Uri.EscapeDataString(lawsuitNumber.Trim());
            var node = await GetJson($"/services/lawoffice/api/inbox/subpoena?lawsuitNumber.equals={q}&size={size}&page=0&sort=publicationDate,desc");
            return node == null ? null : ExtractArray(node);
        }
        catch { return null; }
    }

    async Task<(bool Ok, JsonNode? Body, string Error)> SendJson(HttpMethod method, string path, object payload)
    {
        try
        {
            if (!await Authenticate()) return (false, null, "Sessão do POL expirada.");
            var req = Get(path);
            req.Method = method;
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            var resp = await Http.SendAsync(req);
            var raw = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                _db.Log("WARNING", $"{method} {path} retornou HTTP {(int)resp.StatusCode}: {raw}");
                return (false, null, $"HTTP {(int)resp.StatusCode}: {raw}");
            }
            JsonNode? parsed = null;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try { parsed = JsonNode.Parse(raw); } catch { }
            }
            return (true, parsed, "");
        }
        catch (Exception e)
        {
            _db.Log("WARNING", $"{method} {path} falhou: {e.Message}");
            return (false, null, e.Message);
        }
    }

    public async Task<List<JsonObject>> SearchContacts(string textSearch, int size = 20)
    {
        try
        {
            var q = string.IsNullOrWhiteSpace(textSearch) ? "" : $"&textSearch={Uri.EscapeDataString(textSearch.Trim())}";
            return ExtractArray(await GetJson($"/services/lawoffice/api/contact/contacts?size={size}&page=0{q}"));
        }
        catch { return []; }
    }

    public async Task<List<JsonObject>> GetMatterTypes() =>
        ExtractArray(await GetJson("/services/lawoffice/api/matter/matters/type"));

    public async Task<List<JsonObject>> GetMatterStatuses() =>
        ExtractArray(await GetJson("/services/lawoffice/api/matter/matter-status"));

    public async Task<List<JsonObject>> GetPartyTypes() =>
        ExtractArray(await GetJson("/services/lawoffice/api/judiciary/party-types"));

    public async Task<(bool Ok, long? IdMatter, string Error)> CreateMatter(
        string lawsuitNumber, string subject, string? title, long idMatterType, long idMatterStatus,
        long idContact, string contactName, long idPartyType, string partyTypeName)
    {
        var payload = new Dictionary<string, object?>
        {
            ["lawsuitNumber"] = lawsuitNumber,
            ["subject"] = subject,
            ["title"] = string.IsNullOrWhiteSpace(title) ? subject : title,
            ["idMatterType"] = idMatterType,
            ["idMatterStatus"] = idMatterStatus,
            ["isMonitoring"] = true,
            ["clients"] = new[]
            {
                new Dictionary<string, object>
                {
                    ["idContact"] = idContact,
                    ["idPartyType"] = idPartyType,
                    ["isPrimary"] = true,
                    ["name"] = contactName,
                    ["partyTypeName"] = partyTypeName,
                }
            }
        };
        var (ok, body, err) = await SendJson(HttpMethod.Post, "/services/lawoffice/api/matter/matters", payload);
        long? id = body is JsonObject o && o["id"] is JsonValue jv && jv.TryGetValue<long>(out var v) ? v : null;
        return (ok, id, err);
    }

    public async Task<(bool Ok, string Error)> AddClientToMatter(
        long idMatter, long idContact, string contactName, long idPartyType, string partyTypeName)
    {
        var payload = new Dictionary<string, object>
        {
            ["idContact"] = idContact,
            ["idPartyType"] = idPartyType,
            ["isPrimary"] = true,
            ["name"] = contactName,
            ["partyTypeName"] = partyTypeName,
        };
        var (ok, _, err) = await SendJson(HttpMethod.Post, $"/services/lawoffice/api/matter/matters/{idMatter}/clients", payload);
        return (ok, err);
    }
}
