using System.Diagnostics;

namespace FastDownloadManager.Engine;

public sealed class BandwidthRateLimiter
{
    private readonly object _sync = new();
    private long _bytesPerSecond;
    private double _tokens;
    private long _lastTimestamp = Stopwatch.GetTimestamp();

    public void SetLimit(long bytesPerSecond)
    {
        if (bytesPerSecond < 0)
            throw new ArgumentOutOfRangeException(nameof(bytesPerSecond));

        lock (_sync)
        {
            _bytesPerSecond = bytesPerSecond;
            _tokens = bytesPerSecond;
            _lastTimestamp = Stopwatch.GetTimestamp();
        }
    }

    public async ValueTask WaitAsync(int byteCount, CancellationToken cancellationToken)
    {
        if (byteCount <= 0)
            return;

        double waitSeconds;
        lock (_sync)
        {
            if (_bytesPerSecond == 0)
                return;

            long now = Stopwatch.GetTimestamp();
            double elapsedSeconds = Math.Max(0, (now - _lastTimestamp) / (double)Stopwatch.Frequency);
            _tokens = Math.Min(_bytesPerSecond, _tokens + elapsedSeconds * _bytesPerSecond);
            _tokens -= byteCount;
            _lastTimestamp = now;
            waitSeconds = Math.Max(0, -_tokens / _bytesPerSecond);
        }

        if (waitSeconds > 0)
            await Task.Delay(TimeSpan.FromSeconds(waitSeconds), cancellationToken);
    }
}
