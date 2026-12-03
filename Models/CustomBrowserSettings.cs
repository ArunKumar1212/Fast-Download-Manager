namespace FastDownloadManager.Models;

public sealed class CustomBrowserSettings
{
    public string DisplayName { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;
    public string BrowserFamily { get; set; } = "Chromium";
    public bool Enabled { get; set; } = true;
}
