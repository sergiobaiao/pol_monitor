using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;

namespace PolNotifier.Core;

/// <summary>Verifica GitHub Releases na inicialização e a cada 1 hora; baixa PolNotifier.exe e faz relaunch.</summary>
public sealed class AutoUpdater : IDisposable
{
    const string LatestReleaseUrl = "https://api.github.com/repos/sergiobaiao/pol_monitor/releases/latest";

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };
    static AutoUpdater() => Http.DefaultRequestHeaders.UserAgent.ParseAdd("PolNotifier/2.0");

    readonly Func<Database?> _getDb;
    readonly Action _requestShutdown;
    readonly SemaphoreSlim _lock = new(1, 1);
    readonly CancellationTokenSource _cts = new();
    int _started;

    public AutoUpdater(Func<Database?> getDb, Action requestShutdown)
    {
        _getDb = getDb;
        _requestShutdown = requestShutdown;
    }

    public static string CurrentVersionString
    {
        get
        {
            var info = typeof(AutoUpdater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info)) return info.Split('+')[0];
            var v = typeof(AutoUpdater).Assembly.GetName().Version;
            return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }
    }

    static (Version Ver, string Pre)? ParseSemVer(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var main = raw.Trim().TrimStart('v', 'V').Split('+')[0];
        var dash = main.IndexOf('-');
        var numPart = dash >= 0 ? main[..dash] : main;
        var prePart = dash >= 0 ? main[(dash + 1)..] : "";
        if (!Version.TryParse(numPart, out var v)) return null;
        var norm = new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
        return (norm, prePart);
    }

    static bool IsNewer((Version Ver, string Pre) remote, (Version Ver, string Pre) local)
    {
        var cmp = remote.Ver.CompareTo(local.Ver);
        if (cmp != 0) return cmp > 0;
        // Mesma versão numérica: release estável (Pre == "") é mais nova que pré-release
        if (string.IsNullOrEmpty(remote.Pre) && !string.IsNullOrEmpty(local.Pre)) return true;
        if (!string.IsNullOrEmpty(remote.Pre) && string.IsNullOrEmpty(local.Pre)) return false;
        return string.Compare(remote.Pre, local.Pre, StringComparison.OrdinalIgnoreCase) > 0;
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        _ = Task.Run(LoopAsync);
    }

    public void Stop() => _cts.Cancel();

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        _lock.Dispose();
    }

    async Task LoopAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4), _cts.Token);
            await CheckAndUpdateAsync();
            using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
            while (await timer.WaitForNextTickAsync(_cts.Token))
                await CheckAndUpdateAsync();
        }
        catch (OperationCanceledException) { }
    }

    public async Task CheckAndUpdateAsync()
    {
        if (!await _lock.WaitAsync(0)) return;
        string? tempExe = null;
        try
        {
            var infoVer = CurrentVersionString;
            var localVer = ParseSemVer(infoVer);
            if (localVer is null) return;

            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUrl);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await Http.SendAsync(req, _cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                _getDb()?.Log("WARNING", $"AutoUpdate: falha ao consultar GitHub (HTTP {(int)resp.StatusCode}).");
                return;
            }

            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync(_cts.Token)) as JsonObject;
            var tag = json?["tag_name"]?.GetValue<string>();
            var remoteVer = ParseSemVer(tag);
            if (remoteVer is null || !IsNewer(remoteVer.Value, localVer.Value)) return;

            var procPath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(procPath) ||
                Path.GetFileName(procPath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
                infoVer.Contains("-dev", StringComparison.OrdinalIgnoreCase) ||
                infoVer.Contains("-ci.", StringComparison.OrdinalIgnoreCase))
            {
                _getDb()?.Log("INFO", $"AutoUpdate: nova versão {tag} disponível (atual {infoVer}; substituição ignorada em modo dev).");
                return;
            }

            var downloadUrl = (json?["assets"] as JsonArray)?
                .OfType<JsonObject>()
                .FirstOrDefault(a => string.Equals(a["name"]?.GetValue<string>(), "PolNotifier.exe", StringComparison.OrdinalIgnoreCase))
                ?["browser_download_url"]?.GetValue<string>();
            if (string.IsNullOrEmpty(downloadUrl))
            {
                _getDb()?.Log("WARNING", $"AutoUpdate: release {tag} sem asset PolNotifier.exe.");
                return;
            }

            _getDb()?.Log("INFO", $"AutoUpdate: baixando versão {tag} (atual {infoVer})...");
            tempExe = Path.Combine(Path.GetTempPath(), $"PolNotifier-update-{remoteVer.Value.Ver}.exe");
            await using (var stream = await Http.GetStreamAsync(downloadUrl, _cts.Token))
            await using (var fs = File.Create(tempExe))
                await stream.CopyToAsync(fs, _cts.Token);

            if (new FileInfo(tempExe).Length < 1_000_000)
            {
                _getDb()?.Log("ERROR", "AutoUpdate: arquivo baixado inválido (tamanho insuficiente).");
                return;
            }

            var scriptPath = Path.Combine(Path.GetTempPath(), $"pol_updater_{Environment.ProcessId}.ps1");
            const string script = """
                param([int]$PidOld, [string]$Src, [string]$Dst)
                for ($w = 0; $w -lt 120; $w++) {
                    if (-not (Get-Process -Id $PidOld -ErrorAction SilentlyContinue)) { break }
                    Start-Sleep -Milliseconds 250
                }
                if (Get-Process -Id $PidOld -ErrorAction SilentlyContinue) {
                    Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
                    exit 1
                }
                Start-Sleep -Milliseconds 400
                $moved = $false
                for ($i = 0; $i -lt 10; $i++) {
                    try {
                        Move-Item -LiteralPath $Src -Destination $Dst -Force
                        $moved = $true
                        break
                    } catch {
                        Start-Sleep -Milliseconds 500
                    }
                }
                if ($moved -and (Test-Path -LiteralPath $Dst)) {
                    Start-Process -FilePath $Dst
                }
                Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
                """;
            File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            _getDb()?.Log("INFO", $"AutoUpdate: aplicando {tag} e reiniciando o aplicativo...");
            var psi = new ProcessStartInfo("powershell.exe")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            foreach (var arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", scriptPath,
                                        "-PidOld", Environment.ProcessId.ToString(), "-Src", tempExe, "-Dst", procPath })
                psi.ArgumentList.Add(arg);
            Process.Start(psi);

            tempExe = null; // script assumiu o arquivo temporário
            _requestShutdown();
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            _getDb()?.Log("WARNING", $"AutoUpdate: erro ao verificar/atualizar: {e.Message}");
        }
        finally
        {
            if (tempExe != null) { try { File.Delete(tempExe); } catch { } }
            _lock.Release();
        }
    }
}
