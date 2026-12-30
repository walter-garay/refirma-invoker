using System.Diagnostics;
using SignerBridge.Core.Abstractions;
using SignerBridge.Core.Models;
using SignerBridge.Providers.ReFirmaPdf.Jab;

namespace SignerBridge.Providers.ReFirmaPdf.Monitoring;

/// <summary>
/// Hybrid UI + Log monitor that waits for manual PIN entry (Java DNIe or native Windows/token prompt,
/// or direct signing for soft certificates) and detects completion, cancellation, cryptographic errors, or timeouts.
/// </summary>
internal static class PinAndResultMonitor
{
    public static async Task<SignExecutionResult> WaitForPinAndCompletionAsync(
        JabSession jab,
        RefirmaLogWatcher logWatcher,
        SignJobContext context,
        CancellationToken ct,
        bool pinDialogDetected = true)
    {
        int expectedCount = context.InputPdfFiles.Count;
        var pinTimeout = TimeSpan.FromSeconds(context.Payload.Timeouts.UserPinSec);
        var signingTimeout = TimeSpan.FromSeconds(context.Payload.Timeouts.SigningSec);

        bool pinDialogClosed = !pinDialogDetected;
        bool signingActivitySeen = !pinDialogDetected;
        var phaseWatch = Stopwatch.StartNew();
        var progressTracker = new SigningProgressTracker();

        if (!pinDialogDetected)
        {
            progressTracker.ResetActivity();
            context.ReportProgress(SignJobStatus.SIGNING_IN_PROGRESS, "Firmando documentos en lote...");
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            // 1. Check log lines appended since job start
            var newLines = logWatcher.ReadNewLines();
            if (RefirmaLogWatcher.HasBatchSigningActivity(newLines))
                signingActivitySeen = true;

            var logFinding = RefirmaLogWatcher.InspectLines(newLines);
            if (logFinding.HasTerminalFinding)
            {
                await DismissAnyAlertModalAsync(jab, ct).ConfigureAwait(false);
                return new SignExecutionResult(
                    Success: false,
                    ErrorCode: logFinding.ErrorCode,
                    ErrorDetail: logFinding.Detail,
                    Cancelled: logFinding.Cancelled);
            }

            // 2. Ensure ReFirma PDF is still alive
            var anyReFirma = await jab.FindJavaWindowAsync(
                t => t.Contains("ReFirma PDF", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);
            if (anyReFirma is null)
            {
                return new SignExecutionResult(
                    Success: false,
                    ErrorCode: SignErrorCode.USER_CANCELLED_PIN,
                    ErrorDetail: "ReFirma PDF fue cerrado antes de completar la firma.",
                    Cancelled: true);
            }

            // 3. Track PIN dialog state (Java DNIe/PIN or native Windows/token PIN)
            var javaPinWin = await jab.FindJavaWindowAsync(
                (t, cls) => cls.Contains("SunAwtDialog", StringComparison.Ordinal) &&
                            (t.Contains("DNIe", StringComparison.OrdinalIgnoreCase) || t.Contains("PIN", StringComparison.OrdinalIgnoreCase)), ct)
                .ConfigureAwait(false);
            var nativePinWin = javaPinWin is null
                ? await jab.FindNativePinWindowAsync(ct).ConfigureAwait(false)
                : null;

            bool anyPinOpen = javaPinWin is not null || nativePinWin is not null;

            if (!pinDialogClosed)
            {
                if (!anyPinOpen)
                {
                    pinDialogClosed = true;
                    phaseWatch.Restart();
                    progressTracker.ResetActivity();
                    context.ReportProgress(SignJobStatus.SIGNING_IN_PROGRESS, "PIN procesado; firmando documentos en lote...");
                }
                else if (phaseWatch.Elapsed > pinTimeout)
                {
                    if (javaPinWin is not null)
                        await TryCancelPinDialogAsync(jab, javaPinWin.Value, ct).ConfigureAwait(false);
                    return new SignExecutionResult(
                        Success: false,
                        ErrorCode: SignErrorCode.TIMEOUT,
                        ErrorDetail: "Tiempo de espera agotado esperando el ingreso manual del PIN.",
                        TimedOut: true);
                }
            }
            else
            {
                // If a native/Java PIN dialog reappears (e.g., per-document or retry), reset wait state
                if (anyPinOpen)
                {
                    pinDialogClosed = false;
                    phaseWatch.Restart();
                    progressTracker.ResetActivity();
                    context.ReportProgress(SignJobStatus.WAITING_USER_PIN, "Esperando que el usuario ingrese el PIN de Firma en ReFirma PDF...");
                    await Task.Delay(400, ct).ConfigureAwait(false);
                    continue;
                }

                int readyCount = CountReadyOutputPdfs(context.OutputDirectory);
                if (progressTracker.TryAdvance(readyCount, context.ReportSignedProgress))
                {
                    signingActivitySeen = true;
                    phaseWatch.Restart();
                }

                // 4a. Check SigningBatchProgressDialog ("ReFirma PDF - Firma en lote")
                var progressWin = await jab.FindJavaWindowAsync(
                    (t, cls) => cls.Contains("SunAwtDialog", StringComparison.Ordinal) &&
                                (t.Contains("Firma en lote", StringComparison.OrdinalIgnoreCase) ||
                                 t.Contains("Firma digital en lote", StringComparison.OrdinalIgnoreCase)) &&
                                !t.Contains("Parámetros", StringComparison.OrdinalIgnoreCase) &&
                                !t.Contains("Declaración", StringComparison.OrdinalIgnoreCase), ct)
                    .ConfigureAwait(false);

                if (progressWin is not null)
                {
                    signingActivitySeen = true;
                    string progressText = await ReadDialogLabelsAsync(jab, progressWin.Value, ct).ConfigureAwait(false);
                    var finalizarBtn = await jab.FindNodeAsync(progressWin.Value, n =>
                        n.Info.role_en_US == "push button" &&
                        n.Info.name.Equals("Finalizar", StringComparison.OrdinalIgnoreCase) &&
                        n.Info.states_en_US.Contains("enabled", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);

                    bool batchFinishedUi =
                        progressText.Contains("finalizado", StringComparison.OrdinalIgnoreCase) ||
                        progressText.Contains("ver el reporte", StringComparison.OrdinalIgnoreCase);

                    if (batchFinishedUi && finalizarBtn is not null)
                    {
                        await jab.BringToForegroundAsync(progressWin.Value.Hwnd, ct).ConfigureAwait(false);
                        await Task.Delay(120, ct).ConfigureAwait(false);
                        await jab.ClickNodeCenterAsync(finalizarBtn.Value, ct).ConfigureAwait(false);
                        await Task.Delay(400, ct).ConfigureAwait(false);
                    }
                    else if (LooksLikeErrorDialog(progressText) && finalizarBtn is not null && !AreAllOutputPdfsReady(context.OutputDirectory, expectedCount))
                    {
                        await jab.BringToForegroundAsync(progressWin.Value.Hwnd, ct).ConfigureAwait(false);
                        await jab.ClickNodeCenterAsync(finalizarBtn.Value, ct).ConfigureAwait(false);
                        var errCode = ClassifyUiError(progressText);
                        return new SignExecutionResult(
                            Success: false,
                            ErrorCode: errCode,
                            ErrorDetail: progressText,
                            Cancelled: errCode == SignErrorCode.USER_CANCELLED_PIN);
                    }
                }

                // 4b. Check for alert / error modal ("ReFirma PDF", "Error", "Advertencia")
                var alertWin = await jab.FindJavaWindowAsync(
                    (t, cls) => cls.Contains("SunAwtDialog", StringComparison.Ordinal) &&
                                (t.Equals("ReFirma PDF", StringComparison.OrdinalIgnoreCase) ||
                                 t.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
                                 t.Contains("Advertencia", StringComparison.OrdinalIgnoreCase)), ct)
                    .ConfigureAwait(false);

                if (alertWin is not null)
                {
                    string dialogText = await ReadDialogLabelsAsync(jab, alertWin.Value, ct).ConfigureAwait(false);
                    await DismissDialogAsync(jab, alertWin.Value, ct).ConfigureAwait(false);

                    if (LooksLikeErrorDialog(dialogText) || !AreAllOutputPdfsReady(context.OutputDirectory, expectedCount))
                    {
                        var errCode = ClassifyUiError(dialogText);
                        return new SignExecutionResult(
                            Success: false,
                            ErrorCode: errCode,
                            ErrorDetail: string.IsNullOrWhiteSpace(dialogText)
                                ? "La operación de firma fue cancelada o no generó los PDFs firmados."
                                : dialogText,
                            Cancelled: errCode == SignErrorCode.USER_CANCELLED_PIN);
                    }
                }

                // 4c. Check physical output PDFs (excluding ReFirma's reporteFirma-*.pdf)
                if (readyCount >= expectedCount || AreAllOutputPdfsReady(context.OutputDirectory, expectedCount))
                {
                    // Close batch progress dialog cleanly if still open
                    await DismissBatchProgressIfFinishedAsync(jab, ct).ConfigureAwait(false);
                    await DismissAnyAlertModalAsync(jab, ct).ConfigureAwait(false);
                    return new SignExecutionResult(Success: true);
                }

                // 4d. If PIN dialog closed, no signing progress/activity started, 0 signed PDFs and >8s elapsed,
                //     user likely cancelled the PIN dialog directly.
                if (!signingActivitySeen &&
                    progressWin is null &&
                    phaseWatch.Elapsed.TotalSeconds > 8 &&
                    !GetSignedPdfFiles(context.OutputDirectory).Any())
                {
                    var batchStillOpen = await jab.FindJavaWindowAsync(
                        (t, cls) => cls.Contains("SunAwtDialog", StringComparison.Ordinal) &&
                                    (t.Contains("Parámetros de firma", StringComparison.OrdinalIgnoreCase) ||
                                     t.Contains("Declaración", StringComparison.OrdinalIgnoreCase)), ct).ConfigureAwait(false);
                    if (batchStillOpen is null)
                    {
                        return new SignExecutionResult(
                            Success: false,
                            ErrorCode: SignErrorCode.USER_CANCELLED_PIN,
                            ErrorDetail: "El usuario canceló o cerró el diálogo de PIN sin generar documentos firmados.",
                            Cancelled: true);
                    }
                }

                if (phaseWatch.Elapsed > signingTimeout)
                {
                    string timeoutDetail = progressTracker.LastSignedCount > 0
                        ? $"Tiempo de espera por inactividad agotado tras firmar {progressTracker.LastSignedCount} de {expectedCount} documento(s)."
                        : "Tiempo de espera agotado esperando la generación de los PDFs firmados.";

                    return new SignExecutionResult(
                        Success: false,
                        ErrorCode: SignErrorCode.TIMEOUT,
                        ErrorDetail: timeoutDetail,
                        TimedOut: true);
                }
            }

            await Task.Delay(400, ct).ConfigureAwait(false);
        }
    }

    public static int CountReadyOutputPdfs(string outputDirectory)
    {
        if (!Directory.Exists(outputDirectory))
            return 0;

        int ready = 0;
        foreach (var file in GetSignedPdfFiles(outputDirectory))
        {
            try
            {
                var fi = new FileInfo(file);
                if (fi.Length == 0)
                    continue;

                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
                ready++;
            }
            catch (IOException)
            {
                // Still being written by ReFirma
            }
            catch (UnauthorizedAccessException)
            {
                // Still locked by ReFirma
            }
        }

        return ready;
    }

    public static bool AreAllOutputPdfsReady(string outputDirectory, int expectedCount)
    {
        if (expectedCount <= 0)
            return Directory.Exists(outputDirectory);

        return CountReadyOutputPdfs(outputDirectory) >= expectedCount;
    }

    internal sealed class SigningProgressTracker
    {
        private long _lastActivityTick;

        public SigningProgressTracker(long? initialTimestamp = null)
        {
            _lastActivityTick = initialTimestamp ?? Stopwatch.GetTimestamp();
        }

        public int LastSignedCount { get; private set; }

        public void ResetActivity(long? timestamp = null)
        {
            _lastActivityTick = timestamp ?? Stopwatch.GetTimestamp();
        }

        public bool TryAdvance(int readyCount, Action<int>? reportSignedProgress, long? timestamp = null)
        {
            if (readyCount <= LastSignedCount)
                return false;

            LastSignedCount = readyCount;
            _lastActivityTick = timestamp ?? Stopwatch.GetTimestamp();
            reportSignedProgress?.Invoke(readyCount);
            return true;
        }

        public TimeSpan GetElapsedSinceLastActivity(long? nowTimestamp = null)
        {
            long now = nowTimestamp ?? Stopwatch.GetTimestamp();
            return Stopwatch.GetElapsedTime(_lastActivityTick, now);
        }
    }

    public static bool IsReFirmaReportPdf(string filePath)
        => Path.GetFileName(filePath).StartsWith("reporteFirma-", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> GetSignedPdfFiles(string outputDirectory)
    {
        if (!Directory.Exists(outputDirectory))
            return [];

        return Directory.EnumerateFiles(outputDirectory, "*.pdf", SearchOption.TopDirectoryOnly)
            .Where(f => !IsReFirmaReportPdf(f));
    }

    private static async Task<string> ReadDialogLabelsAsync(JabSession jab, JavaWindow win, CancellationToken ct)
    {
        var nodes = await jab.FindAllNodesAsync(win, n =>
            (n.Info.role_en_US is "label" or "text") && !string.IsNullOrWhiteSpace(n.Info.name), ct).ConfigureAwait(false);
        return string.Join(" ", nodes.Select(n => n.Info.name.Trim()).Distinct());
    }

    private static async Task DismissBatchProgressIfFinishedAsync(JabSession jab, CancellationToken ct)
    {
        var progressWin = await jab.FindJavaWindowAsync(
            (t, cls) => cls.Contains("SunAwtDialog", StringComparison.Ordinal) &&
                        t.Contains("Firma en lote", StringComparison.OrdinalIgnoreCase) &&
                        !t.Contains("Parámetros", StringComparison.OrdinalIgnoreCase) &&
                        !t.Contains("Declaración", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);
        if (progressWin is null)
            return;

        await DismissDialogAsync(jab, progressWin.Value, ct).ConfigureAwait(false);
    }

    private static async Task DismissAnyAlertModalAsync(JabSession jab, CancellationToken ct)
    {
        var alertWin = await jab.FindJavaWindowAsync(
            (t, cls) => cls.Contains("SunAwtDialog", StringComparison.Ordinal) &&
                        t.Equals("ReFirma PDF", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);
        if (alertWin is not null)
            await DismissDialogAsync(jab, alertWin.Value, ct).ConfigureAwait(false);
    }

    private static async Task DismissDialogAsync(JabSession jab, JavaWindow win, CancellationToken ct)
    {
        var btn = await jab.FindNodeAsync(win, n =>
            n.Info.role_en_US == "push button" &&
            n.Info.states_en_US.Contains("enabled", StringComparison.OrdinalIgnoreCase) &&
            (n.Info.name.Equals("Finalizar", StringComparison.OrdinalIgnoreCase) ||
             n.Info.name.Equals("Aceptar", StringComparison.OrdinalIgnoreCase) ||
             n.Info.name.Equals("Cerrar", StringComparison.OrdinalIgnoreCase) ||
             n.Info.name.Equals("OK", StringComparison.OrdinalIgnoreCase)), ct).ConfigureAwait(false);

        if (btn is not null)
        {
            await jab.BringToForegroundAsync(win.Hwnd, ct).ConfigureAwait(false);
            await Task.Delay(120, ct).ConfigureAwait(false);
            await jab.ClickNodeCenterAsync(btn.Value, ct).ConfigureAwait(false);
            await Task.Delay(300, ct).ConfigureAwait(false);
        }
    }

    private static async Task TryCancelPinDialogAsync(JabSession jab, JavaWindow pinWin, CancellationToken ct)
    {
        var cancelBtn = await jab.FindNodeAsync(pinWin, n =>
            n.Info.role_en_US == "push button" && n.Info.name.Equals("Cancelar", StringComparison.OrdinalIgnoreCase), ct).ConfigureAwait(false);
        if (cancelBtn is not null)
        {
            await jab.BringToForegroundAsync(pinWin.Hwnd, ct).ConfigureAwait(false);
            await Task.Delay(120, ct).ConfigureAwait(false);
            await jab.ClickNodeCenterAsync(cancelBtn.Value, ct).ConfigureAwait(false);
            await Task.Delay(400, ct).ConfigureAwait(false);
            await DismissAnyAlertModalAsync(jab, ct).ConfigureAwait(false);
        }
    }

    private static bool LooksLikeErrorDialog(string text)
        => text.Contains("error", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("incorrecto", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("bloquead", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("no se pudo", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("no fue posible", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("fall", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("cancel", StringComparison.OrdinalIgnoreCase);

    private static SignErrorCode ClassifyUiError(string text)
    {
        if (text.Contains("PIN", StringComparison.OrdinalIgnoreCase) || text.Contains("bloquead", StringComparison.OrdinalIgnoreCase))
            return SignErrorCode.INVALID_PIN_OR_LOCKED;
        if (text.Contains("TSL", StringComparison.OrdinalIgnoreCase))
            return SignErrorCode.TSL_VALIDATION_ERROR;
        if (text.Contains("cancel", StringComparison.OrdinalIgnoreCase))
            return SignErrorCode.USER_CANCELLED_PIN;
        return SignErrorCode.UI_AUTOMATION_ERROR;
    }
}
