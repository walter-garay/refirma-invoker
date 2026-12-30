using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SignerBridge.Core.Abstractions;
using SignerBridge.Core.Certificates;
using SignerBridge.Core.Configuration;
using SignerBridge.Core.Jobs;
using SignerBridge.Core.Models;
using SignerBridge.Core.Storage;
using SignerBridge.Host.SystemIntegration;
using SignerBridge.Host.Updates;

namespace SignerBridge.Host.Api;

public static class SignerApiEndpoints
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static void MapSignerApi(this WebApplication app)
    {
        var v1 = app.MapGroup("/v1");

        v1.MapGet("/health", async (JobManager jobs, CancellationToken ct) =>
        {
            var providerInfos = new List<ProviderInfo>();
            foreach (var p in jobs.GetProviders())
            {
                var avail = await p.CheckAvailabilityAsync(ct);
                providerInfos.Add(new ProviderInfo(p.ProviderId, p.DisplayName, avail.Available, avail.Detail));
            }

            string version = AppVersionInfo.GetVersion(typeof(SignerApiEndpoints).Assembly);
            IReadOnlyList<string> capabilities = ["streaming-sessions", "live-signed-count", "cancel"];
            return Results.Ok(new HealthResponse("SignerBridge", version, jobs.IsBusy, jobs.ActiveJobId, providerInfos, capabilities));
        });

        v1.MapGet("/certificates", async (
            HttpRequest req,
            ICertificateDiscoveryService certDiscovery,
            JobManager jobs,
            CancellationToken ct) =>
        {
            string source = (req.Query["source"].FirstOrDefault() ?? "windows").Trim().ToLowerInvariant();
            if (source is not ("windows" or "refirma"))
            {
                return Results.BadRequest(new
                {
                    error = "INVALID_SOURCE",
                    detail = $"Origen de certificados no soportado: '{source}'. Use 'windows' o 'refirma'."
                });
            }

            if (source == "windows")
            {
                var certs = certDiscovery.DiscoverFromWindowsStore();
                return Results.Ok(new CertificateDiscoveryResponse("windows", certs));
            }

            if (jobs.IsUpdating)
            {
                return Results.Json(
                    new { error = "UPDATING", detail = "El agente se está actualizando a una nueva versión. Reintente en unos segundos." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            string providerId = (req.Query["provider"].FirstOrDefault() ?? "refirma-pdf").Trim();
            if (!jobs.TryGetProvider(providerId, out var provider) || provider is not IProviderCertificateScanner scanner)
            {
                return Results.Json(
                    new { error = "PROVIDER_UNSUPPORTED", detail = $"El proveedor '{providerId}' no soporta detección directa." },
                    statusCode: StatusCodes.Status501NotImplemented);
            }

            try
            {
                var (acquired, scanned) = await jobs.TryRunExclusiveOperationAsync(async token =>
                {
                    var fromApp = await scanner.ListCertificatesFromAppAsync(token).ConfigureAwait(false);
                    var windowsCerts = certDiscovery.DiscoverFromWindowsStore();
                    return WindowsCertificateDiscoveryService.EnrichAndSort(fromApp, windowsCerts);
                }, ct).ConfigureAwait(false);

                if (!acquired)
                {
                    return Results.Conflict(new
                    {
                        error = "SIGNER_BUSY",
                        detail = "El agente está ejecutando un trabajo de firma. Espere a que finalice."
                    });
                }

                return Results.Ok(new CertificateDiscoveryResponse("refirma", scanned ?? []));
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(
                    new { error = "APP_NOT_INSTALLED", detail = ex.Message },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        v1.MapGet("/update/status", (IAutoUpdateCoordinator updater) => Results.Ok(updater.Status));

        v1.MapPost("/update/check", async (IAutoUpdateCoordinator updater, CancellationToken ct) =>
        {
            var status = await updater.CheckNowAsync(ct);
            return Results.Ok(status);
        });

        v1.MapPost("/sign/jobs", async (HttpRequest req, JobManager jobs, IArchiveService archiveService, DesktopSessionMonitor sessionMonitor, CancellationToken ct) =>
        {
            if (jobs.IsUpdating)
                return Results.Json(
                    new { error = "UPDATING", detail = "El agente se está actualizando a una nueva versión. Reintente en unos segundos." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            if (sessionMonitor.IsSessionLocked)
                return Results.StatusCode(StatusCodes.Status423Locked);

            if (!req.HasFormContentType)
                return Results.BadRequest(new { error = "INVALID_REQUEST", detail = "Se requiere multipart/form-data." });

            var form = await req.ReadFormAsync(ct);
            var payloadJson = form["payload"].FirstOrDefault();
            SignJobPayload? payload;
            try
            {
                payload = string.IsNullOrWhiteSpace(payloadJson)
                    ? new SignJobPayload()
                    : JsonSerializer.Deserialize<SignJobPayload>(payloadJson, JsonOpts);
            }
            catch (JsonException ex)
            {
                return Results.BadRequest(new { error = "INVALID_PAYLOAD_JSON", detail = ex.Message });
            }

            if (payload is null)
                return Results.BadRequest(new { error = "INVALID_REQUEST", detail = "Payload nulo." });

            if (!jobs.TryGetProvider(payload.Provider, out _))
                return Results.BadRequest(new { error = "UNKNOWN_PROVIDER", detail = $"Proveedor desconocido: {payload.Provider}" });

            string jobId = jobs.CreateJobWorkspace(out string inputDir, out string outputDir);
            try
            {
                var inputPdfs = new List<string>();
                var archiveFile = form.Files.GetFile("archive");
                if (archiveFile is not null)
                {
                    await using var zipStream = archiveFile.OpenReadStream();
                    inputPdfs.AddRange(archiveService.ExtractPdfZipSafely(zipStream, inputDir));
                }
                else
                {
                    foreach (var file in form.Files)
                    {
                        if (!file.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                            continue;

                        await using var pdfStream = file.OpenReadStream();
                        inputPdfs.Add(await archiveService.SavePdfStreamAsync(pdfStream, file.FileName, inputDir, ct));
                    }
                }

                if (inputPdfs.Count == 0)
                {
                    jobs.CleanupJobDirectory(jobId);
                    return Results.BadRequest(new { error = "NO_PDF_FILES", detail = "No se enviaron archivos PDF válidos." });
                }

                var created = jobs.EnqueueJob(jobId, inputDir, outputDir, inputPdfs, payload);
                return Results.Accepted($"/v1/sign/jobs/{jobId}", created);
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
            {
                jobs.CleanupJobDirectory(jobId);
                return Results.BadRequest(new { error = "INVALID_FILES", detail = ex.Message });
            }
            catch
            {
                jobs.CleanupJobDirectory(jobId);
                throw;
            }
        }).DisableAntiforgery();

        v1.MapPost("/sign/sessions", async (HttpRequest req, JobManager jobs, DesktopSessionMonitor sessionMonitor, CancellationToken ct) =>
        {
            if (jobs.IsUpdating)
                return Results.Json(
                    new { error = "UPDATING", detail = "El agente se está actualizando a una nueva versión. Reintente en unos segundos." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            if (sessionMonitor.IsSessionLocked)
                return Results.StatusCode(StatusCodes.Status423Locked);

            SignJobPayload? payload = null;
            if (req.ContentLength is > 0 || req.Headers.TransferEncoding.Count > 0)
            {
                try
                {
                    using var reader = new StreamReader(req.Body, Encoding.UTF8, leaveOpen: true);
                    string body = await reader.ReadToEndAsync(ct);
                    if (!string.IsNullOrWhiteSpace(body))
                        payload = JsonSerializer.Deserialize<SignJobPayload>(body, JsonOpts);
                }
                catch (JsonException ex)
                {
                    return Results.BadRequest(new { error = "INVALID_PAYLOAD_JSON", detail = ex.Message });
                }
            }

            payload ??= new SignJobPayload();
            var result = jobs.CreateStreamingSession(payload);
            if (!result.Success)
                return Results.Json(new { error = result.ErrorCode, detail = result.Detail }, statusCode: result.StatusCode);

            return Results.Created($"/v1/sign/jobs/{result.Job!.JobId}", result.Job);
        });

        v1.MapPost("/sign/sessions/{jobId}/files", async (string jobId, HttpRequest req, JobManager jobs, IArchiveService archiveService, CancellationToken ct) =>
        {
            Stream? uploadStream = null;
            string? fileName = null;
            bool ownsStream = false;

            try
            {
                if (req.HasFormContentType)
                {
                    var form = await req.ReadFormAsync(ct);
                    var formFile = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
                    if (formFile is null)
                        return Results.BadRequest(new { error = "NO_PDF_FILES", detail = "No se adjuntó ningún archivo PDF." });

                    fileName = form["fileName"].FirstOrDefault();
                    if (string.IsNullOrWhiteSpace(fileName))
                        fileName = formFile.FileName;

                    uploadStream = formFile.OpenReadStream();
                    ownsStream = true;
                }
                else
                {
                    fileName = req.Query["fileName"].FirstOrDefault() ?? req.Headers["X-File-Name"].FirstOrDefault();
                    uploadStream = req.Body;
                }

                if (string.IsNullOrWhiteSpace(fileName) || !fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                    return Results.BadRequest(new { error = "INVALID_FILES", detail = "El archivo debe tener extensión .pdf." });

                var addResult = await jobs.AddFileToSessionAsync(
                    jobId,
                    (targetDir, token) => archiveService.SavePdfStreamAsync(uploadStream, fileName, targetDir, token),
                    ct);

                if (!addResult.Success)
                    return Results.Json(new { error = addResult.ErrorCode, detail = addResult.Detail }, statusCode: addResult.StatusCode);

                return Results.Ok(addResult.Response);
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
            {
                return Results.BadRequest(new { error = "INVALID_FILES", detail = ex.Message });
            }
            finally
            {
                if (ownsStream && uploadStream is not null)
                    await uploadStream.DisposeAsync();
            }
        }).DisableAntiforgery();

        v1.MapPost("/sign/sessions/{jobId}/start", async (string jobId, HttpRequest req, JobManager jobs, DesktopSessionMonitor sessionMonitor, CancellationToken ct) =>
        {
            if (sessionMonitor.IsSessionLocked)
                return Results.StatusCode(StatusCodes.Status423Locked);

            SignJobPayload? overridePayload = null;
            if (req.ContentLength is > 0 || req.Headers.TransferEncoding.Count > 0)
            {
                try
                {
                    using var reader = new StreamReader(req.Body, Encoding.UTF8, leaveOpen: true);
                    string body = await reader.ReadToEndAsync(ct);
                    if (!string.IsNullOrWhiteSpace(body))
                        overridePayload = JsonSerializer.Deserialize<SignJobPayload>(body, JsonOpts);
                }
                catch (JsonException ex)
                {
                    return Results.BadRequest(new { error = "INVALID_PAYLOAD_JSON", detail = ex.Message });
                }
            }

            var startResult = jobs.StartStreamingSession(jobId, overridePayload);
            if (!startResult.Success)
                return Results.Json(new { error = startResult.ErrorCode, detail = startResult.Detail }, statusCode: startResult.StatusCode);

            return Results.Accepted($"/v1/sign/jobs/{jobId}", startResult.Job);
        });

        v1.MapGet("/sign/jobs/{jobId}/files", (string jobId, JobManager jobs) =>
        {
            var filesResult = jobs.GetSignedFiles(jobId);
            if (!filesResult.Success)
                return Results.Json(new { error = filesResult.ErrorCode, detail = filesResult.Detail }, statusCode: filesResult.StatusCode);

            return Results.Ok(filesResult.Response);
        });

        v1.MapGet("/sign/jobs/{jobId}/files/{fileName}", async (string jobId, string fileName, JobManager jobs, CancellationToken ct) =>
        {
            var pathResult = jobs.TryResolveSignedFilePath(jobId, fileName);
            if (!pathResult.Success)
                return Results.Json(new { error = pathResult.ErrorCode, detail = pathResult.Detail }, statusCode: pathResult.StatusCode);

            byte[] pdfBytes = await File.ReadAllBytesAsync(pathResult.FullPath!, ct);
            return Results.File(pdfBytes, "application/pdf", pathResult.SafeFileName);
        });

        v1.MapPost("/sign/jobs/{jobId}/cancel", async (string jobId, JobManager jobs, CancellationToken ct) =>
        {
            var cancelled = await jobs.CancelJobAsync(jobId, ct);
            return cancelled is null
                ? Results.NotFound(new { error = "JOB_NOT_FOUND" })
                : Results.Ok(cancelled);
        });

        v1.MapGet("/sign/jobs/{jobId}", (string jobId, JobManager jobs) =>
        {
            var job = jobs.GetJob(jobId);
            return job is null ? Results.NotFound(new { error = "JOB_NOT_FOUND" }) : Results.Ok(job);
        });

        v1.MapGet("/sign/jobs/{jobId}/result", async (
            string jobId,
            JobManager jobs,
            IOptions<SignerBridgeOptions> options,
            HttpResponse response,
            CancellationToken ct) =>
        {
            var job = jobs.GetJob(jobId);
            if (job is null)
                return Results.NotFound(new { error = "JOB_NOT_FOUND" });

            if (job.Status != SignJobStatus.SUCCEEDED)
                return Results.Conflict(new { error = "JOB_NOT_COMPLETED", status = job.Status, detail = job.ErrorDetail ?? job.Message });

            var zipPath = await jobs.GetOrBuildResultZipAsync(jobId, ct);
            if (zipPath is null)
                return Results.NotFound(new { error = "RESULT_NOT_AVAILABLE" });

            byte[] zipBytes = await File.ReadAllBytesAsync(zipPath, ct);
            jobs.MarkResultDownloaded(jobId);
            if (options.Value.CleanupAfterResultDownload)
                jobs.DeleteJob(jobId);

            return Results.File(zipBytes, "application/zip", $"signed-{jobId}.zip");
        });

        v1.MapDelete("/sign/jobs/{jobId}", (string jobId, JobManager jobs) =>
        {
            return jobs.DeleteJob(jobId) ? Results.NoContent() : Results.NotFound(new { error = "JOB_NOT_FOUND" });
        });

        v1.Map("/sign/jobs/{jobId}/events", async (HttpContext ctx, string jobId, JobManager jobs) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            if (jobs.GetJob(jobId) is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await foreach (var ev in jobs.SubscribeEventsAsync(jobId, ctx.RequestAborted))
            {
                var json = JsonSerializer.Serialize(ev);
                var bytes = Encoding.UTF8.GetBytes(json);
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ctx.RequestAborted);
            }

            if (ws.State == WebSocketState.Open)
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
        });
    }
}
