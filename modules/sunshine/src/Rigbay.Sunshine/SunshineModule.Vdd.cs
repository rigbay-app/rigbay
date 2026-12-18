using Rigbay.Abstractions;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine;

/// <summary>Why the virtual display is not taken off the desktop right now (for the line and the warning row).</summary>
internal enum VddBlock
{
    None,
    Streaming,
    Held,
    HoldUnknown,
    NoLog,
    Waiting,
    OnlyDisplay,
    Primary,
    Paused,
}

/// <summary>
/// The virtual display rule (0.1.2, docs/VDD-DESIGN.md): a software display device chosen on the page is enabled before Sunshine starts and disabled after it
/// stops, and taken off the desktop while Sunshine runs and nobody streams. It acts only under the owner's sealed approval of exactly that device, only on a
/// device the allow-list accepts on a fresh read, and logs every action. All device and layout work runs under <see cref="_vddGate"/>.
/// </summary>
public sealed partial class SunshineModule
{
    internal const string NoDevice = "none";
    internal static readonly TimeSpan RigbayStartGrace = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan RevertGrace = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan DisplayDebounce = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan DefaultRevertDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan StartWait = TimeSpan.FromSeconds(10), StartStep = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan SameBootSlack = TimeSpan.FromMinutes(2);
    private static readonly HardwareEffect VddRuleEffect = new("effect.vdd-rule") { Kind = EffectKind.SystemSetting };

    private readonly ObservableValue<string> _vddChoice = new(NoDevice);
    private readonly ObservableValue<bool> _vddFollow = new(false);
    private readonly ObservableValue<bool> _vddFollowEnabled = new(false);
    private readonly ObservableValue<LocalisedText> _vddLine = new(default);
    private readonly ObservableValue<string> _vddNow = new("");
    private readonly ObservableValue<bool> _vddWarnOpen = new(false);
    private readonly ObservableValue<LocalisedText> _vddWarnLine = new(default);

    private readonly SemaphoreSlim _vddGate = new(1, 1);
    private readonly DisplayHoldTracker _hold = new();
    private readonly AttemptWindow _detachAttempts = new();
    private readonly AttemptWindow _deviceFailures = new();
    private readonly object _vddTimerGate = new();
    private IReadOnlyList<DisplayDevice> _vddDevices = Array.Empty<DisplayDevice>();
    private DisplayDevice? _vddDevice;
    private bool _vddOnDesktop;
    private VddBlock _vddBlock;
    private LocalisedText _vddProblem;
    private volatile bool _restartRequired;
    private volatile bool _vddApproving;
    private string? _approvedKey;
    private bool _approvedValue;
    private DateTimeOffset _moduleStartedAt, _sunshineStartedAt, _lastStreamEnd, _vddEnabledAt;
    private ServiceState _lastServiceState;
    private IDisplayEvents? _displayEvents;
    private Timer? _vddTimer;

    /// <summary>Tests: how many times a check of the layout was asked for (a display change, a delay that ends).</summary>
    internal int VddCheckRequests;

    // ------------------------------------------------------------------ lifecycle

    /// <summary>Called by <see cref="Initialize"/>: reads only (the device list, the chosen device), writes and changes nothing.</summary>
    private void InitializeVdd()
    {
        var now = _deps!.Clock.Now;
        _moduleStartedAt = now;
        _sunshineStartedAt = _lastStreamEnd = _vddEnabledAt = DateTimeOffset.MinValue;
        _lastServiceState = _lastSnapshot.State;
        _hold.Forget();
        _detachAttempts.Reset();
        _deviceFailures.Reset();
        _restartRequired = false;
        _vddProblem = default;
        _approvedKey = null;

        _vddDevices = SafeList();
        var stored = _settings.VddDevice;
        string chosen = VddPolicy.IdAllowed(stored) ? stored : NoDevice;
        SetOwn(_vddChoice, chosen);
        SetOwn(_vddFollow, IsVddApproved());
        _vddFollowEnabled.Value = chosen != NoDevice;
        _vddDevice = chosen != NoDevice ? SafeFind(chosen) : null;

        _vddChoice.Changed -= OnVddChoiceChanged;
        _vddChoice.Changed += OnVddChoiceChanged;
        _vddFollow.Changed -= OnVddFollowChanged;
        _vddFollow.Changed += OnVddFollowChanged;
        RefreshVddTexts();
    }

    /// <summary>Called by <see cref="Shutdown"/>: stops listening. The device and the layout stay as they are.</summary>
    private void ShutdownVdd()
    {
        _vddChoice.Changed -= OnVddChoiceChanged;
        _vddFollow.Changed -= OnVddFollowChanged;
        StopDisplayEvents();
        lock (_vddTimerGate)
        {
            _vddTimer?.Dispose();
            _vddTimer = null;
        }
    }

    // ------------------------------------------------------------------ approval

    private string? ChosenDevice()
    {
        string id;
        lock (_settingsGate) id = _settings.VddDevice;
        return VddPolicy.IdAllowed(id) ? id : null;
    }

    /// <summary>True only while the settings hold a seal of exactly this device's rule text (version included). A hand-edited file never passes.</summary>
    internal bool IsVddApproved()
    {
        string id, approval;
        bool follow;
        lock (_settingsGate) { id = _settings.VddDevice; approval = _settings.VddApproval; follow = _settings.VddFollow; }
        if (!follow || !VddPolicy.IdAllowed(id) || string.IsNullOrEmpty(approval) || _deps is null) return false;
        var key = id + "|" + approval;
        lock (_vddTimerGate) if (key == _approvedKey) return _approvedValue;
        string? unsealed;
        try { unsealed = _deps.Seal.Unseal(approval); }
        catch (Exception e) { LogUnexpected("approval check", e); unsealed = null; }
        bool ok = unsealed is not null && string.Equals(unsealed, VddRule.Hash(id), StringComparison.Ordinal);
        lock (_vddTimerGate) { _approvedKey = key; _approvedValue = ok; }
        return ok;
    }

    private bool ApprovalBroken()
    {
        bool follow;
        lock (_settingsGate) follow = _settings.VddFollow;
        return follow && !IsVddApproved();
    }

    private void OnVddFollowChanged()
    {
        if (_ownChange || _stopping) return;
        bool wanted = _vddFollow.Value;
        var host = _host;
        if (host is null) return;
        if (wanted) _vddApproving = true;   // at once: a poll in between must not put the switch back before the question is asked
        Track(Task.Run(async () =>
        {
            try
            {
                if (wanted) await ApproveVddAsync(host).ConfigureAwait(false);
                else
                {
                    await _vddGate.WaitAsync(host.StopToken).ConfigureAwait(false);
                    try { await EndVddApprovalAsync(host, ChosenDevice(), "the switch was turned off").ConfigureAwait(false); }
                    finally { _vddGate.Release(); }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { LogUnexpected("virtual display switch", e); }
            finally { try { RefreshVddTexts(); } catch (Exception) { } }
        }));
    }

    /// <summary>The owner turned the rule on: ask once with the exact device and the three actions; on yes seal the rule text and act on the next check.</summary>
    private async Task ApproveVddAsync(IHostServices host)
    {
        _vddApproving = true;
        try
        {
            var id = ChosenDevice();
            if (id is null) { SetOwn(_vddFollow, false); return; }
            var device = SafeFind(id);
            if (!VddPolicy.Allows(device))
            {
                SetOwn(_vddFollow, false);
                _vddProblem = LocalisedText.Of(device is null ? "vdd.line.not-found" : "vdd.line.not-allowed");
                host.Log.Warn("vdd: " + id + " cannot be approved: " + (device is null ? "it is not present." : "it is not a software display device (allow-list)."));
                return;
            }
            var detail = LocalisedText.Of("detail.vdd-rule", device!.Name, device.InstanceId);
            bool yes = await host.Approval.ConfirmAsync(VddRuleEffect, detail, host.StopToken).ConfigureAwait(false);
            if (!yes || !VddPolicy.Same(ChosenDevice(), id))
            {
                // No, no answer, or another device was chosen while the question was open: the answer counts for nothing.
                SetOwn(_vddFollow, false);
                host.Log.Info("vdd: the rule for " + id + " was not approved; nothing changes.");
                return;
            }
            string? sealedHash;
            try { sealedHash = _deps!.Seal.Seal(VddRule.Hash(id)); }
            catch (Exception e) { LogUnexpected("approval seal", e); sealedHash = null; }
            if (sealedHash is null)
            {
                SetOwn(_vddFollow, false);
                _vddProblem = LocalisedText.Of("vdd.line.seal-failed");
                host.Log.Warn("vdd: Windows could not seal the approval; the rule stays off.");
                return;
            }
            lock (_settingsGate)
            {
                _settings.VddFollow = true;
                _settings.VddApproval = sealedHash;
            }
            SaveSettings();
            _detachAttempts.Reset();
            _deviceFailures.Reset();
            _vddProblem = default;
            host.Log.Info("vdd: rule approved for " + id + " (" + VddRule.Version + "): enable before Sunshine starts, disable after it stops, take it off the desktop while nobody streams.");
            host.RequestPageRefresh();   // the on/off question now says what happens to the virtual display
            RequestVddCheck(TimeSpan.Zero);
        }
        finally { _vddApproving = false; }
    }

    /// <summary>
    /// The approval ends (switch off, None or another device chosen). Its last act: the device the rule disabled in this Windows session is enabled again
    /// (its state at rest). A device that is enabled, or that the rule did not disable, is left alone. The caller holds <see cref="_vddGate"/>.
    /// </summary>
    private async Task EndVddApprovalAsync(IHostServices host, string? oldDevice, string why)
    {
        bool was;
        lock (_settingsGate)
        {
            was = _settings.VddFollow;
            _settings.VddFollow = false;
            _settings.VddApproval = "";
        }
        SaveSettings();
        SetOwn(_vddFollow, false);
        StopDisplayEvents();
        _detachAttempts.Reset();
        _deviceFailures.Reset();
        _vddProblem = default;
        if (was) host.Log.Info("vdd: the rule ended (" + why + ").");
        if (oldDevice is not null) await GiveBackDeviceAsync(host, oldDevice).ConfigureAwait(false);
        host.RequestPageRefresh();
    }

    private async Task GiveBackDeviceAsync(IHostServices host, string id)
    {
        long disabledBoot;
        lock (_settingsGate) disabledBoot = _settings.VddDisabledBoot;
        if (disabledBoot == 0) return;
        if (!SameBoot(disabledBoot)) { ClearDisabledBoot(); return; }   // Windows restarted since: the disable did not survive it
        var device = SafeFind(id);
        if (!VddPolicy.Allows(device)) return;
        if (device!.State != DeviceState.Disabled) { ClearDisabledBoot(); return; }
        var result = await EnableDeviceAsync(host, id, "the rule ended; it was disabled by the rule").ConfigureAwait(false);
        if (result.Ok) ClearDisabledBoot();
    }

    private void OnVddChoiceChanged()
    {
        if (_ownChange || _stopping) return;
        var chosen = _vddChoice.Value;
        var host = _host;
        if (host is null) return;
        Track(Task.Run(async () =>
        {
            try
            {
                string next = chosen != NoDevice && VddPolicy.IdAllowed(chosen) ? chosen : "";
                await _vddGate.WaitAsync(host.StopToken).ConfigureAwait(false);
                try
                {
                    var old = ChosenDevice();
                    if (VddPolicy.Same(old, next)) return;
                    await EndVddApprovalAsync(host, old, "another virtual display was chosen").ConfigureAwait(false);
                    lock (_settingsGate) _settings.VddDevice = next;
                    SaveSettings();
                    _vddFollowEnabled.Value = next.Length > 0;
                    _vddDevice = next.Length > 0 ? SafeFind(next) : null;
                    _vddOnDesktop = false;
                    host.Log.Info("vdd: virtual display for streaming: " + (next.Length > 0 ? next : "none") + ".");
                }
                finally { _vddGate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { LogUnexpected("virtual display choice", e); }
            finally { try { SetOwn(_vddChoice, ChosenDevice() ?? NoDevice); RefreshVddTexts(); host.RequestPageRefresh(); } catch (Exception) { } }
        }));
    }

    // ------------------------------------------------------------------ the poll

    /// <summary>
    /// One look at the virtual display, inside the poll (the service and the log were just read). With <paramref name="act"/> false (the status verb) it only
    /// reads. Otherwise, under the approved rule: the device follows the service, then the layout is checked.
    /// </summary>
    private async Task VddTickAsync(IHostServices host, ServiceSnapshot snapshot, bool act)
    {
        var now = _deps!.Clock.Now;
        if (snapshot.State == ServiceState.Running && _lastServiceState is not (ServiceState.Running or ServiceState.StartPending)) _sunshineStartedAt = now;
        _lastServiceState = snapshot.State;
        if (snapshot.State == ServiceState.Stopped) _detachAttempts.Reset();   // the pause of taking it off the desktop ends when Sunshine is off

        if (host.PageVisible.Value) RefreshDeviceList(host);
        var id = ChosenDevice();
        _vddBlock = VddBlock.None;
        if (id is null)
        {
            StopDisplayEvents();
            _vddDevice = null;
            _vddOnDesktop = false;
            RefreshVddTexts();
            return;
        }

        bool approved = IsVddApproved() && !_vddApproving;
        if (!act || !approved)
        {
            if (!approved) StopDisplayEvents();
            ReadDeviceAndLayout(id);
            RefreshVddTexts();
            return;
        }

        if (!await _vddGate.WaitAsync(0).ConfigureAwait(false)) { RefreshVddTexts(); return; }   // an on/off change runs and does the device itself
        try
        {
            if (_service?.Busy == true) { ReadDeviceAndLayout(id); return; }
            await ReconcileDeviceAsync(host, id, snapshot).ConfigureAwait(false);
            if (snapshot.State == ServiceState.Running) EnsureDisplayEvents(host); else StopDisplayEvents();
            CheckDetach(host, id, snapshot);
        }
        finally
        {
            _vddGate.Release();
            RefreshVddTexts();
        }
    }

    private void ReadDeviceAndLayout(string id)
    {
        _vddDevice = SafeFind(id);
        if (_vddDevice is { State: DeviceState.Started })
        {
            var layout = SafeLayout();
            _vddOnDesktop = layout.Ok && layout.OnDesktop(id);
        }
        else _vddOnDesktop = false;
    }

    private void RefreshDeviceList(IHostServices host)
    {
        var list = SafeList();
        bool changed = list.Count != _vddDevices.Count || list.Zip(_vddDevices).Any(p => p.First.InstanceId != p.Second.InstanceId || p.First.Name != p.Second.Name);
        _vddDevices = list;
        if (changed) host.RequestPageRefresh();
    }

    /// <summary>Sunshine runs: the device is enabled. Sunshine is stopped: it is disabled. Never while a stream runs; nothing while Windows wants a restart.</summary>
    private async Task ReconcileDeviceAsync(IHostServices host, string id, ServiceSnapshot snapshot)
    {
        var device = SafeFind(id);
        _vddDevice = device;
        if (!VddPolicy.Allows(device) || _restartRequired || _deviceFailures.Paused) return;
        if (device!.State == DeviceState.NeedsRestart) { RestartRequired(host, id); return; }
        if (_tracker.Streaming) return;

        if (snapshot.State == ServiceState.Running && device.State == DeviceState.Disabled)
        {
            host.Log.Info("vdd: Sunshine runs and " + id + " is disabled (Sunshine was started outside Rigbay or before it).");
            await EnableDeviceAsync(host, id, "Sunshine runs").ConfigureAwait(false);
        }
        else if (snapshot.State == ServiceState.Stopped && device.State == DeviceState.Started)
        {
            host.Log.Info("vdd: Sunshine is off and " + id + " is enabled (Sunshine was stopped outside Rigbay, or the rule was just approved).");
            await DisableDeviceAsync(host, id, "Sunshine is off").ConfigureAwait(false);
        }
        _vddDevice = SafeFind(id);
    }

    // ------------------------------------------------------------------ enable and disable

    /// <summary>Re-checks the device, enables it and waits up to 10 s for it to start. Logs the result. The caller holds the gate.</summary>
    private async Task<DeviceActionResult> EnableDeviceAsync(IHostServices host, string id, string why)
    {
        var before = SafeFind(id);
        if (!VddPolicy.Allows(before))
        {
            host.Log.Warn("vdd: " + id + " was not enabled: " + (before is null ? "it is not present." : "the allow-list refused it."));
            return new DeviceActionResult(before is null ? DeviceActionStatus.NotFound : DeviceActionStatus.NotAllowed);
        }
        if (before!.State == DeviceState.Started) return new DeviceActionResult(DeviceActionStatus.AlreadyThere);
        if (_restartRequired || before.State == DeviceState.NeedsRestart) { RestartRequired(host, id); return new DeviceActionResult(DeviceActionStatus.NeedsRestart); }

        var result = SafeDeviceCall(() => _deps!.Devices.Enable(id));
        if (result.Status == DeviceActionStatus.Done)
        {
            var state = await WaitForStateAsync(id, DeviceState.Started, host.StopToken).ConfigureAwait(false);
            if (state == DeviceState.NeedsRestart) result = new DeviceActionResult(DeviceActionStatus.NeedsRestart);
            else if (state != DeviceState.Started) result = new DeviceActionResult(DeviceActionStatus.Failed);
        }
        return AfterDeviceCall(host, id, enable: true, why, result);
    }

    /// <summary>
    /// Re-checks the device and disables it, but only when another display is connected (never no picture). The caller holds the gate and Sunshine is off.
    /// </summary>
    private async Task<DeviceActionResult> DisableDeviceAsync(IHostServices host, string id, string why)
    {
        var before = SafeFind(id);
        if (!VddPolicy.Allows(before))
        {
            host.Log.Warn("vdd: " + id + " was not disabled: " + (before is null ? "it is not present." : "the allow-list refused it."));
            return new DeviceActionResult(before is null ? DeviceActionStatus.NotFound : DeviceActionStatus.NotAllowed);
        }
        if (before!.State == DeviceState.Disabled) return new DeviceActionResult(DeviceActionStatus.AlreadyThere);
        if (_restartRequired || before.State == DeviceState.NeedsRestart) { RestartRequired(host, id); return new DeviceActionResult(DeviceActionStatus.NeedsRestart); }

        var layout = SafeLayout();
        if (!layout.Ok || !layout.OthersConnected(id))
        {
            _vddProblem = LocalisedText.Of("vdd.line.no-other-display");
            host.Log.Warn("vdd: " + id + " was not disabled: " + (layout.Ok ? "no other display is connected" : "the display configuration could not be read") + " (it would leave no picture).");
            return new DeviceActionResult(DeviceActionStatus.Refused);
        }
        if (layout.OnlyDisplay(id)) host.Log.Info("vdd: " + id + " is the only active display; after the disable Windows lights the connected monitors with their saved layout.");

        var result = SafeDeviceCall(() => _deps!.Devices.Disable(id));
        if (result.Status == DeviceActionStatus.Done)
        {
            var state = await WaitForStateAsync(id, DeviceState.Disabled, host.StopToken).ConfigureAwait(false);
            if (state == DeviceState.NeedsRestart) result = new DeviceActionResult(DeviceActionStatus.NeedsRestart);
            else if (state != DeviceState.Disabled) result = new DeviceActionResult(DeviceActionStatus.Failed);
        }
        return AfterDeviceCall(host, id, enable: false, why, result);
    }

    private async Task<DeviceState?> WaitForStateAsync(string id, DeviceState wanted, CancellationToken ct)
    {
        DeviceState? state = null;
        for (var waited = TimeSpan.Zero; ; waited += StartStep)
        {
            state = SafeFind(id)?.State;
            if (state == wanted || state == DeviceState.NeedsRestart || waited >= StartWait) return state;
            await _deps!.Clock.Delay(StartStep, ct).ConfigureAwait(false);
        }
    }

    private DeviceActionResult AfterDeviceCall(IHostServices host, string id, bool enable, string why, DeviceActionResult result)
    {
        string verb = enable ? "enabled" : "disabled";
        switch (result.Status)
        {
            case DeviceActionStatus.Done:
                host.Log.Info("vdd: " + verb + " " + id + " (" + why + ").");
                _vddProblem = default;
                if (enable) { _vddEnabledAt = _deps!.Clock.Now; ClearDisabledBoot(); }
                else
                {
                    lock (_settingsGate) _settings.VddDisabledBoot = _deps!.BootTime().UtcTicks;
                    SaveSettings();
                }
                break;
            case DeviceActionStatus.AlreadyThere:
                break;
            case DeviceActionStatus.NeedsRestart:
                RestartRequired(host, id);
                break;
            default:
                host.Log.Warn("vdd: " + id + " could not be " + verb + " (" + why + "): " + result.Status + (result.Code != 0 ? " (CR 0x" + result.Code.ToString("X2", System.Globalization.CultureInfo.InvariantCulture) + ")" : "") + ".");
                _vddProblem = LocalisedText.Of(enable ? "vdd.line.enable-failed" : "vdd.line.disable-failed", DeviceReason(host, result));
                if (_deviceFailures.Add(_deps!.Clock.Now))
                {
                    host.Log.Warn("vdd: 3 failures in 10 minutes; Rigbay stops turning " + id + " on and off until the switch is turned off and on or Rigbay restarts.");
                    Notify(host, ToastKind.Warning, "toast.vdd-device-paused");
                }
                break;
        }
        return result;
    }

    private void RestartRequired(IHostServices host, string id)
    {
        if (_restartRequired) return;
        _restartRequired = true;
        host.Log.Warn("vdd: Windows needs a restart before " + id + " can change. Rigbay does nothing more with it until Windows restarts.");
        Notify(host, ToastKind.Warning, "toast.vdd-restart");
    }

    private static string DeviceReason(IHostServices host, DeviceActionResult result)
    {
        var loc = host.Localisation;
        return result.Status switch
        {
            DeviceActionStatus.Refused => loc.F("vdd.err.refused", "0x" + result.Code.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)),
            DeviceActionStatus.NotFound => loc.T("vdd.err.not-found"),
            DeviceActionStatus.NotAllowed => loc.T("vdd.err.not-allowed"),
            DeviceActionStatus.NeedsRestart => loc.T("vdd.err.restart"),
            _ => loc.F("vdd.err.failed", "0x" + result.Code.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)),
        };
    }

    private bool SameBoot(long ticks) => ticks != 0 && (_deps!.BootTime() - new DateTimeOffset(ticks, TimeSpan.Zero)).Duration() < SameBootSlack;

    private void ClearDisabledBoot()
    {
        bool had;
        lock (_settingsGate) { had = _settings.VddDisabledBoot != 0; _settings.VddDisabledBoot = 0; }
        if (had) SaveSettings();
    }

    // ------------------------------------------------------------------ off the desktop

    /// <summary>
    /// Takes the device off the desktop when every rule holds (docs/VDD-DESIGN.md): Sunshine runs, streams are visible and none runs, the display hold is free,
    /// the idle delay has passed, the device is on the desktop but is neither the only display nor the primary, and the rule is not paused. The log is read
    /// again right before the call. The caller holds the gate.
    /// </summary>
    private void CheckDetach(IHostServices host, string id, ServiceSnapshot snapshot)
    {
        _vddOnDesktop = false;
        if (snapshot.State != ServiceState.Running || _vddDevice is not { State: DeviceState.Started } || !VddPolicy.Allows(_vddDevice)) return;
        var layout = SafeLayout();
        _vddOnDesktop = layout.Ok && layout.OnDesktop(id);
        if (!_vddOnDesktop) return;

        var block = Blocked(out var retryAt);
        if (block != VddBlock.None)
        {
            _vddBlock = block;
            if (retryAt is { } at) RequestVddCheck(at - _deps!.Clock.Now);
            return;
        }
        var (verdict, _) = LayoutPlanner.Detach(layout, id);
        if (verdict is DetachVerdict.OnlyDisplay or DetachVerdict.Primary) { _vddBlock = verdict == DetachVerdict.OnlyDisplay ? VddBlock.OnlyDisplay : VddBlock.Primary; return; }
        if (verdict != DetachVerdict.Plan) return;

        // Right before the call: the log again (a launch may have applied a configuration since the poll's read) and the layout again.
        ReadLog(host, snapshot);
        var late = Blocked(out _);
        if (late != VddBlock.None) { _vddBlock = late; return; }
        var fresh = SafeLayout();
        var (freshVerdict, plan) = LayoutPlanner.Detach(fresh, id);
        if (freshVerdict != DetachVerdict.Plan || plan is null) return;

        int validated = SafeLayoutCall(() => _deps!.Layout.Validate(fresh, plan));
        int applied = validated == 0 ? SafeLayoutCall(() => _deps!.Layout.Apply(fresh, plan)) : -1;
        bool paused = _detachAttempts.Add(_deps!.Clock.Now);
        var after = SafeLayout();
        _vddOnDesktop = after.Ok && after.OnDesktop(id);
        if (validated != 0) host.Log.Warn("vdd: Windows refused the layout without " + id + " (validate, error " + validated + "); nothing was changed.");
        else if (applied != 0) host.Log.Warn("vdd: taking " + id + " off the desktop failed (error " + applied + ").");
        else if (_vddOnDesktop) host.Log.Warn("vdd: " + id + " is still on the desktop after the change.");
        else
        {
            host.Log.Info("vdd: took " + id + " off the desktop (Sunshine runs, nobody streams); kept " + plan.KeepPaths.Count + " display(s), primary unchanged, saved by Windows.");
            Notify(host, ToastKind.Info, "toast.vdd-detached");
        }
        if (paused)
        {
            host.Log.Warn("vdd: " + AttemptWindow.Max + " attempts in 10 minutes; Rigbay stops taking " + id + " off the desktop until Sunshine is turned off, the switch is turned off and on, or Rigbay restarts.");
            Notify(host, ToastKind.Warning, "toast.vdd-paused");
        }
    }

    /// <summary>Why nothing may be done now; <paramref name="retryAt"/> is set when the reason is a delay that ends.</summary>
    private VddBlock Blocked(out DateTimeOffset? retryAt)
    {
        retryAt = null;
        var now = _deps!.Clock.Now;
        if (_detachAttempts.Paused) return VddBlock.Paused;
        if (_logHidden) return VddBlock.NoLog;
        if (!_tailPrimed) return VddBlock.Waiting;
        if (_tracker.Streaming) return VddBlock.Streaming;
        switch (_hold.Now(now))
        {
            case HoldState.Held: return VddBlock.Held;
            case HoldState.Unknown: return VddBlock.HoldUnknown;
            case HoldState.RevertTried: retryAt = now + DisplayHoldTracker.Settle; return VddBlock.Waiting;
        }
        var idleSince = Max(Max(_lastStreamEnd, _sunshineStartedAt), _vddEnabledAt);
        var ready = Max(idleSince == DateTimeOffset.MinValue ? idleSince : idleSince + RevertDelay() + RevertGrace, _moduleStartedAt + RigbayStartGrace);
        if (now < ready) { retryAt = ready; return VddBlock.Waiting; }
        return VddBlock.None;
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    /// <summary><c>dd_config_revert_delay</c> from Sunshine's configuration (milliseconds), read when it is needed; Sunshine's default is 3 s.</summary>
    private TimeSpan RevertDelay()
    {
        var install = _install;
        if (install is null || _deps is null) return DefaultRevertDelay;
        var conf = ConfParser.Parse(_deps.Files.ReadText(install.ConfigFile));
        return conf.TryGetValue("dd_config_revert_delay", out var v) && int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var ms) && ms is >= 0 and <= 600_000
            ? TimeSpan.FromMilliseconds(ms)
            : DefaultRevertDelay;
    }

    // ------------------------------------------------------------------ display changes and the check timer

    private void EnsureDisplayEvents(IHostServices host)
    {
        if (_displayEvents is not null || _stopping) return;
        try
        {
            var events = _deps!.DisplayEvents();
            events.Changed += OnDisplayChanged;
            _displayEvents = events;
        }
        catch (Exception e) { host.Log.Warn("vdd: display changes cannot be heard (" + e.GetType().Name + "); the poll checks instead."); }
    }

    private void StopDisplayEvents()
    {
        var events = _displayEvents;
        _displayEvents = null;
        if (events is null) return;
        events.Changed -= OnDisplayChanged;
        try { events.Dispose(); } catch (Exception) { }
    }

    /// <summary>Windows changed the display settings: look again once they have settled (several changes in a row are one check).</summary>
    private void OnDisplayChanged() => RequestVddCheck(DisplayDebounce);

    /// <summary>Asks for one poll after <paramref name="due"/>; a newer request replaces an older one (the debounce).</summary>
    private void RequestVddCheck(TimeSpan due)
    {
        Interlocked.Increment(ref VddCheckRequests);
        if (_stopping || _deps is not { AutoPoll: true }) return;
        if (due < TimeSpan.FromMilliseconds(200)) due = TimeSpan.FromMilliseconds(200);
        if (due > TimeSpan.FromMinutes(5)) due = TimeSpan.FromMinutes(5);
        lock (_vddTimerGate)
        {
            _vddTimer ??= new Timer(_ => VddTimerTick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _vddTimer.Change(due, Timeout.InfiniteTimeSpan);
        }
    }

    private void VddTimerTick()
    {
        if (_stopping) return;
        Track(Task.Run(async () => { try { await PollOnceAsync().ConfigureAwait(false); } catch (Exception e) { LogUnexpected("display check", e); } }));
    }

    // ------------------------------------------------------------------ texts

    private void RefreshVddTexts()
    {
        var host = _host;
        if (host is null) return;
        var loc = host.Localisation;
        var id = ChosenDevice();
        bool approved = IsVddApproved();
        _vddFollowEnabled.Value = id is not null;
        if (!_vddApproving && !_ownChange) SetOwn(_vddFollow, approved);
        var stateKey = DeviceStateKey(id, out var stateArgs);
        _vddNow.Value = stateArgs is null ? loc.T(stateKey) : loc.F(stateKey, stateArgs);

        LocalisedText line;
        if (id is null) line = default;
        else if (_restartRequired) line = LocalisedText.Of("vdd.line.restart");
        else if (ApprovalBroken()) line = LocalisedText.Of("vdd.line.approval-ended");
        else if (!approved) line = !_vddProblem.IsEmpty ? _vddProblem : LocalisedText.Of("vdd.line.off");
        else if (_deviceFailures.Paused) line = LocalisedText.Of("vdd.line.device-paused");
        else if (_detachAttempts.Paused) line = LocalisedText.Of("vdd.line.paused");
        else if (_vddDevice is null) line = LocalisedText.Of("vdd.line.not-found");
        else if (!VddPolicy.Allows(_vddDevice)) line = LocalisedText.Of("vdd.line.not-allowed");
        else if (!_vddProblem.IsEmpty) line = _vddProblem;
        else if (_logHidden) line = LocalisedText.Of("vdd.line.no-log");
        else if (_vddOnDesktop && _vddBlock == VddBlock.HoldUnknown) line = LocalisedText.Of("vdd.line.hold-unknown");
        else line = LocalisedText.Of("vdd.line.on");
        _vddLine.Value = line;

        bool running = _lastSnapshot.State == ServiceState.Running;
        bool warn = approved && running && _vddOnDesktop && !_tracker.Streaming && (_vddBlock is VddBlock.Held or VddBlock.OnlyDisplay or VddBlock.Primary);
        _vddWarnLine.Value = !warn ? default : LocalisedText.Of(_vddBlock == VddBlock.Held ? "vdd.warn.held" : _vddBlock == VddBlock.Primary ? "vdd.warn.primary" : "vdd.warn.only");
        _vddWarnOpen.Value = warn;
    }

    /// <summary>The key of the device's state for the value row and the status verb; <paramref name="args"/> carries the problem code.</summary>
    private string DeviceStateKey(string? id, out object[]? args)
    {
        args = null;
        if (id is null) return "vdd.now.none";
        var device = _vddDevice;
        if (device is null || !VddPolicy.Same(device.InstanceId, id)) return "vdd.now.not-found";
        switch (device.State)
        {
            case DeviceState.Started: return _vddOnDesktop ? "vdd.now.on-desktop" : "vdd.now.on";
            case DeviceState.Disabled: return "vdd.now.disabled";
            case DeviceState.NeedsRestart: return "vdd.now.restart";
            default:
                args = new object[] { device.ProblemCode };
                return "vdd.now.problem";
        }
    }

    private string RuleWord(IHostServices host)
    {
        var loc = host.Localisation;
        if (_restartRequired) return loc.T("vdd.rule.restart");
        if (!IsVddApproved()) return loc.T("vdd.rule.off");
        if (_detachAttempts.Paused || _deviceFailures.Paused) return loc.T("vdd.rule.paused");
        return loc.T("vdd.rule.on");
    }

    // ------------------------------------------------------------------ safe calls (a failing native call is a quiet miss)

    private IReadOnlyList<DisplayDevice> SafeList()
    {
        try { return _deps!.Devices.ListSoftwareDisplays().Where(VddPolicy.Allows).ToList(); }
        catch (Exception e) { LogUnexpected("device list", e); return Array.Empty<DisplayDevice>(); }
    }

    private DisplayDevice? SafeFind(string id)
    {
        if (!VddPolicy.IdAllowed(id)) return null;
        try { return _deps!.Devices.Find(id); }
        catch (Exception e) { LogUnexpected("device read", e); return null; }
    }

    private LayoutRead SafeLayout()
    {
        try { return _deps!.Layout.Read(); }
        catch (Exception e) { LogUnexpected("display read", e); return LayoutRead.Failed; }
    }

    private DeviceActionResult SafeDeviceCall(Func<DeviceActionResult> call)
    {
        try { return call(); }
        catch (Exception e) { LogUnexpected("device change", e); return new DeviceActionResult(DeviceActionStatus.Failed); }
    }

    private int SafeLayoutCall(Func<int> call)
    {
        try { return call(); }
        catch (Exception e) { LogUnexpected("display change", e); return -1; }
    }
}
