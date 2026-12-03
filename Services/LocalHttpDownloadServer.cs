using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastDownloadManager.Services;

public sealed class LocalHttpDownloadServer : IDisposable
{
    private const int MaximumRequestBytes = 64 * 1024;
    private const string Prefix = "http://127.0.0.1:45892/";
    private readonly Func<BrowserDownloadRequest, Task> _onRequest;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly HashSet<string> _allowedExtensionIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _extensionIdsLock = new();
    private Task? _serverTask;

    public event Action<Exception>? Failed;

    public LocalHttpDownloadServer(Func<BrowserDownloadRequest, Task> onRequest, string defaultExtensionId)
    {
        _onRequest = onRequest;
        AllowExtensionId(defaultExtensionId);
        _listener.Prefixes.Add(Prefix);
    }

    public void AllowExtensionId(string extensionId)
    {
        if (extensionId.Length != 32 || extensionId.Any(character => character < 'a' || character > 'p'))
            throw new ArgumentException("Extension ID must be 32 lowercase characters from a through p.", nameof(extensionId));

        lock (_extensionIdsLock)
            _allowedExtensionIds.Add(extensionId);
    }

    public void Start()
    {
        _serverTask = Task.Run(() => ServeAsync(_cancellation.Token));
    }

    private async Task ServeAsync(CancellationToken cancellationToken)
    {
        try
        {
            _listener.Start();
            while (!cancellationToken.IsCancellationRequested)
            {
                HttpListenerContext context = await _listener.GetContextAsync().WaitAsync(cancellationToken);
                _ = HandleRequestSafelyAsync(context);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (HttpListenerException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Failed?.Invoke(ex);
        }
    }

    private async Task HandleRequestSafelyAsync(HttpListenerContext context)
    {
        try
        {
            await HandleRequestAsync(context);
        }
        catch (Exception ex)
        {
            Failed?.Invoke(ex);
            try
            {
                context.Response.Close();
            }
            catch (HttpListenerException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context)
    {
        HttpListenerResponse response = context.Response;
        AddCorsHeaders(response);
        string? origin = context.Request.Headers["Origin"];
        bool isLocalNativeHostRequest = origin == null &&
                                        context.Request.RemoteEndPoint is IPEndPoint endpoint &&
                                        IPAddress.IsLoopback(endpoint.Address) &&
                                        string.Equals(context.Request.Url?.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase);
        if (!isLocalNativeHostRequest && !IsAllowedOrigin(origin))
        {
            await WriteJsonAsync(response, HttpStatusCode.Forbidden, new { accepted = false, error = "Unregistered browser extension origin." });
            return;
        }

        if (context.Request.HttpMethod == "OPTIONS")
        {
            if (context.Request.Url?.AbsolutePath != "/download")
            {
                await WriteJsonAsync(response, HttpStatusCode.NotFound, new { accepted = false, error = "Endpoint not found." });
                return;
            }
            response.StatusCode = (int)HttpStatusCode.NoContent;
            response.Close();
            return;
        }

        if (context.Request.HttpMethod != "POST" || context.Request.Url?.AbsolutePath != "/download")
        {
            await WriteJsonAsync(response, HttpStatusCode.NotFound, new { accepted = false, error = "Endpoint not found." });
            return;
        }

        if (context.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true)
        {
            await WriteJsonAsync(response, HttpStatusCode.UnsupportedMediaType, new { accepted = false, error = "Content-Type must be application/json." });
            return;
        }

        try
        {
            byte[] body = await ReadLimitedBodyAsync(context.Request);
            BrowserDownloadRequest request = JsonSerializer.Deserialize<BrowserDownloadRequest>(
                body,
                new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
                ?? throw new JsonException("Browser bridge request was empty.");
            if (!string.Equals(request.Action, "download", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(request.Action, "ytdlp", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(request.Action, "download_torrent", StringComparison.OrdinalIgnoreCase))
                throw new JsonException("Unsupported browser handoff action.");
            if (!IsValidRequestUrl(request.Action, request.Url))
                throw new JsonException("The browser handoff URL is invalid for the requested download type.");

            await _onRequest(request);
            await WriteJsonAsync(response, HttpStatusCode.OK, new { accepted = true });
        }
        catch (PayloadTooLargeException ex)
        {
            await WriteJsonAsync(response, HttpStatusCode.RequestEntityTooLarge, new { accepted = false, error = ex.Message });
        }
        catch (JsonException ex)
        {
            await WriteJsonAsync(response, HttpStatusCode.BadRequest, new { accepted = false, error = ex.Message });
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(response, HttpStatusCode.InternalServerError, new { accepted = false, error = ex.Message });
        }
    }

    private async Task<byte[]> ReadLimitedBodyAsync(HttpListenerRequest request)
    {
        if (request.ContentLength64 > MaximumRequestBytes)
            throw new PayloadTooLargeException($"Request body exceeds {MaximumRequestBytes} bytes.");

        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        int read;
        while ((read = await request.InputStream.ReadAsync(chunk)) > 0)
        {
            if (buffer.Length + read > MaximumRequestBytes)
                throw new PayloadTooLargeException($"Request body exceeds {MaximumRequestBytes} bytes.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private bool IsAllowedOrigin(string? origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri) ||
            !string.Equals(uri.Scheme, "chrome-extension", StringComparison.OrdinalIgnoreCase))
            return false;

        lock (_extensionIdsLock)
            return _allowedExtensionIds.Contains(uri.Host);
    }

    private static void AddCorsHeaders(HttpListenerResponse response)
    {
        response.Headers["Access-Control-Allow-Origin"] = "*";
        response.Headers["Access-Control-Allow-Methods"] = "POST, OPTIONS";
        response.Headers["Access-Control-Allow-Headers"] = "Content-Type";
        response.Headers["Access-Control-Max-Age"] = "600";
        response.Headers["Access-Control-Allow-Private-Network"] = "true";
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, HttpStatusCode status, object payload)
    {
        response.StatusCode = (int)status;
        response.ContentType = "application/json; charset=utf-8";
        byte[] content = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        response.ContentLength64 = content.Length;
        try
        {
            await response.OutputStream.WriteAsync(content);
        }
        finally
        {
            response.Close();
        }
    }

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

    public void Dispose()
    {
        _cancellation.Cancel();
        _listener.Close();
        _cancellation.Dispose();
    }

    private sealed class PayloadTooLargeException(string message) : Exception(message)
    {
    }
}
