using System.Globalization;
using Rigbay.Abstractions;

namespace Rigbay.Scenes.Drive;

/// <summary>
/// TEST ONLY, for the live check of the Game scenes module in your own Rigbay instance: a publisher of ONE made-up reading, <c>scenes-drive.streaming</c>, that you drive by
/// writing a file next to the module (<c>drive.txt</c> in the module's own folder). Like a publisher built for host API 0.1.4 (Sunshine's <c>sunshine.streaming</c> is the real one) it
/// publishes only while something asks for the reading, at the interval the demand gives.
/// <list type="bullet">
/// <item>the file holds a number (<c>1</c>, <c>0</c>): that number is published at every look;</item>
/// <item>the file holds <c>silent</c>: nothing is published (the last value gets old: "no data");</item>
/// <item>there is no file: the reading is withdrawn (nobody publishes it).</item>
/// </list>
/// It touches nothing on the machine except reading that one file.
/// </summary>
public sealed class DriveModule : IModule
{
    private static readonly MetricId Streaming = new("scenes-drive.streaming");
    private static readonly TimeSpan Fast = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private IHostServices? _host;
    private Timer? _timer;
    private bool _stopped;
    private bool _withdrawn;

    public ProbeResult Probe() => ProbeResult.Yes();

    public void Initialize(IHostServices host)
    {
        _host = host;
        _stopped = false;
        host.Metrics.Describe(new MetricDescriptor(Streaming, Text.Literal("Drive: streaming"), MetricUnit.Count, "0"));
        host.Metrics.SubscribersChanged += OnDemandChanged;
        lock (_gate) _timer = new Timer(OnTimer, null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    public void Shutdown()
    {
        lock (_gate)
        {
            _stopped = true;
            _timer?.Dispose();
            _timer = null;
        }
        if (_host is { } host)
        {
            host.Metrics.SubscribersChanged -= OnDemandChanged;
            host.Metrics.Withdraw(Streaming);
        }
    }

    private void OnDemandChanged()
    {
        lock (_gate) if (!_stopped) _timer?.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private void OnTimer(object? state)
    {
        var host = _host;
        if (host is null) return;
        var next = TimeSpan.FromSeconds(2);
        try
        {
            var demand = host.Evaluate(new[] { Streaming }, Fast, Timeout.InfiniteTimeSpan);
            if (demand.Kind != DemandKind.Idle)
            {
                string file = Path.Combine(host.ModuleDirectory, "drive.txt");
                string text = File.Exists(file) ? File.ReadAllText(file).Trim() : "";
                if (text.Length == 0)
                {
                    if (!_withdrawn) { host.Metrics.Withdraw(Streaming); _withdrawn = true; host.Log.Info("drive: no file, the reading is withdrawn"); }
                }
                else if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                {
                    _withdrawn = false;
                    host.Metrics.Publish(Streaming, value, MetricUnit.Count);
                    host.Log.Info($"drive: published {value} ({demand.Kind}, every {demand.Interval.TotalSeconds:0} s)");
                }
                // anything else ("silent"): publishes nothing, so the last value gets old
                next = demand.Interval;
            }
        }
        catch (Exception ex)
        {
            host.Log.Error("drive failed", ex);
        }
        finally
        {
            lock (_gate) if (!_stopped) _timer?.Change(next, Timeout.InfiniteTimeSpan);
        }
    }
}
