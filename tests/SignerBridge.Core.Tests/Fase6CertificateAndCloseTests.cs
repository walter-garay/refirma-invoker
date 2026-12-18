using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SignerBridge.Core.Abstractions;
using SignerBridge.Core.Certificates;
using SignerBridge.Core.Configuration;
using SignerBridge.Core.Jobs;
using SignerBridge.Core.Models;
using SignerBridge.Core.Security;
using SignerBridge.Core.Storage;
using SignerBridge.Host;
using SignerBridge.Providers.ReFirmaPdf;
using SignerBridge.Providers.ReFirmaPdf.Jab;
using Xunit;

namespace SignerBridge.Core.Tests;

public sealed class Fase6CertificateAndCloseTests : IClassFixture<Fase6CertificateAndCloseTests.MockHostFactory>
{
    private readonly MockHostFactory _factory;

    public Fase6CertificateAndCloseTests(MockHostFactory factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData("VALDIVIA ALVARADO Beatriz FIR 09428893 (SN:A1B2C3D4E5F6)", "00A1B2C3D4E5F6")]
    [InlineData("VALDIVIA ALVARADO Beatriz FIR 09428893 (SN:00A1B2C3D4E5F6)", "A1B2C3D4E5F6")]
    [InlineData("VALDIVIA ALVARADO Beatriz FIR 09428893 (SN:00:A1:B2:C3:D4:E5:F6)", "A1B2C3D4E5F6")]
    public void ScoreSerialMatch_Normalizes_Leading_Zeros_Between_Net_And_Java(string certLabel, string querySerial)
    {
        var selector = new CertificateSelector { MatchBy = "SN", Query = querySerial };
        int score = JabSession.ScoreCertificateMatch(certLabel, selector);
        Assert.True(score >= 150, $"Expected exact serial score >= 150, got {score}.");
    }

    [Fact]
    public void MapFromX509_And_SortCertificates_Prioritizes_Valid_Signing_Over_Expiring_Auth_And_Expired()
    {
        var now = DateTimeOffset.UtcNow;

        using var validFirCert = CreateSelfSignedCert(
            "CN=GARAY CABALLERO Walter FIR 47654321, C=PE",
            now.AddDays(-10),
            now.AddDays(180),
            X509KeyUsageFlags.NonRepudiation);

        using var expiringFirCert = CreateSelfSignedCert(
            "CN=GARAY CABALLERO Walter FIR 47654321, C=PE",
            now.AddDays(-340),
            now.AddDays(10),
            X509KeyUsageFlags.NonRepudiation);

        using var autCert = CreateSelfSignedCert(
            "CN=GARAY CABALLERO Walter AUT 47654321, C=PE",
            now.AddDays(-10),
            now.AddDays(365),
            X509KeyUsageFlags.DigitalSignature);

        using var expiredFirCert = CreateSelfSignedCert(
            "CN=GARAY CABALLERO Walter FIR 47654321, C=PE",
            now.AddDays(-400),
            now.AddDays(-5),
            X509KeyUsageFlags.NonRepudiation);

        var mappedValid = WindowsCertificateDiscoveryService.MapFromX509(validFirCert, now);
        var mappedExpiring = WindowsCertificateDiscoveryService.MapFromX509(expiringFirCert, now);
        var mappedAut = WindowsCertificateDiscoveryService.MapFromX509(autCert, now);
        var mappedExpired = WindowsCertificateDiscoveryService.MapFromX509(expiredFirCert, now);

        Assert.True(mappedValid.IsSigningCertificate);
        Assert.False(mappedValid.IsAuthOnly);
        Assert.False(mappedValid.IsExpired);

        Assert.True(mappedExpiring.IsSigningCertificate);
        Assert.InRange(mappedExpiring.DaysUntilExpiration!.Value, 9, 10);

        Assert.False(mappedAut.IsSigningCertificate);
        Assert.True(mappedAut.IsAuthOnly);

        Assert.False(mappedExpired.IsSigningCertificate);
        Assert.True(mappedExpired.IsExpired);

        var sorted = WindowsCertificateDiscoveryService.SortCertificates(
            [mappedExpired, mappedAut, mappedExpiring, mappedValid]);

        Assert.Equal(mappedValid.Thumbprint, sorted[0].Thumbprint);
        Assert.Equal(mappedExpiring.Thumbprint, sorted[1].Thumbprint);
        Assert.Equal(mappedAut.Thumbprint, sorted[2].Thumbprint);
        Assert.Equal(mappedExpired.Thumbprint, sorted[3].Thumbprint);
    }

    [Fact]
    public void ParseReFirmaCertificateLabel_Parses_FIR_And_AUT_Labels()
    {
        var fir = ReFirmaPdfProvider.ParseReFirmaCertificateLabel(
            "VALDIVIA ALVARADO Beatriz Rocio FIR 09428893 hard (SN:362E9833BE2C8155)");
        Assert.Equal("362E9833BE2C8155", fir.SerialNumber);
        Assert.True(fir.IsSigningCertificate);
        Assert.False(fir.IsAuthOnly);
        Assert.Equal("VALDIVIA ALVARADO Beatriz Rocio FIR 09428893 hard", fir.CommonName);

        var aut = ReFirmaPdfProvider.ParseReFirmaCertificateLabel(
            "VALDIVIA ALVARADO Beatriz Rocio AUT 09428893 hard (SN:5BDB5D9A81D604D8)");
        Assert.Equal("5BDB5D9A81D604D8", aut.SerialNumber);
        Assert.False(aut.IsSigningCertificate);
        Assert.True(aut.IsAuthOnly);
    }

    [Fact]
    public async Task RunWithGuaranteedCloseAsync_Always_Closes_On_Success_Failure_Cancel_Timeout_And_Exception()
    {
        var reasons = new List<string>();

        var ok = await ReFirmaPdfProvider.RunWithGuaranteedCloseAsync(
            () => Task.FromResult(new SignExecutionResult(Success: true)),
            r => { reasons.Add(r); return Task.CompletedTask; });
        Assert.True(ok.Success);

        var fail = await ReFirmaPdfProvider.RunWithGuaranteedCloseAsync(
            () => Task.FromResult(new SignExecutionResult(false, SignErrorCode.UI_AUTOMATION_ERROR, "err")),
            r => { reasons.Add(r); return Task.CompletedTask; });
        Assert.False(fail.Success);

        var cancelled = await ReFirmaPdfProvider.RunWithGuaranteedCloseAsync(
            () => Task.FromResult(new SignExecutionResult(false, SignErrorCode.USER_CANCELLED_PIN, "cancel", Cancelled: true)),
            r => { reasons.Add(r); return Task.CompletedTask; });
        Assert.True(cancelled.Cancelled);

        var timedOut = await ReFirmaPdfProvider.RunWithGuaranteedCloseAsync(
            () => Task.FromResult(new SignExecutionResult(false, SignErrorCode.TIMEOUT, "timeout", TimedOut: true)),
            r => { reasons.Add(r); return Task.CompletedTask; });
        Assert.True(timedOut.TimedOut);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            ReFirmaPdfProvider.RunWithGuaranteedCloseAsync(
                () => Task.FromException<SignExecutionResult>(new OperationCanceledException()),
                r => { reasons.Add(r); return Task.CompletedTask; }));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ReFirmaPdfProvider.RunWithGuaranteedCloseAsync(
                () => Task.FromException<SignExecutionResult>(new InvalidOperationException("boom")),
                r => { reasons.Add(r); return Task.CompletedTask; }));

        Assert.Equal(6, reasons.Count);
        Assert.Equal("finalización exitosa de firma", reasons[0]);
        Assert.Equal("fallo durante firma", reasons[1]);
        Assert.Equal("cancelación del usuario", reasons[2]);
        Assert.Equal("timeout de firma", reasons[3]);
        Assert.Equal("cancelación del trabajo", reasons[4]);
        Assert.Equal("excepción inesperada", reasons[5]);
    }

    [Fact]
    public async Task JobManager_TryRunExclusiveOperationAsync_Returns_NotAcquired_While_Signing()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"sb-excl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var opts = Options.Create(new SignerBridgeOptions { DataDirectory = tempDir });
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider = new BlockingProvider(started, release);

            using var jm = new JobManager(
                new SignerProviderFactory([provider]),
                new ArchiveService(),
                opts,
                NullLogger<JobManager>.Instance);

            string jobId = jm.CreateJobWorkspace(out string inDir, out string outDir);
            string pdf = Path.Combine(inDir, "doc.pdf");
            File.WriteAllBytes(pdf, "%PDF-1.4\n%%EOF\n"u8.ToArray());

            jm.EnqueueJob(jobId, inDir, outDir, [pdf], new SignJobPayload { Provider = "blocking" });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var (acquiredWhileBusy, _) = await jm.TryRunExclusiveOperationAsync(
                _ => Task.FromResult("should-not-run"),
                CancellationToken.None);
            Assert.False(acquiredWhileBusy);

            release.SetResult();
            for (int i = 0; i < 30 && jm.IsBusy; i++)
                await Task.Delay(50);

            var (acquiredAfter, value) = await jm.TryRunExclusiveOperationAsync(
                _ => Task.FromResult("ok"),
                CancellationToken.None);
            Assert.True(acquiredAfter);
            Assert.Equal("ok", value);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task CertificatesEndpoint_Enforces_Auth_Validates_Source_And_Returns_Mock_List()
    {
        var client = _factory.CreateClient();

        // 1. Missing token -> 401
        var unauth = await client.GetAsync("/v1/certificates");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        client.DefaultRequestHeaders.Add("X-Signer-Token", _factory.Token);

        // 2. Invalid source -> 400
        var badSource = await client.GetAsync("/v1/certificates?source=invalid");
        Assert.Equal(HttpStatusCode.BadRequest, badSource.StatusCode);

        // 3. Default source (windows) -> 200 ordered list
        var winRes = await client.GetAsync("/v1/certificates");
        Assert.Equal(HttpStatusCode.OK, winRes.StatusCode);
        var winBody = await winRes.Content.ReadFromJsonAsync<CertificateDiscoveryResponse>();
        Assert.NotNull(winBody);
        Assert.Equal("windows", winBody!.Source);
        Assert.Equal(2, winBody.Certificates.Count);
        Assert.True(winBody.Certificates[0].IsSigningCertificate);
        Assert.True(winBody.Certificates[1].IsAuthOnly);

        // 4. source=refirma in mock mode -> 200
        var refirmaRes = await client.GetAsync("/v1/certificates?source=refirma");
        Assert.Equal(HttpStatusCode.OK, refirmaRes.StatusCode);
        var refirmaBody = await refirmaRes.Content.ReadFromJsonAsync<CertificateDiscoveryResponse>();
        Assert.NotNull(refirmaBody);
        Assert.Equal("refirma", refirmaBody!.Source);
        Assert.Equal(2, refirmaBody.Certificates.Count);
    }

    private static X509Certificate2 CreateSelfSignedCert(
        string subjectName,
        DateTimeOffset notBefore,
        DateTimeOffset notAfter,
        X509KeyUsageFlags keyUsage)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(subjectName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509KeyUsageExtension(keyUsage, critical: true));
        return req.CreateSelfSigned(notBefore, notAfter);
    }

    private sealed class BlockingProvider(TaskCompletionSource started, TaskCompletionSource release) : ISignerProvider
    {
        public string ProviderId => "blocking";
        public string DisplayName => "Blocking";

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

    public sealed class MockHostFactory : WebApplicationFactory<Program>
    {
        private readonly string _tempDataDir = Path.Combine(Path.GetTempPath(), "sb-cert-host-" + Guid.NewGuid().ToString("N"));
        public string Token { get; private set; } = string.Empty;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("SignerBridge:DataDirectory", _tempDataDir);
            builder.UseSetting("SignerBridge:AutoUpdate:Enabled", "false");
            builder.ConfigureServices(services =>
            {
                services.Configure<SignerBridgeOptions>(o =>
                {
                    o.DataDirectory = _tempDataDir;
                    o.AutoUpdate.Enabled = false;
                });
                services.RemoveAll<ISignerProvider>();
                services.AddSingleton<ISignerProvider>(sp =>
                    new ReFirmaPdfProvider(sp.GetRequiredService<IOptions<SignerBridgeOptions>>(), forceMock: true));
                services.RemoveAll<ICertificateDiscoveryService>();
                services.AddSingleton<ICertificateDiscoveryService>(sp =>
                    new WindowsCertificateDiscoveryService(mockMode: true));
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            Serilog.Log.CloseAndFlush();
            try
            {
                if (Directory.Exists(_tempDataDir))
                    Directory.Delete(_tempDataDir, true);
            }
            catch
            {
                // Ignore transient file lock
            }
        }

        protected override Microsoft.Extensions.Hosting.IHost CreateHost(Microsoft.Extensions.Hosting.IHostBuilder builder)
        {
            var host = base.CreateHost(builder);
            Token = host.Services.GetRequiredService<DpapiTokenStore>().GetOrCreateToken();
            return host;
        }
    }
}
