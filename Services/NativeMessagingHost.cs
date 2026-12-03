using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastDownloadManager.Services;

public static class NativeMessagingHost
{
    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(2) };
    public const string ActivationEventName = @"Global\FastDownloadManager_SingleInstance_Activate";

    public static async Task<BrowserDownloadRequest?> ReadRequestAsync(
        Stream input,
        CancellationToken cancellationToken = default)
    {
        byte[]? body = await NativeMessagingProtocol.ReadFrameAsync(input, cancellationToken);
        if (body == null)
            return null;

        BrowserDownloadRequest request = JsonSerializer.Deserialize<BrowserDownloadRequest>(
                                      body,
                                      new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
                                  ?? throw new InvalidDataException("Browser request was empty.");
        if (!string.Equals(request.Action, "download", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(request.Action, "ytdlp", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(request.Action, "download_torrent", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unsupported browser handoff action: {request.Action}");
        if (!IsValidRequestUrl(request.Action, request.Url))
            throw new InvalidDataException("The browser handoff URL is invalid for the requested download type.");
        return request;
    }

    public static async Task ForwardToRunningInstanceAsync(
        BrowserDownloadRequest request,
        CancellationToken cancellationToken = default)
    {
        const string endpoint = "http://127.0.0.1:45892/download";
        HttpRequestException? lastConnectionError = null;
        for (int attempt = 0; attempt < 12; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using HttpResponseMessage response = await HttpClient.PostAsJsonAsync(endpoint, request, cancellationToken);
                string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
                using JsonDocument document = JsonDocument.Parse(responseBody);
                bool accepted = response.IsSuccessStatusCode &&
                                document.RootElement.TryGetProperty("accepted", out JsonElement acceptedElement) &&
                                acceptedElement.ValueKind == JsonValueKind.True;
                if (!accepted)
                {
                    string error = document.RootElement.TryGetProperty("error", out JsonElement errorElement)
                        ? errorElement.GetString() ?? "The existing application rejected the request."
                        : "The existing application rejected the request.";
                    throw new InvalidOperationException(error);
                }
                return;
            }
            catch (HttpRequestException ex)
            {
                lastConnectionError = ex;
                await Task.Delay(TimeSpan.FromMilliseconds(250 + attempt * 150), cancellationToken);
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                lastConnectionError = new HttpRequestException("Timed out connecting to the existing application.", ex);
                await Task.Delay(TimeSpan.FromMilliseconds(250 + attempt * 150), cancellationToken);
            }
        }

        throw new IOException("Could not forward the browser download to the running application.", lastConnectionError);
    }

    public static Task WriteResponseAsync(Stream output, object response, CancellationToken cancellationToken = default) =>
        NativeMessagingProtocol.WriteFrameAsync(output, response, cancellationToken);

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static bool IsValidRequestUrl(string action, string value)
    {
        if (string.Equals(action, "download_torrent", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(value, UriKind.Absolute, out Uri? magnet) &&
            string.Equals(magnet.Scheme, "magnet", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(magnet.Query))
            return true;

        if (!IsHttpUrl(value))
            return false;

        return !string.Equals(action, "download_torrent", StringComparison.OrdinalIgnoreCase) ||
               Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) &&
               uri.AbsolutePath.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase);
    }
}
