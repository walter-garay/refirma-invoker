using System.Reflection;

namespace SignerBridge.Core.Configuration;

public static class AppVersionInfo
{
    public static string GetVersion(Assembly? assembly = null)
    {
        var asm = assembly ?? Assembly.GetEntryAssembly() ?? typeof(AppVersionInfo).Assembly;
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            int plusIdx = infoVer.IndexOf('+');
            string cleaned = (plusIdx >= 0 ? infoVer[..plusIdx] : infoVer).Trim().TrimStart('v', 'V');
            if (!string.IsNullOrWhiteSpace(cleaned))
                return cleaned;
        }

        return asm.GetName().Version?.ToString(3) ?? "1.0.0";
    }
}
