using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using FastDownloadManager.Models;
using FastDownloadManager.Services;
using Microsoft.Win32;

namespace FastDownloadManager;

public partial class BrowserIntegrationWindow : Window
{
    private readonly BrowserIntegrationService _service;
    private readonly ObservableCollection<BrowserIntegrationEntry> _browsers;

    public AppSettings Settings { get; }
    public string ExtensionId => ExtensionIdTextBox.Text.Trim();
    public bool HasRegisteredBrowsers { get; private set; }

    public BrowserIntegrationWindow(AppSettings settings, BrowserIntegrationService service)
    {
        InitializeComponent();
        _service = service;
        Settings = CloneSettings(settings);
        ExtensionIdTextBox.Text = Settings.BrowserExtensionId;
        _browsers = new ObservableCollection<BrowserIntegrationEntry>(_service.ScanBrowsers(Settings));
        BrowserGrid.ItemsSource = _browsers;
    }

    private void AddBrowser_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Add Browser Executable",
            Filter = "Browser Executable (*.exe)|*.exe",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true)
            return;

        string path = Path.GetFullPath(dialog.FileName);
        BrowserIntegrationEntry? existing = _browsers.FirstOrDefault(browser =>
            string.Equals(browser.ExecutablePath, path, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            existing.Enabled = true;
            BrowserGrid.SelectedItem = existing;
            StatusText.Text = "That executable is already listed.";
            return;
        }

        string selectedFamily = (AddBrowserFamilyCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Chromium";
        string inferredFamily = BrowserIntegrationService.GuessBrowserFamily(path);
        string family = inferredFamily == "Chromium" ? selectedFamily : inferredFamily;
        _browsers.Add(new BrowserIntegrationEntry
        {
            DisplayName = Path.GetFileNameWithoutExtension(path),
            ExecutablePath = path,
            BrowserFamily = family,
            Enabled = true,
            IsCustom = true,
            IntegrationStatus = "Not registered"
        });
        StatusText.Text = "Custom browser added. Register enabled browsers to apply the change.";
    }

    private void RemoveCustom_Click(object sender, RoutedEventArgs e)
    {
        if (BrowserGrid.SelectedItem is not BrowserIntegrationEntry { IsCustom: true } browser)
        {
            StatusText.Text = "Select a custom browser to remove it.";
            return;
        }

        _browsers.Remove(browser);
        StatusText.Text = "Custom browser removed.";
    }

    private void SaveAndClose_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SaveSelection();
            string manifestPath = _service.RegisterEnabledBrowsers(Settings, ExtensionId);
            Settings.BrowserExtensionId = ExtensionId;
            HasRegisteredBrowsers = !string.IsNullOrEmpty(manifestPath);
            StatusText.Text = string.IsNullOrEmpty(manifestPath)
                ? "No enabled browser executables were found."
                : "Native Messaging registered. Store prompts require a published extension.";
            DialogResult = true;
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SaveSelection()
    {
        Settings.EnabledBrowserPaths = _browsers
            .Where(browser => browser.Enabled)
            .Select(browser => Path.GetFullPath(browser.ExecutablePath))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        Settings.CustomBrowsers = _browsers
            .Where(browser => browser.IsCustom)
            .Select(browser => new CustomBrowserSettings
            {
                DisplayName = browser.DisplayName,
                ExecutablePath = browser.ExecutablePath,
                BrowserFamily = browser.BrowserFamily,
                Enabled = browser.Enabled
            })
            .ToList();
    }

    private static AppSettings CloneSettings(AppSettings settings) => new()
    {
        DefaultDownloadFolder = settings.DefaultDownloadFolder,
        DefaultThreadCount = settings.DefaultThreadCount,
        MaxConcurrentDownloads = settings.MaxConcurrentDownloads,
        SpeedLimitBytesPerSecond = settings.SpeedLimitBytesPerSecond,
        BrowserCookiesForYtDlp = settings.BrowserCookiesForYtDlp,
        BrowserExtensionId = settings.BrowserExtensionId,
        CustomBrowsers = (settings.CustomBrowsers ?? new List<CustomBrowserSettings>())
            .Select(browser => new CustomBrowserSettings
            {
                DisplayName = browser.DisplayName,
                ExecutablePath = browser.ExecutablePath,
                BrowserFamily = browser.BrowserFamily,
                Enabled = browser.Enabled
            }).ToList(),
        EnabledBrowserPaths = settings.EnabledBrowserPaths?.ToList()
    };
}
