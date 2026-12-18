using SignerBridge.Core.Models;

namespace SignerBridge.Core.Certificates;

public interface ICertificateDiscoveryService
{
    IReadOnlyList<DetectedCertificateInfo> DiscoverFromWindowsStore();
}
