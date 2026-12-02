using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Huishoudboek.Service;

internal sealed record InvoiceGmailCredentials(string ClientId, string ClientSecret, string RefreshToken);
internal sealed record GmailMessage(string Id, string[]? LabelIds, string? Raw);
internal sealed record GmailMessageList(GmailMessage[]? Messages, string? NextPageToken);
internal sealed record GmailLabel(string Id, string Name, string? Type);

internal sealed class GmailRequestException(HttpStatusCode status, string message) : InvalidOperationException(message)
{
    public HttpStatusCode Status { get; } = status;
}

internal sealed class InvoiceGmailClient(HttpClient http)
{
    public const string Scope = "https://www.googleapis.com/auth/gmail.modify";
    private const string Api = "https://gmail.googleapis.com/gmail/v1/users/me/";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record TokenResponse([property: JsonPropertyName("access_token")] string? AccessToken, string? Scope);
    private sealed record Profile(string EmailAddress);

    public async Task<string> AuthenticateAsync(InvoiceGmailCredentials credentials, string mailbox, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://oauth2.googleapis.com/token");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["client_id"] = credentials.ClientId, ["client_secret"] = credentials.ClientSecret,
            ["refresh_token"] = credentials.RefreshToken
        });
        var result = await SendAsync<TokenResponse>(request, 32768, token);
        if (string.IsNullOrEmpty(result.AccessToken) || result.Scope is { } scope && scope != Scope)
            throw new InvalidOperationException("Machtig alleen de Gmail-machtiging gmail.modify voor de facturenmailbox.");
        var profile = await GetAsync<Profile>("profile", result.AccessToken, 32768, token);
        if (!string.Equals(profile.EmailAddress, mailbox, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Google heeft een andere mailbox gemachtigd dan het opgegeven facturenadres.");
        return result.AccessToken;
    }

    public Task<GmailMessageList> ListAsync(string access, string? page, CancellationToken token) => GetAsync<GmailMessageList>(
        "messages?maxResults=100&q=-in%3Asent%20-in%3Adrafts" + (page == null ? "" : "&pageToken=" + Uri.EscapeDataString(page)), access, 65536, token);

    public Task<GmailMessage> MessageAsync(string access, string id, CancellationToken token) =>
        GetAsync<GmailMessage>("messages/" + Uri.EscapeDataString(id) + "?format=raw", access, 40 * 1024 * 1024, token);

    public static byte[] Decode(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));
    }

    public async Task<string> PaidLabelAsync(string access, string label, CancellationToken token)
    {
        var list = await GetAsync<JsonElement>("labels", access, 256 * 1024, token);
        if (list.TryGetProperty("labels", out var labels))
        {
            var existing = labels.Deserialize<GmailLabel[]>(Json)?.FirstOrDefault(l => l.Type == "user" &&
                string.Equals(l.Name, label, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return existing.Id;
        }
        return (await PostAsync<GmailLabel>("labels", access, new { name = label }, 32768, token)).Id;
    }

    public async Task ModifyAsync(string access, string message, string? add, bool markRead, CancellationToken token)
    {
        var updated = await PostAsync<GmailMessage>("messages/" + Uri.EscapeDataString(message) + "/modify?fields=id,labelIds", access, new
        {
            addLabelIds = add == null ? Array.Empty<string>() : [add], removeLabelIds = markRead ? new[] { "UNREAD" } : []
        }, 65536, token);
        if (updated.Id != message || add != null && updated.LabelIds?.Contains(add) != true ||
            markRead && updated.LabelIds?.Contains("UNREAD") == true)
            throw new InvalidDataException("Gmail heeft de wijziging van het bericht niet bevestigd.");
    }

    private async Task<T> GetAsync<T>(string path, string access, int max, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Api + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        return await SendAsync<T>(request, max, token);
    }

    private async Task<T> PostAsync<T>(string path, string access, object data, int max, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Api + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        request.Content = JsonContent.Create(data);
        return await SendAsync<T>(request, max, token);
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, int max, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            var action = request.RequestUri?.Host == "oauth2.googleapis.com" ? "Google OAuth" : "Gmail";
            throw new GmailRequestException(response.StatusCode, $"{action} antwoordt met HTTP {(int)response.StatusCode}. Controleer de machtiging of probeer later opnieuw.");
        }
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var bytes = await InvoiceAdministration.ReadLimitedAsync(stream, max, timeout.Token);
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidDataException("Gmail gaf een onleesbaar antwoord.");
    }
}
