using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using FastDownloadManager.Models;
using MonoTorrent;
using MonoTorrent.Client;

namespace FastDownloadManager.Services;

public sealed class TorrentDownloadService
{
    private sealed record ProgressSnapshot(long DownloadedBytes, DateTime Timestamp);

    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromMinutes(2) };
    private readonly ConcurrentDictionary<Guid, TorrentManager> _managers = new();
    private readonly ConcurrentDictionary<Guid, ProgressSnapshot> _progressSnapshots = new();
    private readonly SemaphoreSlim _managerCreationLock = new(1, 1);
    private readonly string _cacheDirectory;
    private readonly ClientEngine _engine;

    public static TorrentDownloadService Instance { get; } = new();

    private TorrentDownloadService()
    {
        _cacheDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FastDownloadManager",
            "TorrentCache");
        Directory.CreateDirectory(_cacheDirectory);

        var engineSettings = new EngineSettingsBuilder
        {
            AllowPortForwarding = true,
            AutoSaveLoadFastResume = true,
            AutoSaveLoadMagnetLinkMetadata = true,
            CacheDirectory = _cacheDirectory,
            DhtEndPoint = new IPEndPoint(IPAddress.Any, 0)
        }.ToSettings();
        _engine = new ClientEngine(engineSettings);
    }

    public async Task RestoreAsync(DownloadItem item)
    {
        if (!item.IsTorrent)
            return;

        await GetOrCreateManagerAsync(item);
        item.SpeedBytesPerSec = 0;
        if (item.Status == DownloadStatus.Downloading)
        {
            item.Status = DownloadStatus.Paused;
            item.StatusMessage = "Paused (Application closed)";
        }
    }

    public async Task StartAsync(DownloadItem item)
    {
        TorrentManager manager = await GetOrCreateManagerAsync(item);
        await manager.StartAsync();
        item.Status = DownloadStatus.Downloading;
        item.StatusMessage = manager.HasMetadata ? "Starting torrent..." : "Fetching metadata...";
        _progressSnapshots[item.Id] = new ProgressSnapshot(item.DownloadedBytes, DateTime.UtcNow);
    }

    public async Task PauseAsync(DownloadItem item)
    {
        if (_managers.TryGetValue(item.Id, out TorrentManager? manager))
            await manager.PauseAsync();
        item.SpeedBytesPerSec = 0;
        item.Status = DownloadStatus.Paused;
        item.StatusMessage = "Paused";
    }

    public async Task ResumeAsync(DownloadItem item)
    {
        TorrentManager manager = await GetOrCreateManagerAsync(item);
        await manager.StartAsync();
        item.Status = DownloadStatus.Downloading;
        item.StatusMessage = manager.HasMetadata ? "Downloading..." : "Fetching metadata...";
        _progressSnapshots[item.Id] = new ProgressSnapshot(item.DownloadedBytes, DateTime.UtcNow);
    }

    public async Task RemoveAsync(DownloadItem item)
    {
        if (!_managers.TryRemove(item.Id, out TorrentManager? manager))
            return;

        _progressSnapshots.TryRemove(item.Id, out _);
        if (!string.Equals(manager.State.ToString(), "Stopped", StringComparison.OrdinalIgnoreCase))
            await manager.StopAsync();
        await _engine.RemoveAsync(manager, RemoveMode.CacheDataOnly);
    }

    public void UpdateProgress(DownloadItem item)
    {
        if (!_managers.TryGetValue(item.Id, out TorrentManager? manager))
            return;

        string state = manager.State.ToString();
        if (string.Equals(state, "Error", StringComparison.OrdinalIgnoreCase))
        {
            item.SpeedBytesPerSec = 0;
            item.Status = DownloadStatus.Error;
            item.StatusMessage = "Torrent error";
            return;
        }

        if (state.Contains("Paused", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(state, "Stopped", StringComparison.OrdinalIgnoreCase))
        {
            item.SpeedBytesPerSec = 0;
            if (item.Status != DownloadStatus.Queued)
            {
                item.Status = DownloadStatus.Paused;
                item.StatusMessage = "Paused";
            }
            return;
        }

        if (!manager.HasMetadata || manager.Torrent == null)
        {
            item.StatusMessage = "Fetching metadata...";
            item.SpeedBytesPerSec = 0;
            return;
        }

        item.FileName = SanitizeFileName(manager.Torrent.Name);
        item.TotalBytes = Math.Max(0, manager.Torrent.Size);
        long downloaded = manager.Complete
            ? item.TotalBytes
            : item.TotalBytes > 0
                ? Math.Clamp((long)Math.Round(item.TotalBytes * manager.Progress / 100d), 0, item.TotalBytes)
                : 0;
        DateTime now = DateTime.UtcNow;
        if (_progressSnapshots.TryGetValue(item.Id, out ProgressSnapshot? previous))
        {
            double elapsed = (now - previous.Timestamp).TotalSeconds;
            item.SpeedBytesPerSec = elapsed > 0 && downloaded >= previous.DownloadedBytes
                ? (downloaded - previous.DownloadedBytes) / elapsed
                : 0;
        }
        else
        {
            item.SpeedBytesPerSec = 0;
        }
        item.DownloadedBytes = downloaded;
        _progressSnapshots[item.Id] = new ProgressSnapshot(downloaded, now);

        if (manager.Complete || string.Equals(state, "Seeding", StringComparison.OrdinalIgnoreCase))
        {
            item.DownloadedBytes = item.TotalBytes;
            item.Status = DownloadStatus.Seeding;
            item.StatusMessage = "Seeding / Completed";
        }
        else
        {
            item.Status = DownloadStatus.Downloading;
            item.StatusMessage = $"Downloading (Peers: {manager.OpenConnections})";
        }
    }

    public async Task StopAllAsync()
    {
        foreach (TorrentManager manager in _managers.Values)
        {
            if (!string.Equals(manager.State.ToString(), "Stopped", StringComparison.OrdinalIgnoreCase))
                await manager.StopAsync();
        }

        _engine.Dispose();
        _managers.Clear();
        _progressSnapshots.Clear();
    }

    private async Task<TorrentManager> GetOrCreateManagerAsync(DownloadItem item)
    {
        if (_managers.TryGetValue(item.Id, out TorrentManager? existing))
            return existing;

        await _managerCreationLock.WaitAsync();
        try
        {
            if (_managers.TryGetValue(item.Id, out existing))
                return existing;

            string source = string.IsNullOrWhiteSpace(item.TorrentSource) ? item.Url : item.TorrentSource;
            string saveDirectory = string.IsNullOrWhiteSpace(item.DestinationPath)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "FastDownloadManager", "Torrents")
                : item.DestinationPath;
            Directory.CreateDirectory(saveDirectory);
            var torrentSettings = new TorrentSettingsBuilder
            {
                AllowDht = true,
                AllowPeerExchange = true
            }.ToSettings();

            TorrentManager manager;
            if (Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) &&
                string.Equals(uri.Scheme, "magnet", StringComparison.OrdinalIgnoreCase))
            {
                manager = await _engine.AddAsync(MagnetLink.Parse(source), saveDirectory, torrentSettings);
            }
            else if (File.Exists(source))
            {
                Torrent torrent = await Torrent.LoadAsync(source);
                manager = await _engine.AddAsync(torrent, saveDirectory, torrentSettings);
            }
            else if (Uri.TryCreate(source, UriKind.Absolute, out uri) &&
                     (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                string metadataPath = Path.Combine(_cacheDirectory, $"{item.Id:N}.torrent");
                Torrent torrent = await Torrent.LoadAsync(HttpClient, uri, metadataPath);
                manager = await _engine.AddAsync(torrent, saveDirectory, torrentSettings);
            }
            else
            {
                throw new InvalidDataException("Torrent source must be a magnet link, a .torrent file, or an HTTP/HTTPS .torrent URL.");
            }

            _managers[item.Id] = manager;
            item.IsTorrent = true;
            item.TorrentSource = source;
            item.Category = "Torrents";
            item.DestinationPath = saveDirectory;
            if (manager.HasMetadata && manager.Torrent != null)
            {
                item.FileName = SanitizeFileName(manager.Torrent.Name);
                item.TotalBytes = manager.Torrent.Size;
            }
            else if (string.IsNullOrWhiteSpace(item.FileName))
            {
                item.FileName = "Fetching metadata...";
            }

            return manager;
        }
        finally
        {
            _managerCreationLock.Release();
        }
    }

    private static string SanitizeFileName(string value)
    {
        string fileName = Path.GetFileName(value);
        foreach (char invalidCharacter in Path.GetInvalidFileNameChars())
            fileName = fileName.Replace(invalidCharacter, '_');
        return string.IsNullOrWhiteSpace(fileName) ? "Torrent download" : fileName;
    }
}
