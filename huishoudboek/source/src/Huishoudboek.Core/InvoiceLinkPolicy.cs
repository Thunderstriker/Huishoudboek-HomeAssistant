using System.Globalization;

namespace Huishoudboek.Core;

public static class InvoiceLinkPolicy
{
    public const int MaximumHostListLength = 2048;
    public const int MaximumPathLength = 1000;
    private const int MaximumUrlLength = 8192;

    public static InvoiceSender Normalize(InvoiceSender sender)
    {
        if (sender.DownloadHosts is not { Length: <= MaximumHostListLength } || sender.DownloadPath is not { Length: <= MaximumPathLength })
            throw new InvalidOperationException("Controleer de downloadhosts en het factuurpad.");

        var hosts = sender.DownloadHosts.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(NormalizeHost).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (hosts.Length > 8 || sender.DownloadLinkedPdfs && hosts.Length == 0)
            throw new InvalidOperationException("Geef één tot acht toegestane downloadhosts op, één per regel.");

        var path = sender.DownloadPath.Trim();
        if (path.Length > 0 && (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) || path.Contains('?') ||
            !TryHttpsUrl("https://example.com" + path, out var url) || url.AbsolutePath != path))
            throw new InvalidOperationException("Geef een exact factuurpad op dat met / begint, zonder query of fragment.");

        return sender with { DownloadHosts = string.Join('\n', hosts), DownloadPath = path };
    }

    private static string NormalizeHost(string value)
    {
        if (value.EndsWith('.')) value = value[..^1];
        try
        {
            var host = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(value).ToLowerInvariant();
            if (IsDnsHost(host)) return host;
        }
        catch (ArgumentException) { }
        throw new InvalidOperationException("Geef exacte DNS-hostnamen op, zonder URL, poort of jokertekens.");
    }

    public static bool IsDnsHost(string host) => host.Length is > 0 and <= 253 && host.Contains('.') &&
        Uri.CheckHostName(host) == UriHostNameType.Dns && host.Split('.').All(label => label.Length is > 0 and <= 63 &&
            label[0] != '-' && label[^1] != '-' && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));

    public static bool TryAllowedUrl(InvoiceSender sender, string value, out Uri url)
    {
        url = null!;
        if (!sender.DownloadLinkedPdfs || !TryHttpsUrl(value, out var parsed) ||
            !sender.DownloadHosts.Split('\n').Contains(parsed.IdnHost, StringComparer.OrdinalIgnoreCase) ||
            sender.DownloadPath.Length > 0 && sender.DownloadPath != parsed.AbsolutePath) return false;

        url = parsed;
        return true;
    }

    private static bool TryHttpsUrl(string value, out Uri url)
    {
        url = null!;
        const string prefix = "https://";
        if (!ValidUrlText(value) || !value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var authority = value.AsSpan(prefix.Length);
        var end = authority.IndexOfAny('/', '?', '#');
        if (end >= 0) authority = authority[..end];
        var queryStart = value.IndexOf('?');
        if (authority.Contains('@') || authority.EndsWith(":") || (queryStart >= 0 && value[queryStart..].Any(c => !char.IsAscii(c))) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var parsed) || !parsed.IsWellFormedOriginalString() ||
            parsed.Port != 443 || parsed.HostNameType != UriHostNameType.Dns || !IsDnsHost(parsed.IdnHost)) return false;

        url = parsed;
        return true;
    }

    public static bool ValidUrlText(string value) => value.Length is > 0 and <= MaximumUrlLength &&
        !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '\\' or '#');
}
