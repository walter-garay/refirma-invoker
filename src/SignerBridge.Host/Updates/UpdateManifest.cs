using System.Text.Json.Serialization;

namespace SignerBridge.Host.Updates;

public sealed record UpdateReleaseInfo(
    string Version,
    string Tag,
    string AssetName,
    string DownloadUrl,
    string? Sha256,
    DateTimeOffset? PublishedAt = null);

public sealed record LatestManifestDto
{
    [JsonPropertyName("version")]
    public string? Version { get; init; }

    [JsonPropertyName("tag")]
    public string? Tag { get; init; }

    [JsonPropertyName("assetName")]
    public string? AssetName { get; init; }

    [JsonPropertyName("downloadUrl")]
    public string? DownloadUrl { get; init; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; init; }

    [JsonPropertyName("publishedAt")]
    public DateTimeOffset? PublishedAt { get; init; }
}

public static class SemVerComparer
{
    public static bool TryParse(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string cleaned = raw.Trim().TrimStart('v', 'V');
        int dashIdx = cleaned.IndexOfAny(['-', '+']);
        if (dashIdx >= 0)
            cleaned = cleaned[..dashIdx];

        string[] parts = cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 2 or > 4)
            return false;

        int[] nums = new int[4];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out int n) || n < 0)
                return false;
            nums[i] = n;
        }

        version = new Version(nums[0], nums[1], nums[2], nums[3]);
        return true;
    }

    public static bool IsNewer(string? candidateVersion, string? currentVersion)
    {
        if (!TryParse(candidateVersion, out var candidate) || !TryParse(currentVersion, out var current))
            return false;

        return candidate > current;
    }

    public static string? ParseSha256FromSums(string sha256SumsContent, string assetName)
    {
        if (string.IsNullOrWhiteSpace(sha256SumsContent) || string.IsNullOrWhiteSpace(assetName))
            return null;

        foreach (var rawLine in sha256SumsContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                continue;

            // Standard sha256sum format: "<64-hex>  <filename>" or "<64-hex> *<filename>"
            var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2)
                continue;

            string hash = tokens[0].Trim();
            string file = tokens[^1].Trim().TrimStart('*');
            if (hash.Length == 64 &&
                hash.All(Uri.IsHexDigit) &&
                file.Equals(assetName, StringComparison.OrdinalIgnoreCase))
            {
                return hash.ToLowerInvariant();
            }
        }

        return null;
    }
}
