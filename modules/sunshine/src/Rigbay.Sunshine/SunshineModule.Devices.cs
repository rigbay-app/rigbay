using System.Text;
using Rigbay.Abstractions;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine;

/// <summary>The values behind one paired device's rows. Made once per device (by uuid) and reused when the list is read again.</summary>
internal sealed class DeviceUi
{
    public DeviceUi(PairedDevice device) { Uuid = device.Uuid; Name = device.Name; Enabled = new ObservableValue<bool>(device.Enabled); }
    public string Uuid { get; }
    public string Name { get; set; }
    public ObservableValue<bool> Enabled { get; }
    public ObservableValue<LocalisedText> Line { get; } = new(default);
}

internal enum PairStatus
{
    Paired,
    NotStarted,
    NeedsAccess,
    BadPin,
    BadName,
    NothingWaiting,
    SeveralWaiting,
    NotAccepted,
    Failed,
}

internal sealed record PairResult(PairStatus Status, string Info = "", LocalisedText? Problem = null);

public sealed partial class SunshineModule
{
    private readonly object _devicesGate = new();
    private readonly Dictionary<string, DeviceUi> _devices = new(StringComparer.Ordinal);
    private int _devicesKey;
    internal readonly ObservableValue<string> PairName = new("");
    internal readonly ObservableValue<string> PairPin = new("");

    private void UpdateDevices(IReadOnlyList<PairedDevice> list)
    {
        bool structure = false;
        lock (_devicesGate)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in list)
            {
                seen.Add(d.Uuid);
                if (!_devices.TryGetValue(d.Uuid, out var ui)) { _devices[d.Uuid] = ui = new DeviceUi(d); structure = true; ui.Enabled.Changed += () => OnDeviceToggled(ui); }
                if (ui.Name != d.Name) { ui.Name = d.Name; structure = true; }
                SetOwn(ui.Enabled, d.Enabled);
                ui.Line.Value = d.Enabled ? default : LocalisedText.Of("device.disabled");
            }
            foreach (var gone in _devices.Keys.Where(k => !seen.Contains(k)).ToArray()) { _devices.Remove(gone); structure = true; }
            int key = string.Join('|', list.Select(d => d.Uuid + "=" + d.Name)).GetHashCode();
            if (key != _devicesKey) { _devicesKey = key; structure = true; }
        }
        if (structure) _host?.RequestPageRefresh();
    }

    internal IReadOnlyList<DeviceUi> DeviceList()
    {
        lock (_devicesGate) return _devices.Values.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Enable or disable one device. The host has already asked (the row has an effect); a failure puts the switch back.</summary>
    private void OnDeviceToggled(DeviceUi ui)
    {
        if (_ownChange || _stopping) return;
        bool enabled = ui.Enabled.Value;
        var host = _host;
        if (host is null) return;
        Track(Task.Run(async () =>
        {
            try
            {
                var result = await ApiAsync(a => a.SetDeviceEnabledAsync(ui.Uuid, enabled, host.StopToken)).ConfigureAwait(false);
                if (!result.Ok)
                {
                    SetOwn(ui.Enabled, !enabled);
                    ui.Line.Value = ProblemText(result);
                    return;
                }
                host.Log.Info("A paired device was " + (enabled ? "enabled" : "disabled") + ".");
                ui.Line.Value = enabled ? default : LocalisedText.Of("device.disabled");
            }
            catch (Exception e) { LogUnexpected("device switch", e); }
        }));
    }

    /// <summary>Unpairs one device. The page asks first (the button has a question).</summary>
    internal async Task<ApiResult<bool>> UnpairAsync(string uuid, CancellationToken ct)
    {
        var result = await ApiAsync(a => a.UnpairAsync(uuid, ct)).ConfigureAwait(false);
        if (result.Ok) { _host?.Log.Info("A device was unpaired."); await RefreshDevicesAsync(ct).ConfigureAwait(false); }
        return result;
    }

    internal async Task<ApiResult<bool>> UnpairAllAsync(CancellationToken ct)
    {
        var result = await ApiAsync(a => a.UnpairAllAsync(ct)).ConfigureAwait(false);
        if (result.Ok) { _host?.Log.Info("Every device was unpaired."); await RefreshDevicesAsync(ct).ConfigureAwait(false); }
        return result;
    }

    internal async Task RefreshDevicesAsync(CancellationToken ct)
    {
        var devices = await ApiAsync(a => a.ListDevicesAsync(ct)).ConfigureAwait(false);
        if (devices.Ok) { UpdateDevices(devices.Value!); _host?.Metrics.Publish(PairedMetric, devices.Value!.Count, MetricUnit.Count); }
    }

    /// <summary>
    /// Pairs the device that is waiting for a PIN: the owner started pairing in Moonlight, read the PIN there and typed it here with a name. This is the owner's explicit act, so it asks
    /// nothing more, and there is no verb for it. Sunshine lists the devices waiting (<c>api/pin</c>); one is picked, the PIN is posted, and the call stays open while Moonlight finishes.
    /// </summary>
    internal async Task<PairResult> PairAsync(string deviceName, string pin, CancellationToken ct)
    {
        if (_api is null || _stopping) return new PairResult(PairStatus.NotStarted);
        if (!_hasCredentials.Value) return new PairResult(PairStatus.NeedsAccess);
        pin = (pin ?? "").Trim();
        if (pin.Length != 4 || !pin.All(c => c is >= '0' and <= '9')) return new PairResult(PairStatus.BadPin);
        deviceName = (deviceName ?? "").Trim();
        if (deviceName.Length > 0 && Encoding.UTF8.GetByteCount(deviceName) > 128) return new PairResult(PairStatus.BadName);

        var waiting = await ApiAsync(a => a.PendingPairingsAsync(ct)).ConfigureAwait(false);
        if (!waiting.Ok) return new PairResult(PairStatus.Failed, "", ProblemText(waiting));
        var list = waiting.Value!;
        if (list.Count == 0) return new PairResult(PairStatus.NothingWaiting);

        PendingPairing pick;
        if (list.Count == 1) pick = list[0];
        else
        {
            var byName = list.Where(p => string.Equals(p.Name, deviceName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byName.Count != 1) return new PairResult(PairStatus.SeveralWaiting, string.Join(", ", list.Select(p => p.Name.Length > 0 ? p.Name : p.Address)));
            pick = byName[0];
        }
        var name = deviceName.Length > 0 ? deviceName : pick.Name.Length > 0 ? pick.Name : "Moonlight";

        var pairing = await ApiAsync(a => a.PairAsync(pick.Id, pin, name, ct)).ConfigureAwait(false);
        if (pairing.Status == ApiStatus.Rejected && pairing.Message == "status false") return new PairResult(PairStatus.NotAccepted);
        if (!pairing.Ok) return new PairResult(PairStatus.Failed, "", ProblemText(pairing));
        _host?.Log.Info("A device was paired.");
        PairPin.Value = "";
        await RefreshDevicesAsync(ct).ConfigureAwait(false);
        return new PairResult(PairStatus.Paired, name);
    }

    private void ClearLoaded()
    {
        lock (_devicesGate) { _devices.Clear(); _devicesKey = 0; }
        ClearConfigAndApps();
    }
}
