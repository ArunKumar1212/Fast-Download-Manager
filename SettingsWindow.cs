using System.IO;
using System.Windows;
using FastDownloadManager.Models;
using Forms = System.Windows.Forms;
using WpfControls = System.Windows.Controls;

namespace FastDownloadManager;

public sealed class SettingsWindow : Window
{
    private readonly WpfControls.TextBox _folderTextBox;
    private readonly WpfControls.ComboBox _threadCountCombo;
    private readonly WpfControls.ComboBox _concurrentCombo;
    private readonly WpfControls.ComboBox _browserCookiesCombo;

    public AppSettings Settings { get; }

    public SettingsWindow(AppSettings settings)
    {
        Settings = new AppSettings
        {
            DefaultDownloadFolder = settings.DefaultDownloadFolder,
            DefaultThreadCount = settings.DefaultThreadCount,
            MaxConcurrentDownloads = settings.MaxConcurrentDownloads,
            SpeedLimitBytesPerSecond = settings.SpeedLimitBytesPerSecond,
            BrowserCookiesForYtDlp = settings.BrowserCookiesForYtDlp,
            BrowserExtensionId = settings.BrowserExtensionId,
            CustomBrowsers = settings.CustomBrowsers.Select(browser => new CustomBrowserSettings
            {
                DisplayName = browser.DisplayName,
                ExecutablePath = browser.ExecutablePath,
                BrowserFamily = browser.BrowserFamily,
                Enabled = browser.Enabled
            }).ToList(),
            EnabledBrowserPaths = settings.EnabledBrowserPaths?.ToList()
        };

        Title = "Fast Download Manager Settings";
        Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute));
        Width = 480;
        Height = 390;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(18, 20, 23));
        Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(230, 237, 243));

        var root = new WpfControls.StackPanel { Margin = new Thickness(18) };
        Content = root;

        root.Children.Add(new WpfControls.TextBlock { Text = "Default download folder", Margin = new Thickness(0, 0, 0, 6) });
        var folderRow = new WpfControls.DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        _folderTextBox = new WpfControls.TextBox
        {
            Text = Settings.DefaultDownloadFolder,
            MinHeight = 30,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(13, 17, 23)),
            Foreground = Foreground,
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(48, 54, 61))
        };
        WpfControls.DockPanel.SetDock(_folderTextBox, System.Windows.Controls.Dock.Left);
        folderRow.Children.Add(_folderTextBox);
        var browseButton = CreateButton("Browse...");
        browseButton.Margin = new Thickness(8, 0, 0, 0);
        browseButton.Click += BrowseFolder_Click;
        WpfControls.DockPanel.SetDock(browseButton, System.Windows.Controls.Dock.Right);
        folderRow.Children.Add(browseButton);
        root.Children.Add(folderRow);

        root.Children.Add(new WpfControls.TextBlock { Text = "Default connections per download", Margin = new Thickness(0, 0, 0, 6) });
        _threadCountCombo = CreateCombo(new[] { 4, 8, 16, 32 }, Settings.DefaultThreadCount);
        root.Children.Add(_threadCountCombo);

        root.Children.Add(new WpfControls.TextBlock { Text = "Maximum concurrent downloads", Margin = new Thickness(0, 14, 0, 6) });
        _concurrentCombo = CreateCombo(new[] { 1, 2, 3, 4, 5 }, Settings.MaxConcurrentDownloads);
        root.Children.Add(_concurrentCombo);

        root.Children.Add(new WpfControls.TextBlock { Text = "Browser Cookies for yt-dlp", Margin = new Thickness(0, 14, 0, 6) });
        _browserCookiesCombo = CreateCombo(
            new[] { "None", "Brave", "Chrome", "Edge", "Firefox" },
            Settings.BrowserCookiesForYtDlp);
        root.Children.Add(_browserCookiesCombo);

        var buttons = new WpfControls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 22, 0, 0)
        };
        var saveButton = CreateButton("Save");
        saveButton.IsDefault = true;
        saveButton.MinWidth = 80;
        saveButton.Margin = new Thickness(0, 0, 8, 0);
        saveButton.Click += Save_Click;
        buttons.Children.Add(saveButton);
        var cancelButton = CreateButton("Cancel");
        cancelButton.IsCancel = true;
        cancelButton.MinWidth = 80;
        buttons.Children.Add(cancelButton);
        root.Children.Add(buttons);
    }

    private static WpfControls.ComboBox CreateCombo(IEnumerable<int> values, int selectedValue)
    {
        var combo = new WpfControls.ComboBox
        {
            MinHeight = 30,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(13, 17, 23)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(230, 237, 243)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(48, 54, 61))
        };
        foreach (int value in values)
            combo.Items.Add(new WpfControls.ComboBoxItem
            {
                Content = value.ToString(),
                Tag = value,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 27, 34)),
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(230, 237, 243))
            });
        combo.SelectedItem = combo.Items
            .Cast<WpfControls.ComboBoxItem>()
            .FirstOrDefault(item => (int)item.Tag == selectedValue) ?? (WpfControls.ComboBoxItem)combo.Items[0];
        return combo;
    }

    private static WpfControls.ComboBox CreateCombo(IEnumerable<string> values, string selectedValue)
    {
        var combo = new WpfControls.ComboBox
        {
            MinHeight = 30,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(13, 17, 23)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(230, 237, 243)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(48, 54, 61))
        };
        foreach (string value in values)
            combo.Items.Add(new WpfControls.ComboBoxItem
            {
                Content = value,
                Tag = value,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 27, 34)),
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(230, 237, 243))
            });
        combo.SelectedItem = combo.Items
            .Cast<WpfControls.ComboBoxItem>()
            .FirstOrDefault(item => string.Equals((string)item.Tag, selectedValue, StringComparison.OrdinalIgnoreCase))
            ?? combo.Items.Cast<WpfControls.ComboBoxItem>().First();
        return combo;
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            SelectedPath = Directory.Exists(_folderTextBox.Text) ? _folderTextBox.Text : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ShowNewFolderButton = true
        };
        if (dialog.ShowDialog() == Forms.DialogResult.OK)
            _folderTextBox.Text = dialog.SelectedPath;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_folderTextBox.Text))
        {
            System.Windows.MessageBox.Show(this, "Choose a download folder.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Settings.DefaultDownloadFolder = Path.GetFullPath(_folderTextBox.Text.Trim());
        Settings.DefaultThreadCount = SelectedValue(_threadCountCombo);
        Settings.MaxConcurrentDownloads = SelectedValue(_concurrentCombo);
        Settings.BrowserCookiesForYtDlp = (string)((WpfControls.ComboBoxItem)_browserCookiesCombo.SelectedItem).Tag;
        DialogResult = true;
    }

    private static int SelectedValue(WpfControls.ComboBox combo) =>
        (int)((WpfControls.ComboBoxItem)combo.SelectedItem).Tag;

    private WpfControls.Button CreateButton(string label) => new()
    {
        Content = label,
        Padding = new Thickness(10, 5, 10, 5),
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(33, 38, 45)),
        Foreground = Foreground,
        BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(48, 54, 61))
    };
}
