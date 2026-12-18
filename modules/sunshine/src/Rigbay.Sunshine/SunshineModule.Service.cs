using Rigbay.Abstractions;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine;

internal enum RequestStatus
{
    NotRunning,
    NoService,
    AlreadyThere,
    Busy,
    Declined,
    Done,
    Failed,
}

internal sealed record RequestOutcome(RequestStatus Status, int Win32 = 0, bool EndedStream = false);

public sealed partial class SunshineModule
{
    private TrayItem? _trayItem;
    private IHotkeyBinding? _hotkey;

    private void RegisterTray(IHostServices host)
    {
        var tray = new TrayItem("toggle", "tray.toggle", () => Track(Task.Run(() => ToggleFrom(Origin.Tray)))) { Checkable = true };
        host.Tray.Add(tray);
        _trayItem = tray;
        try
        {
            _hotkey = host.Hotkeys.Register(new HotkeyRegistration("toggle", "hotkey.toggle", null, () => Track(Task.Run(() => ToggleFrom(Origin.Hotkey)))));
        }
        catch (ArgumentException e) { host.Log.Warn("hotkey could not be registered: " + e.Message); }
    }

    private async Task ToggleFrom(Origin origin)
    {
        try
        {
            var snapshot = SafeQuery();
            if (snapshot is null || !snapshot.Exists) return;
            await RequestChangeAsync(!snapshot.IsRunning, origin, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { LogUnexpected("toggle", e); }
    }

    /// <summary>
    /// The one way Sunshine is turned on or off from the tray, a hotkey, a verb or the page. <paramref name="approved"/> is true only when the owner has already said yes to exactly this:
    /// the page (the host asked, because the row carries a <see cref="HardwareEffect"/>). Every other path asks here, with the exact action; turning it off while a stream runs says
    /// that the stream ends. When the host cannot ask the answer is no and nothing changes. Under the approved virtual display rule the question names the device, the device is
    /// enabled before the service starts and disabled after it stops (a device that cannot be enabled does not stop Sunshine from starting; a warning says why).
    /// </summary>
    internal async Task<RequestOutcome> RequestChangeAsync(bool wanted, Origin origin, CancellationToken ct, bool approved = false)
    {
        var host = _host;
        var service = _service;
        if (host is null || service is null || _stopping) return new RequestOutcome(RequestStatus.NotRunning);

        var snapshot = service.Query();
        if (!snapshot.Exists) return new RequestOutcome(RequestStatus.NoService);
        if (wanted ? snapshot.IsRunning : snapshot.State == ServiceState.Stopped) return new RequestOutcome(RequestStatus.AlreadyThere);
        if (service.Busy) return Refused(host, origin);   // nobody is asked about a change that cannot be made now

        bool streamingNow = !wanted && _tracker.Streaming;
        string? vdd = IsVddApproved() ? ChosenDevice() : null;
        if (!approved)
        {
            var effect = new HardwareEffect(wanted ? "effect.verb-on" : streamingNow ? "effect.turn-off-streaming" : "effect.verb-off")
            {
                Kind = EffectKind.SystemSetting,
                RevertDescriptionKey = wanted ? "effect.verb-off" : "effect.verb-on",
            };
            var detail = vdd is null
                ? LocalisedText.Of(wanted ? "detail.turn-on" : streamingNow ? "detail.turn-off-streaming" : "detail.turn-off")
                : LocalisedText.Of(wanted ? "detail.turn-on-vdd" : streamingNow ? "detail.turn-off-streaming-vdd" : "detail.turn-off-vdd", VddName(vdd), vdd);
            bool yes = await host.Approval.ConfirmAsync(effect, detail, ct).ConfigureAwait(false);
            if (!yes)
            {
                host.Log.Info((wanted ? "Turn on" : "Turn off") + " Sunshine: not approved, nothing was changed.");
                return new RequestOutcome(RequestStatus.Declined);
            }
        }

        bool gated = vdd is not null;
        if (gated) await _vddGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // The question may have been open for minutes: inside the gate (ending the rule and choosing another device hold it too) the rule must still be
            // approved for the same device, or the device is left alone.
            if (vdd is not null && (!IsVddApproved() || !VddPolicy.Same(ChosenDevice(), vdd)))
            {
                host.Log.Info("vdd: the rule for " + vdd + " ended while the question was open; Sunshine is " + (wanted ? "started" : "stopped") + " and the device is left alone.");
                vdd = null;
            }
            return await ChangeServiceAsync(host, service, wanted, origin, vdd, streamingNow, ct).ConfigureAwait(false);
        }
        finally { if (gated) _vddGate.Release(); }
    }

    /// <summary>The change itself, after the question. Order under the rule: enable the device, start the service; stop the service, disable the device.</summary>
    private async Task<RequestOutcome> ChangeServiceAsync(IHostServices host, ServiceManager service, bool wanted, Origin origin, string? vdd, bool streamingNow, CancellationToken ct)
    {
        if (wanted && vdd is not null)
        {
            var enabled = await EnableDeviceAsync(host, vdd, "before Sunshine starts").ConfigureAwait(false);
            if (!enabled.Ok && enabled.Status != DeviceActionStatus.NeedsRestart)
                Notify(host, ToastKind.Warning, "toast.vdd-enable-failed", DeviceReason(host, enabled));
        }

        var result = await service.ChangeAsync(wanted, ct).ConfigureAwait(false);
        if (!wanted && vdd is not null && (result.Status is ChangeStatus.Done or ChangeStatus.AlreadyThere))
        {
            // Sunshine is stopped (it reverted its display settings when its app was ended): now the device goes.
            _tracker.Reset();
            await DisableDeviceAsync(host, vdd, "after Sunshine stopped").ConfigureAwait(false);
        }
        if (vdd is not null) _vddDevice = SafeFind(vdd);   // the page shows the device as it is now
        switch (result.Status)
        {
            case ChangeStatus.Busy: return Refused(host, origin);
            case ChangeStatus.AlreadyThere: Resync(); return new RequestOutcome(RequestStatus.AlreadyThere);
            case ChangeStatus.NoService: Resync(); return new RequestOutcome(RequestStatus.NoService);
            case ChangeStatus.Failed:
                host.Log.Warn((wanted ? "Turn on" : "Turn off") + " Sunshine failed (error " + result.Win32 + ").");
                host.Toast.Show(new ToastMessage(LocalisedText.Of("toast.title"), LocalisedText.Of("toast.failed", ReasonOf(result)), ToastKind.Error));
                Resync();
                return new RequestOutcome(RequestStatus.Failed, result.Win32);
        }

        host.Log.Info("Sunshine " + (wanted ? "turned on" : "turned off") + " (" + origin + ").");
        if (!wanted) { _tracker.Reset(); host.Metrics.Withdraw(PairedMetric); }
        Resync();
        if (origin != Origin.Page) Notify(host, ToastKind.Info, wanted ? "toast.on" : "toast.off");
        if (wanted) Track(Task.Run(async () => { try { await Task.Delay(TimeSpan.FromSeconds(3), host.StopToken).ConfigureAwait(false); await CheckWebAsync().ConfigureAwait(false); } catch (OperationCanceledException) { } catch (Exception e) { LogUnexpected("web check", e); } }));
        return new RequestOutcome(RequestStatus.Done, 0, streamingNow);
    }

    /// <summary>The device's name for a question, or its instance ID when it cannot be read.</summary>
    private string VddName(string id) => SafeFind(id)?.Name ?? id;

    private string ReasonOf(ChangeResult result)
    {
        var loc = _host!.Localisation;
        if (result.Win32 == 1058) return loc.T("err.disabled");
        if (result.Win32 != 0) return new System.ComponentModel.Win32Exception(result.Win32).Message;
        return loc.T("err.timeout");
    }

    private RequestOutcome Refused(IHostServices host, Origin origin)
    {
        if (origin != Origin.Verb) Notify(host, ToastKind.Warning, "toast.busy");
        Resync();
        return new RequestOutcome(RequestStatus.Busy);
    }

    private void Notify(IHostServices host, ToastKind kind, string bodyKey, params object[] args)
    {
        try { host.Toast.Show(new ToastMessage(LocalisedText.Of("toast.title"), LocalisedText.Of(bodyKey, args), kind)); }
        catch (Exception e) { host.Log.Warn("notification failed: " + e.GetType().Name); }
    }

    /// <summary>Puts every switch, text and tray check right after a change (the service is read again).</summary>
    private void Resync()
    {
        if (_host is null || _stopping) return;
        var snapshot = SafeQuery();
        if (snapshot is null) return;
        _lastSnapshot = snapshot;
        ApplyService(snapshot);
        RefreshTexts();
        RefreshVddTexts();
    }

    // ------------------------------------------------------------------ edits that come from the page

    /// <summary>The switch: the host has already asked (the row has a hardware effect), so this only does it, in the background.</summary>
    private void OnToggleChanged()
    {
        if (_ownChange || _stopping) return;
        bool wanted = _on.Value;
        var host = _host;
        if (host is null) return;
        Track(Task.Run(async () =>
        {
            try { await RequestChangeAsync(wanted, Origin.Page, host.StopToken, approved: true).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception e) { LogUnexpected("switch", e); }
            finally { try { Resync(); } catch (Exception) { } }   // whatever happened, the switch shows what is real
        }));
    }

    /// <summary>"Start with Windows" = the start type of the service: Automatic or Manual. The host has already asked.</summary>
    private void OnStartChanged()
    {
        if (_ownChange || _stopping) return;
        bool automatic = _startWithWindows.Value;
        var host = _host;
        var service = _service;
        if (host is null || service is null) return;
        Track(Task.Run(() =>
        {
            try
            {
                int code = service.SetStart(automatic);
                if (code != 0)
                {
                    var text = host.Localisation.F("err.start-type", new System.ComponentModel.Win32Exception(code).Message);
                    host.Toast.Show(new ToastMessage(LocalisedText.Of("toast.title"), LocalisedText.Of("toast.failed", text), ToastKind.Error));
                }
                else host.Log.Info("Start type of the Sunshine service set to " + (automatic ? "automatic" : "manual") + ".");
            }
            catch (Exception e) { LogUnexpected("start type", e); }
            finally { try { Resync(); } catch (Exception) { } }
        }));
    }
}
