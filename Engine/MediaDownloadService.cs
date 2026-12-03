using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FastDownloadManager.Models;

namespace FastDownloadManager.Engine;

public sealed record MediaDownloadProgress(long DownloadedBytes, long TotalBytes, double SpeedBytesPerSecond, string? OutputPath);

public sealed class MediaDownloadService
{
    private static readonly HttpClient HttpClient = new();
    private static readonly Regex DownloadProgressPattern = new(
        @"(?<percent>\d+(?:\.\d+)?)%\s+of\s+~?(?<total>\d+(?:\.\d+)?)\s*(?<unit>[KMGT]?i?B)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ProgressSpeedPattern = new(
        @"(?<speed>\d+(?:\.\d+)?)\s*(?<unit>[KMGT]?i?B)/s",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly ConcurrentDictionary<Guid, Process> _activeProcesses = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activeTokens = new();

    public string? GetYtDlpPath() => FindBinary("yt-dlp.exe") ?? FindBinary("yt-dlp");
    public string? GetFfmpegPath() => FindBinary("ffmpeg.exe") ?? FindBinary("ffmpeg");

    public async Task<IReadOnlyList<MediaFormatOption>> GetFormatsAsync(
        string url,
        string browserCookies = "None",
        CancellationToken cancellationToken = default)
    {
        string ytDlpPath = GetYtDlpPath() ?? throw new FileNotFoundException("yt-dlp.exe was not found. Use the download button to install it.");
        var startInfo = CreateStartInfo(ytDlpPath);
        AddBrowserCookiesArgument(startInfo, browserCookies);
        startInfo.ArgumentList.Add("-J");
        startInfo.ArgumentList.Add("--no-warnings");
        startInfo.ArgumentList.Add("--no-playlist");
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add(url);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start yt-dlp.");
        Task<string> outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        string output = await outputTask;
        string error = await errorTask;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"yt-dlp could not inspect the URL: {error.Trim()}");

        using JsonDocument document = JsonDocument.Parse(output);
        var heights = new HashSet<int>();
        if (document.RootElement.TryGetProperty("formats", out JsonElement formats) &&
            formats.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement format in formats.EnumerateArray())
            {
                if (format.TryGetProperty("height", out JsonElement heightElement) &&
                    heightElement.TryGetInt32(out int height) &&
                    height > 0 &&
                    format.TryGetProperty("vcodec", out JsonElement videoCodec) &&
                    videoCodec.GetString() != "none")
                    heights.Add(height);
            }
        }

        var options = new List<MediaFormatOption>
        {
            new() { Name = "Best Video + Audio (MP4)", FormatSelector = "bv*[ext=mp4]+ba[ext=m4a]/b[ext=mp4]/best", MergeMp4 = true }
        };
        foreach (int height in heights.Where(value => value <= 4320).OrderByDescending(value => value))
        {
            options.Add(new MediaFormatOption
            {
                Name = $"{height}p (video + audio)",
                FormatSelector = $"bv*[height<={height}]+ba/best[height<={height}]"
            });
        }
        options.Add(new MediaFormatOption
        {
            Name = "Audio Only (MP3)",
            FormatSelector = "bestaudio/best",
            ExtractAudio = true
        });
        return options;
    }

    public async Task DownloadAsync(
        DownloadItem item,
        string outputFolder,
        IProgress<MediaDownloadProgress> progress,
        string browserCookies,
        CancellationToken cancellationToken = default)
    {
        string ytDlpPath = GetYtDlpPath() ?? throw new FileNotFoundException("yt-dlp.exe was not found.");
        string? ffmpegPath = GetFfmpegPath();
        if ((item.MediaExtractAudio || item.MediaMergeMp4) && ffmpegPath == null)
            throw new FileNotFoundException("ffmpeg.exe is required to convert or merge media. Install it in Engine/Binaries or add it to PATH.");

        Directory.CreateDirectory(outputFolder);
        string cookieBrowser = browserCookies.Trim();
        try
        {
            await RunDownloadAttemptAsync(item, outputFolder, progress, ytDlpPath, ffmpegPath, cookieBrowser, cancellationToken);
        }
        catch (InvalidOperationException ex) when (
            !string.Equals(cookieBrowser, "None", StringComparison.OrdinalIgnoreCase) &&
            ex.Message.Contains("Could not copy", StringComparison.OrdinalIgnoreCase) &&
            ex.Message.Contains("cookie database", StringComparison.OrdinalIgnoreCase))
        {
            item.StatusMessage = "Browser cookie database is locked; retrying without browser cookies...";
            await RunDownloadAttemptAsync(item, outputFolder, progress, ytDlpPath, ffmpegPath, "None", cancellationToken);
        }
    }

    private async Task RunDownloadAttemptAsync(
        DownloadItem item,
        string outputFolder,
        IProgress<MediaDownloadProgress> progress,
        string ytDlpPath,
        string? ffmpegPath,
        string browserCookies,
        CancellationToken cancellationToken)
    {
        var startInfo = CreateStartInfo(ytDlpPath);
        AddBrowserCookiesArgument(startInfo, browserCookies);
        startInfo.ArgumentList.Add("--newline");
        startInfo.ArgumentList.Add("--no-warnings");
        startInfo.ArgumentList.Add("--no-playlist");
        startInfo.ArgumentList.Add("--progress");
        startInfo.ArgumentList.Add("--progress-template");
        startInfo.ArgumentList.Add("download:__FDM_PROGRESS__%(progress._percent)s|%(progress.speed)s|%(progress.total_bytes_estimate)s|%(progress.downloaded_bytes)s");
        if (Uri.TryCreate(item.Referer, UriKind.Absolute, out _))
        {
            startInfo.ArgumentList.Add("--referer");
            startInfo.ArgumentList.Add(item.Referer);
        }
        if (!string.IsNullOrWhiteSpace(item.UserAgent) && item.UserAgent.Length <= 512 && !item.UserAgent.Any(char.IsControl))
        {
            startInfo.ArgumentList.Add("--user-agent");
            startInfo.ArgumentList.Add(item.UserAgent);
        }
        if (ffmpegPath != null)
        {
            startInfo.ArgumentList.Add("--ffmpeg-location");
            startInfo.ArgumentList.Add(Path.GetDirectoryName(ffmpegPath) ?? ffmpegPath);
        }
        startInfo.ArgumentList.Add("--print");
        startInfo.ArgumentList.Add("after_move:FINAL_PATH:%(filepath)s");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add(item.MediaFormatSelector);
        if (item.MediaMergeMp4)
        {
            startInfo.ArgumentList.Add("--merge-output-format");
            startInfo.ArgumentList.Add("mp4");
        }
        if (item.MediaExtractAudio)
        {
            startInfo.ArgumentList.Add("--extract-audio");
            startInfo.ArgumentList.Add("--audio-format");
            startInfo.ArgumentList.Add("mp3");
        }
        startInfo.ArgumentList.Add("-o");
        startInfo.ArgumentList.Add(Path.Combine(outputFolder, "%(title).200B [%(id)s].%(ext)s"));
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add(item.Url);

        string? titlePrefix = GetOutputTitlePrefix(item.FileName);
        DateTime downloadStartedAtUtc = DateTime.UtcNow;
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start yt-dlp.");
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!_activeProcesses.TryAdd(item.Id, process))
        {
            if (!process.HasExited)
                process.Kill(true);
            throw new InvalidOperationException("A media process is already running for this download.");
        }
        if (!_activeTokens.TryAdd(item.Id, linkedCancellation))
        {
            _activeProcesses.TryRemove(item.Id, out _);
            if (!process.HasExited)
                process.Kill(true);
            throw new InvalidOperationException("A media cancellation token is already active for this download.");
        }

        CancellationToken ct = linkedCancellation.Token;
        item.Status = DownloadStatus.Downloading;
        item.StatusMessage = "Starting media download...";
        item.ActiveThreads = 1;
        Task? stdoutTask = null;
        Task? stderrTask = null;
        try
        {
            var errorOutput = new StringBuilder();
            var progressAccumulator = new ProgressAccumulator();
            string? actualOutputPath = null;
            stdoutTask = ReadProgressLinesAsync(
                process.StandardOutput, item, progress, progressAccumulator, null, path => actualOutputPath = path, ct);
            stderrTask = ReadProgressLinesAsync(
                process.StandardError, item, progress, progressAccumulator, errorOutput, null, ct);
            await process.WaitForExitAsync(ct);
            await Task.WhenAll(stdoutTask, stderrTask);
            string error = errorOutput.ToString();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"yt-dlp failed (exit {process.ExitCode}): {error.Trim()}");

            if (string.IsNullOrWhiteSpace(actualOutputPath) || !File.Exists(actualOutputPath))
                actualOutputPath = FindRecentOutputFile(outputFolder, downloadStartedAtUtc, titlePrefix);
            if (string.IsNullOrWhiteSpace(actualOutputPath) || !File.Exists(actualOutputPath))
                throw new IOException($"yt-dlp completed but the final output file could not be found in '{outputFolder}'.");

            var outputInfo = new FileInfo(actualOutputPath);
            item.DestinationPath = outputInfo.FullName;
            item.FileName = outputInfo.Name;
            item.TotalBytes = outputInfo.Length;
            item.DownloadedBytes = outputInfo.Length;
            item.SpeedBytesPerSec = 0;
            item.ActiveThreads = 0;
            progress.Report(new MediaDownloadProgress(outputInfo.Length, outputInfo.Length, 0, outputInfo.FullName));
            item.Status = DownloadStatus.Completed;
            item.StatusMessage = "Completed";
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(true);
            await process.WaitForExitAsync();
            if (stdoutTask != null && stderrTask != null)
            {
                try
                {
                    await Task.WhenAll(stdoutTask, stderrTask);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                catch (IOException) when (process.HasExited)
                {
                }
            }
            item.SpeedBytesPerSec = 0;
            item.ActiveThreads = 0;
            item.Status = DownloadStatus.Paused;
            item.StatusMessage = "Paused";
        }
        finally
        {
            _activeTokens.TryRemove(item.Id, out _);
            _activeProcesses.TryRemove(item.Id, out _);
        }
    }

    private static async Task ReadProgressLinesAsync(
        StreamReader reader,
        DownloadItem item,
        IProgress<MediaDownloadProgress> progress,
        ProgressAccumulator accumulator,
        StringBuilder? errorOutput,
        Action<string>? outputPathFound,
        CancellationToken cancellationToken)
    {
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            string trimmedLine = line.Trim();
            if (errorOutput != null)
                errorOutput.AppendLine(line);

            if (trimmedLine.StartsWith("FINAL_PATH:", StringComparison.Ordinal))
            {
                string path = trimmedLine["FINAL_PATH:".Length..].Trim().Trim('"', '\'');
                outputPathFound?.Invoke(path);
                progress.Report(accumulator.Current(path));
                continue;
            }
            if (trimmedLine.StartsWith("__FDM_FILE__", StringComparison.Ordinal))
            {
                string path = trimmedLine["__FDM_FILE__".Length..].Trim().Trim('"', '\'');
                outputPathFound?.Invoke(path);
                progress.Report(accumulator.Current(path));
                continue;
            }

            if (TryParseProgress(line, out long downloaded, out long total, out double speed))
            {
                progress.Report(accumulator.Update(downloaded, total, speed));
            }
            else if (!string.IsNullOrWhiteSpace(line) && errorOutput == null)
            {
                item.StatusMessage = line.Trim();
            }
        }
    }

    private static bool TryParseProgress(string line, out long downloaded, out long total, out double speed)
    {
        downloaded = 0;
        total = 0;
        speed = 0;

        if (line.StartsWith("__FDM_PROGRESS__", StringComparison.Ordinal))
        {
            string[] values = line["__FDM_PROGRESS__".Length..].Split('|');
            if (values.Length == 4)
            {
                total = ParseLong(values[2]);
                downloaded = ParseLong(values[3]);
                speed = ParseDouble(values[1]);
                if (double.TryParse(values[0].TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out double percent) &&
                    percent >= 0 && percent <= 100 && total > 0 && downloaded <= 0)
                    downloaded = (long)(total * percent / 100);
                return total > 0 || downloaded > 0 || speed > 0;
            }
        }

        Match sizeMatch = DownloadProgressPattern.Match(line);
        if (!sizeMatch.Success ||
            !double.TryParse(sizeMatch.Groups["percent"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedPercent) ||
            !double.TryParse(sizeMatch.Groups["total"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedSize))
            return false;

        total = ToBytes(parsedSize, sizeMatch.Groups["unit"].Value);
        downloaded = total > 0 ? (long)(total * Math.Clamp(parsedPercent, 0, 100) / 100) : 0;
        Match speedMatch = ProgressSpeedPattern.Match(line);
        if (speedMatch.Success &&
            double.TryParse(speedMatch.Groups["speed"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedSpeed))
            speed = ToBytes(parsedSpeed, speedMatch.Groups["unit"].Value);
        return total > 0;
    }

    private static long ToBytes(double value, string unit)
    {
        string normalized = unit.ToUpperInvariant();
        int exponent = normalized[0] switch
        {
            'K' => 1,
            'M' => 2,
            'G' => 3,
            'T' => 4,
            _ => 0
        };
        bool binary = normalized.Contains('I');
        double multiplier = binary ? 1024 : 1000;
        double bytes = value * Math.Pow(multiplier, exponent);
        return bytes >= long.MaxValue ? long.MaxValue : (long)bytes;
    }

    private static string? GetOutputTitlePrefix(string fileName)
    {
        string prefix = Path.GetFileNameWithoutExtension(fileName).Trim();
        if (prefix.Length < 3 ||
            prefix.Equals("Preparing media download", StringComparison.OrdinalIgnoreCase) ||
            prefix.Equals("Browser video", StringComparison.OrdinalIgnoreCase) ||
            prefix.StartsWith("media-", StringComparison.OrdinalIgnoreCase))
            return null;

        foreach (char invalidCharacter in Path.GetInvalidFileNameChars())
            prefix = prefix.Replace(invalidCharacter, '_');
        return prefix;
    }

    private static string? FindRecentOutputFile(string outputFolder, DateTime downloadStartedAtUtc, string? titlePrefix)
    {
        string[] mediaExtensions =
        {
            ".mp4", ".mkv", ".webm", ".mov", ".avi", ".m4v",
            ".mp3", ".m4a", ".aac", ".flac", ".wav", ".ogg"
        };
        DateTime earliestAcceptedUtc = downloadStartedAtUtc.AddSeconds(-2);
        var candidates = Directory.EnumerateFiles(outputFolder, "*", SearchOption.TopDirectoryOnly)
            .Select(path => new FileInfo(path))
            .Where(file =>
                mediaExtensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase) &&
                !file.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) &&
                !file.Name.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase) &&
                (file.CreationTimeUtc >= earliestAcceptedUtc || file.LastWriteTimeUtc >= downloadStartedAtUtc))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ToList();

        if (titlePrefix != null)
        {
            FileInfo? matchingFile = candidates.FirstOrDefault(file =>
                file.Name.StartsWith(titlePrefix, StringComparison.OrdinalIgnoreCase));
            if (matchingFile != null)
                return matchingFile.FullName;
        }

        return candidates.FirstOrDefault()?.FullName;
    }

    public void Pause(Guid downloadId)
    {
        if (_activeTokens.TryGetValue(downloadId, out CancellationTokenSource? cancellation))
            cancellation.Cancel();
        if (_activeProcesses.TryGetValue(downloadId, out Process? process) && !process.HasExited)
            process.Kill(true);
    }

    public async Task<string> DownloadYtDlpAsync(CancellationToken cancellationToken = default)
    {
        string binaryDirectory = Path.Combine(AppContext.BaseDirectory, "Engine", "Binaries");
        Directory.CreateDirectory(binaryDirectory);
        string destination = Path.Combine(binaryDirectory, "yt-dlp.exe");
        string temporaryPath = destination + ".download";
        try
        {
            using (HttpResponseMessage response = await HttpClient.GetAsync(
                       "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe",
                       HttpCompletionOption.ResponseHeadersRead,
                       cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                await using var target = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                await response.Content.CopyToAsync(target, cancellationToken);
            }
            File.Move(temporaryPath, destination, true);
            return destination;
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static ProcessStartInfo CreateStartInfo(string executablePath) => new(executablePath)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };

    private static void AddBrowserCookiesArgument(ProcessStartInfo startInfo, string browserCookies)
    {
        string browser = browserCookies.Trim().ToLowerInvariant();
        if (browser == "none")
            return;
        if (browser is not ("brave" or "chrome" or "edge" or "firefox"))
            throw new ArgumentException("Unsupported browser cookie source.", nameof(browserCookies));

        startInfo.ArgumentList.Add("--cookies-from-browser");
        startInfo.ArgumentList.Add(browser);
    }

    private static string? FindBinary(string executableName)
    {
        string bundled = Path.Combine(AppContext.BaseDirectory, "Engine", "Binaries", executableName);
        if (File.Exists(bundled))
            return bundled;
        string workingDirectoryBinary = Path.Combine(Environment.CurrentDirectory, "Engine", "Binaries", executableName);
        if (File.Exists(workingDirectoryBinary))
            return workingDirectoryBinary;

        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
            return null;

        foreach (string directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(directory.Trim('"'), executableName);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static long ParseLong(string value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long result) ? result : 0;

    private static double ParseDouble(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) ? result : 0;

    private sealed class ProgressAccumulator
    {
        private readonly object _lock = new();
        private long _downloadedBytes;
        private long _totalBytes;
        private double _speedBytesPerSecond;

        public MediaDownloadProgress Update(long downloadedBytes, long totalBytes, double speedBytesPerSecond)
        {
            lock (_lock)
            {
                _downloadedBytes = Math.Max(_downloadedBytes, downloadedBytes);
                _totalBytes = Math.Max(_totalBytes, totalBytes);
                _speedBytesPerSecond = speedBytesPerSecond;
                return new MediaDownloadProgress(_downloadedBytes, _totalBytes, _speedBytesPerSecond, null);
            }
        }

        public MediaDownloadProgress Current(string? outputPath = null)
        {
            lock (_lock)
                return new MediaDownloadProgress(_downloadedBytes, _totalBytes, _speedBytesPerSecond, outputPath);
        }
    }
}
