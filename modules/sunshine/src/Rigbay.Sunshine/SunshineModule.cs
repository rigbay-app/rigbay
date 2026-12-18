using System.Globalization;
using Rigbay.Abstractions;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine;

/// <summary>
/// Game streaming (Sunshine): turns the Sunshine host on and off, pairs Moonlight devices, edits the common stream settings and apps, and publishes whether a stream is
/// running. It talks to the service through the service control manager and to Sunshine's own web interface on <c>https://localhost:&lt;web port&gt;</c>, and only when that server
/// shows Sunshine's own certificate. Every change asks first. Read the skill <c>sunshine-module</c> before changing it.
/// </summary>
public sealed partial class SunshineModule : IModule
{
    private static readonly TimeSpan FastPoll = TimeSpan.FromSeconds(2), IdlePoll = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PairedEvery = TimeSpan.FromSeconds(10), WebEvery = TimeSpan.FromSeconds(10);

    internal static readonly MetricId RunningMetric = new("sunshine.running");
    internal static readonly MetricId StreamingMetric = new("sunshine.streaming");
    internal static readonly MetricId ClientsMetric = new("sunshine.clients");
    internal static readonly MetricId PairedMetric = new("sunshine.paired");
    private static readonly MetricId[] AllMetrics = { RunningMetric, StreamingMetric, ClientsMetric, PairedMetric };

    private Dependencies? _deps;
    private IHostServices? _host;
    private SunshineInstall? _install;
    private ServiceManager? _service;
    private ICredentialStore? _store;
    private ISunshineApi? _api;
    private ILogTail? _tail;
    private SunshineSettings _settings = new();
    private readonly object _settingsGate = new();
    private readonly StreamTracker _tracker = new();
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private readonly List<Task> _background = new();
    private volatile bool _stopping;
    private TimeSpan _pollInterval = IdlePoll;
    private readonly object _rateGate = new();
    private Timer? _timer;
    private bool _languageHooked;
    private bool _tailPrimed;
    private bool _logHidden;
    private DateTimeOffset _lastPaired = DateTimeOffset.MinValue, _lastWeb = DateTimeOffset.MinValue;
    private WebState? _web;
    private ApiStatus? _webStatus;
    private ServiceSnapshot _lastSnapshot = ServiceSnapshot.Missing;
    private bool _wasStreaming;

    // What the page shows. Values the module owns are set only through SetOwn, so its own sets are not taken for the owner's edits.
    private readonly ObservableValue<bool> _on = new(false);
    private readonly ObservableValue<bool> _startWithWindows = new(false);
    private readonly ObservableValue<bool> _startEnabled = new(false);
    private readonly ObservableValue<bool> _notify = new(true);
    private readonly ObservableValue<LocalisedText> _stateLine = new(LocalisedText.Of("state.checking"));
    private readonly ObservableValue<LocalisedText> _startLine = new(default);
    private readonly ObservableValue<LocalisedText> _webLine = new(default);
    private readonly ObservableValue<bool> _hasCredentials = new(false);
    private readonly ObservableValue<bool> _needsConnect = new(true);

    [ThreadStatic] private static bool _ownChange;

    /// <summary>The host's constructor: sets nothing (the real dependencies are made in <see cref="Probe"/>).</summary>
    public SunshineModule() { }

    /// <summary>Tests: the same module with fakes.</summary>
    internal SunshineModule(Dependencies deps) => _deps = deps;

    // ------------------------------------------------------------------ lifecycle

    /// <inheritdoc />
    public ProbeResult Probe()
    {
        _deps ??= Dependencies.Real();
        try
        {
            var outcome = InstallProbe.Probe(_deps.Services, _deps.Files, _deps.Flavour);
            return outcome.Supported ? ProbeResult.Yes() : ProbeResult.No(outcome.ReasonKey);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return ProbeResult.No("probe.unreadable");
        }
    }

    /// <inheritdoc />
    public void Initialize(IHostServices host)
    {
        _deps ??= Dependencies.Real();
        _host = host;
        _stopping = false;
        _tailPrimed = false;
        _tracker.Reset();
        _wasStreaming = false;

        _lastSnapshot = SafeQuery() ?? ServiceSnapshot.Missing;
        _install = InstallProbe.Read(_lastSnapshot, _deps.Files, _deps.Flavour);
        _service = new ServiceManager(_deps.Services, _deps.Clock, _deps.Flavour.ServiceName);
        _store = _deps.Credentials(host.DataDirectory);
        _tail = _deps.LogTail(_install);
        _api = _deps.Api(_install, _deps.Files, LoadCredentials, line => host.Log.Debug("web: " + line));
        _settings = host.Settings.Load<SunshineSettings>();
        SetOwn(_notify, _settings.NotifyStreaming);
        bool has = SafeCredentialsExist();
        SetOwn(_hasCredentials, has);
        _needsConnect.Value = !has;
        _accessText = has ? LocalisedText.Of("access.stored") : LocalisedText.Of("access.none");
        _access.Value = _accessText;
        _access.Changed -= UpdateAccessValue;
        _access.Changed += UpdateAccessValue;
        UpdateAccessValue();
        _notify.Changed -= OnNotifyChanged;
        _notify.Changed += OnNotifyChanged;
        _startWithWindows.Changed -= OnStartChanged;
        _startWithWindows.Changed += OnStartChanged;
        _on.Changed -= OnToggleChanged;
        _on.Changed += OnToggleChanged;

        DescribeMetrics(host);
        RegisterCommands(host);
        RegisterTray(host);
        if (!_languageHooked) { host.Localisation.LanguageChanged += OnLanguageChanged; _languageHooked = true; }
        host.PageVisible.Changed += OnPageVisibleChanged;
        host.Metrics.SubscribersChanged += UpdatePollRate;

        // Read only: what the service says now. Nothing is started, stopped or posted here.
        ApplyService(_lastSnapshot);
        RefreshTexts();
        InitializeVdd();   // reads the device list and the chosen device; the rule acts at the first poll, never here

        _pollInterval = Demand(host).Interval;
        if (_deps.AutoPoll) _timer = new Timer(_ => TimerTick(), null, TimeSpan.Zero, _pollInterval);
    }

    /// <inheritdoc />
    public void Shutdown()
    {
        _stopping = true;
        var host = _host;
        _timer?.Dispose();
        _timer = null;
        if (host is not null)
        {
            host.PageVisible.Changed -= OnPageVisibleChanged;
            host.Metrics.SubscribersChanged -= UpdatePollRate;
            if (_languageHooked) { host.Localisation.LanguageChanged -= OnLanguageChanged; _languageHooked = false; }
            foreach (var id in AllMetrics) host.Metrics.Withdraw(id);
        }
        _notify.Changed -= OnNotifyChanged;
        _access.Changed -= UpdateAccessValue;
        _startWithWindows.Changed -= OnStartChanged;
        _on.Changed -= OnToggleChanged;
        ShutdownVdd();
        // The service is never started or stopped by Shutdown, and the virtual display and the layout stay as they are.
        Task[] pending;
        lock (_background) pending = _background.ToArray();
        try { Task.WaitAll(pending, TimeSpan.FromSeconds(3)); } catch (Exception) { }
        (_api as IDisposable)?.Dispose();
        _api = null;
    }

    private Credentials? LoadCredentials()
    {
        try { return _store?.Load(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { return null; }
    }

    private bool SafeCredentialsExist()
    {
        try { return _store?.Exists ?? false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private ServiceSnapshot? SafeQuery()
    {
        try { return _deps!.Services.Query(_deps.Flavour.ServiceName); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _host?.Log.Warn("service query failed: " + e.GetType().Name);
            return null;
        }
    }

    // ------------------------------------------------------------------ polling

    /// <summary>
    /// How the module should look now (host API 0.1.4, <see cref="MetricDemand"/>): fast (2 s) while the page is on screen or somebody reads one of the metrics, at the
    /// asked interval when only a background reader asks (Game scenes, Watch), otherwise every 15 s. The service state, the log tail and the metrics are updated at every tick
    /// (a few bytes of local reading); the authenticated web calls (the paired count) only while somebody wants the readings.
    /// </summary>
    internal DemandState Demand(IHostServices host) => host.Evaluate(AllMetrics, FastPoll, IdlePoll);

    internal TimeSpan CurrentPollInterval { get { lock (_rateGate) return _pollInterval; } }

    private void UpdatePollRate()
    {
        var host = _host;
        if (host is null || _stopping) return;
        lock (_rateGate)
        {
            var interval = Demand(host).Interval;
            if (interval == _pollInterval) return;
            bool sooner = interval < _pollInterval;
            _pollInterval = interval;
            _timer?.Change(sooner ? TimeSpan.Zero : interval, interval);
        }
    }

    private void OnPageVisibleChanged()
    {
        UpdatePollRate();
        if (_host?.PageVisible.Value == true && !_stopping) Track(Task.Run(async () => { try { await RefreshAllAsync(onlyIfStale: true).ConfigureAwait(false); } catch (Exception e) { LogUnexpected("page refresh", e); } }));
    }

    private void TimerTick()
    {
        if (_stopping) return;
        try
        {
            var poll = PollOnceAsync();
            Track(poll);   // Shutdown waits for it like for the other background work
            poll.GetAwaiter().GetResult();
        }
        catch (Exception e) { LogUnexpected("poll", e); }   // a timer thread is outside the host's boundary: nothing may escape
    }

    private void LogUnexpected(string what, Exception e)
    {
        try { _host?.Log.Warn(what + " failed: " + e.GetType().Name, e); } catch (Exception) { }
    }

    /// <summary>
    /// One look at the machine: service, then the log tail, then the metrics, then the virtual display rule, then (only when somebody wants them) the paired
    /// count. The timer calls it; tests call it directly. With <paramref name="act"/> false (the status verb) the rule only reads.
    /// </summary>
    internal async Task PollOnceAsync(bool act = true)
    {
        var host = _host;
        if (host is null || _stopping || _deps is null) return;
        if (!await _pollGate.WaitAsync(0).ConfigureAwait(false)) return;   // a poll is still running: skip this one
        try
        {
            var snapshot = SafeQuery();
            if (snapshot is null) return;
            _lastSnapshot = snapshot;
            ApplyService(snapshot);
            ReadLog(host, snapshot);
            PublishMetrics(host, snapshot);
            try { await VddTickAsync(host, snapshot, act).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception e) { LogUnexpected("virtual display", e); }   // the rule never stops the poll

            if (!_stopping && snapshot.State == ServiceState.Running && Demand(host).Kind != DemandKind.Idle && _hasCredentials.Value && _deps.Clock.Now - _lastPaired >= PairedEvery)
            {
                _lastPaired = _deps.Clock.Now;
                var list = await ApiAsync(a => a.ListDevicesAsync(host.StopToken)).ConfigureAwait(false);
                if (list.Ok) { host.Metrics.Publish(PairedMetric, list.Value!.Count, MetricUnit.Count); UpdateDevices(list.Value!); }
                else host.Metrics.Withdraw(PairedMetric);
            }
            else if (snapshot.State != ServiceState.Running) host.Metrics.Withdraw(PairedMetric);
            RefreshTexts();
        }
        finally { _pollGate.Release(); }
    }

    /// <summary>Brings the switches and the tray in line with the service.</summary>
    private void ApplyService(ServiceSnapshot snapshot)
    {
        bool on = snapshot.Exists && snapshot.State is ServiceState.Running or ServiceState.StartPending;
        if (!(_service?.Busy ?? false)) SetOwn(_on, on);   // while a change runs the switch shows what was asked; the end of the change puts it right
        SetOwn(_startWithWindows, snapshot.Start == StartKind.Automatic);
        _startEnabled.Value = snapshot.Exists && snapshot.Start != StartKind.Disabled;
        if (_trayItem is { } tray) tray.Checked.Value = on;
    }

    private void ReadLog(IHostServices host, ServiceSnapshot snapshot)
    {
        if (_tail is null || _install is null) return;
        var read = _tail.ReadNew();
        var now = _deps!.Clock.Now;
        if (read.Restarted) _tracker.Reset();   // a new log: Sunshine started again, nobody is connected from before
        if (read.Restarted || !read.Readable) _hold.Forget();   // whether Sunshine holds a display configuration is known again from its first line on
        int before = _tracker.Connected;
        bool changedStream = false;
        foreach (var line in read.Lines)
        {
            _tracker.Apply(line);
            _hold.Apply(line, now);
            if (_tailPrimed && line.Contains("]: Info: Sunshine version:", StringComparison.Ordinal)) _sunshineStartedAt = now;
        }
        if (snapshot.State != ServiceState.Running) _tracker.Reset();   // the program is gone, so is every stream
        _logHidden = !_install.LogShowsStreams;
        if (_tracker.Connected != before) changedStream = true;

        bool streaming = _tracker.Streaming;
        if (changedStream && _tailPrimed && _notify.Value) NotifyStreaming(host, before, _tracker.Connected);
        if (read.Readable) _tailPrimed = true;
        if (streaming != _wasStreaming)
        {
            if (_wasStreaming) _lastStreamEnd = now;   // the virtual display rule waits Sunshine's revert delay from here
            _wasStreaming = streaming;
            host.RequestPageRefresh();   // the text of the question on the on/off switch says whether a stream would end
        }
    }

    private void NotifyStreaming(IHostServices host, int before, int now)
    {
        try
        {
            if (now > before) host.Toast.Show(new ToastMessage(LocalisedText.Of("toast.title"), LocalisedText.Of("toast.stream-started", now), ToastKind.Info));
            else if (now == 0 && before > 0) host.Toast.Show(new ToastMessage(LocalisedText.Of("toast.title"), LocalisedText.Of("toast.stream-stopped"), ToastKind.Info));
            else if (now < before) host.Toast.Show(new ToastMessage(LocalisedText.Of("toast.title"), LocalisedText.Of("toast.stream-left", now), ToastKind.Info));
        }
        catch (Exception e) { LogUnexpected("notification", e); }
    }

    private void PublishMetrics(IHostServices host, ServiceSnapshot snapshot)
    {
        host.Metrics.Publish(RunningMetric, snapshot.State == ServiceState.Running ? 1 : 0, MetricUnit.Count);
        if (_logHidden)
        {
            // The log level hides the connect lines: say nothing rather than a false 0.
            host.Metrics.Withdraw(StreamingMetric);
            host.Metrics.Withdraw(ClientsMetric);
            return;
        }
        host.Metrics.Publish(StreamingMetric, _tracker.Streaming ? 1 : 0, MetricUnit.Count);
        host.Metrics.Publish(ClientsMetric, _tracker.Connected, MetricUnit.Count);
    }

    private void DescribeMetrics(IHostServices host)
    {
        host.Metrics.Describe(new MetricDescriptor(RunningMetric, "metric.running", MetricUnit.Count, "0") { DescriptionKey = "metric.running.description" });
        host.Metrics.Describe(new MetricDescriptor(StreamingMetric, "metric.streaming", MetricUnit.Count, "0") { DescriptionKey = "metric.streaming.description" });
        host.Metrics.Describe(new MetricDescriptor(ClientsMetric, "metric.clients", MetricUnit.Count, "0") { DescriptionKey = "metric.clients.description" });
        host.Metrics.Describe(new MetricDescriptor(PairedMetric, "metric.paired", MetricUnit.Count, "0") { DescriptionKey = "metric.paired.description" });
    }

    // ------------------------------------------------------------------ texts

    private void RefreshTexts()
    {
        var snapshot = _lastSnapshot;
        if (!snapshot.Exists) _stateLine.Value = LocalisedText.Of("state.no-service");
        else if (snapshot.State == ServiceState.Running)
        {
            if (_logHidden) _stateLine.Value = LocalisedText.Of("state.running-no-log");
            else _stateLine.Value = _tracker.Connected switch
            {
                0 => LocalisedText.Of("state.running"),
                1 => LocalisedText.Of("state.streaming-one"),
                var n => LocalisedText.Of("state.streaming-many", n),
            };
        }
        else if (snapshot.State == ServiceState.StartPending) _stateLine.Value = LocalisedText.Of("state.starting");
        else if (snapshot.State == ServiceState.StopPending) _stateLine.Value = LocalisedText.Of("state.stopping");
        else _stateLine.Value = LocalisedText.Of("state.off");
        _startLine.Value = snapshot.Start == StartKind.Disabled ? LocalisedText.Of("start.disabled") : default;
        UpdateAccessValue();
        RefreshWebLine();
    }

    private void RefreshWebLine()
    {
        if (_install is null) return;
        var port = _install.WebPort;
        _webLine.Value = _webStatus switch
        {
            null => default,
            ApiStatus.Ok when _web is { NoPasswordSet: true } => LocalisedText.Of("web.no-password", port),
            ApiStatus.Ok => LocalisedText.Of("web.ok", port),
            ApiStatus.CertificateRefused => LocalisedText.Of("web.certificate", port),
            ApiStatus.Unreachable => LocalisedText.Of("web.unreachable", port),
            _ => LocalisedText.Of("web.failed", port),
        };
    }

    private void OnLanguageChanged()
    {
        var host = _host;
        if (host is null || _stopping) return;
        RefreshTexts();
        RefreshVddTexts();   // the state of the virtual display is a resolved text
        host.RequestPageRefresh();
    }

    // ------------------------------------------------------------------ settings, background work

    private void OnNotifyChanged()
    {
        if (_ownChange) return;
        lock (_settingsGate) _settings.NotifyStreaming = _notify.Value;
        SaveSettings();
    }

    private void SaveSettings()
    {
        var host = _host;
        if (host is null) return;
        try { lock (_settingsGate) host.Settings.Save(_settings); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { host.Log.Warn("settings could not be saved: " + e.Message); }
    }

    private void Track(Task task)
    {
        lock (_background)
        {
            _background.RemoveAll(t => t.IsCompleted);
            _background.Add(task);
        }
    }

    /// <summary>Tests: waits for the work the module started in the background.</summary>
    internal async Task WhenIdleAsync()
    {
        while (true)
        {
            Task[] pending;
            lock (_background) pending = _background.Where(t => !t.IsCompleted).ToArray();
            if (pending.Length == 0) return;
            try { await Task.WhenAll(pending).ConfigureAwait(false); } catch (Exception) { }
        }
    }

    /// <summary>Sets a value the module owns without the module taking it for the owner's edit (<c>Changed</c> runs synchronously on this thread).</summary>
    private static void SetOwn<T>(ObservableValue<T> value, T next)
    {
        bool before = _ownChange;
        _ownChange = true;
        try { value.Value = next; }
        finally { _ownChange = before; }
    }

    internal static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Where a request came from; it decides whether a notification is shown.</summary>
internal enum Origin
{
    Page,
    Tray,
    Hotkey,
    Verb,
}
