namespace ApiRateLimiter.RateLimiting;

/// <summary>
/// Holds the live config and re-reads the file when its contents change. A bad
/// edit is logged and the last good config stays in force.
/// </summary>
/// <remarks>
/// Polls contents rather than using FileSystemWatcher, which is unreliable on
/// container mounts and network drives.
/// </remarks>
public sealed class RateLimitConfigSource : IDisposable
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private readonly string _file;
    private readonly IReadOnlySet<string> _knownRoutes;
    private readonly ILogger<RateLimitConfigSource> _logger;
    private readonly ITimer _timer;
    private string _lastRead;
    private volatile RateLimitConfig _current;

    public RateLimitConfigSource(
        string file, IReadOnlySet<string> knownRoutes, TimeProvider time, ILogger<RateLimitConfigSource> logger)
    {
        (_file, _knownRoutes, _logger) = (file, knownRoutes, logger);
        // Not caught: the API must never start with limits nobody intended.
        _lastRead = File.ReadAllText(file);
        _current = RateLimitConfig.Parse(_lastRead, knownRoutes);
        _timer = time.CreateTimer(_ => ReloadIfChanged(), null, PollInterval, PollInterval);
    }

    public RateLimitConfig Current => _current;

    private void ReloadIfChanged()
    {
        try
        {
            var contents = File.ReadAllText(_file);
            if (contents == _lastRead) return;
            _lastRead = contents;
            _current = RateLimitConfig.Parse(contents, _knownRoutes);
            _logger.LogInformation("Reloaded rate limits from {File}", _file);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Rate limit config reload failed; keeping the previous limits");
        }
    }

    public void Dispose() => _timer.Dispose();
}
