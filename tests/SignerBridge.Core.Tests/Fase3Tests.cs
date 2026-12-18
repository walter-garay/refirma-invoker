using SignerBridge.Core.Models;
using SignerBridge.Providers.ReFirmaPdf;
using SignerBridge.Providers.ReFirmaPdf.Jab;
using Xunit;

namespace SignerBridge.Core.Tests;

public sealed class Fase3Tests
{
    private const string SampleCertLabel =
        "VALDIVIA ALVARADO Beatriz Rocio FIR 09428893 hard (SN:362E9833BE2C815573F13729B7FEE49346DA3662)";

    private const string SampleAuthCertLabel =
        "VALDIVIA ALVARADO Beatriz Rocio AUT 09428893 hard (SN:5BDB5D9A81D604D8D9326E9597ECF29A7601541F)";

    private const string CommaAccentCertLabel =
        "GARCÍA LÓPEZ, María José (47123456) (SN:AA11BB22CC33DD44)";

    private const string NamesFirstCertLabel =
        "Walter David GARAY CABALLERO - PNOPE-47654321 (SN:9988776655443322)";

    [Theory]
    [InlineData("FULL_NAME", "VALDIVIA ALVARADO Beatriz Rocio", true)]
    [InlineData("FULL_NAME", "Beatriz Rocio Valdivia Alvarado", true)]
    [InlineData("FULL_NAME", "Valdivia Alvarado, Beatriz Rocio", true)]
    [InlineData("FULL_NAME", "Beatriz Valdivia", true)]
    [InlineData("FULL_NAME", "PEREZ GOMEZ Juan", false)]
    [InlineData("FIR", "09428893", true)]
    [InlineData("FIR", "FIR 09428893", true)]
    [InlineData("FIR", "DNI:09428893", true)]
    [InlineData("FIR", "PNOPE-09428893", true)]
    [InlineData("FIR", "99999999", false)]
    [InlineData("SN", "362E9833BE2C815573F13729B7FEE49346DA3662", true)]
    [InlineData("SN", "SN:36:2E:98:33:BE:2C", true)]
    [InlineData("SN", "36:2E:98:33:BE:2C", true)]
    [InlineData("AUTO", "Beatriz Rocio", true)]
    [InlineData("AUTO", "Beatriz Rocio Valdivia Alvarado", true)]
    [InlineData("AUTO", "VALDIVIA, BEATRIZ", true)]
    [InlineData("AUTO", "09428893", true)]
    [InlineData("AUTO", "", true)]
    public void MatchesCertificate_Handles_All_Modes(string matchBy, string query, bool expected)
    {
        var selector = new CertificateSelector { MatchBy = matchBy, Query = query };
        Assert.Equal(expected, JabSession.MatchesCertificate(SampleCertLabel, selector));
    }

    [Theory]
    [InlineData(CommaAccentCertLabel, "FULL_NAME", "Maria Jose Garcia Lopez", true)]
    [InlineData(CommaAccentCertLabel, "FULL_NAME", "GARCIA LOPEZ MARIA", true)]
    [InlineData(CommaAccentCertLabel, "FIR", "47123456", true)]
    [InlineData(CommaAccentCertLabel, "AUTO", "47123456", true)]
    [InlineData(NamesFirstCertLabel, "FULL_NAME", "GARAY CABALLERO Walter David", true)]
    [InlineData(NamesFirstCertLabel, "FULL_NAME", "Garay, Walter", true)]
    [InlineData(NamesFirstCertLabel, "FIR", "47654321", true)]
    [InlineData(NamesFirstCertLabel, "AUTO", "PNOPE-47654321", true)]
    public void MatchesCertificate_Handles_Alternative_Peruvian_Formats(
        string certLabel,
        string matchBy,
        string query,
        bool expected)
    {
        var selector = new CertificateSelector { MatchBy = matchBy, Query = query };
        Assert.Equal(expected, JabSession.MatchesCertificate(certLabel, selector));
    }

    [Theory]
    [InlineData("AUTO", "Beatriz Valdivia")]
    [InlineData("FULL_NAME", "VALDIVIA ALVARADO Beatriz Rocio")]
    [InlineData("FIR", "09428893")]
    [InlineData("AUTO", "")]
    public void ScoreCertificateMatch_Prefers_FIR_Signing_Certificate_Over_AUT(string matchBy, string query)
    {
        var selector = new CertificateSelector { MatchBy = matchBy, Query = query };
        int firScore = JabSession.ScoreCertificateMatch(SampleCertLabel, selector);
        int autScore = JabSession.ScoreCertificateMatch(SampleAuthCertLabel, selector);

        Assert.True(firScore > autScore, $"Expected FIR score ({firScore}) > AUT score ({autScore}) for {matchBy}:'{query}'.");
    }

    [Theory]
    [InlineData(@"C:\Users\Usuario\AppRENIEC\common\jre\jre-8\bin\java.exe", @"C:\Users\Usuario\AppRENIEC\common\jre\jre-8\bin", true)]
    [InlineData(@"C:\Users\Usuario\AppRENIEC\common\jre\jre-8\bin\javaw.exe", @"C:\Users\Usuario\AppRENIEC\common\jre\jre-8\bin\", true)]
    [InlineData(@"C:\Program Files\Java\jdk-21\bin\java.exe", @"C:\Users\Usuario\AppRENIEC\common\jre\jre-8\bin", false)]
    [InlineData(null, @"C:\Users\Usuario\AppRENIEC\common\jre\jre-8\bin", false)]
    public void IsReFirmaJreExecutablePath_Matches_Only_Embedded_ReFirma_Jre(
        string? exePath,
        string jreBinPath,
        bool expected)
    {
        Assert.Equal(expected, ReFirmaPdfProvider.IsReFirmaJreExecutablePath(exePath, jreBinPath));
    }
}
