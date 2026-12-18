using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Logging;
using SignerBridge.Core.Models;

namespace SignerBridge.Core.Certificates;

public sealed class WindowsCertificateDiscoveryService : ICertificateDiscoveryService
{
    private readonly ILogger<WindowsCertificateDiscoveryService>? _logger;
    private readonly bool _mockMode;

    public WindowsCertificateDiscoveryService(
        ILogger<WindowsCertificateDiscoveryService>? logger = null,
        bool mockMode = false)
    {
        _logger = logger;
        _mockMode = mockMode;
    }

    public IReadOnlyList<DetectedCertificateInfo> DiscoverFromWindowsStore()
    {
        if (_mockMode)
            return GetMockCertificates();

        var now = DateTimeOffset.UtcNow;
        var results = new List<DetectedCertificateInfo>();

        try
        {
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);

            foreach (var cert in store.Certificates)
            {
                try
                {
                    results.Add(MapFromX509(cert, now));
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "No se pudo leer un certificado del almacén CurrentUser\\My.");
                }
                finally
                {
                    cert.Dispose();
                }
            }
        }
        catch (CryptographicException ex)
        {
            _logger?.LogWarning(ex, "No se pudo abrir el almacén de certificados CurrentUser\\My.");
            return [];
        }

        return SortCertificates(results);
    }

    public static IReadOnlyList<DetectedCertificateInfo> GetMockCertificates()
    {
        var now = DateTimeOffset.UtcNow;
        return SortCertificates(
        [
            new DetectedCertificateInfo(
                SerialNumber: "00A1B2C3D4E5F60718293A4B5C6D7E8F90",
                Thumbprint: "A1B2C3D4E5F60718293A4B5C6D7E8F90A1B2C3D4",
                CommonName: "GARAY CABALLERO Walter David FIR 47654321",
                SubjectName: "CN=GARAY CABALLERO Walter David FIR 47654321, C=PE",
                IssuerName: "RENIEC ECEP",
                NotBefore: now.AddMonths(-6),
                NotAfter: now.AddYears(1),
                IsExpired: false,
                DaysUntilExpiration: 365,
                HasPrivateKey: true,
                IsSigningCertificate: true,
                IsAuthOnly: false,
                DisplayLabel: "GARAY CABALLERO Walter David FIR 47654321"),
            new DetectedCertificateInfo(
                SerialNumber: "5BDB5D9A81D604D8D9326E9597ECF29A7601541F",
                Thumbprint: "5BDB5D9A81D604D8D9326E9597ECF29A7601541F",
                CommonName: "GARAY CABALLERO Walter David AUT 47654321",
                SubjectName: "CN=GARAY CABALLERO Walter David AUT 47654321, C=PE",
                IssuerName: "RENIEC ECEP",
                NotBefore: now.AddMonths(-11),
                NotAfter: now.AddDays(15),
                IsExpired: false,
                DaysUntilExpiration: 15,
                HasPrivateKey: true,
                IsSigningCertificate: false,
                IsAuthOnly: true,
                DisplayLabel: "GARAY CABALLERO Walter David AUT 47654321")
        ]);
    }

    public static DetectedCertificateInfo MapFromX509(X509Certificate2 cert, DateTimeOffset now)
    {
        string serialNumber = NormalizeSerialHex(cert.SerialNumber);
        string thumbprint = (cert.Thumbprint ?? string.Empty).Trim().ToUpperInvariant();
        string subjectName = cert.Subject ?? string.Empty;

        string simpleName = cert.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        string commonName = !string.IsNullOrWhiteSpace(simpleName) ? simpleName.Trim() : subjectName.Trim();

        string issuerSimple = cert.GetNameInfo(X509NameType.SimpleName, forIssuer: true);
        string issuerName = !string.IsNullOrWhiteSpace(issuerSimple) ? issuerSimple.Trim() : (cert.Issuer ?? string.Empty).Trim();

        var notBefore = new DateTimeOffset(cert.NotBefore.ToUniversalTime(), TimeSpan.Zero);
        var notAfter = new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero);

        bool isExpired = now > notAfter;
        int daysUntilExpiration = (int)Math.Floor((notAfter - now).TotalDays);
        bool hasPrivateKey = cert.HasPrivateKey;

        var keyUsageExt = cert.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        bool keyUsageAllowsSign = keyUsageExt is null ||
                                  keyUsageExt.KeyUsages.HasFlag(X509KeyUsageFlags.NonRepudiation) ||
                                  keyUsageExt.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature);

        var tokens = ExtractAlphaNumericTokens($"{commonName} {subjectName}");
        bool isAuthOnly = tokens.Contains("AUT") && !tokens.Contains("FIR");

        bool isSigningCertificate = hasPrivateKey && !isExpired && now >= notBefore && keyUsageAllowsSign && !isAuthOnly;
        string displayLabel = !string.IsNullOrWhiteSpace(commonName) ? commonName : subjectName.Trim();

        return new DetectedCertificateInfo(
            SerialNumber: serialNumber,
            Thumbprint: thumbprint,
            CommonName: commonName,
            SubjectName: subjectName,
            IssuerName: issuerName,
            NotBefore: notBefore,
            NotAfter: notAfter,
            IsExpired: isExpired,
            DaysUntilExpiration: daysUntilExpiration,
            HasPrivateKey: hasPrivateKey,
            IsSigningCertificate: isSigningCertificate,
            IsAuthOnly: isAuthOnly,
            DisplayLabel: displayLabel);
    }

    public static IReadOnlyList<DetectedCertificateInfo> SortCertificates(IEnumerable<DetectedCertificateInfo> certs)
    {
        return certs
            .OrderBy(c => c.IsSigningCertificate ? 0 : 1)
            .ThenBy(c => c.IsSigningCertificate && c.DaysUntilExpiration is >= 0 and <= 30 ? 1 : 0)
            .ThenBy(c => c.IsExpired ? 1 : 0)
            .ThenBy(c => c.IsAuthOnly ? 1 : 0)
            .ThenByDescending(c => c.NotAfter ?? DateTimeOffset.MinValue)
            .ThenBy(c => c.DisplayLabel, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<DetectedCertificateInfo> EnrichAndSort(
        IReadOnlyList<DetectedCertificateInfo> appCerts,
        IReadOnlyList<DetectedCertificateInfo> windowsCerts)
    {
        var enriched = new List<DetectedCertificateInfo>(appCerts.Count);

        foreach (var appCert in appCerts)
        {
            string appTrimmed = TrimLeadingZerosHex(NormalizeSerialHex(appCert.SerialNumber));
            var match = string.IsNullOrEmpty(appTrimmed)
                ? null
                : windowsCerts.FirstOrDefault(w =>
                    string.Equals(
                        TrimLeadingZerosHex(NormalizeSerialHex(w.SerialNumber)),
                        appTrimmed,
                        StringComparison.OrdinalIgnoreCase));

            if (match is not null)
            {
                enriched.Add(appCert with
                {
                    SerialNumber = !string.IsNullOrEmpty(match.SerialNumber) ? match.SerialNumber : appCert.SerialNumber,
                    Thumbprint = match.Thumbprint,
                    IssuerName = !string.IsNullOrWhiteSpace(match.IssuerName) ? match.IssuerName : appCert.IssuerName,
                    NotBefore = match.NotBefore,
                    NotAfter = match.NotAfter,
                    IsExpired = match.IsExpired,
                    DaysUntilExpiration = match.DaysUntilExpiration,
                    HasPrivateKey = match.HasPrivateKey,
                    IsSigningCertificate = match.IsSigningCertificate,
                    IsAuthOnly = appCert.IsAuthOnly || match.IsAuthOnly,
                    DisplayLabel = !string.IsNullOrWhiteSpace(appCert.DisplayLabel) ? appCert.DisplayLabel : match.DisplayLabel
                });
            }
            else
            {
                enriched.Add(appCert);
            }
        }

        return SortCertificates(enriched);
    }

    public static string NormalizeSerialHex(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
            return string.Empty;

        string trimmed = serial.Trim();
        if (trimmed.StartsWith("SN:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("SN=", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[3..];
        }

        return trimmed
            .Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToUpperInvariant();
    }

    public static string TrimLeadingZerosHex(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return string.Empty;

        string normalized = NormalizeSerialHex(hex);
        if (string.IsNullOrEmpty(normalized))
            return string.Empty;

        string trimmed = normalized.TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }

    private static HashSet<string> ExtractAlphaNumericTokens(string input)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = new StringBuilder();

        foreach (char ch in input)
        {
            if (char.IsLetterOrDigit(ch))
            {
                current.Append(char.ToUpperInvariant(ch));
            }
            else if (current.Length > 0)
            {
                tokens.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0)
            tokens.Add(current.ToString());

        return tokens;
    }
}
