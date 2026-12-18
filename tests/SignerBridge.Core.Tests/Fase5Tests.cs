using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SignerBridge.Core.Abstractions;
using SignerBridge.Core.Configuration;
using SignerBridge.Core.Jobs;
using SignerBridge.Core.Models;
using SignerBridge.Core.Storage;
using SignerBridge.Host.Updates;
using Xunit;

namespace SignerBridge.Core.Tests;

public sealed class Fase5Tests
{
    [Theory]
    [InlineData("1.1.0", "1.0.1", true)]
    [InlineData("v1.2.0", "1.1.0", true)]
    [InlineData("1.10.0", "1.2.0", true)]
    [InlineData("2.0.0", "1.9.9", true)]
    [InlineData("1.1.0", "1.1.0", false)]
    [InlineData("v1.0.1", "1.1.0", false)]
    [InlineData("invalid", "1.1.0", false)]
    public void SemVerComparer_Compares_Versions_Accurately(string candidate, string current, bool expectedNewer)
    {
        Assert.Equal(expectedNewer, SemVerComparer.IsNewer(candidate, current));
    }

    [Fact]
    public void SemVerComparer_Parses_Sha256Sums_File()
    {
        string expectedHash = new string('a', 64);
        string content = $"""
            {new string('b', 64)}  ReFirmaInvoker-win-x64.zip
            {expectedHash} *ReFirmaInvoker-win-x64.exe
            """;

        Assert.Equal(expectedHash, SemVerComparer.ParseSha256FromSums(content, "ReFirmaInvoker-win-x64.exe"));
        Assert.Null(SemVerComparer.ParseSha256FromSums(content, "other.exe"));
    }

    [Fact]
    public async Task SelfUpdateInstaller_Verifies_PeHeader_And_Sha256()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"sb-upd-{Guid.NewGuid():N}.exe");
        try
        {
            byte[] validPayload = new byte[4096];
            validPayload[0] = (byte)'M';
            validPayload[1] = (byte)'Z';
            File.WriteAllBytes(tempFile, validPayload);

            string sha256 = Convert.ToHexString(SHA256.HashData(validPayload)).ToLowerInvariant();

            var ok = await SelfUpdateInstaller.VerifyDownloadedBinaryAsync(tempFile, sha256, requireSha256: true, minBytes: 1024);
            Assert.True(ok.Valid, ok.Error);

            var badHash = await SelfUpdateInstaller.VerifyDownloadedBinaryAsync(tempFile, new string('0', 64), requireSha256: true, minBytes: 1024);
            Assert.False(badHash.Valid);

            var missingHash = await SelfUpdateInstaller.VerifyDownloadedBinaryAsync(tempFile, null, requireSha256: true, minBytes: 1024);
            Assert.False(missingHash.Valid);

            // Corrupt PE header
            validPayload[0] = (byte)'X';
            File.WriteAllBytes(tempFile, validPayload);
            string badPeHash = Convert.ToHexString(SHA256.HashData(validPayload)).ToLowerInvariant();
            var badPe = await SelfUpdateInstaller.VerifyDownloadedBinaryAsync(tempFile, badPeHash, requireSha256: true, minBytes: 1024);
            Assert.False(badPe.Valid);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void SelfUpdateInstaller_Rejects_Dotnet_Host_And_Generates_Rollback_Script()
    {
        Assert.False(SelfUpdateInstaller.CanSelfUpdate(@"C:\Program Files\dotnet\dotnet.exe", out _));

        string script = SelfUpdateInstaller.BuildSwapScript(
            currentPid: 12345,
            targetExePath: @"C:\Tools\ReFirmaInvoker-win-x64.exe",
            stagedExePath: @"C:\Temp\new.exe.tmp",
            relaunchArgs: "--headless",
            logFilePath: @"C:\Temp\updater.log");

        Assert.Contains("PID=12345", script);
        Assert.Contains("TARGET_DIR=C:\\Tools", script);
        Assert.Contains(":wait_exit", script);
        Assert.Contains(":rollback", script);
        Assert.Contains("start \"\" /D \"%TARGET_DIR%\" \"%TARGET%\" --headless", script);
    }

    [Fact]
    public async Task AutoUpdateService_Waits_For_Active_Signing_Job_And_Result_Download_Before_Draining()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"sb-drain-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var opts = Options.Create(new SignerBridgeOptions
            {
                DataDirectory = tempDir,
                AutoUpdate = new AutoUpdateOptions { Enabled = true }
            });

            var releaseJob = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var jobStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockingProvider = new BlockingSignProvider(jobStarted, releaseJob);
            var factory = new SignerProviderFactory([blockingProvider]);
            using var jobManager = new JobManager(factory, new ArchiveService(), opts, NullLogger<JobManager>.Instance);

            string jobId = jobManager.CreateJobWorkspace(out string inDir, out string outDir);
            string pdf = Path.Combine(inDir, "contrato.pdf");
            File.WriteAllBytes(pdf, "%PDF-1.4\n%%EOF\n"u8.ToArray());

            jobManager.EnqueueJob(jobId, inDir, outDir, [pdf], new SignJobPayload { Provider = "blocking-mock" });
            await jobStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(jobManager.IsBusy);
            Assert.True(jobManager.HasPendingWork);
            Assert.False(jobManager.TryBeginUpdateDrain());

            using var updater = new AutoUpdateService(
                opts,
                jobManager,
                new DummyLifetime(),
                NullLogger<AutoUpdateService>.Instance);

            var drainTask = updater.WaitAndAcquireUpdateDrainAsync("1.2.0", CancellationToken.None);

            // Must enter WAITING_FOR_IDLE and stay blocked while signing is running
            await Task.Delay(150);
            Assert.False(drainTask.IsCompleted);
            Assert.Equal(AutoUpdateState.WAITING_FOR_IDLE, updater.Status.State);

            // Finish signing job -> still waiting until web client downloads the result ZIP
            releaseJob.SetResult();
            for (int i = 0; i < 30 && jobManager.GetJob(jobId)?.Status != SignJobStatus.SUCCEEDED; i++)
                await Task.Delay(50);

            Assert.Equal(SignJobStatus.SUCCEEDED, jobManager.GetJob(jobId)?.Status);
            Assert.True(jobManager.HasPendingWork);
            Assert.False(drainTask.IsCompleted);

            // Web client downloads ZIP -> drain immediately completes and locks queue for restart
            jobManager.MarkResultDownloaded(jobId);
            bool drained = await drainTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(drained);
            Assert.True(jobManager.IsUpdating);

            jobManager.CancelUpdateDrain();
            Assert.False(jobManager.IsUpdating);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task AutoUpdateService_Fetches_Cdn_Manifest_And_Falls_Back_To_GitHub_Api()
    {
        string expectedHash = new string('c', 64);
        string manifestJson = $$"""
            {
              "version": "1.2.0",
              "tag": "v1.2.0",
              "assetName": "ReFirmaInvoker-win-x64.exe",
              "downloadUrl": "https://github.com/walter-garay/refirma-invoker/releases/download/v1.2.0/ReFirmaInvoker-win-x64.exe",
              "sha256": "{{expectedHash}}"
            }
            """;

        var cdnHandler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith("/latest.json", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifestJson, Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var opts = Options.Create(new SignerBridgeOptions());
        using var jm = new JobManager(new SignerProviderFactory([]), new ArchiveService(), opts, NullLogger<JobManager>.Instance);
        using var cdnUpdater = new AutoUpdateService(opts, jm, new DummyLifetime(), NullLogger<AutoUpdateService>.Instance, httpClient: new HttpClient(cdnHandler));

        var rel = await cdnUpdater.FetchLatestReleaseAsync(CancellationToken.None);
        Assert.NotNull(rel);
        Assert.Equal("1.2.0", rel!.Version);
        Assert.Equal(expectedHash, rel.Sha256);

        // Now test fallback when latest.json is 404 -> GitHub API + SHA256SUMS.txt
        string apiJson = """
            {
              "tag_name": "v1.3.0",
              "draft": false,
              "prerelease": false,
              "assets": [
                { "name": "ReFirmaInvoker-win-x64.exe", "browser_download_url": "https://example.com/ReFirmaInvoker-win-x64.exe" },
                { "name": "SHA256SUMS.txt", "browser_download_url": "https://example.com/SHA256SUMS.txt" }
              ]
            }
            """;
        string sumsTxt = $"{expectedHash}  ReFirmaInvoker-win-x64.exe\n";

        var fallbackHandler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.EndsWith("/latest.json", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (url.Contains("api.github.com", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(apiJson, Encoding.UTF8, "application/json") };
            if (url.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sumsTxt, Encoding.UTF8, "text/plain") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var apiUpdater = new AutoUpdateService(opts, jm, new DummyLifetime(), NullLogger<AutoUpdateService>.Instance, httpClient: new HttpClient(fallbackHandler));
        var fallbackRel = await apiUpdater.FetchLatestReleaseAsync(CancellationToken.None);
        Assert.NotNull(fallbackRel);
        Assert.Equal("1.3.0", fallbackRel!.Version);
        Assert.Equal(expectedHash, fallbackRel.Sha256);
    }

    private sealed class BlockingSignProvider(TaskCompletionSource started, TaskCompletionSource release) : ISignerProvider
    {
        public string ProviderId => "blocking-mock";
        public string DisplayName => "Blocking Mock";

        public Task<ProviderAvailability> CheckAvailabilityAsync(CancellationToken ct = default)
            => Task.FromResult(new ProviderAvailability(true));

        public async Task<SignExecutionResult> ExecuteBatchSignAsync(SignJobContext context, CancellationToken ct)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            foreach (var f in context.InputPdfFiles)
                File.Copy(f, Path.Combine(context.OutputDirectory, Path.GetFileName(f)), overwrite: true);
            return new SignExecutionResult(true);
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class DummyLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
