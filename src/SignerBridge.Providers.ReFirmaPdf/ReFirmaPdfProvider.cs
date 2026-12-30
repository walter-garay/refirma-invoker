using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SignerBridge.Core.Abstractions;
using SignerBridge.Core.Certificates;
using SignerBridge.Core.Configuration;
using SignerBridge.Core.Models;
using SignerBridge.Providers.ReFirmaPdf.Jab;
using SignerBridge.Providers.ReFirmaPdf.Monitoring;

namespace SignerBridge.Providers.ReFirmaPdf;

/// <summary>
/// ReFirma PDF 1.6 automation provider using Java Access Bridge 64-bit on a dedicated STA message pump.
/// </summary>
public sealed class ReFirmaPdfProvider : ISignerProvider, IProviderCertificateScanner, IPreWarmableSignerProvider, IDisposable
{
    public const string Id = "refirma-pdf";

    private readonly string _appRefPath;
    private readonly string _jreBinPath;
    private readonly string _logFilePath;
    private readonly bool _mockExecution;
    private readonly ILogger<ReFirmaPdfProvider>? _logger;
    private readonly Lazy<JabStaDispatcher> _staDispatcher;
    private readonly object _preWarmSync = new();
    private string? _preWarmedJobId;
    private bool _hasUnclosedPreWarm;

    public ReFirmaPdfProvider(
        IOptions<SignerBridgeOptions> options,
        ILogger<ReFirmaPdfProvider>? logger = null,
        bool? forceMock = null)
    {
        options.Value.Providers.TryGetValue(Id, out var cfg);
        _logger = logger;
        _mockExecution = forceMock ?? (cfg?.MockExecution ?? false);

        _appRefPath = !string.IsNullOrWhiteSpace(cfg?.ExecutablePath)
            ? Environment.ExpandEnvironmentVariables(cfg.ExecutablePath)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Windows\Start Menu\Programs\RENIEC\ReFirma Suite\ReFirma PDF 1.6.appref-ms");

        _jreBinPath = !string.IsNullOrWhiteSpace(cfg?.JrePath)
            ? Environment.ExpandEnvironmentVariables(cfg.JrePath)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                @"AppRENIEC\common\jre\jre-8\bin");

        _logFilePath = !string.IsNullOrWhiteSpace(cfg?.LogFilePath)
            ? Environment.ExpandEnvironmentVariables(cfg.LogFilePath)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                @"AppRENIEC\refirma-pdf\refirma-pdf.log");

        _staDispatcher = new Lazy<JabStaDispatcher>(() => new JabStaDispatcher(_jreBinPath));
    }

    public string ProviderId => Id;
    public string DisplayName => "RENIEC ReFirma PDF 1.6";
    public string ResolvedExecutablePath => _appRefPath;
    public string ResolvedJreBinPath => _jreBinPath;
    public string ResolvedLogFilePath => _logFilePath;

    public Task<ProviderAvailability> CheckAvailabilityAsync(CancellationToken ct = default)
    {
        if (_mockExecution)
            return Task.FromResult(new ProviderAvailability(true, "Modo simulación activo."));

        if (!File.Exists(_appRefPath))
            return Task.FromResult(new ProviderAvailability(false, $"No se encontró el acceso directo ClickOnce: {_appRefPath}"));

        string jabDll = Path.Combine(_jreBinPath, "WindowsAccessBridge-64.dll");
        if (!File.Exists(jabDll))
            return Task.FromResult(new ProviderAvailability(false, $"No se encontró WindowsAccessBridge-64.dll en {_jreBinPath}"));

        return Task.FromResult(new ProviderAvailability(true, "ReFirma PDF 1.6 y JAB 64-bit disponibles."));
    }

    public async Task<bool> PrepareSessionAsync(string jobId, SignJobPayload payload, CancellationToken ct)
    {
        lock (_preWarmSync)
        {
            _preWarmedJobId = jobId;
            _hasUnclosedPreWarm = true;
        }

        if (_mockExecution)
        {
            await Task.Delay(30, ct).ConfigureAwait(false);
            return true;
        }

        if (!File.Exists(_appRefPath))
        {
            ClearPreWarmState(jobId);
            return false;
        }

        JabAccessibilityHelper.EnsureJabEnabled(_jreBinPath);
        var jab = new JabSession(_staDispatcher.Value);

        try
        {
            var mainWin = await EnsureMainWindowReadyAsync(
                jab,
                TimeSpan.FromSeconds(payload.Timeouts.AppStartupSec),
                ct).ConfigureAwait(false);

            if (mainWin is null)
            {
                await ForceCloseReFirmaAsync(jab, "pre-apertura fallida sin ventana principal", CancellationToken.None).ConfigureAwait(false);
                ClearPreWarmState(jobId);
                return false;
            }

            var batchWin = await OpenBatchDialogAsync(jab, mainWin.Value, ct).ConfigureAwait(false);
            return batchWin is not null || mainWin is not null;
        }
        catch (OperationCanceledException)
        {
            ClearPreWarmState(jobId);
            await ForceCloseReFirmaAsync(jab, "cancelación durante pre-apertura", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Pre-apertura de ReFirma PDF para job {JobId} no pudo completarse.", jobId);
            ClearPreWarmState(jobId);
            await ForceCloseReFirmaAsync(jab, "error durante pre-apertura", CancellationToken.None).ConfigureAwait(false);
            return false;
        }
    }

    public async Task AbortPreparedSessionAsync(string jobId, string reason, CancellationToken ct = default)
    {
        bool shouldClose;
        lock (_preWarmSync)
        {
            shouldClose = _hasUnclosedPreWarm && string.Equals(_preWarmedJobId, jobId, StringComparison.Ordinal);
            if (shouldClose)
            {
                _preWarmedJobId = null;
                _hasUnclosedPreWarm = false;
            }
        }

        if (!shouldClose || _mockExecution)
            return;

        var jab = new JabSession(_staDispatcher.Value);
        await ForceCloseReFirmaAsync(jab, reason, CancellationToken.None).ConfigureAwait(false);
    }

    private void ClearPreWarmState(string jobId)
    {
        lock (_preWarmSync)
        {
            if (string.Equals(_preWarmedJobId, jobId, StringComparison.Ordinal))
            {
                _preWarmedJobId = null;
                _hasUnclosedPreWarm = false;
            }
        }
    }

    public async Task<SignExecutionResult> ExecuteBatchSignAsync(SignJobContext context, CancellationToken ct)
    {
        bool hasPreWarm;
        lock (_preWarmSync)
        {
            hasPreWarm = _hasUnclosedPreWarm && string.Equals(_preWarmedJobId, context.JobId, StringComparison.Ordinal);
            if (hasPreWarm)
            {
                _preWarmedJobId = null;
                _hasUnclosedPreWarm = false;
            }
        }

        if (_mockExecution)
            return await ExecuteMockAsync(context, ct).ConfigureAwait(false);

        if (!File.Exists(_appRefPath))
        {
            return new SignExecutionResult(
                false,
                SignErrorCode.APP_NOT_INSTALLED,
                $"No se encontró ReFirma PDF en {_appRefPath}");
        }

        JabAccessibilityHelper.EnsureJabEnabled(_jreBinPath);
        var jab = new JabSession(_staDispatcher.Value);
        var logWatcher = new RefirmaLogWatcher(_logFilePath);

        return await RunWithGuaranteedCloseAsync(
            operation: async () =>
            {
                // Phase 3: Launch / Attach + Batch Configuration + Legal Declaration -> Reach PIN Dialog or Signing
                var (prePinResult, pinDialogDetected) = await ExecutePrePinFlowAsync(jab, logWatcher, context, hasPreWarm, ct).ConfigureAwait(false);
                if (!prePinResult.Success)
                    return prePinResult;

                // Phase 4: Wait for manual PIN entry (if applicable) and monitor hybrid UI + refirma-pdf.log
                if (pinDialogDetected)
                {
                    context.ReportProgress(SignJobStatus.WAITING_USER_PIN, "Esperando que el usuario ingrese el PIN de Firma en ReFirma PDF...");
                }

                return await PinAndResultMonitor.WaitForPinAndCompletionAsync(
                    jab, logWatcher, context, ct, pinDialogDetected).ConfigureAwait(false);
            },
            closeAction: reason => ForceCloseReFirmaAsync(jab, reason, CancellationToken.None))
            .ConfigureAwait(false);
    }

    internal static async Task<SignExecutionResult> RunWithGuaranteedCloseAsync(
        Func<Task<SignExecutionResult>> operation,
        Func<string, Task> closeAction)
    {
        string closeReason = "finalización del trabajo";
        try
        {
            var result = await operation().ConfigureAwait(false);
            closeReason = result.Success
                ? "finalización exitosa de firma"
                : result.Cancelled
                    ? "cancelación del usuario"
                    : result.TimedOut
                        ? "timeout de firma"
                        : "fallo durante firma";
            return result;
        }
        catch (OperationCanceledException)
        {
            closeReason = "cancelación del trabajo";
            throw;
        }
        catch
        {
            closeReason = "excepción inesperada";
            throw;
        }
        finally
        {
            await closeAction(closeReason).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<DetectedCertificateInfo>> ListCertificatesFromAppAsync(CancellationToken ct = default)
    {
        if (_mockExecution)
            return WindowsCertificateDiscoveryService.GetMockCertificates();

        if (!File.Exists(_appRefPath))
            throw new InvalidOperationException($"No se encontró ReFirma PDF en {_appRefPath}");

        JabAccessibilityHelper.EnsureJabEnabled(_jreBinPath);
        var jab = new JabSession(_staDispatcher.Value);

        try
        {
            var mainWin = await EnsureMainWindowReadyAsync(jab, TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
            if (mainWin is null)
                throw new InvalidOperationException("No se pudo abrir la ventana principal de ReFirma PDF 1.6.");

            var batchWin = await OpenBatchDialogAsync(jab, mainWin.Value, ct).ConfigureAwait(false);
            if (batchWin is null)
                throw new InvalidOperationException("No se abrió el diálogo 'Parámetros de firma digital en lote' en ReFirma PDF.");

            var rawLabels = new List<string>();
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var listNode = await jab.FindNodeAsync(batchWin.Value, n => n.Info.role_en_US == "list" && n.Info.width > 0, ct).ConfigureAwait(false);
                if (listNode is not null)
                {
                    var labels = await jab.FindChildNodesAsync(listNode.Value, n =>
                        n.Info.role_en_US == "label" && !string.IsNullOrWhiteSpace(n.Info.name), ct).ConfigureAwait(false);

                    if (labels.Count == 0)
                    {
                        labels = await jab.FindAllNodesAsync(batchWin.Value, n =>
                            n.Info.role_en_US == "label" &&
                            n.Info.width > 0 &&
                            n.Info.y >= listNode.Value.Info.y &&
                            n.Info.y <= listNode.Value.Info.y + listNode.Value.Info.height &&
                            !string.IsNullOrWhiteSpace(n.Info.name), ct).ConfigureAwait(false);
                    }

                    rawLabels = labels
                        .Select(l => l.Info.name.Trim())
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                }

                if (rawLabels.Count > 0 || attempt == 1)
                    break;

                await jab.BringToForegroundAsync(batchWin.Value.Hwnd, ct).ConfigureAwait(false);
                await TryClickButtonAsync(jab, batchWin.Value, "Actualizar", ct).ConfigureAwait(false);
                await Task.Delay(1500, ct).ConfigureAwait(false);
            }

            return rawLabels.Select(ParseReFirmaCertificateLabel).ToArray();
        }
        finally
        {
            await ForceCloseReFirmaAsync(jab, "fin de detección de certificados", CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal static DetectedCertificateInfo ParseReFirmaCertificateLabel(string rawLabel)
    {
        string trimmed = (rawLabel ?? string.Empty).Trim();
        string serial = (JabSession.ExtractSerialHex(trimmed) ?? string.Empty).ToUpperInvariant();
        string subjectPart = JabSession.StripSerialSuffix(trimmed).Trim();
        string normalized = JabSession.NormalizeForMatch(subjectPart);
        var tokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        bool isAuthOnly = tokens.Contains("AUT", StringComparer.OrdinalIgnoreCase) &&
                          !tokens.Contains("FIR", StringComparer.OrdinalIgnoreCase);

        string commonName = !string.IsNullOrWhiteSpace(subjectPart) ? subjectPart : trimmed;

        return new DetectedCertificateInfo(
            SerialNumber: serial,
            Thumbprint: string.Empty,
            CommonName: commonName,
            SubjectName: subjectPart,
            IssuerName: "ReFirma PDF",
            NotBefore: null,
            NotAfter: null,
            IsExpired: false,
            DaysUntilExpiration: null,
            HasPrivateKey: true,
            IsSigningCertificate: !isAuthOnly,
            IsAuthOnly: isAuthOnly,
            DisplayLabel: trimmed);
    }

    private async Task<(SignExecutionResult Result, bool PinDialogDetected)> ExecutePrePinFlowAsync(
        JabSession jab,
        RefirmaLogWatcher logWatcher,
        SignJobContext context,
        bool hasPreWarm,
        CancellationToken ct)
    {
        var timeouts = context.Payload.Timeouts;

        JavaWindow? batchWin = null;
        if (hasPreWarm)
        {
            batchWin = await FindBatchDialogAsync(jab, ct).ConfigureAwait(false);
            if (batchWin is not null)
            {
                context.ReportProgress(SignJobStatus.CONFIGURING_BATCH, "Configurando parámetros de firma en lote...");
            }
            else
            {
                var preWarmedMain = await FindMainFrameAsync(jab, ct).ConfigureAwait(false);
                if (preWarmedMain is not null)
                {
                    context.ReportProgress(SignJobStatus.CONFIGURING_BATCH, "Abriendo módulo de firma digital en lote...");
                    batchWin = await OpenBatchDialogAsync(jab, preWarmedMain.Value, ct).ConfigureAwait(false);
                }
            }
        }

        if (batchWin is null)
        {
            // 1. Launch or attach to clean ReFirma PDF 1.6 main frame
            context.ReportProgress(SignJobStatus.LAUNCHING_APP, "Iniciando ReFirma PDF 1.6...");
            var mainWin = await EnsureMainWindowReadyAsync(jab, TimeSpan.FromSeconds(timeouts.AppStartupSec), ct).ConfigureAwait(false);
            if (mainWin is null)
                return (new SignExecutionResult(false, SignErrorCode.TIMEOUT, "No se pudo abrir o detectar la ventana principal de ReFirma PDF 1.6.", TimedOut: true), false);

            // 2. Navigate Archivo -> Firmar en lote...
            context.ReportProgress(SignJobStatus.CONFIGURING_BATCH, "Abriendo módulo de firma digital en lote...");
            batchWin = await OpenBatchDialogAsync(jab, mainWin.Value, ct).ConfigureAwait(false);
        }

        if (batchWin is null)
            return (new SignExecutionResult(false, SignErrorCode.UI_AUTOMATION_ERROR, "No se abrió el diálogo 'Parámetros de firma digital en lote'."), false);

        // 3. Configure Entrada & Salida folders via '...' JFileChooser
        if (!await SetFolderViaChooserAsync(jab, batchWin.Value, "documentos para firmar", context.InputDirectory, ct).ConfigureAwait(false))
            return (new SignExecutionResult(false, SignErrorCode.UI_AUTOMATION_ERROR, "No se pudo configurar la carpeta de entrada en ReFirma PDF."), false);

        batchWin = await FindBatchDialogAsync(jab, ct).ConfigureAwait(false);
        if (batchWin is null)
            return (new SignExecutionResult(false, SignErrorCode.UI_AUTOMATION_ERROR, "Se perdió el diálogo de parámetros tras elegir entrada."), false);

        if (!await SetFolderViaChooserAsync(jab, batchWin.Value, "carpeta destino", context.OutputDirectory, ct).ConfigureAwait(false))
            return (new SignExecutionResult(false, SignErrorCode.UI_AUTOMATION_ERROR, "No se pudo configurar la carpeta de salida temporal en ReFirma PDF."), false);

        // 4. Select Certificate (with flexible format matching + 1 Actualizar retry)
        batchWin = await FindBatchDialogAsync(jab, ct).ConfigureAwait(false);
        if (batchWin is null)
            return (new SignExecutionResult(false, SignErrorCode.UI_AUTOMATION_ERROR, "Se perdió el diálogo de parámetros tras elegir salida."), false);

        var (certOk, certError) = await SelectCertificateAsync(jab, batchWin.Value, context.Payload.Certificate, ct).ConfigureAwait(false);
        if (!certOk)
        {
            await TryClickButtonAsync(jab, batchWin.Value, "Cancelar", ct).ConfigureAwait(false);
            return (new SignExecutionResult(false, SignErrorCode.CERT_NOT_FOUND,
                certError ?? $"No se encontró ningún certificado digital que coincida con '{context.Payload.Certificate.Query}' ({context.Payload.Certificate.MatchBy})."), false);
        }

        // 5. Configure Overwrite, Visible Signature, Stamp Image, Signature Level, Certify, Position, Reason
        batchWin = await FindBatchDialogAsync(jab, ct).ConfigureAwait(false);
        if (batchWin is null)
            return (new SignExecutionResult(false, SignErrorCode.UI_AUTOMATION_ERROR, "Se perdió el diálogo de parámetros tras seleccionar certificado."), false);

        await ConfigureBatchOptionsAsync(jab, batchWin.Value, context.Payload, ct).ConfigureAwait(false);

        // 6. Click Aceptar -> Wait Declaración -> Type ACEPTO -> Click Firmar
        context.ReportProgress(SignJobStatus.AWAITING_DECLARATION, "Confirmando declaración legal (ACEPTO)...");
        batchWin = await FindBatchDialogAsync(jab, ct).ConfigureAwait(false);
        if (batchWin is null)
            return (new SignExecutionResult(false, SignErrorCode.UI_AUTOMATION_ERROR, "Se perdió el diálogo de parámetros antes de aceptar."), false);

        var aceptarBtn = await jab.FindNodeAsync(batchWin.Value, n =>
            n.Info.role_en_US == "push button" && n.Info.name.Equals("Aceptar", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);

        if (aceptarBtn is null || !aceptarBtn.Value.Info.states_en_US.Contains("enabled", StringComparison.OrdinalIgnoreCase))
        {
            string? batchErr = await ReadBatchErrorLabelAsync(jab, batchWin.Value, ct).ConfigureAwait(false);
            string detail = string.IsNullOrWhiteSpace(batchErr)
                ? "El botón 'Aceptar' en Parámetros de firma no está habilitado."
                : $"El botón 'Aceptar' no está habilitado: {batchErr}";
            return (new SignExecutionResult(false, SignErrorCode.UI_AUTOMATION_ERROR, detail), false);
        }

        await jab.BringToForegroundAsync(batchWin.Value.Hwnd, ct).ConfigureAwait(false);
        await Task.Delay(120, ct).ConfigureAwait(false);
        await jab.ClickNodeCenterAsync(aceptarBtn.Value, ct).ConfigureAwait(false);

        var declWin = await jab.WaitForJavaWindowAsync(
            (t, cls) => cls.Contains("SunAwtDialog", StringComparison.Ordinal) &&
                        t.Contains("Declaración", StringComparison.OrdinalIgnoreCase),
            TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);

        if (declWin is null)
        {
            // Check if a warning or error modal popped up instead of Declaración
            var modal = await FindAlertDialogAsync(jab, ct).ConfigureAwait(false);
            if (modal is not null)
            {
                string msg = await ReadDialogTextAsync(jab, modal.Value, ct).ConfigureAwait(false);
                await TryDismissModalAsync(jab, modal.Value, ct).ConfigureAwait(false);
                return (new SignExecutionResult(false, SignErrorCode.UI_AUTOMATION_ERROR,
                    string.IsNullOrWhiteSpace(msg) ? "No apareció el modal de 'Declaración'." : msg), false);
            }
            return (new SignExecutionResult(false, SignErrorCode.UI_AUTOMATION_ERROR, "No apareció el modal de 'Declaración'."), false);
        }

        await Task.Delay(350, ct).ConfigureAwait(false);

        var acepInput = await jab.FindNodeAsync(declWin.Value, n =>
            n.Info.role_en_US == "text" && n.Info.states_en_US.Contains("editable", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);
        if (acepInput is null)
            return (new SignExecutionResult(false, SignErrorCode.UI_AUTOMATION_ERROR, "No se encontró el campo de texto para escribir ACEPTO."), false);

        await jab.BringToForegroundAsync(declWin.Value.Hwnd, ct).ConfigureAwait(false);
        await Task.Delay(150, ct).ConfigureAwait(false);
        await jab.ClickNodeCenterAsync(acepInput.Value, ct).ConfigureAwait(false);
        await Task.Delay(120, ct).ConfigureAwait(false);
        await jab.SendKeysToFocusedAsync("^a{BACKSPACE}", ct).ConfigureAwait(false);
        await Task.Delay(80, ct).ConfigureAwait(false);
        await jab.SendUnicodeTextAsync("ACEPTO", 35, ct).ConfigureAwait(false);
        await Task.Delay(350, ct).ConfigureAwait(false);

        string typed = (await jab.GetNodeTextAsync(acepInput.Value, ct).ConfigureAwait(false)).Trim();
        if (!string.Equals(typed, "ACEPTO", StringComparison.Ordinal))
        {
            _logger?.LogWarning("Texto en Declaración fue '{Typed}', reintentando con setTextContents + Unicode...", typed);
            await jab.SetTextContentsAsync(acepInput.Value, string.Empty, ct).ConfigureAwait(false);
            await Task.Delay(80, ct).ConfigureAwait(false);
            await jab.SendUnicodeTextAsync("ACEPTO", 50, ct).ConfigureAwait(false);
            await Task.Delay(350, ct).ConfigureAwait(false);
        }

        var firmarBtn = await jab.FindNodeAsync(declWin.Value, n =>
            n.Info.role_en_US == "push button" && n.Info.name.Equals("Firmar", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);
        if (firmarBtn is null || !firmarBtn.Value.Info.states_en_US.Contains("enabled", StringComparison.OrdinalIgnoreCase))
            return (new SignExecutionResult(false, SignErrorCode.UI_AUTOMATION_ERROR, "El botón 'Firmar' no se habilitó tras escribir ACEPTO."), false);

        // Drain old log lines right before triggering signing so post-Firmar inspection sees only fresh events
        _ = logWatcher.ReadNewLines();
        await jab.BringToForegroundAsync(declWin.Value.Hwnd, ct).ConfigureAwait(false);
        await Task.Delay(100, ct).ConfigureAwait(false);
        await jab.ClickNodeCenterAsync(firmarBtn.Value, ct).ConfigureAwait(false);

        // 7. Wait for Java PIN dialog (DNIe), Native Windows/Token PIN dialog, or direct batch signing progress (soft cert)
        var sw = Stopwatch.StartNew();
        var waitLimit = TimeSpan.FromSeconds(35);
        while (sw.Elapsed < waitLimit)
        {
            ct.ThrowIfCancellationRequested();

            var newLines = logWatcher.ReadNewLines();
            var logFinding = RefirmaLogWatcher.InspectLines(newLines);
            if (logFinding.HasTerminalFinding)
            {
                var errAlert = await FindAlertDialogAsync(jab, ct).ConfigureAwait(false);
                if (errAlert is not null)
                    await TryDismissModalAsync(jab, errAlert.Value, ct).ConfigureAwait(false);
                return (new SignExecutionResult(false, logFinding.ErrorCode, logFinding.Detail, Cancelled: logFinding.Cancelled), false);
            }

            // 7a. Java DNIe / PIN dialog
            var javaPinWin = await jab.FindJavaWindowAsync(
                (t, cls) => cls.Contains("SunAwtDialog", StringComparison.Ordinal) &&
                            (t.Contains("DNIe", StringComparison.OrdinalIgnoreCase) || t.Contains("PIN", StringComparison.OrdinalIgnoreCase)), ct)
                .ConfigureAwait(false);
            if (javaPinWin is not null)
            {
                await jab.BringToForegroundAsync(javaPinWin.Value.Hwnd, ct).ConfigureAwait(false);
                return (new SignExecutionResult(Success: true), true);
            }

            // 7b. Native Windows / USB token PIN dialog
            var nativePinWin = await jab.FindNativePinWindowAsync(ct).ConfigureAwait(false);
            if (nativePinWin is not null)
            {
                await jab.BringToForegroundAsync(nativePinWin.Value.Hwnd, ct).ConfigureAwait(false);
                return (new SignExecutionResult(Success: true), true);
            }

            // 7c. Soft certificate without PIN: batch progress dialog or output PDFs appear directly
            var progressWin = await jab.FindJavaWindowAsync(
                (t, cls) => cls.Contains("SunAwtDialog", StringComparison.Ordinal) &&
                            t.Contains("Firma en lote", StringComparison.OrdinalIgnoreCase) &&
                            !t.Contains("Parámetros", StringComparison.OrdinalIgnoreCase) &&
                            !t.Contains("Declaración", StringComparison.OrdinalIgnoreCase), ct)
                .ConfigureAwait(false);
            if (progressWin is not null ||
                RefirmaLogWatcher.HasBatchSigningActivity(newLines) ||
                PinAndResultMonitor.AreAllOutputPdfsReady(context.OutputDirectory, context.InputPdfFiles.Count))
            {
                return (new SignExecutionResult(Success: true), false);
            }

            // 7d. Error alert dialog (TSL / key mismatch / etc.)
            var alertWin = await FindAlertDialogAsync(jab, ct).ConfigureAwait(false);
            if (alertWin is not null)
            {
                string msg = await ReadDialogTextAsync(jab, alertWin.Value, ct).ConfigureAwait(false);
                await TryDismissModalAsync(jab, alertWin.Value, ct).ConfigureAwait(false);
                var code = msg.Contains("TSL", StringComparison.OrdinalIgnoreCase)
                    ? SignErrorCode.TSL_VALIDATION_ERROR
                    : SignErrorCode.UI_AUTOMATION_ERROR;
                return (new SignExecutionResult(false, code,
                    string.IsNullOrWhiteSpace(msg) ? "ReFirma PDF mostró una alerta tras confirmar la declaración." : msg), false);
            }

            await Task.Delay(300, ct).ConfigureAwait(false);
        }

        return (new SignExecutionResult(false, SignErrorCode.TSL_VALIDATION_ERROR,
            "No apareció el diálogo de PIN tras confirmar la declaración (posible error de TSL o lector)."), false);
    }

    private async Task<JavaWindow?> EnsureMainWindowReadyAsync(JabSession jab, TimeSpan timeout, CancellationToken ct)
    {
        // Always close any running ReFirma PDF instance (including open modals like PIN,
        // Certificates, Parameters, Settings, or stale PC/SC card locks) to start from a clean state.
        int closed = await ForceCloseReFirmaAsync(jab, "inicio limpio de nuevo trabajo", ct).ConfigureAwait(false);
        if (closed > 0)
        {
            await jab.WaitForWindowToDisappearAsync(
                t => t.Contains("ReFirma PDF", StringComparison.OrdinalIgnoreCase),
                TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        _logger?.LogInformation("Lanzando ReFirma PDF desde {Path}", _appRefPath);
        Process.Start(new ProcessStartInfo { FileName = _appRefPath, UseShellExecute = true });

        JavaWindow? mainFrame = null;
        var sw = Stopwatch.StartNew();
        await Task.Delay(1500, ct).ConfigureAwait(false);

        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();

            bool hasStartupDialog = await jab.HasVisibleJavaWindowAsync(
                (t, cls) => cls.Contains("SunAwtDialog", StringComparison.Ordinal) &&
                            t.Contains("ReFirma", StringComparison.OrdinalIgnoreCase) &&
                            !t.Contains("Iniciando", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);
            if (hasStartupDialog)
            {
                await HandleStartupPopupsAsync(jab, ct).ConfigureAwait(false);
            }

            bool splashVisible = await jab.HasVisibleJavaWindowAsync(
                (t, _) => t.Contains("Iniciando", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);

            if (!splashVisible)
            {
                bool frameVisible = await jab.HasVisibleJavaWindowAsync(
                    (t, cls) => cls.Contains("SunAwtFrame", StringComparison.Ordinal) &&
                                t.Contains("ReFirma PDF", StringComparison.OrdinalIgnoreCase) &&
                                !t.Contains("Iniciando", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);
                if (frameVisible)
                {
                    mainFrame = await FindMainFrameAsync(jab, ct).ConfigureAwait(false);
                    if (mainFrame is not null)
                    {
                        await Task.Delay(400, ct).ConfigureAwait(false);
                        await HandleStartupPopupsAsync(jab, ct).ConfigureAwait(false);
                        break;
                    }
                }
            }

            await Task.Delay(350, ct).ConfigureAwait(false);
        }

        return mainFrame;
    }

    private static Task<JavaWindow?> FindMainFrameAsync(JabSession jab, CancellationToken ct)
        => jab.FindJavaWindowAsync(
            (t, cls) => cls.Contains("SunAwtFrame", StringComparison.Ordinal) &&
                        t.Contains("ReFirma PDF", StringComparison.OrdinalIgnoreCase) &&
                        !t.Contains("Iniciando", StringComparison.OrdinalIgnoreCase), ct);

    private static Task<JavaWindow?> FindBatchDialogAsync(JabSession jab, CancellationToken ct)
        => jab.FindJavaWindowAsync(
            (t, cls) => cls.Contains("SunAwtDialog", StringComparison.Ordinal) &&
                        t.Contains("Parámetros de firma digital en lote", StringComparison.OrdinalIgnoreCase), ct);

    private static Task<JavaWindow?> FindAlertDialogAsync(JabSession jab, CancellationToken ct)
        => jab.FindJavaWindowAsync(
            (t, cls) => cls.Contains("SunAwtDialog", StringComparison.Ordinal) &&
                        (t.Equals("ReFirma PDF", StringComparison.OrdinalIgnoreCase) ||
                         t.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
                         t.Contains("Advertencia", StringComparison.OrdinalIgnoreCase)), ct);

    private async Task HandleStartupPopupsAsync(JabSession jab, CancellationToken ct)
    {
        var dialogs = await jab.FindAllJavaWindowsAsync(
            (t, cls) => cls.Contains("SunAwtDialog", StringComparison.Ordinal) &&
                        t.Contains("ReFirma", StringComparison.OrdinalIgnoreCase) &&
                        !t.Contains("Iniciando", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);

        foreach (var dlg in dialogs)
        {
            string text = await ReadDialogTextAsync(jab, dlg, ct).ConfigureAwait(false);
            if (text.Contains("Términos de Uso", StringComparison.OrdinalIgnoreCase))
            {
                _logger?.LogInformation("Aceptando diálogo de Términos de Uso de ReFirma PDF...");
                await TryClickButtonAsync(jab, dlg, "Aceptar", ct).ConfigureAwait(false);
                await Task.Delay(400, ct).ConfigureAwait(false);
            }
            else if (text.Contains("actualizar", StringComparison.OrdinalIgnoreCase) ||
                     text.Contains("nueva versión", StringComparison.OrdinalIgnoreCase))
            {
                _logger?.LogInformation("Descartando aviso de actualización de ReFirma PDF...");
                if (!await TryClickButtonAsync(jab, dlg, "No", ct).ConfigureAwait(false))
                    await TryClickButtonAsync(jab, dlg, "Cancelar", ct).ConfigureAwait(false);
                await Task.Delay(400, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<JavaWindow?> OpenBatchDialogAsync(JabSession jab, JavaWindow mainWin, CancellationToken ct)
    {
        var alreadyOpen = await FindBatchDialogAsync(jab, ct).ConfigureAwait(false);
        if (alreadyOpen is not null)
            return alreadyOpen;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            await jab.BringToForegroundAsync(mainWin.Hwnd, ct).ConfigureAwait(false);
            await Task.Delay(250, ct).ConfigureAwait(false);

            var archivoMenu = await jab.FindNodeAsync(mainWin, n =>
                n.Info.role_en_US == "menu" && n.Info.name.Equals("Archivo", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);
            if (archivoMenu is null) return null;

            await jab.DoAccessibleActionAsync(archivoMenu.Value, "hacer clic", ct).ConfigureAwait(false);
            await Task.Delay(350, ct).ConfigureAwait(false);

            var batchItem = await jab.FindNodeIncludingPopupsAsync(mainWin, n =>
                n.Info.role_en_US == "menu item" &&
                n.Info.width > 0 &&
                n.Info.name.Contains("Firmar en lote", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);

            if (batchItem is null)
            {
                await jab.BringToForegroundAsync(mainWin.Hwnd, ct).ConfigureAwait(false);
                await jab.ClickNodeCenterAsync(archivoMenu.Value, ct).ConfigureAwait(false);
                await Task.Delay(350, ct).ConfigureAwait(false);

                batchItem = await jab.FindNodeIncludingPopupsAsync(mainWin, n =>
                    n.Info.role_en_US == "menu item" &&
                    n.Info.width > 0 &&
                    n.Info.name.Contains("Firmar en lote", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);

                if (batchItem is null) continue;
            }

            await jab.ClickNodeCenterAsync(batchItem.Value, ct).ConfigureAwait(false);

            var dlg = await jab.WaitForJavaWindowAsync(
                (t, cls) => cls.Contains("SunAwtDialog", StringComparison.Ordinal) &&
                            t.Contains("Parámetros de firma digital en lote", StringComparison.OrdinalIgnoreCase),
                TimeSpan.FromSeconds(attempt == 0 ? 8 : 12), ct).ConfigureAwait(false);

            if (dlg is not null)
                return dlg;
        }

        return null;
    }

    private async Task<bool> SetFolderViaChooserAsync(
        JabSession jab,
        JavaWindow batchWin,
        string buttonDescContains,
        string folderPath,
        CancellationToken ct)
    {
        var btn = await jab.FindNodeAsync(batchWin, n =>
            n.Info.role_en_US == "push button" &&
            n.Info.description.Contains(buttonDescContains, StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);
        if (btn is null) return false;

        await jab.BringToForegroundAsync(batchWin.Hwnd, ct).ConfigureAwait(false);
        await Task.Delay(120, ct).ConfigureAwait(false);
        await jab.ClickNodeCenterAsync(btn.Value, ct).ConfigureAwait(false);

        var chooser = await jab.WaitForJavaWindowAsync(
            (t, cls) => cls.Contains("SunAwtDialog", StringComparison.Ordinal) &&
                        (t.Contains("Seleccionar directorio", StringComparison.OrdinalIgnoreCase) ||
                         t.Contains("Select", StringComparison.OrdinalIgnoreCase)),
            TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        if (chooser is null) return false;

        await Task.Delay(350, ct).ConfigureAwait(false);
        await jab.BringToForegroundAsync(chooser.Value.Hwnd, ct).ConfigureAwait(false);
        await Task.Delay(120, ct).ConfigureAwait(false);

        var pathInput = await jab.FindNodeAsync(chooser.Value, n =>
            n.Info.role_en_US == "text" &&
            (n.Info.name.Contains("Nombre de carpeta", StringComparison.OrdinalIgnoreCase) ||
             n.Info.name.Contains("Folder name", StringComparison.OrdinalIgnoreCase) ||
             n.Info.name.Contains("Nombre de archivo", StringComparison.OrdinalIgnoreCase) ||
             n.Info.name.Contains("File name", StringComparison.OrdinalIgnoreCase)), ct).ConfigureAwait(false);

        pathInput ??= await jab.FindNodeAsync(chooser.Value, n =>
            n.Info.role_en_US == "text" &&
            n.Info.states_en_US.Contains("editable", StringComparison.OrdinalIgnoreCase) &&
            n.Info.width > 0, ct).ConfigureAwait(false);

        if (pathInput is null) return false;

        bool setOk = await jab.SetTextContentsAsync(pathInput.Value, folderPath, ct).ConfigureAwait(false);
        await Task.Delay(150, ct).ConfigureAwait(false);

        string currentText = (await jab.GetNodeTextAsync(pathInput.Value, ct).ConfigureAwait(false)).Trim();
        if (!setOk || !string.Equals(currentText, folderPath, StringComparison.OrdinalIgnoreCase))
        {
            await jab.ClickNodeCenterAsync(pathInput.Value, ct).ConfigureAwait(false);
            await Task.Delay(80, ct).ConfigureAwait(false);
            await jab.SendKeysToFocusedAsync("^a{BACKSPACE}", ct).ConfigureAwait(false);
            await Task.Delay(80, ct).ConfigureAwait(false);
            await jab.SendUnicodeTextAsync(folderPath, 10, ct).ConfigureAwait(false);
            await Task.Delay(180, ct).ConfigureAwait(false);
        }

        var openBtn = await jab.FindNodeAsync(chooser.Value, n =>
            n.Info.role_en_US == "push button" &&
            (n.Info.name.Equals("Abrir", StringComparison.OrdinalIgnoreCase) ||
             n.Info.name.Equals("Open", StringComparison.OrdinalIgnoreCase)), ct).ConfigureAwait(false);
        if (openBtn is null) return false;

        await jab.BringToForegroundAsync(chooser.Value.Hwnd, ct).ConfigureAwait(false);
        await jab.ClickNodeCenterAsync(openBtn.Value, ct).ConfigureAwait(false);
        await jab.WaitForWindowClosedAsync(chooser.Value.Hwnd, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        await Task.Delay(250, ct).ConfigureAwait(false);
        return true;
    }

    private async Task<(bool Selected, string? ErrorDetail)> SelectCertificateAsync(
        JabSession jab,
        JavaWindow batchWin,
        CertificateSelector selector,
        CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var listNode = await jab.FindNodeAsync(batchWin, n => n.Info.role_en_US == "list" && n.Info.width > 0, ct).ConfigureAwait(false);
            if (listNode is not null)
            {
                var labels = await jab.FindChildNodesAsync(listNode.Value, n =>
                    n.Info.role_en_US == "label" && !string.IsNullOrWhiteSpace(n.Info.name), ct).ConfigureAwait(false);

                // Fallback to bounding-box query if JAB didn't expose children directly under list
                if (labels.Count == 0)
                {
                    labels = await jab.FindAllNodesAsync(batchWin, n =>
                        n.Info.role_en_US == "label" &&
                        n.Info.width > 0 &&
                        n.Info.y >= listNode.Value.Info.y &&
                        n.Info.y <= listNode.Value.Info.y + listNode.Value.Info.height &&
                        !string.IsNullOrWhiteSpace(n.Info.name), ct).ConfigureAwait(false);
                }

                var best = JabSession.SelectBestCertificate(labels, selector);
                if (best is not null && best.Value.Ac != IntPtr.Zero)
                {
                    _logger?.LogInformation("Certificado seleccionado: '{Cert}' (Query='{Query}', MatchBy='{MatchBy}')",
                        best.Value.Info.name, selector.Query, selector.MatchBy);

                    await jab.BringToForegroundAsync(batchWin.Hwnd, ct).ConfigureAwait(false);
                    await Task.Delay(120, ct).ConfigureAwait(false);

                    bool isInsideViewport =
                        best.Value.Info.width > 0 &&
                        best.Value.Info.height > 0 &&
                        best.Value.Info.y >= listNode.Value.Info.y &&
                        best.Value.Info.y + best.Value.Info.height <= listNode.Value.Info.y + listNode.Value.Info.height + 2;

                    if (isInsideViewport)
                    {
                        await jab.ClickNodeCenterAsync(best.Value, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        int targetIndex = labels.FindIndex(l => l.Ac == best.Value.Ac);
                        await jab.ClickNodeCenterAsync(listNode.Value, ct).ConfigureAwait(false);
                        await Task.Delay(100, ct).ConfigureAwait(false);
                        await jab.SendKeysToFocusedAsync("{HOME}", ct).ConfigureAwait(false);
                        for (int k = 0; k < targetIndex; k++)
                        {
                            await jab.SendKeysToFocusedAsync("{DOWN}", ct).ConfigureAwait(false);
                            await Task.Delay(40, ct).ConfigureAwait(false);
                        }
                    }

                    await Task.Delay(550, ct).ConfigureAwait(false);

                    // Dismiss optional near-expiration warning modal ("Presione Aceptar para continuar")
                    var warnWin = await FindAlertDialogAsync(jab, ct).ConfigureAwait(false);
                    if (warnWin is not null)
                    {
                        string warnText = await ReadDialogTextAsync(jab, warnWin.Value, ct).ConfigureAwait(false);
                        if (warnText.Contains("expirar en", StringComparison.OrdinalIgnoreCase) ||
                            warnText.Contains("Presione Aceptar para continuar", StringComparison.OrdinalIgnoreCase))
                        {
                            _logger?.LogWarning("Aviso de renovación de certificado en ReFirma: {Text}", warnText);
                            await TryDismissModalAsync(jab, warnWin.Value, ct).ConfigureAwait(false);
                        }
                    }

                    string? certErr = await ReadBatchErrorLabelAsync(jab, batchWin, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(certErr) &&
                        (certErr.Contains("expirado", StringComparison.OrdinalIgnoreCase) ||
                         certErr.Contains("No Repudio", StringComparison.OrdinalIgnoreCase) ||
                         certErr.Contains("no puede ser utilizado", StringComparison.OrdinalIgnoreCase) ||
                         certErr.Contains("será válido a partir", StringComparison.OrdinalIgnoreCase)))
                    {
                        return (false, $"Certificado seleccionado inválido para firma: {certErr}");
                    }

                    return (true, null);
                }

                if (attempt == 1)
                {
                    _logger?.LogWarning("No hubo coincidencia para Query='{Query}' ({MatchBy}). Certificados detectados ({Count}): {Certs}",
                        selector.Query, selector.MatchBy, labels.Count,
                        string.Join(" | ", labels.Select(l => l.Info.name)));
                }
            }

            if (attempt == 0)
            {
                await jab.BringToForegroundAsync(batchWin.Hwnd, ct).ConfigureAwait(false);
                await TryClickButtonAsync(jab, batchWin, "Actualizar", ct).ConfigureAwait(false);
                await Task.Delay(1500, ct).ConfigureAwait(false);
            }
        }

        return (false, null);
    }

    private async Task ConfigureBatchOptionsAsync(JabSession jab, JavaWindow batchWin, SignJobPayload payload, CancellationToken ct)
    {
        await jab.BringToForegroundAsync(batchWin.Hwnd, ct).ConfigureAwait(false);
        await Task.Delay(100, ct).ConfigureAwait(false);

        await EnsureCheckBoxStateAsync(jab, batchWin, "Sobrescribir", payload.Overwrite, ct).ConfigureAwait(false);
        await EnsureCheckBoxStateAsync(jab, batchWin, "Firma visible", payload.Signature.Visible, ct).ConfigureAwait(false);
        await EnsureCheckBoxStateAsync(jab, batchWin, "Certificar los documentos", payload.Signature.CertifyDocuments, ct).ConfigureAwait(false);

        if (payload.Signature.Visible)
        {
            // Stamp image selection: all visible toggle buttons ordered left-to-right (no hardcoded screen Y)
            if (payload.Signature.StampIndex is int stampIdx && stampIdx >= 0)
            {
                var stamps = (await jab.FindAllNodesAsync(batchWin, n =>
                    n.Info.role_en_US == "toggle button" && n.Info.width > 0 && n.Info.height > 0, ct).ConfigureAwait(false))
                    .OrderBy(n => n.Info.x)
                    .ToList();

                if (stampIdx < stamps.Count && !stamps[stampIdx].Info.states_en_US.Contains("checked", StringComparison.OrdinalIgnoreCase))
                {
                    await jab.BringToForegroundAsync(batchWin.Hwnd, ct).ConfigureAwait(false);
                    await jab.ClickNodeCenterAsync(stamps[stampIdx], ct).ConfigureAwait(false);
                    await Task.Delay(200, ct).ConfigureAwait(false);
                }
            }

            // Position (XY or GRID)
            await ConfigurePositionAsync(jab, batchWin, payload.Signature.Position, ct).ConfigureAwait(false);
        }

        // Identify Nivel de firma & Motivo combo boxes structurally (by their items, with relative Y fallback)
        var (levelCombo, reasonCombo) = await IdentifyBatchComboBoxesAsync(jab, batchWin, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(payload.Signature.Level) && levelCombo is not null)
        {
            await SelectComboItemAsync(jab, batchWin, levelCombo.Value, payload.Signature.Level, ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(payload.Signature.Reason) && reasonCombo is not null)
        {
            await SelectComboItemAsync(jab, batchWin, reasonCombo.Value, payload.Signature.Reason, ct).ConfigureAwait(false);
        }
    }

    private static async Task<(JabNode? LevelCombo, JabNode? ReasonCombo)> IdentifyBatchComboBoxesAsync(
        JabSession jab,
        JavaWindow batchWin,
        CancellationToken ct)
    {
        var combos = (await jab.FindAllNodesAsync(batchWin, n =>
            n.Info.role_en_US == "combo box" && n.Info.width > 0 && n.Info.height > 0, ct).ConfigureAwait(false))
            .OrderBy(c => c.Info.y)
            .ToList();

        JabNode? levelCombo = null;
        JabNode? reasonCombo = null;

        foreach (var combo in combos)
        {
            var items = await jab.FindChildNodesAsync(combo, n =>
                n.Info.role_en_US == "label" && !string.IsNullOrWhiteSpace(n.Info.name), ct).ConfigureAwait(false);

            if (items.Any(i => i.Info.name.StartsWith("PAdES", StringComparison.OrdinalIgnoreCase)))
                levelCombo = combo;
            else if (items.Any(i => i.Info.name.Contains("autor", StringComparison.OrdinalIgnoreCase) ||
                                    i.Info.name.Contains("conformidad", StringComparison.OrdinalIgnoreCase) ||
                                    i.Info.name.Contains("Doy fe", StringComparison.OrdinalIgnoreCase)))
                reasonCombo = combo;
        }

        // Fallback to relative vertical order (upper combo = Nivel de firma, lower combo = Motivo)
        if (levelCombo is null && combos.Count >= 1)
            levelCombo = combos[0];
        if (reasonCombo is null && combos.Count >= 2)
            reasonCombo = combos[^1];

        return (levelCombo, reasonCombo);
    }

    private async Task ConfigurePositionAsync(JabSession jab, JavaWindow batchWin, PositionOptions pos, CancellationToken ct)
    {
        var posBtn = await jab.FindNodeAsync(batchWin, n =>
            n.Info.role_en_US == "push button" && n.Info.description.Contains("posición", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);
        if (posBtn is null) return;

        await jab.BringToForegroundAsync(batchWin.Hwnd, ct).ConfigureAwait(false);
        await Task.Delay(100, ct).ConfigureAwait(false);
        await jab.ClickNodeCenterAsync(posBtn.Value, ct).ConfigureAwait(false);
        await Task.Delay(400, ct).ConfigureAwait(false);

        if (pos.Mode.Equals("XY", StringComparison.OrdinalIgnoreCase) && pos.X is int x && pos.Y is int y)
        {
            var xyItem = await jab.FindNodeIncludingPopupsAsync(batchWin, n =>
                n.Info.role_en_US == "menu item" &&
                n.Info.width > 0 &&
                n.Info.name.Contains("X / Y", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);
            if (xyItem is null) return;

            await jab.ClickNodeCenterAsync(xyItem.Value, ct).ConfigureAwait(false);
            var xHwnd = await FillCoordinatePromptAsync(jab, x.ToString(), "coordenada X", IntPtr.Zero, ct).ConfigureAwait(false);
            await FillCoordinatePromptAsync(jab, y.ToString(), "coordenada Y", xHwnd, ct).ConfigureAwait(false);
        }
        else if (pos.GridIndex is int gridIdx and >= 0 and <= 14)
        {
            var radios = await jab.FindAllNodesIncludingPopupsAsync(batchWin, n =>
                n.Info.role_en_US == "radio button" && n.Info.width > 0 && n.Info.height > 0, ct).ConfigureAwait(false);
            if (gridIdx < radios.Count)
            {
                await jab.ClickNodeCenterAsync(radios[gridIdx], ct).ConfigureAwait(false);
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<IntPtr> FillCoordinatePromptAsync(
        JabSession jab,
        string value,
        string expectedPromptHint,
        IntPtr excludeHwnd,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        JavaWindow? promptWin = null;
        while (sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            ct.ThrowIfCancellationRequested();
            var candidates = await jab.FindAllJavaWindowsAsync(
                (t, cls) => cls.Contains("SunAwtDialog", StringComparison.Ordinal) &&
                            t.Equals("ReFirma PDF", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);

            foreach (var c in candidates)
            {
                if (excludeHwnd != IntPtr.Zero && c.Hwnd == excludeHwnd)
                    continue;
                promptWin = c;
                break;
            }

            if (promptWin is not null)
                break;

            await Task.Delay(200, ct).ConfigureAwait(false);
        }

        if (promptWin is null)
            throw new InvalidOperationException($"No apareció el modal de {expectedPromptHint}.");

        await Task.Delay(250, ct).ConfigureAwait(false);
        await jab.BringToForegroundAsync(promptWin.Value.Hwnd, ct).ConfigureAwait(false);
        await Task.Delay(100, ct).ConfigureAwait(false);

        var input = await jab.FindNodeAsync(promptWin.Value, n => n.Info.role_en_US == "text", ct).ConfigureAwait(false);
        var okBtn = await jab.FindNodeAsync(promptWin.Value, n =>
            n.Info.role_en_US == "push button" && n.Info.name.Equals("Aceptar", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);

        if (input is null || okBtn is null)
            throw new InvalidOperationException($"Controles del modal de {expectedPromptHint} no encontrados.");

        bool setOk = await jab.SetTextContentsAsync(input.Value, value, ct).ConfigureAwait(false);
        await Task.Delay(120, ct).ConfigureAwait(false);

        string readBack = (await jab.GetNodeTextAsync(input.Value, ct).ConfigureAwait(false)).Trim();
        if (!setOk || !string.Equals(readBack, value, StringComparison.Ordinal))
        {
            await jab.ClickNodeCenterAsync(input.Value, ct).ConfigureAwait(false);
            await Task.Delay(80, ct).ConfigureAwait(false);
            await jab.SendKeysToFocusedAsync("^a{BACKSPACE}", ct).ConfigureAwait(false);
            await Task.Delay(60, ct).ConfigureAwait(false);
            await jab.SendUnicodeTextAsync(value, 25, ct).ConfigureAwait(false);
            await Task.Delay(120, ct).ConfigureAwait(false);
        }

        await jab.ClickNodeCenterAsync(okBtn.Value, ct).ConfigureAwait(false);
        await jab.WaitForWindowClosedAsync(promptWin.Value.Hwnd, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        await Task.Delay(200, ct).ConfigureAwait(false);
        return promptWin.Value.Hwnd;
    }

    private static async Task EnsureCheckBoxStateAsync(JabSession jab, JavaWindow win, string nameContains, bool desiredChecked, CancellationToken ct)
    {
        var cb = await jab.FindNodeAsync(win, n =>
            n.Info.role_en_US == "check box" && n.Info.name.Contains(nameContains, StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);
        if (cb is null) return;

        bool isChecked = cb.Value.Info.states_en_US.Contains("checked", StringComparison.OrdinalIgnoreCase);
        if (isChecked != desiredChecked)
        {
            await jab.BringToForegroundAsync(win.Hwnd, ct).ConfigureAwait(false);
            await jab.ClickNodeCenterAsync(cb.Value, ct).ConfigureAwait(false);
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
    }

    private async Task SelectComboItemAsync(
        JabSession jab,
        JavaWindow win,
        JabNode combo,
        string itemText,
        CancellationToken ct)
    {
        if (!combo.Info.states_en_US.Contains("enabled", StringComparison.OrdinalIgnoreCase))
            return;

        var items = (await jab.FindChildNodesAsync(combo, n =>
            n.Info.role_en_US == "label" && !string.IsNullOrWhiteSpace(n.Info.name), ct).ConfigureAwait(false))
            .OrderBy(i => i.Info.indexInParent)
            .ToList();

        string targetNorm = JabSession.NormalizeForMatch(itemText);
        int targetIndex = items.FindIndex(i =>
            i.Info.name.Equals(itemText, StringComparison.OrdinalIgnoreCase) ||
            i.Info.name.Contains(itemText, StringComparison.OrdinalIgnoreCase) ||
            JabSession.NormalizeForMatch(i.Info.name).Equals(targetNorm, StringComparison.Ordinal) ||
            JabSession.NormalizeForMatch(i.Info.name).Contains(targetNorm, StringComparison.Ordinal));

        if (targetIndex < 0)
        {
            _logger?.LogWarning("No se encontró la opción '{Item}' en el combo box de ReFirma.", itemText);
            return;
        }

        // Skip if already selected
        if (items[targetIndex].Info.states_en_US.Contains("selected", StringComparison.OrdinalIgnoreCase))
            return;

        string exactName = items[targetIndex].Info.name;

        await jab.BringToForegroundAsync(win.Hwnd, ct).ConfigureAwait(false);
        await Task.Delay(100, ct).ConfigureAwait(false);

        // Method 1: Toggle popup and click visible option (searching both batchWin and heavyweight SunAwtWindow popups)
        await jab.DoAccessibleActionAsync(combo, "togglePopup", ct).ConfigureAwait(false);
        await Task.Delay(300, ct).ConfigureAwait(false);

        var visibleOption = await jab.FindNodeIncludingPopupsAsync(win, n =>
            n.Info.role_en_US == "label" &&
            n.Info.width > 0 &&
            n.Info.height > 0 &&
            n.Info.name.Equals(exactName, StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);

        if (visibleOption is not null)
        {
            await jab.ClickNodeCenterAsync(visibleOption.Value, ct).ConfigureAwait(false);
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        else
        {
            // Close popup before deterministic keyboard fallback
            await jab.DoAccessibleActionAsync(combo, "togglePopup", ct).ConfigureAwait(false);
            await Task.Delay(150, ct).ConfigureAwait(false);
        }

        // Verify selection; if popup click didn't stick (e.g. transient JList cell with rect -1), use deterministic keyboard selection
        var verifyItems = (await jab.FindChildNodesAsync(combo, n =>
            n.Info.role_en_US == "label" && !string.IsNullOrWhiteSpace(n.Info.name), ct).ConfigureAwait(false))
            .OrderBy(i => i.Info.indexInParent)
            .ToList();

        if (targetIndex < verifyItems.Count &&
            verifyItems[targetIndex].Info.states_en_US.Contains("selected", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _logger?.LogInformation("Aplicando selección por teclado para '{Item}' (índice {Index}).", exactName, targetIndex);
        await jab.BringToForegroundAsync(win.Hwnd, ct).ConfigureAwait(false);
        await jab.ClickNodeCenterAsync(combo, ct).ConfigureAwait(false);
        await Task.Delay(200, ct).ConfigureAwait(false);
        await jab.SendKeysToFocusedAsync("{HOME}", ct).ConfigureAwait(false);
        await Task.Delay(80, ct).ConfigureAwait(false);
        for (int i = 0; i < targetIndex; i++)
        {
            await jab.SendKeysToFocusedAsync("{DOWN}", ct).ConfigureAwait(false);
            await Task.Delay(60, ct).ConfigureAwait(false);
        }
        await jab.SendKeysToFocusedAsync("{ENTER}", ct).ConfigureAwait(false);
        await Task.Delay(250, ct).ConfigureAwait(false);
    }

    private static async Task<string?> ReadBatchErrorLabelAsync(JabSession jab, JavaWindow batchWin, CancellationToken ct)
    {
        var labels = await jab.FindAllNodesAsync(batchWin, n =>
            n.Info.role_en_US == "label" &&
            n.Info.width > 200 &&
            !string.IsNullOrWhiteSpace(n.Info.name), ct).ConfigureAwait(false);

        foreach (var lbl in labels)
        {
            string txt = lbl.Info.name.Trim();
            if (txt.Contains("Certificado", StringComparison.OrdinalIgnoreCase) && txt.EndsWith(':'))
                continue;
            if (txt.Contains("expir", StringComparison.OrdinalIgnoreCase) ||
                txt.Contains("No Repudio", StringComparison.OrdinalIgnoreCase) ||
                txt.Contains("no puede ser utilizado", StringComparison.OrdinalIgnoreCase) ||
                txt.Contains("no existe", StringComparison.OrdinalIgnoreCase) ||
                txt.Contains("subdirectorio", StringComparison.OrdinalIgnoreCase) ||
                txt.Contains("mismo directorio", StringComparison.OrdinalIgnoreCase) ||
                txt.Contains("no seleccionado", StringComparison.OrdinalIgnoreCase))
            {
                return txt;
            }
        }
        return null;
    }

    private static async Task<string> ReadDialogTextAsync(JabSession jab, JavaWindow win, CancellationToken ct)
    {
        var nodes = await jab.FindAllNodesAsync(win, n =>
            (n.Info.role_en_US is "label" or "text") && !string.IsNullOrWhiteSpace(n.Info.name), ct).ConfigureAwait(false);
        return string.Join(" ", nodes.Select(n => n.Info.name.Trim()).Distinct());
    }

    private static async Task TryDismissModalAsync(JabSession jab, JavaWindow win, CancellationToken ct)
    {
        await jab.BringToForegroundAsync(win.Hwnd, ct).ConfigureAwait(false);
        await Task.Delay(100, ct).ConfigureAwait(false);
        bool clicked =
            await TryClickButtonAsync(jab, win, "Aceptar", ct).ConfigureAwait(false) ||
            await TryClickButtonAsync(jab, win, "OK", ct).ConfigureAwait(false) ||
            await TryClickButtonAsync(jab, win, "Cerrar", ct).ConfigureAwait(false) ||
            await TryClickButtonAsync(jab, win, "Cancelar", ct).ConfigureAwait(false);
        if (clicked)
            await Task.Delay(250, ct).ConfigureAwait(false);
    }

    private static async Task<bool> TryClickButtonAsync(JabSession jab, JavaWindow win, string buttonName, CancellationToken ct)
    {
        var btn = await jab.FindNodeAsync(win, n =>
            n.Info.role_en_US == "push button" &&
            n.Info.states_en_US.Contains("enabled", StringComparison.OrdinalIgnoreCase) &&
            n.Info.name.Equals(buttonName, StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);
        if (btn is null)
            return false;

        await jab.BringToForegroundAsync(win.Hwnd, ct).ConfigureAwait(false);
        await Task.Delay(80, ct).ConfigureAwait(false);
        if (btn.Value.Info.width > 0 && btn.Value.Info.height > 0)
            await jab.ClickNodeCenterAsync(btn.Value, ct).ConfigureAwait(false);
        else
            await jab.DoAccessibleActionAsync(btn.Value, "hacer clic", ct).ConfigureAwait(false);
        return true;
    }

    private static async Task<SignExecutionResult> ExecuteMockAsync(SignJobContext context, CancellationToken ct)
    {
        context.ReportProgress(SignJobStatus.LAUNCHING_APP, "Iniciando ReFirma PDF (simulación)...");
        await Task.Delay(120, ct).ConfigureAwait(false);

        context.ReportProgress(SignJobStatus.CONFIGURING_BATCH, "Configurando parámetros de firma en lote (simulación)...");
        await Task.Delay(120, ct).ConfigureAwait(false);

        context.ReportProgress(SignJobStatus.AWAITING_DECLARATION, "Aceptando declaración legal (simulación)...");
        await Task.Delay(80, ct).ConfigureAwait(false);

        context.ReportProgress(SignJobStatus.WAITING_USER_PIN, "Esperando ingreso manual de PIN (simulación)...");
        await Task.Delay(120, ct).ConfigureAwait(false);

        context.ReportProgress(SignJobStatus.SIGNING_IN_PROGRESS, "Generando documentos firmados (simulación)...");
        int signedCount = 0;
        foreach (var inFile in context.InputPdfFiles)
        {
            ct.ThrowIfCancellationRequested();
            string dest = Path.Combine(context.OutputDirectory, Path.GetFileName(inFile));
            File.Copy(inFile, dest, overwrite: true);
            signedCount++;
            context.ReportSignedProgress?.Invoke(signedCount);
        }

        return new SignExecutionResult(Success: true);
    }

    internal static bool IsReFirmaJreExecutablePath(string? processExecutablePath, string jreBinPath)
    {
        if (string.IsNullOrWhiteSpace(processExecutablePath) || string.IsNullOrWhiteSpace(jreBinPath))
            return false;

        string normalizedDir = Path.GetFullPath(jreBinPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string normalizedExe = Path.GetFullPath(processExecutablePath);
        return normalizedExe.StartsWith(normalizedDir, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<int> ForceCloseReFirmaAsync(
        JabSession jab,
        string reason = "fallo/cancelación",
        CancellationToken ct = default)
    {
        int closedCount = 0;
        var pids = new HashSet<int>();

        try
        {
            var windowPids = await jab.GetReFirmaPidsAsync(ct).ConfigureAwait(false);
            foreach (uint pid in windowPids)
                pids.Add((int)pid);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Error enumerando ventanas de ReFirma PDF para cierre ({Reason}).", reason);
        }

        // Also detect ReFirma processes running from AppRENIEC's private JRE (catches launcher,
        // minimized, hidden, or frozen instances without affecting unrelated Java apps).
        foreach (string procName in new[] { "java", "javaw" })
        {
            foreach (var proc in Process.GetProcessesByName(procName))
            {
                try
                {
                    if (IsReFirmaJreExecutablePath(proc.MainModule?.FileName, _jreBinPath))
                        pids.Add(proc.Id);
                }
                catch
                {
                    // Access denied or process already exited
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }

        foreach (int pid in pids)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited)
                    continue;

                _logger?.LogInformation("Cerrando ReFirma PDF (PID {Pid}) por {Reason}.", pid, reason);
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(5000);
                closedCount++;
            }
            catch (ArgumentException)
            {
                // Process already exited
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "No se pudo cerrar el proceso ReFirma PDF (PID {Pid}).", pid);
            }
        }

        if (closedCount > 0)
        {
            try
            {
                await jab.WaitForWindowToDisappearAsync(
                    t => t.Contains("ReFirma PDF", StringComparison.OrdinalIgnoreCase),
                    TimeSpan.FromSeconds(3),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Ignore cleanup wait errors
            }
        }

        return closedCount;
    }

    public void Dispose()
    {
        if (_staDispatcher.IsValueCreated)
            _staDispatcher.Value.Dispose();
    }
}
