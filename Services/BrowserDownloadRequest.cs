using System.Text.Json.Serialization;

namespace FastDownloadManager.Services;

public sealed class BrowserDownloadRequest
{
    [JsonPropertyName("action")]
    public string Action { get; set; } = "download";

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("pageUrl")]
    public string PageUrl { get; set; } = string.Empty;

    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("quality")]
    public string Quality { get; set; } = string.Empty;

    [JsonPropertyName("referer")]
    public string Referer { get; set; } = string.Empty;

    [JsonPropertyName("userAgent")]
    public string UserAgent { get; set; } = string.Empty;
}
