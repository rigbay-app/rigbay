using Rigbay.Abstractions;

namespace Rigbay.Scenes;

/// <summary>What the module knows about a scene's reading at the last look.</summary>
internal enum ReadingState
{
    /// <summary>Not looked at (the scene is off, or the poll has not run yet).</summary>
    Unknown,

    /// <summary>No sample, a withdrawn metric, or a sample older than twice the interval: never treated as a value.</summary>
    NoData,

    /// <summary>A fresh sample and the comparison holds.</summary>
    Holds,

    /// <summary>A fresh sample and the comparison does not hold.</summary>
    NotHolding,
}

/// <summary>The answer for one reading: its state and the sample that gave it (when there is a fresh one).</summary>
internal readonly record struct ReadingView(ReadingState State, double? Value, DateTimeOffset? At);

internal static class Readings
{
    /// <summary>The stored form of a metric id typed by the owner: trimmed, lower case. Null when it is not a valid id (an empty text is not either).</summary>
    public static string? Normalise(string? text)
    {
        var t = (text ?? "").Trim().ToLowerInvariant();
        return MetricId.IsValid(t) ? t : null;
    }

    public static bool IsStoredMetric(string? metric) => metric is not null && MetricId.IsValid(metric);

    public static string ComparisonKey(string compare) => "cmp." + (Comparison.IsValid(compare) ? compare : Comparison.Above);
}

/// <summary>
/// The readings the scenes ask for. Each id is asked for with <see cref="IMetricsBus.SubscribeBackground"/> (never <c>Subscribe</c>, which would count as a reader and make every
/// publisher poll at its fast rate) and only while <see cref="Want"/> lists it. A sample older than twice the interval, a withdrawn metric or a metric nobody publishes is
/// "no data": it is never the value, so a stale "streaming = 1" cannot keep a scene running or start one.
/// </summary>
internal sealed class ReadingFeed : IDisposable
{
    private readonly IMetricsBus _bus;
    private readonly ILog _log;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _gate = new();
    private readonly Dictionary<string, IDisposable> _subscriptions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MetricSample> _last = new(StringComparer.Ordinal);
    private bool _disposed;

    public ReadingFeed(IMetricsBus bus, ILog log, TimeSpan interval, Func<DateTimeOffset> now)
    {
        _bus = bus;
        _log = log;
        // the host moves an interval into 5 s to 1 h; the age limit uses the same number
        Interval = interval < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : interval;
        _now = now;
    }

    /// <summary>How often a publisher is asked to publish in the background; a sample is old after twice this.</summary>
    public TimeSpan Interval { get; }

    /// <summary>The ids that are being asked for now (tests).</summary>
    public IReadOnlyCollection<string> Asked { get { lock (_gate) return _subscriptions.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(); } }

    /// <summary>Asks for exactly these ids: new ones are subscribed, ones no longer listed are dropped (and forgotten).</summary>
    public void Want(IReadOnlyCollection<string> metrics)
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var id in _subscriptions.Keys.Where(k => !metrics.Contains(k)).ToList())
            {
                try { _subscriptions[id].Dispose(); } catch (Exception ex) { _log.Warn("scenes: dropping the reading " + id + " failed: " + ex.Message); }
                _subscriptions.Remove(id);
                _last.Remove(id);
            }
            foreach (var id in metrics)
            {
                if (_subscriptions.ContainsKey(id) || !MetricId.IsValid(id)) continue;
                var metric = new MetricId(id);
                try
                {
                    _subscriptions[id] = _bus.SubscribeBackground(metric, Interval, Record);
                    if (_bus.Latest(metric) is { } cached) _last[id] = cached;   // judged by its age like any other
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // for example a module may hold at most 64: the reading then stays "no data" and the scene waits
                    _log.Warn("scenes: asking for the reading " + id + " failed: " + ex.Message);
                }
            }
        }
    }

    private void Record(MetricSample sample)
    {
        lock (_gate)
        {
            if (_disposed || !_subscriptions.ContainsKey(sample.Id.Value)) return;
            _last[sample.Id.Value] = sample;
        }
    }

    /// <summary>The state of one reading against a comparison, now.</summary>
    public ReadingView Evaluate(string metric, string compare, double limit)
    {
        MetricSample? sample;
        lock (_gate) sample = _last.GetValueOrDefault(metric);
        if (sample is null || !sample.IsAvailable || !double.IsFinite(sample.Value) || _now() - sample.Timestamp > Interval * 2)
            return new ReadingView(ReadingState.NoData, null, null);
        return new ReadingView(Comparison.Holds(compare, sample.Value, limit) ? ReadingState.Holds : ReadingState.NotHolding, sample.Value, sample.Timestamp);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var sub in _subscriptions.Values)
            {
                try { sub.Dispose(); } catch (Exception) { /* the host removes what is left when the module stops */ }
            }
            _subscriptions.Clear();
            _last.Clear();
        }
    }
}
