using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace FastDownloadManager.Models;

public enum DownloadStatus
{
    Queued,
    Downloading,
    Paused,
    Completed,
    Error,
    Seeding
}

public class ChunkState
{
    public int Id { get; set; }
    public long StartByte { get; set; }
    public long EndByte { get; set; }
    public long CurrentByte { get; set; }
    [JsonIgnore]
    public bool IsCompleted => CurrentByte > EndByte;
    [JsonIgnore]
    public long RemainingBytes => Math.Max(0, EndByte - CurrentByte + 1);
}

public class DownloadStateFile
{
    public string Url { get; set; } = string.Empty;
    public string Referer { get; set; } = string.Empty;
    public string UserAgent { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
    public long TotalBytes { get; set; }
    public bool SupportsRanges { get; set; }
    public List<ChunkState> Chunks { get; set; } = new();
}

public class DownloadItem : INotifyPropertyChanged
{
    private string _fileName = string.Empty;
    private string _category = "General";
    private long _totalBytes;
    private long _downloadedBytes;
    private double _speedBytesPerSec;
    private DownloadStatus _status = DownloadStatus.Queued;
    private int _activeThreads;
    private string _statusMessage = "Ready";
    private string _sha256Hash = "—";

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Url { get; set; } = string.Empty;
    public string Referer { get; set; } = string.Empty;
    public string UserAgent { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
    public bool IsTorrent { get; set; }
    public string TorrentSource { get; set; } = string.Empty;
    public bool SupportsRanges { get; set; }
    public List<ChunkState> Chunks { get; set; } = new();
    public bool IsMediaDownload { get; set; }
    public string MediaFormatSelector { get; set; } = string.Empty;
    public bool MediaExtractAudio { get; set; }
    public bool MediaMergeMp4 { get; set; }

    public string FileName
    {
        get => _fileName;
        set { _fileName = value; OnPropertyChanged(); }
    }

    public string Category
    {
        get => _category;
        set { _category = value; OnPropertyChanged(); }
    }

    public long TotalBytes
    {
        get => _totalBytes;
        set { _totalBytes = value; OnPropertyChanged(); OnPropertyChanged(nameof(SizeDisplay)); OnPropertyChanged(nameof(ProgressPercent)); }
    }

    public long DownloadedBytes
    {
        get => _downloadedBytes;
        set { _downloadedBytes = value; OnPropertyChanged(); OnPropertyChanged(nameof(SizeDisplay)); OnPropertyChanged(nameof(ProgressPercent)); OnPropertyChanged(nameof(EtaDisplay)); }
    }

    public double SpeedBytesPerSec
    {
        get => _speedBytesPerSec;
        set { _speedBytesPerSec = value; OnPropertyChanged(); OnPropertyChanged(nameof(SpeedDisplay)); OnPropertyChanged(nameof(EtaDisplay)); }
    }

    public DownloadStatus Status
    {
        get => _status;
        set
        {
            _status = value;
            if (value == DownloadStatus.Completed && TotalBytes <= 0 && DownloadedBytes > 0)
                TotalBytes = DownloadedBytes;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProgressPercent));
            OnPropertyChanged(nameof(SizeDisplay));
        }
    }

    public int ActiveThreads
    {
        get => _activeThreads;
        set { _activeThreads = value; OnPropertyChanged(); }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set { _statusMessage = value; OnPropertyChanged(); }
    }

    public string Sha256Hash
    {
        get => _sha256Hash;
        set { _sha256Hash = value; OnPropertyChanged(); }
    }

    [JsonIgnore]
    public double ProgressPercent => Status is DownloadStatus.Completed or DownloadStatus.Seeding
        ? 100.0
        : TotalBytes > 0 ? Math.Min(100.0, (double)DownloadedBytes / TotalBytes * 100.0) : 0.0;

    [JsonIgnore]
    public string SizeDisplay => TotalBytes > 0
        ? $"{FormatBytes(DownloadedBytes)} / {FormatBytes(TotalBytes)}"
        : $"{FormatBytes(DownloadedBytes)} / Unknown";

    [JsonIgnore]
    public string SpeedDisplay => (Status is DownloadStatus.Downloading or DownloadStatus.Seeding) && SpeedBytesPerSec > 0
        ? $"{FormatBytes((long)SpeedBytesPerSec)}/s"
        : "—";

    [JsonIgnore]
    public string EtaDisplay
    {
        get
        {
            if (Status != DownloadStatus.Downloading || SpeedBytesPerSec <= 100 || TotalBytes <= 0)
                return "—";
            long remaining = TotalBytes - DownloadedBytes;
            if (remaining <= 0) return "0s";
            var ts = TimeSpan.FromSeconds(remaining / SpeedBytesPerSec);
            return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}h {ts.Minutes}m" : $"{ts.Minutes}m {ts.Seconds}s";
        }
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return $"{val:0.##} {units[idx]}";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}