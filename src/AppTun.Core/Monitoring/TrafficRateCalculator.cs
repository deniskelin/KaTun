namespace AppTun.Core.Monitoring;

internal readonly record struct TrafficRates(double UploadBytesPerSecond, double DownloadBytesPerSecond);

internal sealed class TrafficRateCalculator
{
    private const double MinimumElapsedSeconds = 0.25;
    private readonly long _windowTicks;
    private readonly long _minimumElapsedTicks;
    private readonly long _timestampFrequency;
    private readonly Queue<SamplePoint> _samples = [];
    private long _sessionId = -1;
    private long _lastUploaded;
    private long _lastDownloaded;
    private TrafficRates _lastRates;

    public TrafficRateCalculator(TimeSpan window, long timestampFrequency)
    {
        if (window <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(window));
        if (timestampFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(timestampFrequency));
        _timestampFrequency = timestampFrequency;
        _windowTicks = Math.Max(1, (long)Math.Round(window.TotalSeconds * timestampFrequency));
        _minimumElapsedTicks = Math.Max(1, (long)Math.Round(MinimumElapsedSeconds * timestampFrequency));
    }

    public TrafficRates Sample(
        long sessionId,
        long uploadedBytes,
        long downloadedBytes,
        long timestamp,
        bool isRunning)
    {
        if (!isRunning)
        {
            Reset(sessionId, uploadedBytes, downloadedBytes);
            return default;
        }

        if (_samples.Count == 0 ||
            sessionId != _sessionId ||
            uploadedBytes < _lastUploaded ||
            downloadedBytes < _lastDownloaded ||
            timestamp <= _samples.Last().Timestamp)
        {
            Reset(sessionId, uploadedBytes, downloadedBytes);
            _samples.Enqueue(new(timestamp, uploadedBytes, downloadedBytes));
            return default;
        }

        var previous = _samples.Last();
        var elapsedSincePrevious = timestamp - previous.Timestamp;
        if (elapsedSincePrevious > _windowTicks)
        {
            _lastUploaded = uploadedBytes;
            _lastDownloaded = downloadedBytes;
            _samples.Clear();
            _samples.Enqueue(new(timestamp, uploadedBytes, downloadedBytes));
            var gapSeconds = elapsedSincePrevious / (double)_timestampFrequency;
            _lastRates = new(
                Math.Max(0, uploadedBytes - previous.UploadedBytes) / gapSeconds,
                Math.Max(0, downloadedBytes - previous.DownloadedBytes) / gapSeconds);
            return _lastRates;
        }

        _lastUploaded = uploadedBytes;
        _lastDownloaded = downloadedBytes;
        _samples.Enqueue(new(timestamp, uploadedBytes, downloadedBytes));

        var cutoff = timestamp - _windowTicks;
        while (_samples.Count > 1 && _samples.Peek().Timestamp < cutoff)
            _samples.Dequeue();

        var oldest = _samples.Peek();
        var elapsedTicks = timestamp - oldest.Timestamp;
        if (elapsedTicks < _minimumElapsedTicks) return _lastRates;

        var elapsedSeconds = elapsedTicks / (double)_timestampFrequency;
        _lastRates = new(
            Math.Max(0, uploadedBytes - oldest.UploadedBytes) / elapsedSeconds,
            Math.Max(0, downloadedBytes - oldest.DownloadedBytes) / elapsedSeconds);
        return _lastRates;
    }

    private void Reset(long sessionId, long uploadedBytes, long downloadedBytes)
    {
        _samples.Clear();
        _sessionId = sessionId;
        _lastUploaded = uploadedBytes;
        _lastDownloaded = downloadedBytes;
        _lastRates = default;
    }

    private readonly record struct SamplePoint(
        long Timestamp,
        long UploadedBytes,
        long DownloadedBytes);
}
