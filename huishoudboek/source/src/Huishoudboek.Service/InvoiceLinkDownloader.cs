using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Huishoudboek.Core;
using Huishoudboek.Infrastructure;

namespace Huishoudboek.Service;

internal sealed class InvoiceLinkDownloader(HttpMessageHandler handler, TimeSpan? downloadTimeout = null) : IDisposable
{
    private const int MaximumRedirects = 2;
    private readonly HttpClient _http = new(handler) { Timeout = Timeout.InfiniteTimeSpan };

    private static readonly IPNetwork[] NonPublicV4 = Networks(
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
        "168.63.129.16/32", // Azure platform virtual address
        "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15", "198.51.100.0/24",
        "203.0.113.0/24", "224.0.0.0/3");
    private static readonly IPNetwork GlobalUnicastV6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] NonPublicV6 = Networks("2001::/23", "2001:db8::/32", "2002::/16", "2620:4f:8000::/48", "3fff::/20");

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        Credentials = null,
        ActivityHeadersPropagator = null,
        MaxResponseHeadersLength = 16,
        MaxResponseDrainSize = 0,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.Zero,
        // Keep TLS identity checks, but don't fetch certificate-supplied URLs outside the download policy.
        SslOptions = new SslClientAuthenticationOptions
        {
            CertificateChainPolicy = new X509ChainPolicy { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck }
        },
        ConnectCallback = (context, token) => ConnectPublicAsync(context.DnsEndPoint, Dns.GetHostAddressesAsync, ConnectSocketAsync, token)
    };

    public async Task<ReceiptDocument?> DownloadAsync(InvoiceSender sender, Uri link, string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(downloadTimeout ?? TimeSpan.FromSeconds(10));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var target = link.OriginalString;
        try
        {
            for (var hop = 0; hop <= MaximumRedirects; hop++)
            {
                if (!InvoiceLinkPolicy.TryAllowedUrl(sender, target, out var url)) return null;
                var requestUrl = RequestUrl(url);
                if (!seen.Add(requestUrl)) return null;

                // The path is already canonical and checked. Keep the validated ASCII query byte for byte for signed links.
                var requestUri = new Uri(requestUrl, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
                using var request = new HttpRequestMessage(HttpMethod.Get, requestUri) { VersionPolicy = HttpVersionPolicy.RequestVersionExact };
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or
                    HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (hop == MaximumRedirects || response.Headers.Location is not { } location ||
                        !TryRedirect(url, location.OriginalString, out target)) return null;
                    continue;
                }

                var length = response.Content.Headers.ContentLength;
                if (response.StatusCode != HttpStatusCode.OK || length is <= 0 or > PurchaseReceipts.MaximumDocumentBytes) return null;
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                var bytes = await InvoiceAdministration.ReadLimitedAsync(stream, PurchaseReceipts.MaximumDocumentBytes, timeout.Token);
                if (length != null && length != bytes.Length) return null;
                timeout.Token.ThrowIfCancellationRequested();
                return ReceiptDocuments.Create(Guid.Empty, name, bytes);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or FormatException or OperationCanceledException)
        {
            // Network errors can include the request target. Report only the sanitized review reason in Gmail sync.
            token.ThrowIfCancellationRequested();
        }
        return null;
    }

    internal static string RequestUrl(Uri url)
    {
        var queryStart = url.OriginalString.IndexOf('?');
        return "https://" + url.IdnHost.ToLowerInvariant() + url.AbsolutePath + (queryStart < 0 ? "" : url.OriginalString[queryStart..]);
    }

    private static bool TryRedirect(Uri current, string location, out string target)
    {
        target = "";
        if (!InvoiceLinkPolicy.ValidUrlText(location)) return false;
        var separator = location.AsSpan().IndexOfAny(':', '/', '?');
        if (separator >= 0 && location[separator] == ':') target = location;
        else if (location.StartsWith("//", StringComparison.Ordinal)) target = "https:" + location;
        else if (Uri.TryCreate(current, location, out var resolved)) target = resolved.OriginalString;
        return target.Length > 0;
    }

    internal static async ValueTask<Stream> ConnectPublicAsync(DnsEndPoint endpoint, Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> connect, CancellationToken token)
    {
        if (endpoint.Port != 443 || !InvoiceLinkPolicy.IsDnsHost(endpoint.Host)) throw new HttpRequestException("Ongeldige PDF-downloadbestemming.");
        // Query the exact DNS name, without the machine's search suffixes. Pin the socket to an address from this answer.
        var addresses = (await resolve(endpoint.Host + ".", token)).Select(ip => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).Distinct().ToArray();
        if (addresses.Length == 0 || addresses.Any(ip => !IsPublic(ip))) throw new HttpRequestException("Ongeldige PDF-downloadbestemming.");

        foreach (var address in addresses.Take(8))
        {
            token.ThrowIfCancellationRequested();
            try { return await connect(new(address, endpoint.Port), token); }
            catch (SocketException) { }
        }
        token.ThrowIfCancellationRequested();
        throw new HttpRequestException("De PDF-downloadbestemming is onbereikbaar.");
    }

    private static bool IsPublic(IPAddress ip) => ip.AddressFamily switch
    {
        AddressFamily.InterNetwork => !NonPublicV4.Any(network => network.Contains(ip)),
        AddressFamily.InterNetworkV6 => ip.ScopeId == 0 && GlobalUnicastV6.Contains(ip) && !NonPublicV6.Any(network => network.Contains(ip)),
        _ => false
    };

    private static async ValueTask<Stream> ConnectSocketAsync(IPEndPoint endpoint, CancellationToken token)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    private static IPNetwork[] Networks(params string[] values) => values.Select(IPNetwork.Parse).ToArray();

    public void Dispose() => _http.Dispose();
}
