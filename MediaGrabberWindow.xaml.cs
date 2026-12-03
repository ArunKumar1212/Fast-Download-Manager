using System.Windows;
using FastDownloadManager.Engine;
using FastDownloadManager.Models;

namespace FastDownloadManager;

public partial class MediaGrabberWindow : Window
{
    private readonly MediaDownloadService _mediaService;
    private readonly string _browserCookies;

    public string MediaUrl => UrlTextBox.Text.Trim();
    public MediaFormatOption? SelectedFormat => QualityCombo.SelectedItem as MediaFormatOption;

    public MediaGrabberWindow(MediaDownloadService mediaService, string browserCookies)
    {
        InitializeComponent();
        _mediaService = mediaService;
        _browserCookies = browserCookies;
        StatusText.Text = _mediaService.GetYtDlpPath() is null
            ? "yt-dlp is missing. Install it here or add it to PATH."
            : _mediaService.GetFfmpegPath() is null
                ? "ffmpeg not found; MP3 extraction will require it."
                : "Ready";
    }

    private async void Analyze_Click(object sender, RoutedEventArgs e)
    {
        if (!IsValidUrl(MediaUrl))
        {
            System.Windows.MessageBox.Show(this, "Enter a valid HTTP or HTTPS media URL.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        StatusText.Text = "Inspecting available formats...";
        IsEnabled = false;
        try
        {
            QualityCombo.ItemsSource = await _mediaService.GetFormatsAsync(MediaUrl, _browserCookies);
            QualityCombo.DisplayMemberPath = nameof(MediaFormatOption.Name);
            QualityCombo.SelectedIndex = 0;
            StatusText.Text = $"{QualityCombo.Items.Count} format choices available.";
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
            System.Windows.MessageBox.Show(this, ex.Message, "Media inspection failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void InstallYtDlp_Click(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "Downloading yt-dlp from the official GitHub release...";
        IsEnabled = false;
        try
        {
            string path = await _mediaService.DownloadYtDlpAsync();
            StatusText.Text = $"Installed: {path}";
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
            System.Windows.MessageBox.Show(this, ex.Message, "yt-dlp installation failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private void Queue_Click(object sender, RoutedEventArgs e)
    {
        if (!IsValidUrl(MediaUrl))
        {
            System.Windows.MessageBox.Show(this, "Enter a valid HTTP or HTTPS media URL.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (SelectedFormat is null)
        {
            System.Windows.MessageBox.Show(this, "Analyze the URL and choose a quality first.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        DialogResult = true;
    }

    private static bool IsValidUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
