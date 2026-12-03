using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FastDownloadManager.Models;
using Microsoft.Win32.SafeHandles;

namespace FastDownloadManager.Engine;

public class SegmentedDownloadEngine
{
    private static readonly HttpClient _httpClient = CreateHttpClient();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activeTokens = new();
    private readonly BandwidthRateLimiter _bandwidthLimiter = new();
    private const long MinStealSize = 512 * 1024; // 512 KB minimum split threshold
    private const int WorkerBufferSize = 256 * 1024; // 256 KB RAM buffer per thread to protect HDD I/O

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 32,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AllowAutoRedirect = true
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) FastDownloadManager/1.0");
        return client;
    }

    public void SetSpeedLimit(long bytesPerSecond) => _bandwidthLimiter.SetLimit(bytesPerSecond);

    public Task<(string FileName, long TotalBytes, bool SupportsRanges)> ProbeUrlAsync(string url, CancellationToken ct = default) =>
        ProbeUrlAsync(url, null, null, ct);

    public Task<(string FileName, long TotalBytes, bool SupportsRanges)> ProbeUrlAsync(
        string url,
        string? referer,
        CancellationToken ct = default) =>
        ProbeUrlAsync(url, referer, null, ct);

    public async Task<(string FileName, long TotalBytes, bool SupportsRanges)> ProbeUrlAsync(
        string url,
        string? referer,
        string? userAgent,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Range = new RangeHeaderValue(0, 0);
        if (Uri.TryCreate(referer, UriKind.Absolute, out Uri? refererUri))
            req.Headers.Referrer = refererUri;
        AddUserAgent(req, userAgent);

        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        string? fileName = resp.Content.Headers.ContentDisposition?.FileNameStar
                           ?? resp.Content.Headers.ContentDisposition?.FileName?.Trim('"');

        if (string.IsNullOrWhiteSpace(fileName))
        {
            var uri = resp.RequestMessage?.RequestUri ?? new Uri(url);
            fileName = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
            if (string.IsNullOrWhiteSpace(fileName)) fileName = $"download_{DateTime.Now:yyyyMMdd_HHmmss}.bin";
        }

        bool supportsRanges = resp.StatusCode == HttpStatusCode.PartialContent;
        long totalBytes = resp.Content.Headers.ContentRange?.Length
                          ?? resp.Content.Headers.ContentLength
                          ?? -1;

        return (SanitizeFileName(fileName), totalBytes, supportsRanges);
    }

    public async Task StartOrResumeAsync(DownloadItem item, int maxConnections = 8)
    {
        if (_activeTokens.ContainsKey(item.Id)) return;

        var cts = new CancellationTokenSource();
        _activeTokens[item.Id] = cts;
        var ct = cts.Token;
        Task? monitorTask = null;

        string partPath = item.DestinationPath + ".part";
        string metaPath = item.DestinationPath + ".fdm";

        try
        {
            item.Status = DownloadStatus.Downloading;
            item.StatusMessage = "Connecting...";

            if (item.TotalBytes <= 0 || item.Chunks.Count == 0)
            {
                var probe = await ProbeUrlAsync(item.Url, item.Referer, item.UserAgent, ct);
                if (string.IsNullOrWhiteSpace(item.FileName))
                    item.FileName = probe.FileName;

                item.TotalBytes = probe.TotalBytes;
                item.SupportsRanges = probe.SupportsRanges;
                bool shouldSegment = item.SupportsRanges && probe.TotalBytes > MinStealSize * 2;
                InitializeChunks(item, shouldSegment ? maxConnections : 1);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(item.DestinationPath)!);

            using SafeFileHandle fileHandle = File.OpenHandle(
                partPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.ReadWrite,
                FileOptions.Asynchronous);

            if (item.TotalBytes > 0)
            {
                RandomAccess.SetLength(fileHandle, item.TotalBytes);
            }

            object chunkLock = new();
            var claimedChunkIds = new HashSet<int>();
            long bytesSinceLastTick = 0;

            // Speed & state persistence background loop
            monitorTask = Task.Run(async () =>
            {
                var lastCheck = DateTime.UtcNow;
                int saveCounter = 0;
                while (!ct.IsCancellationRequested && item.Status == DownloadStatus.Downloading)
                {
                    await Task.Delay(500, ct);
                    var now = DateTime.UtcNow;
                    double elapsed = (now - lastCheck).TotalSeconds;
                    if (elapsed > 0)
                    {
                        long delta = Interlocked.Exchange(ref bytesSinceLastTick, 0);
                        item.SpeedBytesPerSec = delta / elapsed;
                        lastCheck = now;
                    }

                    long totalDown;
                    int active;
                    lock (chunkLock)
                    {
                        totalDown = item.Chunks.Sum(c => c.CurrentByte - c.StartByte);
                        active = item.Chunks.Count(c => !c.IsCompleted);
                    }
                    item.DownloadedBytes = totalDown;
                    item.ActiveThreads = Math.Min(active, maxConnections);
                    item.StatusMessage = $"Downloading ({item.ActiveThreads} streams)";

                    if (++saveCounter % 4 == 0) // Persist state every ~2s
                        await SaveStateAsync(item, metaPath, chunkLock);
                }
            });

            int workerCount = item.SupportsRanges ? maxConnections : 1;
            var workers = Enumerable.Range(0, workerCount)
                .Select(_ => RunWorkerAsync(item, fileHandle, claimedChunkIds, chunkLock, _bandwidthLimiter, b => Interlocked.Add(ref bytesSinceLastTick, b), ct))
                .ToArray();

            await Task.WhenAll(workers);
            cts.Cancel();
            await AwaitMonitorAsync(monitorTask);
            monitorTask = null;

            long finalDownloaded;
            lock (chunkLock)
            {
                finalDownloaded = item.Chunks.Sum(c => c.CurrentByte - c.StartByte);
            }

            if (item.TotalBytes > 0 && finalDownloaded < item.TotalBytes)
            {
                throw new IOException($"Incomplete stream: received {finalDownloaded:N0} of {item.TotalBytes:N0} bytes.");
            }

            item.DownloadedBytes = item.TotalBytes > 0 ? item.TotalBytes : finalDownloaded;
            item.SpeedBytesPerSec = 0;
            item.ActiveThreads = 0;
            fileHandle.Close();

            if (File.Exists(item.DestinationPath)) File.Delete(item.DestinationPath);
            File.Move(partPath, item.DestinationPath);
            if (File.Exists(metaPath)) File.Delete(metaPath);

            item.Status = DownloadStatus.Completed;
            item.StatusMessage = "Completed";
        }
        catch (OperationCanceledException)
        {
            item.SpeedBytesPerSec = 0;
            item.ActiveThreads = 0;
            if (item.Status != DownloadStatus.Paused)
            {
                item.Status = DownloadStatus.Paused;
                item.StatusMessage = "Paused";
            }
            await SaveStateAsync(item, metaPath, new object());
        }
        catch (Exception ex)
        {
            item.SpeedBytesPerSec = 0;
            item.ActiveThreads = 0;
            item.Status = DownloadStatus.Error;
            item.StatusMessage = $"Error: {ex.Message}";
            await SaveStateAsync(item, metaPath, new object());
        }
        finally
        {
            cts.Cancel();
            try
            {
                if (monitorTask != null)
                    await AwaitMonitorAsync(monitorTask);
            }
            finally
            {
                _activeTokens.TryRemove(item.Id, out _);
            }
        }
    }

    private static async Task AwaitMonitorAsync(Task monitorTask)
    {
        try
        {
            await monitorTask;
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Pause(DownloadItem item)
    {
        item.Status = DownloadStatus.Paused;
        item.StatusMessage = "Pausing...";
        if (_activeTokens.TryGetValue(item.Id, out var cts))
        {
            cts.Cancel();
        }
    }

    private static void InitializeChunks(DownloadItem item, int count)
    {
        item.Chunks.Clear();
        if (item.TotalBytes <= 0 || count <= 1)
        {
            item.Chunks.Add(new ChunkState
            {
                Id = 0,
                StartByte = 0,
                CurrentByte = 0,
                EndByte = item.TotalBytes > 0 ? item.TotalBytes - 1 : long.MaxValue - 1
            });
            return;
        }

        long chunkSize = item.TotalBytes / count;
        for (int i = 0; i < count; i++)
        {
            long start = i * chunkSize;
            long end = (i == count - 1) ? item.TotalBytes - 1 : (start + chunkSize - 1);
            item.Chunks.Add(new ChunkState
            {
                Id = i,
                StartByte = start,
                CurrentByte = start,
                EndByte = end
            });
        }
    }

    private static async Task RunWorkerAsync(
        DownloadItem item,
        SafeFileHandle fileHandle,
        HashSet<int> claimedChunkIds,
        object chunkLock,
        BandwidthRateLimiter bandwidthLimiter,
        Action<long> onBytesReceived,
        CancellationToken ct)
    {
        byte[] netBuffer = new byte[64 * 1024];
        byte[] diskBuffer = new byte[WorkerBufferSize];

        while (!ct.IsCancellationRequested)
        {
            ChunkState? chunk = AcquireOrStealChunk(item, claimedChunkIds, chunkLock);
            if (chunk == null) break;

            int retries = 0;
            while (!ct.IsCancellationRequested)
            {
                long startOffset, endOffset;
                lock (chunkLock)
                {
                    if (!item.SupportsRanges && item.TotalBytes > 0)
                        chunk.CurrentByte = chunk.StartByte;
                    if (chunk.IsCompleted) break;
                    startOffset = chunk.CurrentByte;
                    endOffset = chunk.EndByte;
                }

                int bufferedCount = 0;
                long bufferStartDiskOffset = startOffset;
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, item.Url);
                    if (Uri.TryCreate(item.Referer, UriKind.Absolute, out Uri? refererUri))
                        req.Headers.Referrer = refererUri;
                    AddUserAgent(req, item.UserAgent);
                    if (item.SupportsRanges)
                    {
                        long? rangeEnd = endOffset < long.MaxValue - 1 ? endOffset : null;
                        req.Headers.Range = new RangeHeaderValue(startOffset, rangeEnd);
                    }

                    using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    resp.EnsureSuccessStatusCode();
                    if (item.SupportsRanges &&
                        (resp.StatusCode != HttpStatusCode.PartialContent ||
                         resp.Content.Headers.ContentRange?.From != startOffset))
                    {
                        throw new IOException($"Server returned an invalid byte range for chunk {chunk.Id}.");
                    }

                    await using var stream = await resp.Content.ReadAsStreamAsync(ct);

                    while (!ct.IsCancellationRequested)
                    {
                        long allowedToRead;
                        lock (chunkLock)
                        {
                            allowedToRead = chunk.EndByte - chunk.CurrentByte + 1;
                        }
                        if (allowedToRead <= 0) break;

                        int toRead = (int)Math.Min(netBuffer.Length, allowedToRead);
                        await bandwidthLimiter.WaitAsync(toRead, ct);
                        int read = await stream.ReadAsync(netBuffer.AsMemory(0, toRead), ct);
                        if (read == 0)
                        {
                            if (item.TotalBytes <= 0)
                            {
                                lock (chunkLock)
                                    chunk.EndByte = chunk.CurrentByte - 1;
                            }
                            break;
                        }

                        if (bufferedCount + read > diskBuffer.Length)
                        {
                            await RandomAccess.WriteAsync(fileHandle, diskBuffer.AsMemory(0, bufferedCount), bufferStartDiskOffset, ct);
                            bufferStartDiskOffset += bufferedCount;
                            bufferedCount = 0;
                        }

                        Buffer.BlockCopy(netBuffer, 0, diskBuffer, bufferedCount, read);
                        bufferedCount += read;

                        lock (chunkLock)
                        {
                            chunk.CurrentByte += read;
                        }
                        onBytesReceived(read);
                    }

                    if (bufferedCount > 0)
                    {
                        await RandomAccess.WriteAsync(fileHandle, diskBuffer.AsMemory(0, bufferedCount), bufferStartDiskOffset, ct);
                        bufferedCount = 0;
                    }

                    bool done;
                    lock (chunkLock) { done = chunk.IsCompleted; }
                    if (done) break;
                    if (!item.SupportsRanges && item.TotalBytes <= 0)
                        break;

                    if (!item.SupportsRanges)
                    {
                        lock (chunkLock)
                            chunk.CurrentByte = chunk.StartByte;
                    }

                    // Server closed the response early; request only the remaining range.
                    if (retries >= 5)
                        throw new IOException($"Chunk {chunk.Id} closed early after {retries} retries.");
                    await Task.Delay(300 * ++retries, ct);
                }
                catch (OperationCanceledException)
                {
                    if (bufferedCount > 0)
                        await RandomAccess.WriteAsync(fileHandle, diskBuffer.AsMemory(0, bufferedCount), bufferStartDiskOffset, CancellationToken.None);
                    throw;
                }
                catch when (retries < 5)
                {
                    if (bufferedCount > 0)
                        await RandomAccess.WriteAsync(fileHandle, diskBuffer.AsMemory(0, bufferedCount), bufferStartDiskOffset, CancellationToken.None);
                    if (!item.SupportsRanges && item.TotalBytes > 0)
                    {
                        lock (chunkLock)
                            chunk.CurrentByte = chunk.StartByte;
                    }
                    await Task.Delay(300 * ++retries, ct);
                }
            }
        }
    }

    // Dynamic work-stealing: picks an unstarted chunk, or splits the largest active chunk in half
    private static ChunkState? AcquireOrStealChunk(DownloadItem item, HashSet<int> claimedChunkIds, object chunkLock)
    {
        lock (chunkLock)
        {
            if (!item.SupportsRanges)
            {
                var single = item.Chunks.FirstOrDefault();
                if (single != null && !single.IsCompleted && claimedChunkIds.Add(single.Id))
                    return single;
                return null;
            }

            // 1. First claim any existing incomplete, unclaimed chunk (e.g., on start or resume)
            var unclaimed = item.Chunks
                .Where(c => !c.IsCompleted && !claimedChunkIds.Contains(c.Id))
                .OrderByDescending(c => c.RemainingBytes)
                .FirstOrDefault();

            if (unclaimed != null)
            {
                claimedChunkIds.Add(unclaimed.Id);
                return unclaimed;
            }

            // 2. Otherwise bisect the largest active chunk (dynamic work-stealing)
            var largest = item.Chunks
                .Where(c => item.TotalBytes > 0 && !c.IsCompleted && c.RemainingBytes > MinStealSize * 2)
                .OrderByDescending(c => c.RemainingBytes)
                .FirstOrDefault();

            if (largest == null) return null;

            long mid = largest.CurrentByte + (largest.RemainingBytes / 2);
            var stolen = new ChunkState
            {
                Id = item.Chunks.Count,
                StartByte = mid,
                CurrentByte = mid,
                EndByte = largest.EndByte
            };
            largest.EndByte = mid - 1;
            item.Chunks.Add(stolen);
            claimedChunkIds.Add(stolen.Id);
            return stolen;
        }
    }

    public static async Task<string> ComputeSha256Async(string filePath)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
        byte[] hash = await SHA256.HashDataAsync(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void AddUserAgent(HttpRequestMessage request, string? userAgent)
    {
        if (!string.IsNullOrWhiteSpace(userAgent) &&
            userAgent.Length <= 512 &&
            !userAgent.Any(char.IsControl))
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
    }

    private static async Task SaveStateAsync(DownloadItem item, string metaPath, object chunkLock)
    {
        try
        {
            DownloadStateFile snapshot;
            lock (chunkLock)
            {
                snapshot = new DownloadStateFile
                {
                    Url = item.Url,
                    Referer = item.Referer,
                    UserAgent = item.UserAgent,
                    FileName = item.FileName,
                    DestinationPath = item.DestinationPath,
                    TotalBytes = item.TotalBytes,
                    SupportsRanges = item.SupportsRanges,
                    Chunks = item.Chunks.Select(c => new ChunkState
                    {
                        Id = c.Id,
                        StartByte = c.StartByte,
                        EndByte = c.EndByte,
                        CurrentByte = c.CurrentByte
                    }).ToList()
                };
            }

            string json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(metaPath, json);
        }
        catch { /* Ignore transient lock during shutdown */ }
    }

    public static string CategorizeFile(string fileName)
    {
        string ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".exe" or ".msi" or ".msix" or ".bat" => "Programs",
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".iso" => "Compressed",
            ".mp4" or ".mkv" or ".webm" or ".avi" or ".mov" => "Videos",
            ".mp3" or ".flac" or ".wav" or ".aac" or ".ogg" => "Music",
            ".pdf" or ".docx" or ".xlsx" or ".pptx" or ".txt" or ".csv" => "Documents",
            _ => "General"
        };
    }

    private static string SanitizeFileName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name;
    }
}