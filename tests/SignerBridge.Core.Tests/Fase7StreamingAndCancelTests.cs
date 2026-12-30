using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SignerBridge.Core.Abstractions;
using SignerBridge.Core.Configuration;
using SignerBridge.Core.Jobs;
using SignerBridge.Core.Models;
using SignerBridge.Core.Security;
using SignerBridge.Core.Storage;
using SignerBridge.Host;
using SignerBridge.Providers.ReFirmaPdf.Monitoring;
using Xunit;

namespace SignerBridge.Core.Tests;

public sealed class Fase7StreamingAndCancelTests
{
    private static readonly byte[] MinimalPdfBytes = "%PDF-1.4\n%%EOF\n"u8.ToArray();

    [Fact]
    public async Task Health_Reports_Streaming_Capabilities()
    {
        using var factory = new StreamingTestHostFactory(new FakePreWarmStreamingProvider());
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Signer-Token", factory.Token);

        var res = await client.GetAsync("/v1/health");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var health = await res.Content.ReadFromJsonAsync<HealthResponse>();
        Assert.NotNull(health);
        Assert.NotNull(health!.Capabilities);
        Assert.Contains("streaming-sessions", health.Capabilities!);
        Assert.Contains("live-signed-count", health.Capabilities!);
        Assert.Contains("cancel", health.Capabilities!);
    }

    [Fact]
    public async Task StreamingSession_EndToEnd_PreWarm_ConcurrentUploads_LiveProgress_And_IndividualDownloads()
    {
        var provider = new FakePreWarmStreamingProvider();
        using var factory = new StreamingTestHostFactory(provider);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Signer-Token", factory.Token);

        // 1. Create streaming session -> 201 PREPARING + triggers pre-warm
        var createRes = await client.PostAsJsonAsync("/v1/sign/sessions", new SignJobPayload { Provider = provider.ProviderId });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var session = await createRes.Content.ReadFromJsonAsync<SignJobResponse>();
        Assert.NotNull(session);
        Assert.Equal(SignJobStatus.PREPARING, session!.Status);

        await provider.PreWarmInvoked.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 2. Concurrent session creation while busy -> 409 SIGNER_BUSY
        var busyRes = await client.PostAsJsonAsync("/v1/sign/sessions", new SignJobPayload { Provider = provider.ProviderId });
        Assert.Equal(HttpStatusCode.Conflict, busyRes.StatusCode);

        // 3. Upload 3 PDFs concurrently
        var uploadTasks = Enumerable.Range(1, 3).Select(async idx =>
        {
            using var form = new MultipartFormDataContent();
            var content = new ByteArrayContent(MinimalPdfBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form.Add(content, "file", $"contrato-{idx}.pdf");

            var upRes = await client.PostAsync($"/v1/sign/sessions/{session.JobId}/files", form);
            Assert.Equal(HttpStatusCode.OK, upRes.StatusCode);
            return await upRes.Content.ReadFromJsonAsync<SessionFileUploadResponse>();
        });

        var uploaded = await Task.WhenAll(uploadTasks);
        Assert.Equal(3, uploaded.Max(u => u!.InputFilesCount));

        // 4. Start signing -> 202 Accepted
        var startRes = await client.PostAsJsonAsync($"/v1/sign/sessions/{session.JobId}/start", new SignJobPayload { Provider = provider.ProviderId });
        Assert.Equal(HttpStatusCode.Accepted, startRes.StatusCode);

        // Subscribe to events to verify incremental SignedFilesCount
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var jobManager = factory.Services.GetRequiredService<JobManager>();
        var seenCounts = new List<int>();
        await foreach (var ev in jobManager.SubscribeEventsAsync(session.JobId, cts.Token))
        {
            if (ev.SignedFilesCount is int c && c > 0)
                seenCounts.Add(c);
        }

        Assert.Contains(1, seenCounts);
        Assert.Contains(2, seenCounts);
        Assert.Contains(3, seenCounts);

        var finalJob = await client.GetFromJsonAsync<SignJobResponse>($"/v1/sign/jobs/{session.JobId}");
        Assert.NotNull(finalJob);
        Assert.Equal(SignJobStatus.SUCCEEDED, finalJob!.Status);
        Assert.Equal(3, finalJob.SignedFilesCount);

        // 5. List signed files (reporteFirma-*.pdf must be excluded)
        var listRes = await client.GetAsync($"/v1/sign/jobs/{session.JobId}/files");
        Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
        var listBody = await listRes.Content.ReadFromJsonAsync<JobSignedFilesResponse>();
        Assert.NotNull(listBody);
        Assert.Equal(3, listBody!.FilesCount);
        Assert.DoesNotContain(listBody.Files, f => f.FileName.StartsWith("reporteFirma-", StringComparison.OrdinalIgnoreCase));

        // 6. Download each file individually without deleting the job
        foreach (var item in listBody.Files)
        {
            var fileRes = await client.GetAsync($"/v1/sign/jobs/{session.JobId}/files/{Uri.EscapeDataString(item.FileName)}");
            Assert.Equal(HttpStatusCode.OK, fileRes.StatusCode);
            var bytes = await fileRes.Content.ReadAsByteArrayAsync();
            Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(bytes));
        }

        // Path traversal / invalid file rejected
        var badFileRes = await client.GetAsync($"/v1/sign/jobs/{session.JobId}/files/..%2Fsecret.pdf");
        Assert.Equal(HttpStatusCode.BadRequest, badFileRes.StatusCode);

        // Job still exists until DELETE
        var stillThere = await client.GetAsync($"/v1/sign/jobs/{session.JobId}");
        Assert.Equal(HttpStatusCode.OK, stillThere.StatusCode);

        var delRes = await client.DeleteAsync($"/v1/sign/jobs/{session.JobId}");
        Assert.Equal(HttpStatusCode.NoContent, delRes.StatusCode);

        var afterDel = await client.GetAsync($"/v1/sign/jobs/{session.JobId}");
        Assert.Equal(HttpStatusCode.NotFound, afterDel.StatusCode);
    }

    [Fact]
    public async Task Cancel_During_Preparing_Aborts_PreWarm_Releases_Lock_And_Cleans_Up()
    {
        var provider = new FakePreWarmStreamingProvider();
        using var factory = new StreamingTestHostFactory(provider);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Signer-Token", factory.Token);

        var createRes = await client.PostAsJsonAsync("/v1/sign/sessions", new SignJobPayload { Provider = provider.ProviderId });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var session = await createRes.Content.ReadFromJsonAsync<SignJobResponse>();
        Assert.NotNull(session);

        await provider.PreWarmInvoked.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var cancelRes = await client.PostAsync($"/v1/sign/jobs/{session!.JobId}/cancel", content: null);
        Assert.Equal(HttpStatusCode.OK, cancelRes.StatusCode);
        var cancelledJob = await cancelRes.Content.ReadFromJsonAsync<SignJobResponse>();
        Assert.NotNull(cancelledJob);
        Assert.Equal(SignJobStatus.CANCELLED, cancelledJob!.Status);
        Assert.True(provider.AbortPreWarmCalled);

        var jm = factory.Services.GetRequiredService<JobManager>();
        Assert.False(jm.IsBusy);
        Assert.Null(jm.ActiveJobId);
        Assert.False(Directory.Exists(Path.Combine(factory.TempDataDir, "jobs", session.JobId)));

        // Agent must immediately accept a new session after cancellation
        var nextRes = await client.PostAsJsonAsync("/v1/sign/sessions", new SignJobPayload { Provider = provider.ProviderId });
        Assert.Equal(HttpStatusCode.Created, nextRes.StatusCode);
    }

    [Fact]
    public async Task Cancel_During_Execution_Waits_For_Finally_And_Releases_Lock()
    {
        var provider = new FakePreWarmStreamingProvider { BlockExecutionUntilCancelled = true };
        using var factory = new StreamingTestHostFactory(provider);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Signer-Token", factory.Token);

        var createRes = await client.PostAsJsonAsync("/v1/sign/sessions", new SignJobPayload { Provider = provider.ProviderId });
        var session = await createRes.Content.ReadFromJsonAsync<SignJobResponse>();
        Assert.NotNull(session);

        using (var form = new MultipartFormDataContent())
        {
            var content = new ByteArrayContent(MinimalPdfBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form.Add(content, "file", "doc.pdf");
            await client.PostAsync($"/v1/sign/sessions/{session!.JobId}/files", form);
        }

        var startRes = await client.PostAsync($"/v1/sign/sessions/{session.JobId}/start", content: null);
        Assert.Equal(HttpStatusCode.Accepted, startRes.StatusCode);

        await provider.ExecutionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var cancelRes = await client.PostAsync($"/v1/sign/jobs/{session.JobId}/cancel", content: null);
        Assert.Equal(HttpStatusCode.OK, cancelRes.StatusCode);
        var cancelled = await cancelRes.Content.ReadFromJsonAsync<SignJobResponse>();
        Assert.NotNull(cancelled);
        Assert.Equal(SignJobStatus.CANCELLED, cancelled!.Status);
        Assert.True(provider.ExecutionFinallyCompleted);

        var jm = factory.Services.GetRequiredService<JobManager>();
        Assert.False(jm.IsBusy);
        Assert.Null(jm.ActiveJobId);
        Assert.False(Directory.Exists(Path.Combine(factory.TempDataDir, "jobs", session.JobId)));
    }

    [Fact]
    public async Task Preparing_Inactivity_Watchdog_Times_Out_And_Resets_On_FileUpload()
    {
        Assert.Equal(180, new SignerBridgeOptions().PreparingInactivityTimeoutSec);

        string tempDir = Path.Combine(Path.GetTempPath(), $"sb-watchdog-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var opts = Options.Create(new SignerBridgeOptions
            {
                DataDirectory = tempDir,
                PreparingInactivityTimeoutSec = 1
            });
            var provider = new FakePreWarmStreamingProvider();
            using var jm = new JobManager(
                new SignerProviderFactory([provider]),
                new ArchiveService(),
                opts,
                NullLogger<JobManager>.Instance);

            var created = jm.CreateStreamingSession(new SignJobPayload { Provider = provider.ProviderId });
            Assert.True(created.Success);
            string jobId = created.Job!.JobId;

            // Activity at ~600ms keeps session alive past the initial 1000ms mark
            await Task.Delay(600);
            var addRes = await jm.AddFileToSessionAsync(
                jobId,
                async (dir, ct) =>
                {
                    string path = Path.Combine(dir, "keepalive.pdf");
                    await File.WriteAllBytesAsync(path, MinimalPdfBytes, ct);
                    return path;
                },
                CancellationToken.None);
            Assert.True(addRes.Success);

            await Task.Delay(550);
            Assert.Equal(SignJobStatus.PREPARING, jm.GetJob(jobId)?.Status);

            // Now leave idle until watchdog fires
            SignJobResponse? latest = null;
            for (int i = 0; i < 30; i++)
            {
                await Task.Delay(150);
                latest = jm.GetJob(jobId);
                if (latest?.Status == SignJobStatus.TIMED_OUT)
                    break;
            }

            Assert.NotNull(latest);
            Assert.Equal(SignJobStatus.TIMED_OUT, latest!.Status);
            Assert.True(provider.AbortPreWarmCalled);
            Assert.False(jm.IsBusy);
            Assert.False(Directory.Exists(Path.Combine(tempDir, "jobs", jobId)));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void PinAndResultMonitor_CountReadyOutputPdfs_And_ActivityTimeoutReset()
    {
        string outDir = Path.Combine(Path.GetTempPath(), $"sb-live-count-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outDir);
        try
        {
            File.WriteAllBytes(Path.Combine(outDir, "reporteFirma-20261230.pdf"), MinimalPdfBytes);
            File.WriteAllBytes(Path.Combine(outDir, "empty.pdf"), []);

            string lockedPdf = Path.Combine(outDir, "writing.pdf");
            using var lockedStream = new FileStream(lockedPdf, FileMode.Create, FileAccess.Write, FileShare.None);
            lockedStream.Write(MinimalPdfBytes);
            lockedStream.Flush();

            File.WriteAllBytes(Path.Combine(outDir, "ready1.pdf"), MinimalPdfBytes);
            Assert.Equal(1, PinAndResultMonitor.CountReadyOutputPdfs(outDir));

            lockedStream.Dispose();
            Assert.Equal(2, PinAndResultMonitor.CountReadyOutputPdfs(outDir));

            long t0 = 1_000_000;
            var tracker = new PinAndResultMonitor.SigningProgressTracker(t0);
            int reported = 0;

            Assert.False(tracker.TryAdvance(0, c => reported = c, t0 + Stopwatch.Frequency));
            Assert.Equal(0, reported);

            long t1 = t0 + (5 * Stopwatch.Frequency);
            Assert.True(tracker.TryAdvance(1, c => reported = c, t1));
            Assert.Equal(1, reported);
            Assert.Equal(1, tracker.LastSignedCount);

            // Same count does not reset activity or re-emit
            long t2 = t1 + (2 * Stopwatch.Frequency);
            Assert.False(tracker.TryAdvance(1, c => reported = c, t2));
            Assert.Equal(TimeSpan.FromSeconds(2), tracker.GetElapsedSinceLastActivity(t2));

            // Advancing resets activity timestamp
            Assert.True(tracker.TryAdvance(2, c => reported = c, t2));
            Assert.Equal(2, reported);
            Assert.Equal(TimeSpan.Zero, tracker.GetElapsedSinceLastActivity(t2));
        }
        finally
        {
            if (Directory.Exists(outDir))
                Directory.Delete(outDir, true);
        }
    }

    [Fact]
    public async Task OriginAndTokenMiddleware_Cancel_Keepalive_Cors_And_QueryToken()
    {
        var provider = new FakePreWarmStreamingProvider();
        using var factory = new StreamingTestHostFactory(provider);
        var client = factory.CreateClient();

        // Preflight OPTIONS exposes PNA and Max-Age
        var preflight = new HttpRequestMessage(HttpMethod.Options, "/v1/sign/jobs/abc/cancel");
        preflight.Headers.Add("Origin", "https://sigvin.sistemasudh.com");
        var preflightRes = await client.SendAsync(preflight);
        Assert.Equal(HttpStatusCode.NoContent, preflightRes.StatusCode);
        Assert.Equal("true", preflightRes.Headers.GetValues("Access-Control-Allow-Private-Network").First());
        Assert.Equal("600", preflightRes.Headers.GetValues("Access-Control-Max-Age").First());

        // ?token= is rejected on normal endpoints like /v1/health
        var healthWithQuery = new HttpRequestMessage(HttpMethod.Get, $"/v1/health?token={Uri.EscapeDataString(factory.Token)}");
        healthWithQuery.Headers.Add("Origin", "https://sigvin.sistemasudh.com");
        var healthRes = await client.SendAsync(healthWithQuery);
        Assert.Equal(HttpStatusCode.Unauthorized, healthRes.StatusCode);

        // Create session using header token
        var createReq = new HttpRequestMessage(HttpMethod.Post, "/v1/sign/sessions");
        createReq.Headers.Add("X-Signer-Token", factory.Token);
        createReq.Headers.Add("Origin", "https://sigvin.sistemasudh.com");
        createReq.Content = JsonContent.Create(new SignJobPayload { Provider = provider.ProviderId });
        var createRes = await client.SendAsync(createReq);
        var session = await createRes.Content.ReadFromJsonAsync<SignJobResponse>();
        Assert.NotNull(session);

        // Bad ?token= on cancel -> 401
        var badCancel = new HttpRequestMessage(HttpMethod.Post, $"/v1/sign/jobs/{session!.JobId}/cancel?token=invalid");
        badCancel.Headers.Add("Origin", "https://sigvin.sistemasudh.com");
        var badCancelRes = await client.SendAsync(badCancel);
        Assert.Equal(HttpStatusCode.Unauthorized, badCancelRes.StatusCode);

        // Valid ?token= on POST /cancel (pagehide keepalive) -> 200 CANCELLED
        var okCancel = new HttpRequestMessage(HttpMethod.Post, $"/v1/sign/jobs/{session.JobId}/cancel?token={Uri.EscapeDataString(factory.Token)}");
        okCancel.Headers.Add("Origin", "https://sigvin.sistemasudh.com");
        var okCancelRes = await client.SendAsync(okCancel);
        Assert.Equal(HttpStatusCode.OK, okCancelRes.StatusCode);
        var cancelled = await okCancelRes.Content.ReadFromJsonAsync<SignJobResponse>();
        Assert.Equal(SignJobStatus.CANCELLED, cancelled!.Status);
    }

    private sealed class FakePreWarmStreamingProvider : ISignerProvider, IPreWarmableSignerProvider
    {
        public string ProviderId => "refirma-pdf";
        public string DisplayName => "Fake Streaming Provider";
        public TaskCompletionSource PreWarmInvoked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ExecutionStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool AbortPreWarmCalled { get; private set; }
        public bool ExecutionFinallyCompleted { get; private set; }
        public bool BlockExecutionUntilCancelled { get; init; }

        public Task<ProviderAvailability> CheckAvailabilityAsync(CancellationToken ct = default)
            => Task.FromResult(new ProviderAvailability(true));

        public Task<bool> PrepareSessionAsync(string jobId, SignJobPayload payload, CancellationToken ct)
        {
            PreWarmInvoked.TrySetResult();
            return Task.FromResult(true);
        }

        public Task AbortPreparedSessionAsync(string jobId, string reason, CancellationToken ct = default)
        {
            AbortPreWarmCalled = true;
            return Task.CompletedTask;
        }

        public async Task<SignExecutionResult> ExecuteBatchSignAsync(SignJobContext context, CancellationToken ct)
        {
            ExecutionStarted.TrySetResult();
            try
            {
                if (BlockExecutionUntilCancelled)
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }

                context.ReportProgress(SignJobStatus.WAITING_USER_PIN, "Ingresa PIN...");
                await Task.Delay(30, ct);

                int count = 0;
                foreach (var inFile in context.InputPdfFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    string dest = Path.Combine(context.OutputDirectory, Path.GetFileName(inFile));
                    File.Copy(inFile, dest, overwrite: true);
                    count++;
                    context.ReportSignedProgress?.Invoke(count);
                    await Task.Delay(25, ct);
                }

                // Also write ReFirma's report PDF to ensure it is filtered out
                File.WriteAllBytes(Path.Combine(context.OutputDirectory, "reporteFirma-20261230.pdf"), MinimalPdfBytes);
                return new SignExecutionResult(true);
            }
            finally
            {
                ExecutionFinallyCompleted = true;
            }
        }
    }

    private sealed class StreamingTestHostFactory : WebApplicationFactory<Program>
    {
        private readonly ISignerProvider _provider;
        public string TempDataDir { get; } = Path.Combine(Path.GetTempPath(), "sb-stream-host-" + Guid.NewGuid().ToString("N"));
        public string Token { get; private set; } = string.Empty;

        public StreamingTestHostFactory(ISignerProvider provider)
        {
            _provider = provider;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("SignerBridge:DataDirectory", TempDataDir);
            builder.UseSetting("SignerBridge:AutoUpdate:Enabled", "false");
            builder.ConfigureServices(services =>
            {
                services.Configure<SignerBridgeOptions>(o =>
                {
                    o.DataDirectory = TempDataDir;
                    o.AutoUpdate.Enabled = false;
                });
                services.RemoveAll<ISignerProvider>();
                services.AddSingleton(_provider);
            });
        }

        protected override Microsoft.Extensions.Hosting.IHost CreateHost(Microsoft.Extensions.Hosting.IHostBuilder builder)
        {
            var host = base.CreateHost(builder);
            Token = host.Services.GetRequiredService<DpapiTokenStore>().GetOrCreateToken();
            return host;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            Serilog.Log.CloseAndFlush();
            try
            {
                if (Directory.Exists(TempDataDir))
                    Directory.Delete(TempDataDir, true);
            }
            catch
            {
                // Ignore transient cleanup lock
            }
        }
    }
}
