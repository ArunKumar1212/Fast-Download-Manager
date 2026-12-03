namespace FastDownloadManager.Models;

public sealed class MediaFormatOption
{
    public string Name { get; init; } = string.Empty;
    public string FormatSelector { get; init; } = string.Empty;
    public bool ExtractAudio { get; init; }
    public bool MergeMp4 { get; init; }
}
