using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SignerBridge.Core.Configuration;
using SignerBridge.Core.Jobs;
using SignerBridge.Core.Models;

namespace SignerBridge.Host.Updates;

public interface IAutoUpdateCoordinator
{
    AutoUpdateStatus Status { get; }
    event Action<AutoUpdateStatus>? StatusChanged;
    void RegisterShutdownCallback(Action shutdownCallback);
    Task<AutoUpdateStatus> CheckNowAsync(CancellationToken ct = default);
}

public sealed class AutoUpdateService : BackgroundService, IAutoUpdateCoordinator
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly SignerBridgeOptions _options;
    private readonly JobManager _jobManager;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<AutoUpdateService> _logger;
    private readonly HttpClient _http;
    private readonly string[] _startupArgs;
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly object _statusLock = new();

    private Action? _shutdownCallback;
    private AutoUpdateStatus _status;

    public AutoUpdateService(
        IOptions<SignerBridgeOptions> options,
        JobManager jobManager,
        IHostApplicationLifetime lifetime,
        ILogger<AutoUpdateService> logger,
        string[]? startupArgs = null,
        HttpClient? httpClient = null)
    {
        _options = options.Value;
        _jobManager = jobManager;
        _lifetime = lifetime;
        _logger = logger;
        _startupArgs = startupArgs ?? [];

        CurrentVersion = AppVersionInfo.GetVersion(typeof(AutoUpdateService).Assembly);
        _status = _options.AutoUpdate.Enabled
            ? new AutoUpdateStatus(CurrentVersion, AutoUpdateState.IDLE, $"Versión actual v{CurrentVersion}")
            : new AutoUpdateStatus(CurrentVersion, AutoUpdateState.DISABLED, "Actualización automática deshabilitada.");

        if (httpClient is not null)
        {
            _http = httpClient;
        }
        else
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.All
            };
            _http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMinutes(3)
            };
            _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ReFirmaInvoker", CurrentVersion));
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }
    }

    public string CurrentVersion { get; }

    public AutoUpdateStatus Status
    {
        get
        {
            lock (_statusLock)
                return _status;
        }
    }

    public event Action<AutoUpdateStatus>? StatusChanged;

    public void RegisterShutdownCallback(Action shutdownCallback)
    {
        _shutdownCallback = shutdownCallback;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string updatesDir = GetUpdatesDirectory();
        SelfUpdateInstaller.CleanupPreviousBackup(Environment.ProcessPath, updatesDir);

        if (!_options.AutoUpdate.Enabled)
        {
            _logger.LogInformation("Auto-actualización deshabilitada por configuración.");
            return;
        }

        int initialDelaySec = Math.Max(3, _options.AutoUpdate.InitialDelaySeconds);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(initialDelaySec), stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CheckNowAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error en ciclo periódico de verificación de actualizaciones.");
            }

            int intervalMin = Math.Max(2, _options.AutoUpdate.CheckIntervalMinutes);
            int jitterSec = Random.Shared.Next(0, 45);
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(intervalMin) + TimeSpan.FromSeconds(jitterSec), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public async Task<AutoUpdateStatus> CheckNowAsync(CancellationToken ct = default)
    {
        if (!_options.AutoUpdate.Enabled)
            return Status;

        if (!await _checkGate.WaitAsync(0, ct).ConfigureAwait(false))
            return Status;

        try
        {
            SetStatus(AutoUpdateState.CHECKING, "Buscando nuevas versiones...", lastCheckedAt: DateTimeOffset.UtcNow);

            var release = await FetchLatestReleaseAsync(ct).ConfigureAwait(false);
            if (release is null)
            {
                return SetStatus(
                    AutoUpdateState.UP_TO_DATE,
                    $"Sin publicaciones nuevas disponibles (v{CurrentVersion}).",
                    lastCheckedAt: DateTimeOffset.UtcNow);
            }

            if (!SemVerComparer.IsNewer(release.Version, CurrentVersion))
            {
                _logger.LogDebug("Agente actualizado (actual=v{Current}, remota=v{Remote}).", CurrentVersion, release.Version);
                return SetStatus(
                    AutoUpdateState.UP_TO_DATE,
                    $"Actualizado (v{CurrentVersion}).",
                    availableVersion: release.Version,
                    lastCheckedAt: DateTimeOffset.UtcNow);
            }

            _logger.LogInformation("Nueva versión detectada: v{NewVersion} (actual: v{Current}).", release.Version, CurrentVersion);

            if (!SelfUpdateInstaller.CanSelfUpdate(Environment.ProcessPath, out string? cannotReason))
            {
                _logger.LogInformation("Actualización v{NewVersion} disponible, pero no aplicable en este entorno: {Reason}", release.Version, cannotReason);
                return SetStatus(
                    AutoUpdateState.UP_TO_DATE,
                    $"Versión v{release.Version} disponible ({cannotReason})",
                    availableVersion: release.Version,
                    lastCheckedAt: DateTimeOffset.UtcNow);
            }

            string updatesDir = GetUpdatesDirectory();
            Directory.CreateDirectory(updatesDir);
            string stagedPath = Path.Combine(updatesDir, $"ReFirmaInvoker-v{release.Version}.exe.tmp");

            SetStatus(
                AutoUpdateState.DOWNLOADING,
                $"Descargando actualización v{release.Version}...",
                availableVersion: release.Version,
                lastCheckedAt: DateTimeOffset.UtcNow);

            await DownloadFileAsync(release.DownloadUrl, stagedPath, ct).ConfigureAwait(false);

            var (valid, verifyErr) = await SelfUpdateInstaller.VerifyDownloadedBinaryAsync(
                stagedPath,
                release.Sha256,
                _options.AutoUpdate.RequireSha256,
                ct).ConfigureAwait(false);

            if (!valid)
            {
                TryDeleteFile(stagedPath);
                _logger.LogError("Verificación de actualización v{Version} falló: {Error}", release.Version, verifyErr);
                return SetStatus(
                    AutoUpdateState.ERROR,
                    $"Error verificando v{release.Version}: {verifyErr}",
                    availableVersion: release.Version,
                    lastCheckedAt: DateTimeOffset.UtcNow);
            }

            // Wait until any active/queued signing job (and its ZIP result download) finishes!
            bool drained = await WaitAndAcquireUpdateDrainAsync(release.Version, ct).ConfigureAwait(false);
            if (!drained)
            {
                TryDeleteFile(stagedPath);
                return SetStatus(AutoUpdateState.IDLE, "Actualización pospuesta.", availableVersion: release.Version);
            }

            try
            {
                SetStatus(
                    AutoUpdateState.INSTALLING,
                    $"Aplicando actualización v{release.Version} y reiniciando...",
                    availableVersion: release.Version,
                    lastCheckedAt: DateTimeOffset.UtcNow);

                _logger.LogInformation("Aplicando actualización a v{Version} en {TargetExe}...", release.Version, Environment.ProcessPath);
                SelfUpdateInstaller.LaunchSwapScript(updatesDir, Environment.ProcessPath!, stagedPath, _startupArgs);

                // Trigger clean shutdown so the swap script replaces the locked binary and relaunches
                if (_shutdownCallback is not null)
                    _shutdownCallback();
                else
                    _lifetime.StopApplication();

                return Status;
            }
            catch (Exception ex)
            {
                _jobManager.CancelUpdateDrain();
                TryDeleteFile(stagedPath);
                _logger.LogError(ex, "Error lanzando el instalador de actualización para v{Version}.", release.Version);
                return SetStatus(
                    AutoUpdateState.ERROR,
                    $"No se pudo aplicar actualización v{release.Version}: {ex.Message}",
                    availableVersion: release.Version,
                    lastCheckedAt: DateTimeOffset.UtcNow);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Status;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No se pudo comprobar actualizaciones.");
            return SetStatus(
                AutoUpdateState.ERROR,
                $"No se pudo verificar actualizaciones: {ex.Message}",
                lastCheckedAt: DateTimeOffset.UtcNow);
        }
        finally
        {
            _checkGate.Release();
        }
    }

    internal async Task<bool> WaitAndAcquireUpdateDrainAsync(string targetVersion, CancellationToken ct)
    {
        if (_jobManager.TryBeginUpdateDrain())
            return true;

        _logger.LogInformation("Actualización v{Version} lista; esperando a que finalice la firma en curso...", targetVersion);
        SetStatus(
            AutoUpdateState.WAITING_FOR_IDLE,
            $"Actualización v{targetVersion} lista; esperando fin de firma en curso...",
            availableVersion: targetVersion,
            lastCheckedAt: DateTimeOffset.UtcNow);

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            if (_jobManager.TryBeginUpdateDrain())
                return true;
        }

        return false;
    }

    internal async Task<UpdateReleaseInfo?> FetchLatestReleaseAsync(CancellationToken ct)
    {
        var cfg = _options.AutoUpdate;
        string manifestUrl = !string.IsNullOrWhiteSpace(cfg.ManifestUrlOverride)
            ? cfg.ManifestUrlOverride
            : $"https://github.com/{cfg.GitHubOwner}/{cfg.GitHubRepo}/releases/latest/download/latest.json";

        // 1. Primary: CDN-backed latest.json (no 60 req/hr GitHub API rate limit on corporate NATs)
        try
        {
            using var res = await _http.GetAsync(manifestUrl, ct).ConfigureAwait(false);
            if (res.IsSuccessStatusCode)
            {
                string json = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var dto = JsonSerializer.Deserialize<LatestManifestDto>(json, JsonOpts);
                if (dto is not null &&
                    !string.IsNullOrWhiteSpace(dto.Version) &&
                    !string.IsNullOrWhiteSpace(dto.DownloadUrl))
                {
                    return new UpdateReleaseInfo(
                        dto.Version.Trim().TrimStart('v', 'V'),
                        dto.Tag ?? $"v{dto.Version.Trim().TrimStart('v', 'V')}",
                        dto.AssetName ?? cfg.AssetName,
                        dto.DownloadUrl,
                        dto.Sha256,
                        dto.PublishedAt);
                }
            }
            else if (res.StatusCode != HttpStatusCode.NotFound)
            {
                _logger.LogDebug("Manifest CDN respondió {Status} en {Url}; intentando API de GitHub.", res.StatusCode, manifestUrl);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (ct.IsCancellationRequested) throw;
            _logger.LogDebug(ex, "Fallo consultando {Url}; intentando fallback API de GitHub.", manifestUrl);
        }

        // 2. Fallback: GitHub Releases REST API
        string apiUrl = $"https://api.github.com/repos/{cfg.GitHubOwner}/{cfg.GitHubRepo}/releases/latest";
        using var apiRes = await _http.GetAsync(apiUrl, ct).ConfigureAwait(false);
        if (apiRes.StatusCode == HttpStatusCode.NotFound)
            return null;

        apiRes.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await apiRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = doc.RootElement;

        if (root.TryGetProperty("draft", out var draftProp) && draftProp.GetBoolean())
            return null;
        if (root.TryGetProperty("prerelease", out var preProp) && preProp.GetBoolean())
            return null;

        string tag = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? string.Empty : string.Empty;
        string version = tag.Trim().TrimStart('v', 'V');
        if (string.IsNullOrWhiteSpace(version) || !root.TryGetProperty("assets", out var assetsEl))
            return null;

        string? exeUrl = null;
        string? sumsUrl = null;
        string matchedAssetName = cfg.AssetName;

        foreach (var asset in assetsEl.EnumerateArray())
        {
            string name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
            string url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? string.Empty : string.Empty;

            if (name.Equals(cfg.AssetName, StringComparison.OrdinalIgnoreCase))
            {
                exeUrl = url;
                matchedAssetName = name;
            }
            else if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
            {
                sumsUrl = url;
            }
        }

        if (string.IsNullOrWhiteSpace(exeUrl))
            return null;

        string? sha256 = null;
        if (!string.IsNullOrWhiteSpace(sumsUrl))
        {
            using var sumsRes = await _http.GetAsync(sumsUrl, ct).ConfigureAwait(false);
            if (sumsRes.IsSuccessStatusCode)
            {
                string sumsText = await sumsRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                sha256 = SemVerComparer.ParseSha256FromSums(sumsText, matchedAssetName);
            }
        }

        DateTimeOffset? publishedAt = root.TryGetProperty("published_at", out var pubProp) &&
                                      DateTimeOffset.TryParse(pubProp.GetString(), out var parsedPub)
            ? parsedPub
            : null;

        return new UpdateReleaseInfo(version, tag, matchedAssetName, exeUrl, sha256, publishedAt);
    }

    private async Task DownloadFileAsync(string url, string destinationPath, CancellationToken ct)
    {
        using var res = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();

        await using var src = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = File.Create(destinationPath);
        await src.CopyToAsync(dst, ct).ConfigureAwait(false);
    }

    private AutoUpdateStatus SetStatus(
        AutoUpdateState state,
        string message,
        string? availableVersion = null,
        DateTimeOffset? lastCheckedAt = null)
    {
        AutoUpdateStatus snapshot;
        lock (_statusLock)
        {
            _status = new AutoUpdateStatus(
                CurrentVersion,
                state,
                message,
                availableVersion ?? _status.AvailableVersion,
                lastCheckedAt ?? _status.LastCheckedAt);
            snapshot = _status;
        }

        StatusChanged?.Invoke(snapshot);
        return snapshot;
    }

    private string GetUpdatesDirectory() => Path.Combine(_options.DataDirectory, "updates");

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore cleanup failure
        }
    }

    public override void Dispose()
    {
        _checkGate.Dispose();
        base.Dispose();
    }
}
