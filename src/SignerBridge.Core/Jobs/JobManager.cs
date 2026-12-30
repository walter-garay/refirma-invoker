using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SignerBridge.Core.Abstractions;
using SignerBridge.Core.Configuration;
using SignerBridge.Core.Models;
using SignerBridge.Core.Storage;

namespace SignerBridge.Core.Jobs;

public sealed record CreateSessionResult(
    bool Success,
    SignJobResponse? Job = null,
    string? ErrorCode = null,
    string? Detail = null,
    int StatusCode = 201);

public sealed record AddFileResult(
    bool Success,
    SessionFileUploadResponse? Response = null,
    string? ErrorCode = null,
    string? Detail = null,
    int StatusCode = 200);

public sealed record StartSessionResult(
    bool Success,
    SignJobResponse? Job = null,
    string? ErrorCode = null,
    string? Detail = null,
    int StatusCode = 202);

public sealed record SignedFilesResult(
    bool Success,
    JobSignedFilesResponse? Response = null,
    string? ErrorCode = null,
    string? Detail = null,
    int StatusCode = 200);

public sealed record SignedFilePathResult(
    bool Success,
    string? FullPath = null,
    string? SafeFileName = null,
    string? ErrorCode = null,
    string? Detail = null,
    int StatusCode = 200);

public sealed class JobManager : IDisposable
{
    private readonly ConcurrentDictionary<string, JobRecord> _jobs = new();
    private readonly SemaphoreSlim _signingLock = new(1, 1);
    private readonly ISignerProviderFactory _providerFactory;
    private readonly IArchiveService _archiveService;
    private readonly SignerBridgeOptions _options;
    private readonly ILogger<JobManager> _logger;
    private readonly Timer _cleanupTimer;
    private string? _activeJobId;
    private volatile bool _isUpdating;
    private int _updateLockHeld;

    private static readonly TimeSpan ResultDownloadGraceWindow = TimeSpan.FromSeconds(30);

    public JobManager(
        ISignerProviderFactory providerFactory,
        IArchiveService archiveService,
        IOptions<SignerBridgeOptions> options,
        ILogger<JobManager> logger)
    {
        _providerFactory = providerFactory;
        _archiveService = archiveService;
        _options = options.Value;
        _logger = logger;

        Directory.CreateDirectory(GetJobsRoot());
        _cleanupTimer = new Timer(_ => CleanupExpiredJobs(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    public bool IsBusy => _signingLock.CurrentCount == 0 && !_isUpdating;
    public bool IsUpdating => _isUpdating;
    public string? ActiveJobId => Volatile.Read(ref _activeJobId);

    /// <summary>
    /// Returns true if a signing job is actively running, queued, or recently completed
    /// and still awaiting its ZIP or streaming result download by the web client.
    /// </summary>
    public bool HasPendingWork => IsBusy || HasPendingJobsOrDownloads();

    private bool HasPendingJobsOrDownloads()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var rec in _jobs.Values)
        {
            if (!IsTerminal(rec.Status))
                return true;

            if (rec.Status == SignJobStatus.SUCCEEDED &&
                !rec.ResultDownloaded &&
                (now - rec.GetLastActivityAt()) < ResultDownloadGraceWindow)
            {
                return true;
            }
        }

        return false;
    }

    public void MarkResultDownloaded(string jobId)
    {
        if (_jobs.TryGetValue(jobId, out var rec))
        {
            rec.ResultDownloaded = true;
            rec.TouchActivity();
        }
    }

    /// <summary>
    /// Atomically locks the signing queue for an in-place agent update only when no signing job
    /// is running, queued, or waiting for result download. Returns false if work is still in progress.
    /// </summary>
    public bool TryBeginUpdateDrain()
    {
        if (HasPendingWork)
            return false;

        if (!_signingLock.Wait(0))
            return false;

        // Re-check queued or undownloaded jobs now that we hold _signingLock
        if (HasPendingJobsOrDownloads())
        {
            _signingLock.Release();
            return false;
        }

        _isUpdating = true;
        Interlocked.Exchange(ref _updateLockHeld, 1);
        return true;
    }

    public void CancelUpdateDrain()
    {
        _isUpdating = false;
        if (Interlocked.Exchange(ref _updateLockHeld, 0) == 1)
            _signingLock.Release();
    }

    public IReadOnlyCollection<ISignerProvider> GetProviders() => _providerFactory.GetAll();

    public bool TryGetProvider(string providerId, out ISignerProvider provider)
        => _providerFactory.TryGetProvider(providerId, out provider);

    public async Task<(bool Acquired, T? Result)> TryRunExclusiveOperationAsync<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct)
    {
        if (_isUpdating)
            return (false, default);

        if (!await _signingLock.WaitAsync(0, ct).ConfigureAwait(false))
            return (false, default);

        try
        {
            if (_isUpdating)
                return (false, default);

            var result = await action(ct).ConfigureAwait(false);
            return (true, result);
        }
        finally
        {
            _signingLock.Release();
        }
    }

    public string CreateJobWorkspace(out string inputDir, out string outputDir)
    {
        string jobId = Guid.NewGuid().ToString("N");
        string jobRoot = Path.Combine(GetJobsRoot(), jobId);
        inputDir = Path.Combine(jobRoot, "input");
        outputDir = Path.Combine(jobRoot, "output");
        Directory.CreateDirectory(inputDir);
        Directory.CreateDirectory(outputDir);
        return jobId;
    }

    public SignJobResponse EnqueueJob(
        string jobId,
        string inputDir,
        string outputDir,
        IReadOnlyList<string> inputPdfFiles,
        SignJobPayload payload)
    {
        if (!_providerFactory.TryGetProvider(payload.Provider, out var provider))
            throw new ArgumentException($"Proveedor de firma no soportado: '{payload.Provider}'.");

        var now = DateTimeOffset.UtcNow;
        var record = new JobRecord
        {
            JobId = jobId,
            ProviderId = provider.ProviderId,
            Provider = provider,
            IsStreamingSession = false,
            InputDir = inputDir,
            OutputDir = outputDir,
            ResultZipPath = Path.Combine(GetJobsRoot(), jobId, "result.zip"),
            Payload = payload,
            Status = SignJobStatus.QUEUED,
            Message = "Trabajo encolado esperando turno de firma.",
            CreatedAt = now,
            UpdatedAt = now
        };
        record.AddInputFiles(inputPdfFiles);
        record.TouchActivity(now);

        _jobs[jobId] = record;
        record.PublishEvent(new SignJobEvent(jobId, record.Status, record.Message, now, FilesCount: inputPdfFiles.Count));

        record.ExecutionTask = Task.Run(() => ProcessJobAsync(record, provider, lockAlreadyHeld: false));
        return record.ToResponse();
    }

    public CreateSessionResult CreateStreamingSession(SignJobPayload payload)
    {
        if (_isUpdating)
        {
            return new CreateSessionResult(
                false,
                ErrorCode: "UPDATING",
                Detail: "El agente se está actualizando a una nueva versión. Reintente en unos segundos.",
                StatusCode: 503);
        }

        if (!_providerFactory.TryGetProvider(payload.Provider, out var provider))
        {
            return new CreateSessionResult(
                false,
                ErrorCode: "UNKNOWN_PROVIDER",
                Detail: $"Proveedor de firma no soportado: '{payload.Provider}'.",
                StatusCode: 400);
        }

        if (!_signingLock.Wait(0))
        {
            return new CreateSessionResult(
                false,
                ErrorCode: "SIGNER_BUSY",
                Detail: "El agente ya está ejecutando otra sesión o trabajo de firma.",
                StatusCode: 409);
        }

        if (_isUpdating)
        {
            _signingLock.Release();
            return new CreateSessionResult(
                false,
                ErrorCode: "UPDATING",
                Detail: "El agente se está actualizando a una nueva versión. Reintente en unos segundos.",
                StatusCode: 503);
        }

        string jobId = CreateJobWorkspace(out string inputDir, out string outputDir);
        var now = DateTimeOffset.UtcNow;
        var record = new JobRecord
        {
            JobId = jobId,
            ProviderId = provider.ProviderId,
            Provider = provider,
            IsStreamingSession = true,
            InputDir = inputDir,
            OutputDir = outputDir,
            ResultZipPath = Path.Combine(GetJobsRoot(), jobId, "result.zip"),
            Payload = payload,
            Status = SignJobStatus.PREPARING,
            Message = "Preparando sesión de firma y abriendo ReFirma PDF...",
            CreatedAt = now,
            UpdatedAt = now
        };
        record.MarkLockAcquired();
        record.TouchActivity(now);

        Volatile.Write(ref _activeJobId, jobId);
        _jobs[jobId] = record;
        record.PublishEvent(new SignJobEvent(jobId, record.Status, record.Message, now, FilesCount: 0, SignedFilesCount: 0));

        if (provider is IPreWarmableSignerProvider preWarmable)
        {
            record.PreWarmTask = Task.Run(async () =>
            {
                try
                {
                    await preWarmable.PrepareSessionAsync(jobId, payload, record.Cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected when user cancels or watchdog times out during PREPARING
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Pre-apertura paralela falló para sesión {JobId}; se reintentará al iniciar.", jobId);
                }
            });
        }

        _ = Task.Run(() => RunPreparingWatchdogAsync(record));

        return new CreateSessionResult(true, record.ToResponse(), StatusCode: 201);
    }

    public async Task<AddFileResult> AddFileToSessionAsync(
        string jobId,
        Func<string, CancellationToken, Task<string>> saveFileAction,
        CancellationToken ct)
    {
        if (!_jobs.TryGetValue(jobId, out var rec))
        {
            return new AddFileResult(false, ErrorCode: "JOB_NOT_FOUND", Detail: "Sesión no encontrada.", StatusCode: 404);
        }

        if (!rec.TryBeginPreparingActivity())
        {
            return new AddFileResult(
                false,
                ErrorCode: "SESSION_NOT_PREPARING",
                Detail: "La sesión ya no está aceptando archivos porque inició o finalizó.",
                StatusCode: 409);
        }

        string savedPath = await saveFileAction(rec.InputDir, ct).ConfigureAwait(false);

        if (!rec.TryAddInputFileIfPreparing(savedPath, out int totalFiles))
        {
            TryDeleteFileQuietly(savedPath);
            return new AddFileResult(
                false,
                ErrorCode: "SESSION_NOT_PREPARING",
                Detail: "La sesión cambió de estado mientras se recibía el archivo.",
                StatusCode: 409);
        }

        var response = new SessionFileUploadResponse(
            jobId,
            Path.GetFileName(savedPath),
            totalFiles,
            SignJobStatus.PREPARING);

        return new AddFileResult(true, response, StatusCode: 200);
    }

    public StartSessionResult StartStreamingSession(string jobId, SignJobPayload? overridePayload = null)
    {
        if (!_jobs.TryGetValue(jobId, out var rec))
        {
            return new StartSessionResult(false, ErrorCode: "JOB_NOT_FOUND", Detail: "Sesión no encontrada.", StatusCode: 404);
        }

        if (overridePayload is not null && !_providerFactory.TryGetProvider(overridePayload.Provider, out _))
        {
            return new StartSessionResult(
                false,
                ErrorCode: "UNKNOWN_PROVIDER",
                Detail: $"Proveedor desconocido: '{overridePayload.Provider}'.",
                StatusCode: 400);
        }

        var transition = rec.TryTransitionPreparingToLaunching(overridePayload, out int filesCount, out var response);
        if (transition == PreparingStartOutcome.NotPreparing)
        {
            return new StartSessionResult(
                false,
                ErrorCode: "SESSION_NOT_PREPARING",
                Detail: "La sesión no se encuentra en estado PREPARING.",
                StatusCode: 409);
        }

        if (transition == PreparingStartOutcome.NoPdfFiles)
        {
            return new StartSessionResult(
                false,
                ErrorCode: "NO_PDF_FILES",
                Detail: "No se han cargado archivos PDF en la sesión.",
                StatusCode: 400);
        }

        rec.PreparingWatchdogCts.Cancel();
        rec.PublishEvent(new SignJobEvent(
            rec.JobId,
            SignJobStatus.LAUNCHING_APP,
            "Iniciando firma en ReFirma PDF...",
            DateTimeOffset.UtcNow,
            FilesCount: filesCount,
            SignedFilesCount: 0));

        rec.ExecutionTask = Task.Run(() => ProcessJobAsync(rec, rec.Provider, lockAlreadyHeld: true));

        return new StartSessionResult(true, response, StatusCode: 202);
    }

    public async Task<SignJobResponse?> CancelJobAsync(string jobId, CancellationToken ct = default)
    {
        if (!_jobs.TryGetValue(jobId, out var rec))
            return null;

        if (IsTerminal(rec.Status))
            return rec.ToResponse();

        if (rec.Status == SignJobStatus.PREPARING)
        {
            await AbortPreparingSessionAsync(rec, timedOut: false, "Trabajo cancelado por el usuario.").ConfigureAwait(false);
            return rec.ToResponse();
        }

        rec.DeleteDirectoryOnExit = true;
        rec.Cts.Cancel();

        var execTask = rec.ExecutionTask;
        if (execTask is not null)
        {
            try
            {
                await execTask.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Timeout esperando finalización de ejecución al cancelar job {JobId}.", jobId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Caller cancelled HTTP wait; ProcessJobAsync will still complete cleanup in finally
            }
        }

        return rec.ToResponse();
    }

    public SignedFilesResult GetSignedFiles(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var rec))
        {
            return new SignedFilesResult(false, ErrorCode: "JOB_NOT_FOUND", Detail: "Trabajo no encontrado.", StatusCode: 404);
        }

        if (rec.Status != SignJobStatus.SUCCEEDED)
        {
            return new SignedFilesResult(
                false,
                ErrorCode: "JOB_NOT_COMPLETED",
                Detail: rec.ErrorDetail ?? rec.Message,
                StatusCode: 409);
        }

        rec.TouchActivity();

        var items = Directory.Exists(rec.OutputDir)
            ? Directory.GetFiles(rec.OutputDir, "*.pdf", SearchOption.TopDirectoryOnly)
                .Where(f => !Path.GetFileName(f).StartsWith("reporteFirma-", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                .Select(f => new JobSignedFileItem(Path.GetFileName(f), new FileInfo(f).Length))
                .ToArray()
            : [];

        return new SignedFilesResult(
            true,
            new JobSignedFilesResponse(jobId, items.Length, items),
            StatusCode: 200);
    }

    public SignedFilePathResult TryResolveSignedFilePath(string jobId, string fileName)
    {
        if (!_jobs.TryGetValue(jobId, out var rec))
        {
            return new SignedFilePathResult(false, ErrorCode: "JOB_NOT_FOUND", Detail: "Trabajo no encontrado.", StatusCode: 404);
        }

        if (rec.Status != SignJobStatus.SUCCEEDED)
        {
            return new SignedFilePathResult(
                false,
                ErrorCode: "JOB_NOT_COMPLETED",
                Detail: rec.ErrorDetail ?? rec.Message,
                StatusCode: 409);
        }

        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.Contains('/') ||
            fileName.Contains('\\') ||
            fileName.Contains("..", StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal) ||
            !fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
            fileName.StartsWith("reporteFirma-", StringComparison.OrdinalIgnoreCase))
        {
            return new SignedFilePathResult(
                false,
                ErrorCode: "INVALID_FILE_NAME",
                Detail: "Nombre de archivo inválido.",
                StatusCode: 400);
        }

        string fullOutputRoot = Path.GetFullPath(rec.OutputDir);
        if (!fullOutputRoot.EndsWith(Path.DirectorySeparatorChar))
            fullOutputRoot += Path.DirectorySeparatorChar;

        string candidate = Path.GetFullPath(Path.Combine(fullOutputRoot, fileName));
        if (!candidate.StartsWith(fullOutputRoot, StringComparison.OrdinalIgnoreCase))
        {
            return new SignedFilePathResult(
                false,
                ErrorCode: "INVALID_FILE_NAME",
                Detail: "Ruta de archivo inválida.",
                StatusCode: 400);
        }

        if (!File.Exists(candidate))
        {
            return new SignedFilePathResult(
                false,
                ErrorCode: "FILE_NOT_FOUND",
                Detail: "El archivo firmado no existe.",
                StatusCode: 404);
        }

        rec.TouchActivity();
        return new SignedFilePathResult(true, candidate, fileName, StatusCode: 200);
    }

    public async Task<string?> GetOrBuildResultZipAsync(string jobId, CancellationToken ct)
    {
        if (!_jobs.TryGetValue(jobId, out var rec) || rec.Status != SignJobStatus.SUCCEEDED)
            return null;

        if (File.Exists(rec.ResultZipPath))
            return rec.ResultZipPath;

        if (!Directory.Exists(rec.OutputDir))
            return null;

        await _archiveService.BuildResultZipAsync(
            rec.JobId,
            rec.ProviderId,
            rec.OutputDir,
            rec.ResultZipPath,
            ct).ConfigureAwait(false);

        return File.Exists(rec.ResultZipPath) ? rec.ResultZipPath : null;
    }

    public SignJobResponse? GetJob(string jobId)
        => _jobs.TryGetValue(jobId, out var rec) ? rec.ToResponse() : null;

    public string? GetResultZipPath(string jobId)
    {
        if (_jobs.TryGetValue(jobId, out var rec) && rec.Status == SignJobStatus.SUCCEEDED && File.Exists(rec.ResultZipPath))
            return rec.ResultZipPath;
        return null;
    }

    public async IAsyncEnumerable<SignJobEvent> SubscribeEventsAsync(
        string jobId,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (!_jobs.TryGetValue(jobId, out var rec))
            yield break;

        var (reader, subId, history) = rec.Subscribe();
        try
        {
            foreach (var ev in history)
                yield return ev;

            while (await reader.WaitToReadAsync(ct))
            {
                while (reader.TryRead(out var ev))
                {
                    yield return ev;
                    if (IsTerminal(ev.Status))
                        yield break;
                }
            }
        }
        finally
        {
            rec.Unsubscribe(subId);
        }
    }

    public bool DeleteJob(string jobId)
    {
        if (!_jobs.TryRemove(jobId, out var rec))
            return false;

        if (!IsTerminal(rec.Status))
        {
            if (rec.Status == SignJobStatus.PREPARING)
            {
                _ = AbortPreparingSessionAsync(rec, timedOut: false, "Sesión eliminada.");
                return true;
            }

            rec.DeleteDirectoryOnExit = true;
            rec.Cts.Cancel();
            return true;
        }

        CleanupJobDirectory(rec.JobId);
        return true;
    }

    private async Task RunPreparingWatchdogAsync(JobRecord rec)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(1, _options.PreparingInactivityTimeoutSec));
        int pollMs = Math.Clamp((int)(timeout.TotalMilliseconds / 4), 100, 1000);

        try
        {
            while (!rec.PreparingWatchdogCts.IsCancellationRequested && rec.Status == SignJobStatus.PREPARING)
            {
                await Task.Delay(pollMs, rec.PreparingWatchdogCts.Token).ConfigureAwait(false);
                if (rec.Status != SignJobStatus.PREPARING)
                    break;

                if (DateTimeOffset.UtcNow - rec.GetLastActivityAt() >= timeout)
                {
                    _logger.LogWarning(
                        "Sesión {JobId} excedió {TimeoutSec}s de inactividad en PREPARING; cancelando automáticamente.",
                        rec.JobId,
                        _options.PreparingInactivityTimeoutSec);

                    await AbortPreparingSessionAsync(
                        rec,
                        timedOut: true,
                        "Sesión cancelada automáticamente por inactividad durante la preparación.").ConfigureAwait(false);
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal exit when /start or /cancel is called
        }
    }

    private async Task AbortPreparingSessionAsync(JobRecord rec, bool timedOut, string reason)
    {
        var status = timedOut ? SignJobStatus.TIMED_OUT : SignJobStatus.CANCELLED;
        var errorCode = timedOut ? SignErrorCode.TIMEOUT : SignErrorCode.USER_CANCELLED_PIN;

        var cleanupTask = rec.BeginPreparingAbort(status, errorCode, reason, () => RunPreparingCleanupAsync(rec, status, errorCode, reason));

        rec.PreparingWatchdogCts.Cancel();
        rec.Cts.Cancel();

        if (cleanupTask is not null)
        {
            await cleanupTask.ConfigureAwait(false);
        }
    }

    private async Task RunPreparingCleanupAsync(JobRecord rec, SignJobStatus terminalStatus, SignErrorCode errorCode, string reason)
    {
        try
        {
            if (rec.PreWarmTask is not null)
            {
                try
                {
                    await rec.PreWarmTask.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
                {
                    // Expected
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error esperando pre-apertura al abortar sesión {JobId}.", rec.JobId);
                }
            }

            if (rec.Provider is IPreWarmableSignerProvider preWarmable)
            {
                try
                {
                    await preWarmable.AbortPreparedSessionAsync(rec.JobId, reason, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error cerrando instancia pre-abierta de sesión {JobId}.", rec.JobId);
                }
            }

            rec.PublishEvent(new SignJobEvent(
                rec.JobId,
                terminalStatus,
                reason,
                DateTimeOffset.UtcNow,
                errorCode,
                reason,
                FilesCount: rec.InputFilesCount,
                SignedFilesCount: 0));
        }
        finally
        {
            ReleaseJobSigningLock(rec);
            CleanupJobDirectory(rec.JobId);
        }
    }

    private async Task ProcessJobAsync(JobRecord rec, ISignerProvider provider, bool lockAlreadyHeld = false)
    {
        if (!lockAlreadyHeld)
        {
            await _signingLock.WaitAsync(rec.Cts.Token).ConfigureAwait(false);
            rec.MarkLockAcquired();
            Volatile.Write(ref _activeJobId, rec.JobId);
        }

        try
        {
            if (rec.PreWarmTask is not null)
            {
                await rec.PreWarmTask.ConfigureAwait(false);
            }

            rec.Cts.Token.ThrowIfCancellationRequested();

            var inputFiles = rec.SnapshotInputPdfFiles();
            _logger.LogInformation("Iniciando job {JobId} con proveedor {ProviderId} ({Count} PDFs).",
                rec.JobId, provider.ProviderId, inputFiles.Count);

            var context = new SignJobContext
            {
                JobId = rec.JobId,
                InputDirectory = rec.InputDir,
                OutputDirectory = rec.OutputDir,
                Payload = rec.Payload,
                InputPdfFiles = inputFiles,
                ReportProgress = (status, msg) =>
                {
                    rec.UpdateState(status, msg);
                    rec.TouchActivity();
                    rec.PublishEvent(new SignJobEvent(
                        rec.JobId,
                        status,
                        msg,
                        DateTimeOffset.UtcNow,
                        FilesCount: inputFiles.Count,
                        SignedFilesCount: rec.GetSignedFilesCount()));
                },
                ReportSignedProgress = signedCount =>
                {
                    rec.SetSignedFilesCount(signedCount);
                    rec.TouchActivity();
                    rec.PublishEvent(new SignJobEvent(
                        rec.JobId,
                        SignJobStatus.SIGNING_IN_PROGRESS,
                        $"Firmando {signedCount}/{inputFiles.Count} documento(s)...",
                        DateTimeOffset.UtcNow,
                        FilesCount: inputFiles.Count,
                        SignedFilesCount: signedCount));
                }
            };

            var result = await provider.ExecuteBatchSignAsync(context, rec.Cts.Token).ConfigureAwait(false);

            if (result.Success)
            {
                if (!rec.IsStreamingSession)
                {
                    await _archiveService.BuildResultZipAsync(
                        rec.JobId, provider.ProviderId, rec.OutputDir, rec.ResultZipPath, rec.Cts.Token).ConfigureAwait(false);
                }

                int outCount = Directory.Exists(rec.OutputDir)
                    ? Directory.GetFiles(rec.OutputDir, "*.pdf", SearchOption.TopDirectoryOnly)
                        .Count(f => !Path.GetFileName(f).StartsWith("reporteFirma-", StringComparison.OrdinalIgnoreCase))
                    : 0;

                rec.OutputFilesCount = outCount;
                rec.SetSignedFilesCount(outCount);
                rec.TouchActivity();
                rec.UpdateState(SignJobStatus.SUCCEEDED, $"Firma completada exitosamente ({outCount} documento(s)).");
                rec.PublishEvent(new SignJobEvent(
                    rec.JobId,
                    SignJobStatus.SUCCEEDED,
                    rec.Message,
                    DateTimeOffset.UtcNow,
                    FilesCount: outCount,
                    SignedFilesCount: outCount));

                _logger.LogInformation("Job {JobId} completado con éxito ({Count} PDFs).", rec.JobId, outCount);
            }
            else if (result.Cancelled)
            {
                rec.UpdateState(SignJobStatus.CANCELLED, result.ErrorDetail ?? "Operación cancelada por el usuario.", result.ErrorCode, result.ErrorDetail);
                rec.PublishEvent(new SignJobEvent(
                    rec.JobId,
                    SignJobStatus.CANCELLED,
                    rec.Message,
                    DateTimeOffset.UtcNow,
                    result.ErrorCode,
                    result.ErrorDetail,
                    FilesCount: inputFiles.Count,
                    SignedFilesCount: rec.GetSignedFilesCount()));
            }
            else if (result.TimedOut)
            {
                rec.UpdateState(SignJobStatus.TIMED_OUT, result.ErrorDetail ?? "Tiempo de espera agotado.", result.ErrorCode, result.ErrorDetail);
                rec.PublishEvent(new SignJobEvent(
                    rec.JobId,
                    SignJobStatus.TIMED_OUT,
                    rec.Message,
                    DateTimeOffset.UtcNow,
                    result.ErrorCode,
                    result.ErrorDetail,
                    FilesCount: inputFiles.Count,
                    SignedFilesCount: rec.GetSignedFilesCount()));
            }
            else
            {
                rec.UpdateState(SignJobStatus.FAILED, result.ErrorDetail ?? "Error durante la firma.", result.ErrorCode, result.ErrorDetail);
                rec.PublishEvent(new SignJobEvent(
                    rec.JobId,
                    SignJobStatus.FAILED,
                    rec.Message,
                    DateTimeOffset.UtcNow,
                    result.ErrorCode,
                    result.ErrorDetail,
                    FilesCount: inputFiles.Count,
                    SignedFilesCount: rec.GetSignedFilesCount()));
            }
        }
        catch (OperationCanceledException)
        {
            rec.UpdateState(SignJobStatus.CANCELLED, "Trabajo cancelado.", SignErrorCode.USER_CANCELLED_PIN);
            rec.PublishEvent(new SignJobEvent(
                rec.JobId,
                SignJobStatus.CANCELLED,
                rec.Message,
                DateTimeOffset.UtcNow,
                SignErrorCode.USER_CANCELLED_PIN,
                FilesCount: rec.InputFilesCount,
                SignedFilesCount: rec.GetSignedFilesCount()));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error inesperado procesando job {JobId}", rec.JobId);
            rec.UpdateState(SignJobStatus.FAILED, "Error interno ejecutando la firma.", SignErrorCode.INTERNAL_ERROR, ex.Message);
            rec.PublishEvent(new SignJobEvent(
                rec.JobId,
                SignJobStatus.FAILED,
                rec.Message,
                DateTimeOffset.UtcNow,
                SignErrorCode.INTERNAL_ERROR,
                ex.Message,
                FilesCount: rec.InputFilesCount,
                SignedFilesCount: rec.GetSignedFilesCount()));
        }
        finally
        {
            if (provider is IPreWarmableSignerProvider preWarmable)
            {
                try
                {
                    await preWarmable.AbortPreparedSessionAsync(
                        rec.JobId,
                        "cierre de seguridad al finalizar job",
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error en cierre de seguridad pre-warm para job {JobId}.", rec.JobId);
                }
            }

            ReleaseJobSigningLock(rec);

            if (rec.DeleteDirectoryOnExit)
            {
                CleanupJobDirectory(rec.JobId);
            }
        }
    }

    private void ReleaseJobSigningLock(JobRecord rec)
    {
        if (!rec.TryReleaseLockFlag())
            return;

        Interlocked.CompareExchange(ref _activeJobId, null, rec.JobId);
        _signingLock.Release();
    }

    private void CleanupExpiredJobs()
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-_options.JobTtlMinutes);
        foreach (var kvp in _jobs)
        {
            if (IsTerminal(kvp.Value.Status) && kvp.Value.GetLastActivityAt() < cutoff)
            {
                if (_jobs.TryRemove(kvp.Key, out _))
                    CleanupJobDirectory(kvp.Key);
            }
        }
    }

    public void CleanupJobDirectory(string jobId)
    {
        try
        {
            string jobRoot = Path.Combine(GetJobsRoot(), jobId);
            if (Directory.Exists(jobRoot))
                Directory.Delete(jobRoot, recursive: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No se pudo limpiar la carpeta temporal del job {JobId}", jobId);
        }
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore transient cleanup failure
        }
    }

    private string GetJobsRoot() => Path.Combine(_options.DataDirectory, "jobs");

    private static bool IsTerminal(SignJobStatus s) =>
        s is SignJobStatus.SUCCEEDED or SignJobStatus.FAILED or SignJobStatus.CANCELLED or SignJobStatus.TIMED_OUT;

    public void Dispose()
    {
        _cleanupTimer.Dispose();
        _signingLock.Dispose();
    }

    private enum PreparingStartOutcome
    {
        Started,
        NotPreparing,
        NoPdfFiles
    }

    private sealed class JobRecord
    {
        private readonly object _sync = new();
        private readonly List<string> _inputPdfFiles = [];
        private readonly List<SignJobEvent> _history = [];
        private readonly Dictionary<Guid, Channel<SignJobEvent>> _subscribers = [];
        private int _holdsSigningLock;

        public required string JobId { get; init; }
        public required string ProviderId { get; init; }
        public required ISignerProvider Provider { get; init; }
        public required bool IsStreamingSession { get; init; }
        public required string InputDir { get; init; }
        public required string OutputDir { get; init; }
        public required string ResultZipPath { get; init; }
        public SignJobPayload Payload { get; set; } = new();
        public SignJobStatus Status { get; set; }
        public string Message { get; set; } = string.Empty;
        public int? OutputFilesCount { get; set; }
        public int? SignedFilesCount { get; private set; }
        public SignErrorCode ErrorCode { get; set; } = SignErrorCode.NONE;
        public string? ErrorDetail { get; set; }
        public bool ResultDownloaded { get; set; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset UpdatedAt { get; set; }
        public DateTimeOffset LastActivityAt { get; private set; }
        public CancellationTokenSource Cts { get; } = new();
        public CancellationTokenSource PreparingWatchdogCts { get; } = new();
        public Task? PreWarmTask { get; set; }
        public Task? ExecutionTask { get; set; }
        public Task? PreparingCleanupTask { get; private set; }
        public volatile bool DeleteDirectoryOnExit;

        public int InputFilesCount
        {
            get
            {
                lock (_sync)
                    return _inputPdfFiles.Count;
            }
        }

        public void MarkLockAcquired() => Interlocked.Exchange(ref _holdsSigningLock, 1);

        public bool TryReleaseLockFlag() => Interlocked.Exchange(ref _holdsSigningLock, 0) == 1;

        public void AddInputFiles(IEnumerable<string> paths)
        {
            lock (_sync)
            {
                foreach (var path in paths)
                {
                    if (!_inputPdfFiles.Contains(path, StringComparer.OrdinalIgnoreCase))
                        _inputPdfFiles.Add(path);
                }
            }
        }

        public IReadOnlyList<string> SnapshotInputPdfFiles()
        {
            lock (_sync)
                return _inputPdfFiles.ToArray();
        }

        public void TouchActivity(DateTimeOffset? timestamp = null)
        {
            lock (_sync)
            {
                LastActivityAt = timestamp ?? DateTimeOffset.UtcNow;
            }
        }

        public DateTimeOffset GetLastActivityAt()
        {
            lock (_sync)
                return LastActivityAt;
        }

        public void SetSignedFilesCount(int count)
        {
            lock (_sync)
            {
                SignedFilesCount = count;
                UpdatedAt = DateTimeOffset.UtcNow;
            }
        }

        public int? GetSignedFilesCount()
        {
            lock (_sync)
                return SignedFilesCount;
        }

        public bool TryBeginPreparingActivity()
        {
            lock (_sync)
            {
                if (Status != SignJobStatus.PREPARING)
                    return false;

                LastActivityAt = DateTimeOffset.UtcNow;
                return true;
            }
        }

        public bool TryAddInputFileIfPreparing(string path, out int totalCount)
        {
            lock (_sync)
            {
                if (Status != SignJobStatus.PREPARING)
                {
                    totalCount = _inputPdfFiles.Count;
                    return false;
                }

                if (!_inputPdfFiles.Contains(path, StringComparer.OrdinalIgnoreCase))
                    _inputPdfFiles.Add(path);

                var now = DateTimeOffset.UtcNow;
                LastActivityAt = now;
                UpdatedAt = now;
                totalCount = _inputPdfFiles.Count;
                return true;
            }
        }

        public PreparingStartOutcome TryTransitionPreparingToLaunching(
            SignJobPayload? overridePayload,
            out int filesCount,
            out SignJobResponse? response)
        {
            lock (_sync)
            {
                filesCount = _inputPdfFiles.Count;
                if (Status != SignJobStatus.PREPARING)
                {
                    response = null;
                    return PreparingStartOutcome.NotPreparing;
                }

                if (filesCount == 0)
                {
                    response = null;
                    return PreparingStartOutcome.NoPdfFiles;
                }

                if (overridePayload is not null)
                    Payload = overridePayload;

                var now = DateTimeOffset.UtcNow;
                Status = SignJobStatus.LAUNCHING_APP;
                Message = "Iniciando firma en ReFirma PDF...";
                UpdatedAt = now;
                LastActivityAt = now;
                SignedFilesCount ??= 0;
                response = ToResponseUnlocked();
                return PreparingStartOutcome.Started;
            }
        }

        public Task? BeginPreparingAbort(
            SignJobStatus terminalStatus,
            SignErrorCode errorCode,
            string reason,
            Func<Task> cleanupFactory)
        {
            lock (_sync)
            {
                if (Status == SignJobStatus.PREPARING)
                {
                    var now = DateTimeOffset.UtcNow;
                    Status = terminalStatus;
                    ErrorCode = errorCode;
                    Message = reason;
                    ErrorDetail = reason;
                    UpdatedAt = now;
                    LastActivityAt = now;
                    DeleteDirectoryOnExit = true;
                    PreparingCleanupTask = cleanupFactory();
                }

                return PreparingCleanupTask;
            }
        }

        public void UpdateState(SignJobStatus status, string message, SignErrorCode errorCode = SignErrorCode.NONE, string? errorDetail = null)
        {
            lock (_sync)
            {
                Status = status;
                Message = message;
                ErrorCode = errorCode;
                ErrorDetail = errorDetail;
                UpdatedAt = DateTimeOffset.UtcNow;
            }
        }

        public void PublishEvent(SignJobEvent ev)
        {
            lock (_sync)
            {
                _history.Add(ev);
                foreach (var ch in _subscribers.Values)
                {
                    ch.Writer.TryWrite(ev);
                    if (IsTerminal(ev.Status))
                        ch.Writer.TryComplete();
                }
            }
        }

        public (ChannelReader<SignJobEvent> Reader, Guid SubId, List<SignJobEvent> History) Subscribe()
        {
            lock (_sync)
            {
                var id = Guid.NewGuid();
                var ch = Channel.CreateUnbounded<SignJobEvent>();
                if (!IsTerminal(Status))
                    _subscribers[id] = ch;
                else
                    ch.Writer.TryComplete();

                return (ch.Reader, id, [.. _history]);
            }
        }

        public void Unsubscribe(Guid subId)
        {
            lock (_sync)
            {
                if (_subscribers.Remove(subId, out var ch))
                    ch.Writer.TryComplete();
            }
        }

        public SignJobResponse ToResponse()
        {
            lock (_sync)
                return ToResponseUnlocked();
        }

        private SignJobResponse ToResponseUnlocked() => new(
            JobId,
            ProviderId,
            Status,
            Message,
            _inputPdfFiles.Count,
            OutputFilesCount,
            ErrorCode,
            ErrorDetail,
            CreatedAt,
            UpdatedAt,
            $"/v1/sign/jobs/{JobId}/events",
            $"/v1/sign/jobs/{JobId}/result",
            SignedFilesCount);
    }
}
