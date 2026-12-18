#pragma warning disable CS0649   // fields a test may set
using System.Globalization;
using System.Text.Json.Nodes;
using Rigbay.Abstractions;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine.Tests;

// Everything the tests use is made up: the install folder C:\Sun, the user "example-user", the password "example-password-not-real", the devices "example-phone" and "example-tv".
// No test ever touches the real SunshineService, a real file of Sunshine's or the real web port.

internal sealed class FakeClock : IClock
{
    private readonly object _gate = new();
    private DateTimeOffset _now = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
    public int Delays;

    public DateTimeOffset Now { get { lock (_gate) return _now; } set { lock (_gate) _now = value; } }

    public Task Delay(TimeSpan span, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Increment(ref Delays);
        lock (_gate) _now += span;
        return Task.CompletedTask;
    }
}

/// <summary>The one service. Start and Stop change <see cref="Snapshot"/> at once, unless a test sets a result or says the state never arrives.</summary>
internal sealed class FakeServices : IServiceControl
{
    private readonly object _gate = new();
    public ServiceSnapshot Snapshot = new(true, ServiceState.Running, StartKind.Automatic, "\"C:\\Sun\\tools\\sunshinesvc.exe\"");
    public readonly List<string> Calls = new();
    public readonly List<StartKind> StartChanges = new();
    public int StartResult, StopResult, SetStartResult;
    public bool StateNeverArrives;
    public Exception? QueryThrows;
    public string? LastName;

    public ServiceSnapshot Query(string serviceName)
    {
        if (QueryThrows is { } ex) throw ex;
        lock (_gate) { LastName = serviceName; return serviceName == "SunshineService" ? Snapshot : ServiceSnapshot.Missing; }
    }

    public int Start(string serviceName)
    {
        lock (_gate)
        {
            Calls.Add("start " + serviceName);
            if (StartResult != 0) return StartResult;
            if (!StateNeverArrives) Snapshot = Snapshot with { State = ServiceState.Running };
            return 0;
        }
    }

    public int Stop(string serviceName)
    {
        lock (_gate)
        {
            Calls.Add("stop " + serviceName);
            if (StopResult != 0) return StopResult;
            if (!StateNeverArrives) Snapshot = Snapshot with { State = ServiceState.Stopped };
            return 0;
        }
    }

    public int SetStartKind(string serviceName, StartKind start)
    {
        lock (_gate)
        {
            Calls.Add("start-type " + serviceName + " " + start);
            StartChanges.Add(start);
            if (SetStartResult == 0) Snapshot = Snapshot with { Start = start };
            return SetStartResult;
        }
    }

    public void Set(ServiceState state, StartKind start = StartKind.Automatic) { lock (_gate) Snapshot = Snapshot with { Exists = true, State = state, Start = start }; }
    public void Remove() { lock (_gate) Snapshot = ServiceSnapshot.Missing; }
    public int ChangeCalls { get { lock (_gate) return Calls.Count(c => c.StartsWith("start ", StringComparison.Ordinal) || c.StartsWith("stop ", StringComparison.Ordinal) || c.StartsWith("start-type", StringComparison.Ordinal)); } }
}

internal sealed class FakeFiles : IFiles
{
    public readonly Dictionary<string, string> Texts = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<string> Read = new();

    public bool Exists(string path) => Texts.ContainsKey(path);
    public string? ReadText(string path) { Read.Add(path); return Texts.TryGetValue(path, out var t) ? t : null; }
    public byte[]? ReadBytes(string path) { Read.Add(path); return Texts.TryGetValue(path, out var t) ? System.Text.Encoding.UTF8.GetBytes(t) : null; }
}

internal sealed class FakeCredentialStore : ICredentialStore
{
    public Credentials? Stored;
    public int Saves, Forgets;
    public Exception? SaveThrows;

    public bool Exists => Stored is not null;
    public Credentials? Load() => Stored;
    public void Save(Credentials credentials) { if (SaveThrows is { } ex) throw ex; Stored = credentials; Saves++; }
    public void Forget() { Stored = null; Forgets++; }
}

internal sealed class FakeLogTail : ILogTail
{
    private readonly Queue<LogRead> _reads = new();
    public bool Readable = true;
    public int Reads;

    public void Add(params string[] lines) => _reads.Enqueue(new LogRead(lines, false, true));
    public void AddRestart(params string[] lines) => _reads.Enqueue(new LogRead(lines, true, true));

    public LogRead ReadNew()
    {
        Reads++;
        return _reads.Count > 0 ? _reads.Dequeue() : new LogRead(Array.Empty<string>(), false, Readable);
    }

    public static string Connected(int second = 0) => $"[2026-12-05 10:00:{second:00}.000]: Info: CLIENT CONNECTED";
    public static string Disconnected(int second = 0) => $"[2026-12-05 10:00:{second:00}.000]: Info: CLIENT DISCONNECTED";
    public static string Started => "[2026-12-05 09:59:00.000]: Info: Sunshine version: 2026.914.0";
}

/// <summary>Sunshine's web interface, in memory: the configuration, devices, apps and pairings, and a record of every call (so a test can see what was and was not sent).</summary>
internal sealed class FakeApi : ISunshineApi
{
    public readonly List<string> Calls = new();
    public ApiStatus Status = ApiStatus.Ok;           // what every authenticated call answers
    public string FailMessage = "";
    public WebState Web = new(AuthRequired: true, NoPasswordSet: false);
    public ApiStatus WebStatus = ApiStatus.Ok;
    public string Version = "2026.914.0";
    public Credentials? AcceptedCredentials = new("example-user", "example-password-not-real");
    public Dictionary<string, string> Config = new()
    {
        ["sunshine_name"] = "EXAMPLE-PC", ["encoder"] = "", ["hevc_mode"] = "0", ["upnp"] = "disabled", ["origin_web_ui_allowed"] = "lan",
        ["some_future_key"] = "keep me", ["dd_config_revert_delay"] = "3000",
    };
    public List<PairedDevice> Devices = new() { new("uuid-phone", "example-phone", true), new("uuid-tv", "example-tv", true) };
    public List<PendingPairing> Pending = new();
    public List<AppEntry> Apps = new() { new(0, JsonNode.Parse("{\"name\":\"Desktop\",\"image-path\":\"desktop.png\",\"future-key\":1}")!.AsObject()) };
    public Dictionary<string, string>? PostedConfig;
    public (string Id, string Pin, string Name)? Paired;
    public bool PairAccepted = true;
    public Action? OnRestart;
    public Func<Task>? BeforeCall;

    private async Task<ApiResult<T>> Auth<T>(string call, Func<T> value)
    {
        Calls.Add(call);
        if (BeforeCall is { } before) await before().ConfigureAwait(false);
        return Status == ApiStatus.Ok ? ApiResult<T>.Success(value()) : ApiResult<T>.Fail(Status, FailMessage);
    }

    public int Count(string call) => Calls.Count(c => c == call);

    public Task<ApiResult<WebState>> CheckWebAsync(CancellationToken ct)
    {
        Calls.Add("check-web");
        return Task.FromResult(WebStatus == ApiStatus.Ok ? ApiResult<WebState>.Success(Web) : ApiResult<WebState>.Fail(WebStatus));
    }

    public Task<ApiResult<string>> VerifyAsync(Credentials credentials, CancellationToken ct)
    {
        Calls.Add("verify");
        if (Status != ApiStatus.Ok) return Task.FromResult(ApiResult<string>.Fail(Status));
        bool right = AcceptedCredentials is { } a && a.User == credentials.User && a.Password == credentials.Password;
        return Task.FromResult(right ? ApiResult<string>.Success(Version) : ApiResult<string>.Fail(ApiStatus.Unauthorized, "", 401));
    }

    public Task<ApiResult<ConfigSnapshot>> GetConfigAsync(CancellationToken ct) => Auth("get-config", () => new ConfigSnapshot(new Dictionary<string, string>(Config), Version, "windows"));

    public Task<ApiResult<bool>> SaveConfigAsync(IReadOnlyDictionary<string, string> allValues, CancellationToken ct) =>
        Auth("save-config", () => { PostedConfig = new Dictionary<string, string>(allValues); Config = new Dictionary<string, string>(allValues); return true; });

    public Task<ApiResult<bool>> RestartAsync(CancellationToken ct) => Auth("restart", () => { OnRestart?.Invoke(); return true; });

    public Task<ApiResult<IReadOnlyList<PairedDevice>>> ListDevicesAsync(CancellationToken ct) => Auth<IReadOnlyList<PairedDevice>>("list-devices", () => Devices.ToList());

    public Task<ApiResult<bool>> SetDeviceEnabledAsync(string uuid, bool enabled, CancellationToken ct) =>
        Auth("enable " + uuid + " " + enabled, () => { Devices = Devices.Select(d => d.Uuid == uuid ? d with { Enabled = enabled } : d).ToList(); return true; });

    public Task<ApiResult<bool>> UnpairAsync(string uuid, CancellationToken ct) =>
        Auth("unpair " + uuid, () => { Devices = Devices.Where(d => d.Uuid != uuid).ToList(); return true; });

    public Task<ApiResult<bool>> UnpairAllAsync(CancellationToken ct) => Auth("unpair-all", () => { Devices = new(); return true; });

    public Task<ApiResult<IReadOnlyList<PendingPairing>>> PendingPairingsAsync(CancellationToken ct) => Auth<IReadOnlyList<PendingPairing>>("pending", () => Pending.ToList());

    public async Task<ApiResult<bool>> PairAsync(string pairingId, string pin, string deviceName, CancellationToken ct)
    {
        var result = await Auth("pair", () => true).ConfigureAwait(false);
        if (!result.Ok) return result;
        if (!PairAccepted) return ApiResult<bool>.Fail(ApiStatus.Rejected, "status false");
        Paired = (pairingId, pin, deviceName);
        Devices = Devices.Append(new PairedDevice("uuid-" + deviceName, deviceName, true)).ToList();
        Pending = Pending.Where(p => p.Id != pairingId).ToList();
        return result;
    }

    public Task<ApiResult<IReadOnlyList<AppEntry>>> ListAppsAsync(CancellationToken ct) => Auth<IReadOnlyList<AppEntry>>("list-apps", () => Apps.Select(a => new AppEntry(a.Index, (JsonObject)a.Json.DeepClone())).ToList());

    public Task<ApiResult<bool>> SaveAppAsync(int index, JsonObject app, CancellationToken ct) =>
        Auth("save-app " + index, () =>
        {
            var list = Apps.ToList();
            if (index < 0) list.Add(new AppEntry(list.Count, (JsonObject)app.DeepClone()));
            else list[index] = new AppEntry(index, (JsonObject)app.DeepClone());
            Apps = list;
            return true;
        });

    public Task<ApiResult<bool>> DeleteAppAsync(int index, CancellationToken ct) =>
        Auth("delete-app " + index, () => { Apps = Apps.Where(a => a.Index != index).Select((a, i) => new AppEntry(i, a.Json)).ToList(); return true; });

    public Task<ApiResult<bool>> CloseAppAsync(CancellationToken ct) => Auth("close-app", () => true);
}

// ------------------------------------------------------------------ the virtual display (made-up devices: no real instance ID of anybody's PC)

/// <summary>The device tree: a virtual display (software, ROOT\) and a graphics card (PCI). Enable and disable change the state at once unless a test says otherwise.</summary>
internal sealed class FakeDevices : IDeviceControl
{
    public const string Vdd = @"ROOT\DISPLAY\0000";
    public const string Gpu = @"PCI\VEN_1234&DEV_0001\3&EXAMPLE&0&10";
    public const string OtherClass = @"ROOT\SYSTEM\0001";
    public const string Vdd2 = @"ROOT\DISPLAY\0001";

    private readonly object _gate = new();
    private readonly FakeServices _services;
    public readonly Dictionary<string, DisplayDevice> Present = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<string> Calls = new();
    public DeviceActionResult? EnableAnswer, DisableAnswer;   // null: Done and the state changes
    public DeviceState? StateAfterEnable, StateAfterDisable;
    public Exception? FindThrows;
    public Action? OnFind, OnDisable;   // run outside the lock, before the fake answers (a test stops the module there)

    public FakeDevices(FakeServices services)
    {
        _services = services;
        Present[Vdd] = VddDevice(DeviceState.Started);
        Present[Gpu] = new DisplayDevice(Gpu, "Example graphics card", VddPolicy.DisplayClass, false, DeviceState.Started);
    }

    public static DisplayDevice VddDevice(DeviceState state) => new(Vdd, "Example Virtual Display", VddPolicy.DisplayClass, true, state, state == DeviceState.Disabled ? 22 : 0);

    public DeviceState? State(string id = Vdd) { lock (_gate) return Present.TryGetValue(id, out var d) ? d.State : null; }
    public void AddSecond(DeviceState state = DeviceState.Started) { lock (_gate) Present[Vdd2] = new DisplayDevice(Vdd2, "Example Virtual Display 2", VddPolicy.DisplayClass, true, state); }
    public void AddOtherClass() { lock (_gate) Present[OtherClass] = new DisplayDevice(OtherClass, "Example system device", new Guid("4d36e97d-e325-11ce-bfc1-08002be10318"), true, DeviceState.Started); }
    public void Set(DeviceState state) { lock (_gate) Present[Vdd] = VddDevice(state); }
    public int Changes { get { lock (_gate) return Calls.Count; } }

    public IReadOnlyList<DisplayDevice> ListSoftwareDisplays() { lock (_gate) return Present.Values.ToList(); }   // everything: the module must filter

    public DisplayDevice? Find(string instanceId)
    {
        OnFind?.Invoke();
        if (FindThrows is { } e) throw e;
        lock (_gate) return Present.TryGetValue(instanceId, out var d) ? d : null;
    }

    public DeviceActionResult Enable(string instanceId)
    {
        lock (_gate)
        {
            Calls.Add("enable " + instanceId + " (service " + _services.Snapshot.State + ")");
            if (EnableAnswer is { } a) return a;
            Present[instanceId] = Present[instanceId] with { State = StateAfterEnable ?? DeviceState.Started, ProblemCode = 0 };
            return new DeviceActionResult(DeviceActionStatus.Done);
        }
    }

    public DeviceActionResult Disable(string instanceId)
    {
        OnDisable?.Invoke();
        lock (_gate)
        {
            Calls.Add("disable " + instanceId + " (service " + _services.Snapshot.State + ")");
            if (DisableAnswer is { } a) return a;
            Present[instanceId] = Present[instanceId] with { State = StateAfterDisable ?? DeviceState.Disabled, ProblemCode = 22 };
            return new DeviceActionResult(DeviceActionStatus.Done);
        }
    }
}

/// <summary>
/// The display configuration of a laptop with an external monitor: the monitor (primary) at 0,0, the internal panel to its right. The virtual display is
/// connected while its device is started, and on the desktop when a test puts it there (as Windows does for a combination of monitors it has not seen).
/// </summary>
internal sealed class FakeLayout : IDisplayLayout
{
    public const string Monitor = @"PCI\VEN_1234&DEV_0001\3&EXAMPLE&0&10";
    public const string Panel = @"PCI\VEN_5678&DEV_0002\3&EXAMPLE&0&20";

    private readonly object _gate = new();
    private readonly FakeDevices _devices;
    public List<ActivePath> Active;
    public bool ReadOk = true, MonitorConnected = true, PanelConnected = true;
    public int ValidateAnswer, ApplyAnswer;
    public bool ApplyLeavesVdd;
    public bool UnknownConnected, UnknownActive;   // a target or an active path on an adapter Windows did not name
    public Action? OnValidate;
    public readonly List<string> Calls = new();
    public LayoutPlan? Applied;
    public LayoutRead? AppliedTo;

    public FakeLayout(FakeDevices devices)
    {
        _devices = devices;
        Active = Normal();
    }

    public static List<ActivePath> Normal() => new()
    {
        new ActivePath(0, Monitor, 4352, 1, 0, 0, 1920, 1080),
        new ActivePath(1, Panel, 8388688, 3, 1920, 0, 2560, 1600),
    };

    /// <summary>Windows extends the desktop to the virtual display, to the right of the others.</summary>
    public void Extend() { lock (_gate) { Active = Active.Where(p => p.AdapterId != FakeDevices.Vdd).ToList(); Active.Add(new ActivePath(Active.Count, FakeDevices.Vdd, 256, 2 * Active.Count + 1, 4480, 0, 1920, 1080)); } }

    /// <summary>Sunshine's "ensure only display": the virtual display is the one active display.</summary>
    public void OnlyVdd() { lock (_gate) Active = new() { new ActivePath(0, FakeDevices.Vdd, 256, 1, 0, 0, 1920, 1080) }; }

    /// <summary>The virtual display is the primary (at 0,0), the monitor to its right.</summary>
    public void VddPrimary() { lock (_gate) Active = new() { new ActivePath(0, FakeDevices.Vdd, 256, 1, 0, 0, 1920, 1080), new ActivePath(1, Monitor, 4352, 3, 1920, 0, 1920, 1080) }; }

    public int Count(string call) { lock (_gate) return Calls.Count(c => c == call); }

    public LayoutRead Read()
    {
        lock (_gate)
        {
            if (!ReadOk) return LayoutRead.Failed;
            bool vddUp = _devices.State() == DeviceState.Started;
            var active = Active.Where(p => vddUp || p.AdapterId != FakeDevices.Vdd).ToList();
            var connected = new List<ConnectedTarget>();
            if (MonitorConnected) connected.Add(new ConnectedTarget(Monitor, 4352));
            if (PanelConnected) connected.Add(new ConnectedTarget(Panel, 8388688));
            if (vddUp) connected.Add(new ConnectedTarget(FakeDevices.Vdd, 256));
            if (UnknownConnected) connected.Add(new ConnectedTarget("", 999));
            if (UnknownActive) active.Add(new ActivePath(active.Count, "", 998, 99, 9000, 0, 1024, 768));
            return new LayoutRead(true, active, connected, "fake arrays");
        }
    }

    public int Validate(LayoutRead read, LayoutPlan plan)
    {
        lock (_gate) Calls.Add("validate");
        OnValidate?.Invoke();
        return ValidateAnswer;
    }

    public int Apply(LayoutRead read, LayoutPlan plan)
    {
        lock (_gate)
        {
            Calls.Add("apply");
            Applied = plan;
            AppliedTo = read;
            if (ApplyAnswer != 0 || ApplyLeavesVdd) return ApplyAnswer;
            var kept = plan.KeepPaths.Select(i => read.Active.Single(p => p.Index == i)).ToList();
            Active = kept.Select((p, i) =>
            {
                var place = plan.Positions.FirstOrDefault(x => x.SourceMode == p.SourceMode);
                return p with { Index = i, X = place?.X ?? p.X, Y = place?.Y ?? p.Y };
            }).ToList();
            return 0;
        }
    }
}

internal sealed class FakeDisplayEvents : IDisplayEvents
{
    public bool Disposed;
    public event Action? Changed;
    public void Raise() => Changed?.Invoke();
    public void Dispose() => Disposed = true;
}

/// <summary>A seal anybody can read in a test: "sealed:" and the text. A plain hash in the settings (a hand edit) is not a seal.</summary>
internal sealed class FakeSeal : IApprovalSeal
{
    public bool Fails;
    public int Unseals;
    public string? Seal(string text) => Fails ? null : "sealed:" + text;
    public string? Unseal(string? sealedText) { Unseals++; return sealedText is { } s && s.StartsWith("sealed:", StringComparison.Ordinal) ? s[7..] : null; }
}

/// <summary>The whole machine of one test.</summary>
internal sealed class World
{
    public readonly FakeClock Clock = new();
    public readonly FakeServices Services = new();
    public readonly FakeFiles Files = new();
    public readonly FakeCredentialStore Store = new();
    public readonly FakeLogTail Tail = new();
    public readonly FakeApi Api = new();
    public readonly FakeDevices Devices;
    public readonly FakeLayout Layout;
    public readonly FakeSeal Seal = new();
    public readonly List<FakeDisplayEvents> Events = new();
    public DateTimeOffset Boot = new(2026, 12, 5, 8, 0, 0, TimeSpan.Zero);
    public bool AutoPoll;   // real timers: only for the test of what Shutdown leaves behind

    public const string InstallDir = @"C:\Sun";
    public static string ConfigDir => Path.Combine(InstallDir, "config");

    public World()
    {
        Devices = new FakeDevices(Services);
        Layout = new FakeLayout(Devices);
        Files.Texts[Path.Combine(InstallDir, "sunshine.exe")] = "x";
        Files.Texts[Path.Combine(ConfigDir, "sunshine.conf")] = "sunshine_name = EXAMPLE-PC\n";
    }

    public Dependencies Dependencies => new()
    {
        Services = Services,
        Files = Files,
        Clock = Clock,
        Credentials = _ => Store,
        LogTail = _ => Tail,
        Api = (install, files, credentials, log) => Api,
        Devices = Devices,
        Layout = Layout,
        DisplayEvents = () => { var e = new FakeDisplayEvents(); lock (Events) Events.Add(e); return e; },
        Seal = Seal,
        BootTime = () => Boot,
        AutoPoll = AutoPoll,
    };
}

// ------------------------------------------------------------------ host fakes

internal sealed class FakeBus : IMetricsBus
{
    private readonly object _gate = new();
    public readonly Dictionary<string, (double Value, MetricUnit Unit)> Latest = new();
    public readonly List<MetricDescriptor> Descriptors = new();
    public readonly List<string> Withdrawn = new();
    public readonly List<string> Published = new();
    public readonly HashSet<string> Subscribed = new();

    public void Publish(MetricId id, double value, MetricUnit unit) { lock (_gate) { Latest[id.Value] = (value, unit); Published.Add(id.Value); } }
    public void Withdraw(MetricId id) { lock (_gate) { if (Latest.Remove(id.Value)) Withdrawn.Add(id.Value); } }
    public void Describe(MetricDescriptor descriptor) { lock (_gate) Descriptors.Add(descriptor); }
    public int SubscriberCount(MetricId id) { lock (_gate) return Subscribed.Contains(id.Value) ? 1 : 0; }
    public event Action? SubscribersChanged;
    public void RaiseSubscribersChanged() => SubscribersChanged?.Invoke();

    public readonly Dictionary<string, TimeSpan> Background = new();
    public TimeSpan? BackgroundInterval(MetricId id) { lock (_gate) return Background.TryGetValue(id.Value, out var t) ? t : null; }

    public void SetBackground(string id, TimeSpan? interval)
    {
        lock (_gate) { if (interval is { } t) Background[id] = t; else Background.Remove(id); }
        SubscribersChanged?.Invoke();
    }
    public IDisposable Subscribe(Action<MetricSample> handler) => new Nop();
    public IDisposable Subscribe(MetricId id, Action<MetricSample> handler) => new Nop();
    public bool TryGetLatest(MetricId id, out MetricSample sample) { sample = null!; return false; }
    public IReadOnlyList<MetricSample> GetLatest() => Array.Empty<MetricSample>();
    public bool Has(string id) { lock (_gate) return Latest.ContainsKey(id); }
    public double Value(string id) { lock (_gate) return Latest[id].Value; }

    private sealed class Nop : IDisposable { public void Dispose() { } }
}

/// <summary>Reads the module's real en.lang or vi.lang, so a key mistake shows up as the key text.</summary>
internal sealed class FakeLocalisation : ILocalisation
{
    private const string Prefix = "module.sunshine.";
    private readonly Dictionary<string, string> _english;
    private Dictionary<string, string> _current;

    public FakeLocalisation(string language = "en")
    {
        _english = Load("en");
        _current = language == "en" ? _english : Load(language);
        Language = language;
    }

    public string Language { get; private set; }
    public event Action? LanguageChanged;

    public void Switch(string language)
    {
        _current = language == "en" ? _english : Load(language);
        Language = language;
        LanguageChanged?.Invoke();
    }

    public static Dictionary<string, string> Load(string language)
    {
        var d = new Dictionary<string, string>();
        foreach (var raw in File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "lang", language + ".lang")))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#' || line[0] == '@') continue;
            int eq = line.IndexOf('=');
            if (eq < 0) continue;
            d[line[..eq].Trim()] = Unescape(line[(eq + 1)..].Trim());
        }
        return d;
    }

    public static string Unescape(string s)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length) { char c = s[++i]; sb.Append(c == 'n' ? '\n' : c == 't' ? '\t' : c); }
            else sb.Append(s[i]);
        }
        return sb.ToString();
    }

    public bool Has(string key) => _english.ContainsKey(Prefix + key);

    public string T(string key)
    {
        if (Text.IsLiteral(key)) return Text.Unwrap(key);
        return _current.TryGetValue(Prefix + key, out var v) ? v : _english.TryGetValue(Prefix + key, out var e) ? e : Prefix + key;
    }

    public string F(string key, params object[] args) => Text.IsLiteral(key) && args.Length == 0 ? Text.Unwrap(key) : string.Format(CultureInfo.InvariantCulture, T(key), args);
    public string Resolve(LocalisedText text) => text.IsEmpty ? "" : text.Args is { Length: > 0 } ? F(text.Key, text.Args) : T(text.Key);
}

internal sealed class FakeLog : ILog
{
    public readonly List<(LogLevel Level, string Message)> Entries = new();
    public void Write(LogLevel level, string message, Exception? exception = null) { lock (Entries) Entries.Add((level, message + (exception is null ? "" : " | " + exception.GetType().Name + ": " + exception.Message))); }
    public string All() { lock (Entries) return string.Join("\n", Entries.Select(e => e.Message)); }
}

internal sealed class FakeSettings : ISettingsStore
{
    public object? Stored;
    public int Saves;
    public T Load<T>() where T : class, new() => Stored as T ?? new T();
    public T Load<T>(out int storedVersion) where T : class, new() { storedVersion = Stored is null ? 0 : 1; return Load<T>(); }
    public void Save<T>(T value, int version = 1) where T : class { Stored = value; Saves++; }
}

/// <summary>Answers every question with <see cref="Answer"/> and remembers what was asked, word for word.</summary>
internal sealed class FakeApproval : IHardwareApproval
{
    public bool Answer;
    public Action? WhileAsking;   // runs while the question is open (the owner does something else on the page)
    public readonly List<(HardwareEffect Effect, LocalisedText? Detail)> Asked = new();

    public Task<bool> ConfirmAsync(HardwareEffect effect, LocalisedText? detail = null, CancellationToken cancellationToken = default)
    {
        lock (Asked) Asked.Add((effect, detail));
        WhileAsking?.Invoke();
        return Task.FromResult(Answer);
    }

    public int Count { get { lock (Asked) return Asked.Count; } }
}

internal sealed class FakeBinding : IHotkeyBinding
{
    public FakeBinding(string id, HotkeyGesture? gesture) { ActionId = id; Gesture = new ObservableValue<HotkeyGesture?>(gesture); }
    public string ActionId { get; }
    public IObservableValue<HotkeyGesture?> Gesture { get; }
    public IObservableValue<bool> HasConflict { get; } = new ObservableValue<bool>(false);
}

internal sealed class FakeHotkeys : IHotkeyService
{
    public readonly List<HotkeyRegistration> Registered = new();

    public IHotkeyBinding Register(HotkeyRegistration registration)
    {
        if (Registered.Any(r => r.ActionId == registration.ActionId)) throw new ArgumentException("duplicate action id");
        Registered.Add(registration);
        return new FakeBinding(registration.ActionId, registration.Default);
    }

    public void Press(string actionId) => Registered.Single(r => r.ActionId == actionId).Invoke();
}

internal sealed class FakeCommands : ICommandRegistry
{
    public readonly Dictionary<string, (string DescriptionKey, CommandHandler Handler)> Verbs = new();
    public readonly Dictionary<string, CommandInfo> Infos = new();

    public void Register(CommandInfo info, CommandHandler handler)
    {
        Register(info.Verb, info.DescriptionKey, handler);
        Infos[info.Verb] = info;
    }

    public void Register(string verb, string descriptionKey, CommandHandler handler)
    {
        if (Verbs.ContainsKey(verb)) throw new ArgumentException("duplicate verb");
        Verbs[verb] = (descriptionKey, handler);
    }

    public Task<CommandResult> Run(string verb, params string[] args) => Verbs[verb].Handler(new CommandContext(args, CancellationToken.None));
}

internal sealed class FakeToast : IToastService
{
    public readonly List<ToastMessage> Shown = new();
    public void Show(ToastMessage message) { lock (Shown) Shown.Add(message); }
    public ToastMessage[] All() { lock (Shown) return Shown.ToArray(); }
}

internal sealed class FakeTray : ITrayService
{
    public readonly List<TrayItem> Items = new();
    public void Add(TrayItem item) { if (Items.Any(i => i.Id == item.Id)) throw new ArgumentException("duplicate tray id"); Items.Add(item); }
    public void Remove(string id) => Items.RemoveAll(i => i.Id == id);
    public TrayItem Item(string id) => Items.Single(i => i.Id == id);
}

internal sealed class FakeHost : IHostServices
{
    private readonly CancellationTokenSource _stop = new();

    public FakeHost(string language = "en") => Localisation = new FakeLocalisation(language);

    public readonly FakeBus MetricsBus = new();
    public readonly FakeLog LogSink = new();
    public readonly FakeSettings SettingsStore = new();
    public readonly FakeApproval ApprovalService = new();
    public readonly FakeHotkeys HotkeyService = new();
    public readonly FakeCommands CommandRegistry = new();
    public readonly FakeToast ToastService = new();
    public readonly FakeTray TrayService = new();
    public readonly ObservableValue<bool> PageVisibleValue = new(false);
    public int PageRefreshRequests;
    public FakeLocalisation Loc => (FakeLocalisation)Localisation;

    public string ModuleId => "sunshine";
    public string ModuleDirectory => AppContext.BaseDirectory;
    public string DataDirectory { get; init; } = Path.GetTempPath();
    public Version HostVersion { get; } = new(0, 1);
    public CancellationToken StopToken => _stop.Token;
    public ISettingsStore Settings => SettingsStore;
    public ILocalisation Localisation { get; }
    public ILog Log => LogSink;
    public IHotkeyService Hotkeys => HotkeyService;
    public ITrayService Tray => TrayService;
    public ICommandRegistry Commands => CommandRegistry;
    public IToastService Toast => ToastService;
    public IMetricsBus Metrics => MetricsBus;
    public IHardwareApproval Approval => ApprovalService;
    public IObservableValue<bool> PageVisible => PageVisibleValue;
    public void RunOnUi(Action action) => action();
    public void RequestPageRefresh() => Interlocked.Increment(ref PageRefreshRequests);
    public void CancelStop() => _stop.Cancel();   // as the host does when it stops the module
}

/// <summary>One module on fakes, started.</summary>
internal sealed class Rig
{
    public readonly World W = new();
    public readonly FakeHost Host = new();
    public SunshineModule Module = null!;

    public Rig WithCredentials()
    {
        W.Store.Stored = new Credentials("example-user", "example-password-not-real");
        return this;
    }

    public Rig Start()
    {
        Module = new SunshineModule(W.Dependencies);
        Assert.True(Module.Probe().Supported);
        Module.Initialize(Host);
        return this;
    }

    public Task Poll() => Module.PollOnceAsync();

    public PageModel Page() => Module.GetPageModel(Host)!;

    public IEnumerable<Row> AllRows()
    {
        var page = Page();
        var rows = new List<Row>();
        if (page.Primary is { } p) rows.Add(p);
        foreach (var g in page.Groups) Walk(g.Rows, rows);
        return rows;
    }

    private static void Walk(IEnumerable<Row> source, List<Row> into)
    {
        foreach (var row in source)
        {
            into.Add(row);
            if (row is ExpanderRow e) { if (e.HeaderRow is { } h) into.Add(h); Walk(e.Children, into); }
        }
    }

    public T Find<T>(string headerKey) where T : Row => AllRows().OfType<T>().First(r => r.HeaderKey == headerKey);
}
