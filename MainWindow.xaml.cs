using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using FastDownloadManager.Engine;
using FastDownloadManager.Models;
using FastDownloadManager.Services;
using Forms = System.Windows.Forms;

namespace FastDownloadManager;

public partial class MainWindow : Window
{
    private static readonly HashSet<string> ClipboardDownloadExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".mp3", ".m4a", ".wav", ".flac", ".aac",
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".svg",
        ".m3u8", ".mpd", ".ts", ".zip", ".rar", ".7z", ".tar", ".gz", ".iso", ".exe", ".msi",
        ".msix", ".apk", ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".csv"
    };

    private readonly SegmentedDownloadEngine _engine = new();
    private readonly MediaDownloadService _mediaService = new();
    private readonly TorrentDownloadService _torrentService = TorrentDownloadService.Instance;
    private readonly BrowserIntegrationService _browserIntegration = new();
    private readonly ObservableCollection<DownloadItem> _items = new();
    private ICollectionView? _downloadsView;
    private readonly string _settingsPath = AppSettings.SettingsFilePath;
    private readonly string _downloadsHistoryPath = Path.Combine(
        Path.GetDirectoryName(AppSettings.SettingsFilePath)!,
        "downloads.json");
    private readonly Forms.NotifyIcon _trayIcon;
    private readonly LocalHttpDownloadServer _localHttpDownloadServer;
    private readonly DispatcherTimer _sessionStatsTimer;
    private readonly DispatcherTimer _historySaveTimer;
    private readonly Dictionary<string, DateTime> _recentQueuedUrls = new(StringComparer.OrdinalIgnoreCase);
    private AppSettings _settings;
    private string _baseDownloadDir;
    private bool _exitRequested;
    private bool _initializing = true;
    private bool _isUrlPlaceholder = true;
    private bool _isSearchPlaceholder = true;
    private string? _lastSeenClipboardText;
    private string _selectedCategoryFilter = "All";
    private bool _isLoadingDownloadsHistory;
    private bool _isBatchUpdatingDownloads;
    private bool _torrentShutdownInProgress;
    private bool _torrentShutdownReady;
    private bool _suspendQueueProcessing;

    public MainWindow()
    {
        InitializeComponent();
        _items.CollectionChanged += Downloads_CollectionChanged;
        _historySaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _historySaveTimer.Tick += (_, _) =>
        {
            _historySaveTimer.Stop();
            SaveDownloadsHistory();
        };
        _downloadsView = CollectionViewSource.GetDefaultView(_items);
        _downloadsView.Filter = FilterDownload;
        if (_downloadsView is ICollectionViewLiveShaping liveView && liveView.CanChangeLiveFiltering)
        {
            liveView.LiveFilteringProperties.Add(nameof(DownloadItem.FileName));
            liveView.LiveFilteringProperties.Add(nameof(DownloadItem.Category));
            liveView.LiveFilteringProperties.Add(nameof(DownloadItem.Url));
            liveView.IsLiveFiltering = true;
        }
        DownloadsGrid.ItemsSource = _downloadsView;

        _settings = LoadSettings();
        _baseDownloadDir = _settings.DefaultDownloadFolder;
        Directory.CreateDirectory(_baseDownloadDir);
        FooterStatusText.Text = $"Save Location: {_baseDownloadDir}";
        SelectThreadCount(_settings.DefaultThreadCount);
        SelectSpeedLimit(_settings.SpeedLimitBytesPerSecond);
        _engine.SetSpeedLimit(_settings.SpeedLimitBytesPerSecond);
        _initializing = false;
        _sessionStatsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _sessionStatsTimer.Tick += (_, _) =>
        {
            bool queueHasSpace = false;
            foreach (DownloadItem item in _items.Where(item => item.IsTorrent))
            {
                bool wasActive = item.Status is DownloadStatus.Downloading or DownloadStatus.Seeding;
                _torrentService.UpdateProgress(item);
                queueHasSpace |= wasActive && item.Status is not (DownloadStatus.Downloading or DownloadStatus.Seeding);
            }
            if (queueHasSpace)
                ProcessQueue();
            UpdateSessionStats();
        };
        _sessionStatsTimer.Start();
        UpdateSessionStats();

        _trayIcon = CreateTrayIcon();
        StateChanged += MainWindow_StateChanged;
        Closing += MainWindow_Closing;

        LoadDownloadsHistory();
        Activated += MainWindow_Activated;
        _localHttpDownloadServer = new LocalHttpDownloadServer(
            AddBrowserDownloadOnUiAsync,
            _settings.BrowserExtensionId);
        _localHttpDownloadServer.Failed += ex => Dispatcher.Invoke(() => FooterStatusText.Text = $"Local browser bridge error: {ex.Message}");
        _localHttpDownloadServer.Start();
        _ = RestoreTorrentHistoryAsync();
    }

    private AppSettings LoadSettings()
    {
        string legacySettingsPath = Path.Combine(AppContext.BaseDirectory, "settings.json");
        string settingsPath = File.Exists(_settingsPath) ? _settingsPath : legacySettingsPath;
        if (!File.Exists(settingsPath))
            return new AppSettings();

        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(settingsPath)) ?? new AppSettings();
            if (string.IsNullOrWhiteSpace(settings.DefaultDownloadFolder))
                settings.DefaultDownloadFolder = new AppSettings().DefaultDownloadFolder;
            if (settings.DefaultThreadCount is not (4 or 8 or 16 or 32))
                settings.DefaultThreadCount = 8;
            if (settings.MaxConcurrentDownloads < 1 || settings.MaxConcurrentDownloads > 5)
                settings.MaxConcurrentDownloads = 3;
            settings.CustomBrowsers ??= new List<CustomBrowserSettings>();
            if (settings.SpeedLimitBytesPerSecond < 0)
                settings.SpeedLimitBytesPerSecond = 0;
            settings.BrowserCookiesForYtDlp = settings.BrowserCookiesForYtDlp switch
            {
                "Brave" => "Brave",
                "Chrome" => "Chrome",
                "Edge" => "Edge",
                "Firefox" => "Firefox",
                _ => "None"
            };
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Windows.MessageBox.Show($"Could not load settings.json: {ex.Message}", "Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            return new AppSettings();
        }
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Windows.MessageBox.Show($"Could not save settings.json: {ex.Message}", "Settings", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private Forms.NotifyIcon CreateTrayIcon()
    {
        var trayIcon = new Forms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "Fast Download Manager",
            Visible = true,
            ContextMenuStrip = new Forms.ContextMenuStrip()
        };
        trayIcon.ContextMenuStrip.Items.Add("Open Fast Download Manager", null, (_, _) => RestoreFromTray());
        trayIcon.ContextMenuStrip.Items.Add("Pause All", null, (_, _) =>
        {
            foreach (var item in _items.Where(item => item.Status is DownloadStatus.Downloading or DownloadStatus.Seeding or DownloadStatus.Queued))
            {
                if (item.IsTorrent)
                    _ = PauseTorrentAsync(item);
                else if (item.Status == DownloadStatus.Downloading && item.IsMediaDownload)
                    _mediaService.Pause(item.Id);
                else if (item.Status == DownloadStatus.Downloading)
                    _engine.Pause(item);
                else
                {
                    item.Status = DownloadStatus.Paused;
                    item.StatusMessage = "Paused";
                }
            }
        });
        trayIcon.ContextMenuStrip.Items.Add("Exit", null, (_, _) =>
        {
            _exitRequested = true;
            Close();
        });
        trayIcon.DoubleClick += (_, _) => RestoreFromTray();
        return trayIcon;
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
            Hide();
    }

    private async void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        SaveDownloadsHistory();
        if (!_exitRequested)
        {
            e.Cancel = true;
            Hide();
            _trayIcon.ShowBalloonTip(3000, "Fast Download Manager", "The app is still running in the system tray.", Forms.ToolTipIcon.Info);
            return;
        }

        if (!_torrentShutdownReady)
        {
            e.Cancel = true;
            if (_torrentShutdownInProgress)
                return;

            _torrentShutdownInProgress = true;
            try
            {
                await _torrentService.StopAllAsync();
                SaveDownloadsHistory();
                _torrentShutdownReady = true;
                Close();
            }
            catch (Exception ex)
            {
                _torrentShutdownInProgress = false;
                FooterStatusText.Text = $"Could not safely stop torrents: {ex.Message}";
                System.Windows.MessageBox.Show(
                    $"Active torrents could not be stopped safely. The application will remain open.\n\n{ex.Message}",
                    "Torrent Shutdown",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            return;
        }

        _trayIcon.Visible = false;
        _sessionStatsTimer.Stop();
        var trayImage = _trayIcon.Icon;
        _trayIcon.Dispose();
        trayImage?.Dispose();
        _historySaveTimer.Stop();
        _localHttpDownloadServer.Dispose();
    }

    private static System.Drawing.Icon LoadTrayIcon()
    {
        var resource = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute))
                       ?? throw new FileNotFoundException("The embedded app icon resource was not found.");
        using Stream stream = resource.Stream;
        using var icon = new System.Drawing.Icon(stream);
        return (System.Drawing.Icon)icon.Clone();
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void MainWindow_Activated(object? sender, EventArgs e)
    {
        try
        {
            if (!System.Windows.Clipboard.ContainsText())
            {
                _lastSeenClipboardText = null;
                return;
            }

            string clip = System.Windows.Clipboard.GetText().Trim();
            if (string.Equals(clip, _lastSeenClipboardText, StringComparison.Ordinal))
                return;

            _lastSeenClipboardText = clip;
            if ((_isUrlPlaceholder || string.IsNullOrWhiteSpace(UrlTextBox.Text)) && IsDownloadableClipboardUrl(clip))
            {
                _isUrlPlaceholder = false;
                UrlTextBox.Text = clip;
                UrlTextBox.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(230, 237, 243));
                ClipboardHintText.Visibility = Visibility.Visible;
            }
        }
        catch (System.Runtime.InteropServices.ExternalException) { }
        catch (InvalidOperationException) { }
    }

    private void UrlTextBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (!_isUrlPlaceholder)
            return;

        _isUrlPlaceholder = false;
        UrlTextBox.Clear();
        UrlTextBox.Foreground = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(230, 237, 243));
    }

    private void UrlTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(UrlTextBox.Text))
            SetUrlPlaceholder();
    }

    private void SetUrlPlaceholder()
    {
        _isUrlPlaceholder = true;
        UrlTextBox.Text = "Paste file, YouTube, or media stream URL here...";
        UrlTextBox.Foreground = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(110, 118, 129));
    }

    private bool FilterDownload(object candidate)
    {
        if (candidate is not DownloadItem item)
            return false;

        bool categoryMatches = _selectedCategoryFilter switch
        {
            "All" => true,
            "Archives" => item.Category is "Archives" or "Compressed",
            _ => string.Equals(item.Category, _selectedCategoryFilter, StringComparison.OrdinalIgnoreCase)
        };
        if (!categoryMatches)
            return false;

        string search = _isSearchPlaceholder ? string.Empty : DownloadSearchBox.Text.Trim();
        return search.Length == 0 ||
               item.FileName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
               item.Category.Contains(search, StringComparison.OrdinalIgnoreCase) ||
               item.Url.Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    private void DownloadCategoryFilter_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton { Tag: string category })
            _selectedCategoryFilter = category;
        _downloadsView?.Refresh();
    }

    private void DownloadSearch_GotFocus(object sender, RoutedEventArgs e)
    {
        if (!_isSearchPlaceholder)
            return;

        _isSearchPlaceholder = false;
        DownloadSearchBox.Clear();
        DownloadSearchBox.Foreground = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(230, 237, 243));
    }

    private void DownloadSearch_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(DownloadSearchBox.Text))
            return;

        _isSearchPlaceholder = true;
        DownloadSearchBox.Text = "Filter downloads...";
        DownloadSearchBox.Foreground = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(139, 148, 158));
    }

    private void DownloadSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isSearchPlaceholder)
            _downloadsView?.Refresh();
    }

    private void LoadDownloadsHistory()
    {
        bool historyNeedsSave = false;
        _isLoadingDownloadsHistory = true;
        try
        {
            if (File.Exists(_downloadsHistoryPath))
            {
                List<DownloadItem> savedItems = JsonSerializer.Deserialize<List<DownloadItem>>(
                    File.ReadAllText(_downloadsHistoryPath)) ?? new List<DownloadItem>();
                foreach (DownloadItem item in savedItems)
                {
                    if (item.Status is DownloadStatus.Downloading or DownloadStatus.Seeding)
                    {
                        item.Status = DownloadStatus.Paused;
                        item.StatusMessage = "Paused (Application closed)";
                        historyNeedsSave = true;
                    }
                    item.SpeedBytesPerSec = 0;
                    item.ActiveThreads = 0;
                    _items.Add(item);
                }
                return;
            }

            LoadSavedDownloads();
            if (_items.Count > 0)
                SaveDownloadsHistory();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Windows.MessageBox.Show(
                $"Could not load download history: {ex.Message}",
                "Download History",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            if (_items.Count == 0)
                LoadSavedDownloads();
        }
        finally
        {
            _isLoadingDownloadsHistory = false;
            if (historyNeedsSave)
                SaveDownloadsHistory();
        }
    }

    private async Task RestoreTorrentHistoryAsync()
    {
        foreach (DownloadItem item in _items.Where(item => item.IsTorrent).ToList())
        {
            try
            {
                await _torrentService.RestoreAsync(item);
            }
            catch (Exception ex)
            {
                item.Status = DownloadStatus.Error;
                item.StatusMessage = $"Torrent restore failed: {ex.Message}";
            }
        }

        ProcessQueue();
    }

    private void LoadSavedDownloads()
    {
        foreach (string metaFile in Directory.GetFiles(_baseDownloadDir, "*.fdm", SearchOption.AllDirectories))
        {
            try
            {
                var state = JsonSerializer.Deserialize<DownloadStateFile>(File.ReadAllText(metaFile));
                if (state == null) continue;

                var item = new DownloadItem
                {
                    Url = state.Url,
                    Referer = state.Referer,
                    UserAgent = state.UserAgent,
                    FileName = state.FileName,
                    DestinationPath = state.DestinationPath,
                    Category = SegmentedDownloadEngine.CategorizeFile(state.FileName),
                    TotalBytes = state.TotalBytes,
                    SupportsRanges = state.SupportsRanges,
                    Chunks = state.Chunks,
                    DownloadedBytes = state.Chunks.Sum(c => c.CurrentByte - c.StartByte),
                    Status = DownloadStatus.Paused,
                    StatusMessage = "Paused (Saved)"
                };
                _items.Add(item);
            }
            catch { /* Skip corrupt metadata */ }
        }
    }

    private void Downloads_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
        {
            foreach (DownloadItem item in e.OldItems)
                item.PropertyChanged -= DownloadItem_PropertyChanged;
        }

        if (e.NewItems != null)
        {
            foreach (DownloadItem item in e.NewItems)
                item.PropertyChanged += DownloadItem_PropertyChanged;
        }

        if (!_isLoadingDownloadsHistory && !_isBatchUpdatingDownloads)
            SaveDownloadsHistory();
    }

    private void DownloadItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isLoadingDownloadsHistory)
            return;

        if (e.PropertyName == nameof(DownloadItem.Status))
        {
            if (Dispatcher.CheckAccess())
                SaveDownloadsHistory();
            else
                Dispatcher.BeginInvoke(new Action(SaveDownloadsHistory));
            return;
        }

        ScheduleDownloadsHistorySave();
    }

    private void ScheduleDownloadsHistorySave()
    {
        if (_isLoadingDownloadsHistory)
            return;

        if (Dispatcher.CheckAccess())
            _historySaveTimer.Stop();
        else
        {
            Dispatcher.BeginInvoke(new Action(ScheduleDownloadsHistorySave));
            return;
        }

        _historySaveTimer.Start();
    }

    public void SaveDownloadsHistory()
    {
        try
        {
            string? directory = Path.GetDirectoryName(_downloadsHistoryPath);
            if (string.IsNullOrEmpty(directory))
                throw new InvalidOperationException("The downloads history directory is invalid.");
            Directory.CreateDirectory(directory);

            string temporaryPath = _downloadsHistoryPath + ".tmp";
            string json = JsonSerializer.Serialize(_items.ToList(), new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(temporaryPath, json);
            File.Move(temporaryPath, _downloadsHistoryPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            FooterStatusText.Text = $"History save failed: {ex.Message}";
        }
    }

    private int GetSelectedThreadCount()
    {
        if (ThreadsCombo.SelectedItem is ComboBoxItem cbi && int.TryParse(cbi.Tag?.ToString(), out int threads))
            return threads;
        return _settings.DefaultThreadCount;
    }

    private void SelectThreadCount(int threadCount)
    {
        ThreadsCombo.SelectedItem = ThreadsCombo.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => int.TryParse(item.Tag?.ToString(), out int value) && value == threadCount);
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(_settings) { Owner = this };
        if (dialog.ShowDialog() != true)
            return;

        _settings = dialog.Settings;
        _baseDownloadDir = _settings.DefaultDownloadFolder;
        Directory.CreateDirectory(_baseDownloadDir);
        FooterStatusText.Text = $"Save Location: {_baseDownloadDir}";
        SelectThreadCount(_settings.DefaultThreadCount);
        SaveSettings();
        ProcessQueue();
    }

    private void About_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new AboutWindow { Owner = this };
        dialog.ShowDialog();
    }

    private void UpdateSessionStats()
    {
        int active = _items.Count(item => item.Status is DownloadStatus.Downloading or DownloadStatus.Seeding);
        int completed = _items.Count(item => item.Status == DownloadStatus.Completed);
        double totalSpeed = _items
            .Where(item => item.Status is DownloadStatus.Downloading or DownloadStatus.Seeding)
            .Sum(item => item.SpeedBytesPerSec);
        SessionStatsText.Text = $"Active: {active} | Completed: {completed} | Total Speed: {DownloadItem.FormatBytes((long)totalSpeed)}/s";
    }

    private void SelectSpeedLimit(long bytesPerSecond)
    {
        var option = SpeedLimitCombo.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => long.TryParse(item.Tag?.ToString(), out long value) && value == bytesPerSecond);
        if (option != null)
        {
            SpeedLimitCombo.SelectedItem = option;
            CustomSpeedLimitTextBox.Visibility = Visibility.Collapsed;
            ApplyCustomSpeedLimitButton.Visibility = Visibility.Collapsed;
            return;
        }

        SpeedLimitCombo.SelectedItem = SpeedLimitCombo.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => item.Tag?.ToString() == "custom");
        CustomSpeedLimitTextBox.Text = (bytesPerSecond / 1024d).ToString("0.##");
        CustomSpeedLimitTextBox.Visibility = Visibility.Visible;
        ApplyCustomSpeedLimitButton.Visibility = Visibility.Visible;
    }

    private void SpeedLimitCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || SpeedLimitCombo.SelectedItem is not ComboBoxItem selected)
            return;

        if (selected.Tag?.ToString() == "custom")
        {
            CustomSpeedLimitTextBox.Visibility = Visibility.Visible;
            ApplyCustomSpeedLimitButton.Visibility = Visibility.Visible;
            CustomSpeedLimitTextBox.Focus();
            return;
        }

        CustomSpeedLimitTextBox.Visibility = Visibility.Collapsed;
        ApplyCustomSpeedLimitButton.Visibility = Visibility.Collapsed;
        if (long.TryParse(selected.Tag?.ToString(), out long bytesPerSecond))
            SetSpeedLimit(bytesPerSecond);
    }

    private void ApplyCustomSpeedLimit_Click(object sender, RoutedEventArgs e)
    {
        if (!decimal.TryParse(CustomSpeedLimitTextBox.Text.Trim(), out decimal kilobytesPerSecond) ||
            kilobytesPerSecond <= 0 ||
            kilobytesPerSecond > (decimal)long.MaxValue / 1024)
        {
            System.Windows.MessageBox.Show("Enter a positive custom limit in KB/s.", "Speed Limit", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SetSpeedLimit((long)(kilobytesPerSecond * 1024));
    }

    private void SetSpeedLimit(long bytesPerSecond)
    {
        _settings.SpeedLimitBytesPerSecond = bytesPerSecond;
        _engine.SetSpeedLimit(bytesPerSecond);
        SaveSettings();
    }

    private void ProcessQueue()
    {
        if (_suspendQueueProcessing)
            return;

        int activeCount = _items.Count(item => item.Status is DownloadStatus.Downloading or DownloadStatus.Seeding);
        foreach (var item in _items.Reverse().Where(item =>
                     item.Status == DownloadStatus.Queued &&
                     !string.IsNullOrWhiteSpace(item.DestinationPath)).ToList())
        {
            if (activeCount >= _settings.MaxConcurrentDownloads)
                break;

            item.StatusMessage = "Queued";
            activeCount++;
            if (item.IsTorrent)
                _ = StartTorrentAndPumpAsync(item);
            else
                _ = StartDownloadAndPumpAsync(item, GetSelectedThreadCount());
        }
    }

    private async Task StartTorrentAndPumpAsync(DownloadItem item)
    {
        item.Status = DownloadStatus.Downloading;
        try
        {
            await _torrentService.StartAsync(item);
        }
        catch (Exception ex)
        {
            item.SpeedBytesPerSec = 0;
            item.Status = DownloadStatus.Error;
            item.StatusMessage = $"Torrent error: {ex.Message}";
            FooterStatusText.Text = item.StatusMessage;
            ProcessQueue();
        }
    }

    private async Task PauseTorrentAsync(DownloadItem item)
    {
        try
        {
            await _torrentService.PauseAsync(item);
            ProcessQueue();
        }
        catch (Exception ex)
        {
            item.Status = DownloadStatus.Error;
            item.StatusMessage = $"Could not pause torrent: {ex.Message}";
        }
    }

    private async Task StartDownloadAndPumpAsync(DownloadItem item, int threads)
    {
        try
        {
            if (item.IsMediaDownload)
            {
                var progress = new Progress<MediaDownloadProgress>(value =>
                {
                    if (item.Status == DownloadStatus.Completed)
                        return;
                    if (value.TotalBytes > 0)
                        item.TotalBytes = Math.Max(item.TotalBytes, value.TotalBytes);
                    item.DownloadedBytes = Math.Max(item.DownloadedBytes, value.DownloadedBytes);
                    item.SpeedBytesPerSec = value.SpeedBytesPerSecond;
                    if (!string.IsNullOrWhiteSpace(value.OutputPath))
                    {
                        item.DestinationPath = value.OutputPath;
                        item.FileName = Path.GetFileName(value.OutputPath);
                    }
                });
                await _mediaService.DownloadAsync(
                    item,
                    Path.GetDirectoryName(item.DestinationPath)!,
                    progress,
                    _settings.BrowserCookiesForYtDlp);
            }
            else
            {
                await _engine.StartOrResumeAsync(item, threads);
            }
        }
        catch (Exception ex)
        {
            item.SpeedBytesPerSec = 0;
            item.ActiveThreads = 0;
            item.Status = DownloadStatus.Error;
            item.StatusMessage = $"Error: {ex.Message}";
        }

        if (item.Status == DownloadStatus.Completed)
            _trayIcon.ShowBalloonTip(5000, "Download complete", item.FileName, Forms.ToolTipIcon.Info);
        ProcessQueue();
    }

    private void GrabMedia_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new MediaGrabberWindow(_mediaService, _settings.BrowserCookiesForYtDlp) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.SelectedFormat is not { } format)
            return;
        if (!TryReserveQueuedUrl(dialog.MediaUrl))
            return;

        string category = format.ExtractAudio ? "Music" : "Videos";
        string categoryDirectory = Path.Combine(_baseDownloadDir, category);
        Directory.CreateDirectory(categoryDirectory);
        var item = new DownloadItem
        {
            Url = dialog.MediaUrl,
            FileName = "Preparing media download...",
            Category = category,
            DestinationPath = Path.Combine(categoryDirectory, $"media-{Guid.NewGuid():N}"),
            Status = DownloadStatus.Queued,
            StatusMessage = "Queued",
            IsMediaDownload = true,
            MediaFormatSelector = format.FormatSelector,
            MediaExtractAudio = format.ExtractAudio,
            MediaMergeMp4 = format.MergeMp4
        };
        _items.Insert(0, item);
        ProcessQueue();
    }

    private void BrowserIntegration_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new BrowserIntegrationWindow(_settings, _browserIntegration) { Owner = this };
        if (dialog.ShowDialog() != true)
            return;

        try
        {
            _settings = dialog.Settings;
            _settings.BrowserExtensionId = dialog.ExtensionId;
            SaveSettings();
            _localHttpDownloadServer.AllowExtensionId(dialog.ExtensionId);
            System.Windows.MessageBox.Show(
                dialog.HasRegisteredBrowsers
                    ? "Native Messaging was registered for the selected browsers. Store-based extension prompts require the extension to be published in each browser's extension store."
                    : "No enabled browser executable was found. Existing Fast Download Manager browser registrations were removed.",
                "Browser Integration",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(ex.Message, "Browser Integration", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task AddBrowserDownloadAsync(BrowserDownloadRequest request)
    {
        if (string.Equals(request.Action, "download_torrent", StringComparison.OrdinalIgnoreCase) ||
            IsTorrentUrl(request.Url))
        {
            await QueueTorrentAsync(request.Url, request.FileName);
            return;
        }
        if (string.Equals(request.Action, "ytdlp", StringComparison.OrdinalIgnoreCase))
        {
            QueueBrowserMediaDownload(request);
            return;
        }
        if (!string.Equals(request.Action, "download", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unsupported browser handoff action: {request.Action}");
        if (!TryReserveQueuedUrl(request.Url))
            return;

        var item = new DownloadItem
        {
            Url = request.Url,
            Referer = string.IsNullOrWhiteSpace(request.Referer) ? request.PageUrl : request.Referer,
            UserAgent = request.UserAgent,
            FileName = string.IsNullOrWhiteSpace(request.FileName) ? "Fetching file info..." : Path.GetFileName(request.FileName),
            Status = DownloadStatus.Queued,
            StatusMessage = "Probing browser download..."
        };
        _items.Insert(0, item);
        try
        {
            var probe = await _engine.ProbeUrlAsync(item.Url, item.Referer, item.UserAgent);
            string fileName = string.IsNullOrWhiteSpace(item.FileName) || item.FileName == "Fetching file info..."
                ? probe.FileName
                : SanitizeFileName(item.FileName);
            string category = SegmentedDownloadEngine.CategorizeFile(fileName);
            string categoryDirectory = Path.Combine(_baseDownloadDir, category);
            Directory.CreateDirectory(categoryDirectory);
            string destinationPath = GetUniqueFilePath(Path.Combine(categoryDirectory, fileName));
            item.FileName = Path.GetFileName(destinationPath);
            item.Category = category;
            item.DestinationPath = destinationPath;
            item.TotalBytes = probe.TotalBytes;
            item.SupportsRanges = probe.SupportsRanges;
            item.StatusMessage = "Queued";
            ProcessQueue();
        }
        catch (Exception ex)
        {
            item.Status = DownloadStatus.Error;
            item.StatusMessage = $"Browser handoff failed: {ex.Message}";
            throw;
        }
    }

    private void QueueBrowserMediaDownload(BrowserDownloadRequest request)
    {
        if (!TryReserveQueuedUrl(request.Url))
            return;

        string quality = request.Quality.Trim().ToLowerInvariant();
        MediaFormatOption format = quality switch
        {
            "4320p" => new MediaFormatOption
            {
                Name = "8K Ultra HD (4320p)",
                FormatSelector = "bestvideo[height<=4320]+bestaudio/best[height<=4320]",
                MergeMp4 = true
            },
            "2160p" => new MediaFormatOption
            {
                Name = "4K Ultra HD (2160p)",
                FormatSelector = "bestvideo[height<=2160]+bestaudio/best[height<=2160]",
                MergeMp4 = true
            },
            "1440p" => new MediaFormatOption
            {
                Name = "2K Quad HD (1440p)",
                FormatSelector = "bestvideo[height<=1440]+bestaudio/best[height<=1440]",
                MergeMp4 = true
            },
            "1080p" => new MediaFormatOption { Name = "1080p", FormatSelector = "bv*[height<=1080]+ba/best[height<=1080]" },
            "720p" => new MediaFormatOption { Name = "720p", FormatSelector = "bv*[height<=720]+ba/best[height<=720]" },
            "480p" => new MediaFormatOption { Name = "480p", FormatSelector = "bv*[height<=480]+ba/best[height<=480]" },
            "mp3" => new MediaFormatOption { Name = "Audio Only (MP3)", FormatSelector = "bestaudio/best", ExtractAudio = true },
            _ => new MediaFormatOption
            {
                Name = "Best Quality (MP4)",
                FormatSelector = "bv*[ext=mp4]+ba[ext=m4a]/b[ext=mp4]/best",
                MergeMp4 = true
            }
        };
        string category = format.ExtractAudio ? "Music" : "Videos";
        string outputDirectory = Path.Combine(_baseDownloadDir, category);
        Directory.CreateDirectory(outputDirectory);
        string title = SanitizeFileName(Path.GetFileName(request.FileName));
        if (string.IsNullOrWhiteSpace(title))
            title = "Browser video";
        var item = new DownloadItem
        {
            Url = request.Url,
            Referer = string.IsNullOrWhiteSpace(request.Referer) ? request.PageUrl : request.Referer,
            UserAgent = request.UserAgent,
            FileName = title,
            Category = category,
            DestinationPath = Path.Combine(outputDirectory, $"media-{Guid.NewGuid():N}"),
            Status = DownloadStatus.Queued,
            StatusMessage = $"Queued ({format.Name})",
            IsMediaDownload = true,
            MediaFormatSelector = format.FormatSelector,
            MediaExtractAudio = format.ExtractAudio,
            MediaMergeMp4 = format.MergeMp4
        };
        _items.Insert(0, item);
        ProcessQueue();
    }

    private Task AddBrowserDownloadOnUiAsync(BrowserDownloadRequest request) =>
        QueueBrowserRequestAsync(request);

    public Task QueueBrowserRequestAsync(BrowserDownloadRequest request) =>
        Dispatcher.InvokeAsync(() => QueueBrowserRequestOnUiAsync(request)).Task.Unwrap();

    private async Task QueueBrowserRequestOnUiAsync(BrowserDownloadRequest request)
    {
        ActivateFromBrowserRequest();
        await AddBrowserDownloadAsync(request);
    }

    public void ActivateFromBrowserRequest()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private async void AddDownload_Click(object sender, RoutedEventArgs e)
    {
        string url = _isUrlPlaceholder ? string.Empty : UrlTextBox.Text.Trim();
        if (!IsSupportedDownloadUrl(url))
        {
            System.Windows.MessageBox.Show("Enter a valid HTTP/HTTPS URL, .torrent URL, or magnet link.", "Invalid URL", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SetUrlPlaceholder();
        ClipboardHintText.Visibility = Visibility.Collapsed;
        await QueueUrlAsync(url);
    }

    private async Task QueueUrlAsync(string url)
    {
        if (IsTorrentUrl(url))
        {
            await QueueTorrentAsync(url);
            return;
        }

        if (!TryReserveQueuedUrl(url))
            return;

        var item = new DownloadItem
        {
            Url = url,
            FileName = "Fetching file info...",
            Status = DownloadStatus.Queued,
            StatusMessage = "Probing server..."
        };
        _items.Insert(0, item);

        try
        {
            var probe = await _engine.ProbeUrlAsync(url);
            string category = SegmentedDownloadEngine.CategorizeFile(probe.FileName);
            string categoryDir = Path.Combine(_baseDownloadDir, category);
            Directory.CreateDirectory(categoryDir);

            string destPath = GetUniqueFilePath(Path.Combine(categoryDir, probe.FileName));
            item.FileName = Path.GetFileName(destPath);
            item.Category = category;
            item.DestinationPath = destPath;
            item.TotalBytes = probe.TotalBytes;
            item.SupportsRanges = probe.SupportsRanges;
            ProcessQueue();
        }
        catch (Exception ex)
        {
            item.Status = DownloadStatus.Error;
            item.StatusMessage = $"Probe failed: {ex.Message}";
        }
    }

    private Task QueueTorrentAsync(string source, string suggestedFileName = "")
    {
        if (!TryReserveQueuedUrl(source))
            return Task.CompletedTask;

        string torrentDirectory = Path.Combine(_baseDownloadDir, "Torrents");
        Directory.CreateDirectory(torrentDirectory);
        string fileName = string.IsNullOrWhiteSpace(suggestedFileName)
            ? "Fetching metadata..."
            : SanitizeFileName(Path.GetFileName(suggestedFileName));
        var item = new DownloadItem
        {
            Url = source,
            TorrentSource = source,
            FileName = fileName,
            Category = "Torrents",
            DestinationPath = torrentDirectory,
            IsTorrent = true,
            Status = DownloadStatus.Queued,
            StatusMessage = "Queued"
        };
        _items.Insert(0, item);
        ProcessQueue();
        return Task.CompletedTask;
    }

    private bool TryReserveQueuedUrl(string url)
    {
        DateTime now = DateTime.UtcNow;
        foreach (string expiredUrl in _recentQueuedUrls
                     .Where(entry => now - entry.Value >= TimeSpan.FromSeconds(5))
                     .Select(entry => entry.Key)
                     .ToList())
            _recentQueuedUrls.Remove(expiredUrl);

        string normalizedUrl = url.Trim();
        if (_recentQueuedUrls.TryGetValue(normalizedUrl, out DateTime queuedAt) &&
            now - queuedAt < TimeSpan.FromSeconds(5))
            return false;

        _recentQueuedUrls[normalizedUrl] = now;
        return true;
    }

    private async void OpenTorrent_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Open Torrent File",
            Filter = "Torrent files (*.torrent)|*.torrent",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
            await QueueTorrentAsync(dialog.FileName, Path.GetFileName(dialog.FileName));
    }

    private void MainWindow_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = SupportsDropData(e.Data) ? System.Windows.DragDropEffects.Copy : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private async void MainWindow_Drop(object sender, System.Windows.DragEventArgs e)
    {
        e.Handled = true;
        var urls = new List<string>();
        try
        {
            if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop) &&
                e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files)
            {
                foreach (string file in files)
                {
                    if (Path.GetExtension(file).Equals(".torrent", StringComparison.OrdinalIgnoreCase))
                        await QueueTorrentAsync(file, Path.GetFileName(file));
                    else if (Path.GetExtension(file).Equals(".txt", StringComparison.OrdinalIgnoreCase))
                        urls.AddRange(await File.ReadAllLinesAsync(file));
                }
            }
            else if (GetDroppedText(e.Data) is { } droppedText)
            {
                urls.AddRange(droppedText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(ex.Message, "Drop URLs", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        foreach (string url in urls.Select(value => value.Trim()).Where(IsSupportedDownloadUrl).Distinct(StringComparer.OrdinalIgnoreCase))
            await QueueUrlAsync(url);
    }

    private static bool SupportsDropData(System.Windows.IDataObject data)
    {
        if (data.GetDataPresent(System.Windows.DataFormats.FileDrop) &&
            data.GetData(System.Windows.DataFormats.FileDrop) is string[] files)
            return files.Any(path => Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase) ||
                                     Path.GetExtension(path).Equals(".torrent", StringComparison.OrdinalIgnoreCase));
        return GetDroppedText(data) is { } text &&
               text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Any(value => IsSupportedDownloadUrl(value.Trim()));
    }

    private static string? GetDroppedText(System.Windows.IDataObject data)
    {
        foreach (string format in new[]
                 {
                     System.Windows.DataFormats.UnicodeText,
                     System.Windows.DataFormats.Text,
                     System.Windows.DataFormats.StringFormat,
                     "UniformResourceLocatorW",
                     "UniformResourceLocator"
                 })
        {
            if (data.GetDataPresent(format) && data.GetData(format) is string text)
                return text;
        }
        return null;
    }

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static bool IsSupportedDownloadUrl(string value) => IsHttpUrl(value) || IsTorrentUrl(value);

    private static bool IsTorrentUrl(string value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) &&
            string.Equals(uri.Scheme, "magnet", StringComparison.OrdinalIgnoreCase))
            return !string.IsNullOrWhiteSpace(uri.Query);

        return IsHttpUrl(value) &&
               Uri.TryCreate(value, UriKind.Absolute, out uri) &&
               uri.AbsolutePath.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDownloadableClipboardUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        ClipboardDownloadExtensions.Contains(Path.GetExtension(uri.AbsolutePath));

    private void Resume_Click(object sender, RoutedEventArgs e)
    {
        bool hasQueuedItems = false;
        foreach (DownloadItem item in GetSelectedDownloadItems())
        {
            if (item.Status is not (DownloadStatus.Paused or DownloadStatus.Error or DownloadStatus.Queued))
                continue;

            item.Status = DownloadStatus.Queued;
            hasQueuedItems = true;
        }
        if (hasQueuedItems)
            ProcessQueue();
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        foreach (DownloadItem item in GetSelectedDownloadItems())
        {
            PauseDownload(item);
        }
        ProcessQueue();
    }

    private List<DownloadItem> GetSelectedDownloadItems() =>
        DownloadsGrid.SelectedItems.Cast<DownloadItem>().ToList();

    private void PauseDownload(DownloadItem item)
    {
        if (item.Status == DownloadStatus.Queued)
        {
            item.Status = DownloadStatus.Paused;
            item.StatusMessage = "Paused";
        }
        else if (item.Status is DownloadStatus.Downloading or DownloadStatus.Seeding)
        {
            if (item.IsTorrent)
                _ = PauseTorrentAsync(item);
            else if (item.IsMediaDownload)
                _mediaService.Pause(item.Id);
            else
                _engine.Pause(item);
        }
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e) =>
        DownloadsGrid.SelectAll();

    private void DownloadsGrid_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
        {
            DownloadsGrid.SelectAll();
            e.Handled = true;
        }
    }

    private void DownloadsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DownloadsGrid.SelectedItem is DownloadItem item && item.Status == DownloadStatus.Completed)
            OpenDownloadedFile(item);
    }

    private void DownloadsGridRow_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is DataGridRow row &&
            row.Item is DownloadItem &&
            !DownloadsGrid.SelectedItems.Contains(row.Item))
        {
            DownloadsGrid.SelectedItems.Clear();
            row.IsSelected = true;
            DownloadsGrid.SelectedItem = row.Item;
        }
    }

    private static DownloadItem? GetContextDownloadItem(object sender)
    {
        if (sender is MenuItem menuItem &&
            menuItem.Parent is ContextMenu contextMenu &&
            contextMenu.PlacementTarget is DataGridRow row)
            return row.Item as DownloadItem;
        return null;
    }

    private void ContextOpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextDownloadItem(sender) is { } item)
            OpenDownloadedFile(item);
    }

    private static void OpenDownloadedFile(DownloadItem item)
    {
        if (item.Status != DownloadStatus.Completed || !File.Exists(item.DestinationPath))
        {
            System.Windows.MessageBox.Show(
                "The completed download file could not be found.",
                "Open File",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(item.DestinationPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(ex.Message, "Open File", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ContextOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextDownloadItem(sender) is not { } item)
            return;
        string? directory = item.IsTorrent && Directory.Exists(item.DestinationPath)
            ? item.DestinationPath
            : Path.GetDirectoryName(item.DestinationPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            System.Windows.MessageBox.Show("The containing folder could not be found.", "Open Containing Folder", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            if (File.Exists(item.DestinationPath))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.DestinationPath}\"") { UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(ex.Message, "Open Containing Folder", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ContextToggleDownload_Click(object sender, RoutedEventArgs e)
    {
        bool hasQueuedItems = false;
        foreach (DownloadItem item in GetSelectedDownloadItems())
        {
            if (item.Status is DownloadStatus.Downloading or DownloadStatus.Seeding)
                PauseDownload(item);
            else if (item.Status is DownloadStatus.Paused or DownloadStatus.Error or DownloadStatus.Queued)
            {
                item.Status = DownloadStatus.Queued;
                hasQueuedItems = true;
            }
        }

        if (hasQueuedItems)
            ProcessQueue();
    }

    private void ContextCopyUrl_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextDownloadItem(sender) is not { } item)
            return;
        try
        {
            System.Windows.Clipboard.SetText(item.Url);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(ex.Message, "Copy Download URL", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ContextVerifySha256_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextDownloadItem(sender) is { } item)
            await VerifyDownloadSha256Async(item);
    }

    private async void ContextRemove_Click(object sender, RoutedEventArgs e) =>
        await RemoveSelectedDownloadsAsync(deletePartialFiles: false);

    private void ClearCompleted_Click(object sender, RoutedEventArgs e)
    {
        _isBatchUpdatingDownloads = true;
        try
        {
            foreach (DownloadItem item in _items.Where(item => item.Status == DownloadStatus.Completed).ToList())
                _items.Remove(item);
        }
        finally
        {
            _isBatchUpdatingDownloads = false;
        }
        SaveDownloadsHistory();
    }

    private async void Remove_Click(object sender, RoutedEventArgs e) =>
        await RemoveSelectedDownloadsAsync(deletePartialFiles: true);

    private async void ClearAll_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0)
            return;

        MessageBoxResult result = System.Windows.MessageBox.Show(
            $"Remove all {_items.Count} downloads from the list? Downloaded files will remain on disk.",
            "Clear All Downloads",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes)
            return;

        await RemoveDownloadsAsync(_items.ToList(), deletePartialFiles: false);
    }

    private Task RemoveSelectedDownloadsAsync(bool deletePartialFiles) =>
        RemoveDownloadsAsync(GetSelectedDownloadItems(), deletePartialFiles);

    private async Task RemoveDownloadsAsync(IReadOnlyCollection<DownloadItem> items, bool deletePartialFiles)
    {
        _suspendQueueProcessing = true;
        bool wasBatchUpdatingDownloads = _isBatchUpdatingDownloads;
        _isBatchUpdatingDownloads = true;
        try
        {
            foreach (DownloadItem item in items)
                await RemoveDownloadFromListAsync(item, deletePartialFiles);
        }
        finally
        {
            _suspendQueueProcessing = false;
            _isBatchUpdatingDownloads = wasBatchUpdatingDownloads;
        }

        SaveDownloadsHistory();
        ProcessQueue();
    }

    private async Task RemoveDownloadFromListAsync(DownloadItem item, bool deletePartialFiles)
    {
        if (item.IsTorrent)
        {
            try
            {
                await _torrentService.RemoveAsync(item);
            }
            catch (Exception ex)
            {
                item.Status = DownloadStatus.Error;
                item.StatusMessage = $"Could not remove torrent: {ex.Message}";
                return;
            }
        }
        else if (item.Status is DownloadStatus.Downloading or DownloadStatus.Seeding)
        {
            if (item.IsMediaDownload)
                _mediaService.Pause(item.Id);
            else
                _engine.Pause(item);
        }

        try
        {
            if (deletePartialFiles && File.Exists(item.DestinationPath + ".part")) File.Delete(item.DestinationPath + ".part");
            if (File.Exists(item.DestinationPath + ".fdm")) File.Delete(item.DestinationPath + ".fdm");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FooterStatusText.Text = $"Could not delete partial download files: {ex.Message}";
        }

        _items.Remove(item);
        if (!_suspendQueueProcessing)
            ProcessQueue();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (DownloadsGrid.SelectedItem is DownloadItem item && item.IsTorrent && Directory.Exists(item.DestinationPath))
        {
            Process.Start(new ProcessStartInfo(item.DestinationPath) { UseShellExecute = true });
        }
        else if (DownloadsGrid.SelectedItem is DownloadItem fileItem && File.Exists(fileItem.DestinationPath))
        {
            Process.Start("explorer.exe", $"/select,\"{fileItem.DestinationPath}\"");
        }
        else
        {
            Process.Start("explorer.exe", $"\"{_baseDownloadDir}\"");
        }
    }

    private async void VerifySha256_Click(object sender, RoutedEventArgs e)
    {
        if (DownloadsGrid.SelectedItem is not DownloadItem item || item.Status != DownloadStatus.Completed)
        {
            System.Windows.MessageBox.Show("Select a completed download first.", "SHA-256 Check", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await VerifyDownloadSha256Async(item);
    }

    private static async Task VerifyDownloadSha256Async(DownloadItem item)
    {
        if (item.Status != DownloadStatus.Completed || !File.Exists(item.DestinationPath))
        {
            System.Windows.MessageBox.Show("Select a completed download with an existing file first.", "SHA-256 Check", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        item.Sha256Hash = "Computing...";
        try
        {
            item.Sha256Hash = await SegmentedDownloadEngine.ComputeSha256Async(item.DestinationPath);
            System.Windows.Clipboard.SetText(item.Sha256Hash);
            System.Windows.MessageBox.Show($"SHA-256 (copied to clipboard):\n{item.Sha256Hash}", "Checksum Verified", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            item.Sha256Hash = "—";
            System.Windows.MessageBox.Show(ex.Message, "SHA-256 Check Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string GetUniqueFilePath(string path)
    {
        if (!File.Exists(path) && !File.Exists(path + ".part")) return path;
        string dir = Path.GetDirectoryName(path)!;
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        int count = 1;
        string candidate;
        do
        {
            candidate = Path.Combine(dir, $"{name} ({count++}){ext}");
        } while (File.Exists(candidate) || File.Exists(candidate + ".part"));
        return candidate;
    }

    private static string SanitizeFileName(string fileName)
    {
        foreach (char invalidCharacter in Path.GetInvalidFileNameChars())
            fileName = fileName.Replace(invalidCharacter, '_');
        return fileName;
    }
}