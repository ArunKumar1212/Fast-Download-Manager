using System.IO;
using System.Security;
using System.Text.Json;
using FastDownloadManager.Models;
using Microsoft.Win32;

namespace FastDownloadManager.Services;

public sealed class BrowserIntegrationEntry
{
    public string DisplayName { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;
    public string BrowserFamily { get; set; } = string.Empty;
    public string IntegrationStatus { get; set; } = "Not registered";
    public bool Enabled { get; set; }
    public bool IsCustom { get; set; }
}

public sealed class BrowserIntegrationService
{
    private const string HostName = "com.fastdownloadmanager.native";
    private const string ChromeStoreUpdateUrl = "https://clients2.google.com/service/update2/crx";
    private const string EdgeStoreUpdateUrl = "https://edge.microsoft.com/extensionwebstorebase/v1/crx";
    public const string DefaultExtensionId = "ncmpepndkannpanfgljkialkjpeinedb";
    public static IReadOnlyList<string> SupportedFamilies { get; } =
        new[] { "Chrome", "Edge", "Brave", "Vivaldi", "Opera", "Firefox", "Chromium" };

    private static readonly IReadOnlyDictionary<string, string> NativeMessagingRegistryPaths =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Chrome"] = @"Software\Google\Chrome\NativeMessagingHosts\com.fastdownloadmanager.native",
            ["Edge"] = @"Software\Microsoft\Edge\NativeMessagingHosts\com.fastdownloadmanager.native",
            ["Brave"] = @"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\com.fastdownloadmanager.native",
            ["Vivaldi"] = @"Software\Vivaldi\NativeMessagingHosts\com.fastdownloadmanager.native",
            ["Opera"] = @"Software\Opera Software\NativeMessagingHosts\com.fastdownloadmanager.native",
            ["Firefox"] = @"Software\Mozilla\NativeMessagingHosts\com.fastdownloadmanager.native",
            ["Chromium"] = @"Software\Google\Chrome\NativeMessagingHosts\com.fastdownloadmanager.native"
        };

    private static readonly IReadOnlyDictionary<string, (string RegistryPath, string UpdateUrl)> ExternalExtensionPaths =
        new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["Chrome"] = (@"Software\Google\Chrome\Extensions", ChromeStoreUpdateUrl),
            ["Edge"] = (@"Software\Microsoft\Edge\Extensions", EdgeStoreUpdateUrl),
            ["Brave"] = (@"Software\BraveSoftware\Brave-Browser\Extensions", ChromeStoreUpdateUrl)
        };

    public IReadOnlyList<BrowserIntegrationEntry> ScanBrowsers(AppSettings settings, string extensionId = DefaultExtensionId)
    {
        var entries = new Dictionary<string, BrowserIntegrationEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (BrowserInstallation installation in DiscoverInstallations())
        {
            string path = NormalizePath(installation.ExecutablePath);
            entries.TryAdd(path, new BrowserIntegrationEntry
            {
                DisplayName = installation.DisplayName,
                ExecutablePath = path,
                BrowserFamily = installation.BrowserFamily,
                Enabled = settings.EnabledBrowserPaths == null ||
                          settings.EnabledBrowserPaths.Contains(path, StringComparer.OrdinalIgnoreCase)
            });
        }

        foreach (CustomBrowserSettings custom in settings.CustomBrowsers ?? new List<CustomBrowserSettings>())
        {
            if (string.IsNullOrWhiteSpace(custom.ExecutablePath))
                continue;

            string path = NormalizePath(custom.ExecutablePath);
            entries.TryAdd(path, new BrowserIntegrationEntry
            {
                DisplayName = string.IsNullOrWhiteSpace(custom.DisplayName)
                    ? Path.GetFileNameWithoutExtension(path)
                    : custom.DisplayName,
                ExecutablePath = path,
                BrowserFamily = NormalizeFamily(custom.BrowserFamily),
                Enabled = settings.EnabledBrowserPaths == null
                    ? custom.Enabled
                    : settings.EnabledBrowserPaths.Contains(path, StringComparer.OrdinalIgnoreCase),
                IsCustom = true
            });
        }

        foreach (BrowserIntegrationEntry entry in entries.Values)
            entry.IntegrationStatus = GetIntegrationStatus(entry.BrowserFamily, extensionId);
        return entries.Values.OrderBy(entry => entry.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string GuessBrowserFamily(string executablePath) =>
        GetBrowserFamily($"{Path.GetFileName(executablePath)} {executablePath}") ?? "Chromium";

    public string RegisterEnabledBrowsers(AppSettings settings, string extensionId)
    {
        ValidateExtensionId(extensionId);
        IReadOnlyList<BrowserIntegrationEntry> entries = ScanBrowsers(settings, extensionId);
        List<BrowserIntegrationEntry> enabledEntries = entries.Where(entry => entry.Enabled).ToList();
        settings.EnabledBrowserPaths = enabledEntries
            .Select(entry => NormalizePath(entry.ExecutablePath))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        settings.CustomBrowsers = enabledEntries
            .Where(entry => entry.IsCustom)
            .Select(entry => new CustomBrowserSettings
            {
                DisplayName = entry.DisplayName,
                ExecutablePath = entry.ExecutablePath,
                BrowserFamily = NormalizeFamily(entry.BrowserFamily),
                Enabled = true
            })
            .Concat(settings.CustomBrowsers
                .Where(custom => !enabledEntries.Any(entry =>
                    string.Equals(NormalizePath(entry.ExecutablePath), NormalizePath(custom.ExecutablePath), StringComparison.OrdinalIgnoreCase)))
                .Select(custom => new CustomBrowserSettings
                {
                    DisplayName = custom.DisplayName,
                    ExecutablePath = custom.ExecutablePath,
                    BrowserFamily = NormalizeFamily(custom.BrowserFamily),
                    Enabled = false
                }))
            .ToList();

        UnregisterBrowsers(extensionId);
        List<BrowserIntegrationEntry> available = enabledEntries
            .Where(entry => File.Exists(entry.ExecutablePath))
            .ToList();
        if (available.Count == 0)
            return string.Empty;

        bool hasFirefox = available.Any(entry => entry.BrowserFamily == "Firefox");
        bool hasChromium = available.Any(entry => entry.BrowserFamily != "Firefox");
        string? chromiumManifest = hasChromium ? WriteNativeHostManifest(extensionId, firefox: false) : null;
        string? firefoxManifest = hasFirefox ? WriteNativeHostManifest(extensionId, firefox: true) : null;

        foreach (string family in available.Select(entry => NormalizeFamily(entry.BrowserFamily)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!NativeMessagingRegistryPaths.TryGetValue(family, out string? registryPath))
                continue;
            string manifestPath = family == "Firefox" ? firefoxManifest! : chromiumManifest!;
            SetCurrentUserRegistryValue(registryPath, string.Empty, manifestPath);
        }

        foreach (string family in available.Select(entry => NormalizeFamily(entry.BrowserFamily)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (ExternalExtensionPaths.TryGetValue(family, out var external))
                SetCurrentUserRegistryValue($"{external.RegistryPath}\\{extensionId}", "update_url", external.UpdateUrl);
        }

        return chromiumManifest ?? firefoxManifest ?? string.Empty;
    }

    public void UnregisterBrowsers(string extensionId = DefaultExtensionId)
    {
        ValidateExtensionId(extensionId);
        foreach (string registryPath in NativeMessagingRegistryPaths.Values.Distinct(StringComparer.OrdinalIgnoreCase))
            DeleteCurrentUserRegistryKey(registryPath);
        foreach (string registryPath in ExternalExtensionPaths.Values
                     .Select(value => $"{value.RegistryPath}\\{extensionId}")
                     .Distinct(StringComparer.OrdinalIgnoreCase))
            DeleteCurrentUserRegistryKey(registryPath);

        string nativeDirectory = GetNativeMessagingDirectory();
        foreach (string file in Directory.Exists(nativeDirectory)
                     ? Directory.GetFiles(nativeDirectory, "FastDownloadManager.NativeHost*.json")
                     : Array.Empty<string>())
            File.Delete(file);
    }

    private static IEnumerable<BrowserInstallation> DiscoverInstallations()
    {
        foreach (RegistryHive hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (RegistryView view in RegistryViews())
            {
                using RegistryKey? root = TryOpenRegistryRoot(hive, view);
                if (root == null)
                    continue;

                using RegistryKey? startMenu = TryOpenSubKey(root, @"SOFTWARE\Clients\StartMenuInternet");
                if (startMenu != null)
                {
                    foreach (string browserKeyName in startMenu.GetSubKeyNames())
                    {
                        using RegistryKey? commandKey = TryOpenSubKey(
                            root,
                            $@"SOFTWARE\Clients\StartMenuInternet\{browserKeyName}\shell\open\command");
                        string? command = commandKey?.GetValue(null) as string;
                        if (string.IsNullOrWhiteSpace(command))
                            continue;

                        string executablePath = ExtractExecutablePath(command);
                        string? family = GetBrowserFamily($"{browserKeyName} {executablePath}");
                        if (family != null && File.Exists(executablePath))
                            yield return new BrowserInstallation(GetDisplayName(family), family, executablePath);
                    }
                }

                foreach ((string executableName, string family) in AppPathExecutables())
                {
                    using RegistryKey? appPath = TryOpenSubKey(
                        root,
                        $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{executableName}");
                    string? executable = appPath?.GetValue(null) as string;
                    if (!string.IsNullOrWhiteSpace(executable))
                    {
                        string path = ExtractExecutablePath(executable);
                        if (File.Exists(path))
                            yield return new BrowserInstallation(GetDisplayName(family), family, path);
                    }
                }
            }
        }

        foreach (BrowserInstallation installation in StandardInstallations())
        {
            if (File.Exists(installation.ExecutablePath))
                yield return installation;
        }
    }

    private static IEnumerable<BrowserInstallation> StandardInstallations()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        foreach (string root in new[] { programFiles, programFilesX86, localAppData, appData }.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            yield return new BrowserInstallation("Google Chrome", "Chrome", Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe"));
            yield return new BrowserInstallation("Microsoft Edge", "Edge", Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe"));
            yield return new BrowserInstallation("Brave Browser", "Brave", Path.Combine(root, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"));
            yield return new BrowserInstallation("Vivaldi", "Vivaldi", Path.Combine(root, "Vivaldi", "Application", "vivaldi.exe"));
            yield return new BrowserInstallation("Opera", "Opera", Path.Combine(root, "Programs", "Opera", "launcher.exe"));
            yield return new BrowserInstallation("Mozilla Firefox", "Firefox", Path.Combine(root, "Mozilla Firefox", "firefox.exe"));
        }
        yield return new BrowserInstallation("Opera", "Opera", Path.Combine(programFiles, "Opera", "launcher.exe"));
        yield return new BrowserInstallation("Opera", "Opera", Path.Combine(programFilesX86, "Opera", "launcher.exe"));
    }

    private static IEnumerable<(string ExecutableName, string Family)> AppPathExecutables()
    {
        yield return ("chrome.exe", "Chrome");
        yield return ("msedge.exe", "Edge");
        yield return ("brave.exe", "Brave");
        yield return ("vivaldi.exe", "Vivaldi");
        yield return ("opera.exe", "Opera");
        yield return ("launcher.exe", "Opera");
        yield return ("firefox.exe", "Firefox");
    }

    private static IEnumerable<RegistryView> RegistryViews()
    {
        yield return RegistryView.Registry64;
        yield return RegistryView.Registry32;
    }

    private static RegistryKey? TryOpenRegistryRoot(RegistryHive hive, RegistryView view)
    {
        try
        {
            return RegistryKey.OpenBaseKey(hive, view);
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static RegistryKey? TryOpenSubKey(RegistryKey root, string path)
    {
        try
        {
            return root.OpenSubKey(path);
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? GetBrowserFamily(string value)
    {
        if (value.Contains("brave", StringComparison.OrdinalIgnoreCase)) return "Brave";
        if (value.Contains("edge", StringComparison.OrdinalIgnoreCase) || value.Contains("msedge", StringComparison.OrdinalIgnoreCase)) return "Edge";
        if (value.Contains("vivaldi", StringComparison.OrdinalIgnoreCase)) return "Vivaldi";
        if (value.Contains("opera", StringComparison.OrdinalIgnoreCase)) return "Opera";
        if (value.Contains("firefox", StringComparison.OrdinalIgnoreCase) || value.Contains("mozilla", StringComparison.OrdinalIgnoreCase)) return "Firefox";
        if (value.Contains("chrome", StringComparison.OrdinalIgnoreCase) || value.Contains("google", StringComparison.OrdinalIgnoreCase)) return "Chrome";
        if (value.Contains("chromium", StringComparison.OrdinalIgnoreCase)) return "Chromium";
        return null;
    }

    private static string NormalizeFamily(string? family) =>
        SupportedFamilies.FirstOrDefault(value => string.Equals(value, family, StringComparison.OrdinalIgnoreCase))
        ?? "Chromium";

    private static string GetDisplayName(string family) => family switch
    {
        "Chrome" => "Google Chrome",
        "Edge" => "Microsoft Edge",
        "Brave" => "Brave Browser",
        "Firefox" => "Mozilla Firefox",
        _ => family
    };

    private static string ExtractExecutablePath(string command)
    {
        string value = Environment.ExpandEnvironmentVariables(command.Trim());
        int executableEnd = value.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (executableEnd >= 0)
            value = value[..(executableEnd + 4)];
        return value.Trim().Trim('"');
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(path)).TrimEnd(Path.DirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return path.Trim();
        }
    }

    private static string GetIntegrationStatus(string family, string extensionId)
    {
        if (!NativeMessagingRegistryPaths.TryGetValue(NormalizeFamily(family), out string? registryPath))
            return "Unsupported family";

        string expectedManifest = GetManifestPath(NormalizeFamily(family) == "Firefox");
        foreach (RegistryView view in RegistryViews())
        {
            using RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
            using RegistryKey? key = root.OpenSubKey(registryPath);
            if (string.Equals(key?.GetValue(null) as string, expectedManifest, StringComparison.OrdinalIgnoreCase))
                return "Native host registered";
        }
        return "Not registered";
    }

    private static string WriteNativeHostManifest(string extensionId, bool firefox)
    {
        string executablePath = Path.Combine(AppContext.BaseDirectory, "FastDownloadManager.exe");
        if (!File.Exists(executablePath))
            executablePath = Environment.ProcessPath ?? throw new FileNotFoundException("Could not find FastDownloadManager.exe.");
        string manifestPath = GetManifestPath(firefox);
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        object manifest = firefox
            ? new
            {
                name = HostName,
                description = "Fast Download Manager browser download handoff",
                path = executablePath,
                type = "stdio",
                allowed_extensions = new[] { extensionId }
            }
            : new
            {
                name = HostName,
                description = "Fast Download Manager browser download handoff",
                path = executablePath,
                type = "stdio",
                allowed_origins = new[] { $"chrome-extension://{extensionId}/" }
            };
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        return manifestPath;
    }

    private static string GetManifestPath(bool firefox) =>
        Path.Combine(GetNativeMessagingDirectory(), firefox
            ? "FastDownloadManager.NativeHost.Firefox.json"
            : "FastDownloadManager.NativeHost.json");

    private static string GetNativeMessagingDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FastDownloadManager", "NativeMessaging");

    private static void SetCurrentUserRegistryValue(string path, string valueName, string value)
    {
        foreach (RegistryView view in RegistryViews())
        {
            using RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
            using RegistryKey key = root.CreateSubKey(path, true)
                                    ?? throw new IOException($"Could not create browser integration key: {path}");
            key.SetValue(valueName, value, RegistryValueKind.String);
        }
    }

    private static void DeleteCurrentUserRegistryKey(string path)
    {
        foreach (RegistryView view in RegistryViews())
        {
            using RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
            root.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
        }
    }

    private static void ValidateExtensionId(string extensionId)
    {
        if (extensionId.Length != 32 || extensionId.Any(character => character < 'a' || character > 'p'))
            throw new ArgumentException("Enter the 32-character extension ID shown by your browser.", nameof(extensionId));
    }

    private sealed record BrowserInstallation(string DisplayName, string BrowserFamily, string ExecutablePath);
}
