using System.IO;

namespace FastDownloadManager.Models;

public class AppSettings
{
    public static string SettingsFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FastDownloadManager",
        "settings.json");

    public string DefaultDownloadFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads",
        "FastDownloadManager");

    public int DefaultThreadCount { get; set; } = 8;
    public int MaxConcurrentDownloads { get; set; } = 3;
    public long SpeedLimitBytesPerSecond { get; set; }
    public string BrowserCookiesForYtDlp { get; set; } = "None";
    public string BrowserExtensionId { get; set; } = "ncmpepndkannpanfgljkialkjpeinedb";
    public List<CustomBrowserSettings> CustomBrowsers { get; set; } = new();
    public List<string>? EnabledBrowserPaths { get; set; }
}
