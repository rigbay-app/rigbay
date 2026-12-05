using Rigbay.Abstractions;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine;

internal enum ConnectOutcome
{
    Connected,
    NotStarted,
    EmptyFields,
    Unauthorized,
    NoWebPassword,
    CertificateRefused,
    Unreachable,
    CouldNotStore,
    Failed,
}

public sealed partial class SunshineModule
{
    private readonly ObservableValue<LocalisedText> _access = new(default);
    /// <summary>The same text, resolved: the host draws a custom row without its Line, so the connection state is shown by a row of its own.</summary>
    private readonly ObservableValue<string> _accessValue = new("");
    private LocalisedText _accessText;
    private DateTimeOffset _lastRefresh = DateTimeOffset.MinValue;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    // ------------------------------------------------------------------ the one place a request leaves

    /// <summary>
    /// Runs one call of the web client. It records what the answer says about the connection (a refused password, a wrong certificate, nothing listening) so the page can say so,
    /// and never throws for an expected failure.
    /// </summary>
    private async Task<ApiResult<T>> ApiAsync<T>(Func<ISunshineApi, Task<ApiResult<T>>> call)
    {
        var api = _api;
        if (api is null || _stopping) return ApiResult<T>.Fail(ApiStatus.Failed, "stopped");
        ApiResult<T> result;
        try { result = await call(api).ConfigureAwait(false); }
        catch (OperationCanceledException) { return ApiResult<T>.Fail(ApiStatus.Failed, "cancelled"); }
        NoteAccess(result.Status);
        return result;
    }

    private void NoteAccess(ApiStatus status)
    {
        if (!_hasCredentials.Value) return;
        _accessText = status switch
        {
            ApiStatus.Ok => LocalisedText.Of("access.connected", _version.Length > 0 ? _version : "?"),
            ApiStatus.Unauthorized => LocalisedText.Of("access.refused"),
            ApiStatus.CertificateRefused => LocalisedText.Of("access.certificate"),
            ApiStatus.Unreachable => LocalisedText.Of("access.unreachable"),
            ApiStatus.NoWebPassword => LocalisedText.Of("access.no-password"),
            _ => _accessText,
        };
        _access.Value = _accessText;
    }

    private string _version = "";

    private void UpdateAccessValue()
    {
        var host = _host;
        if (host is null) return;
        _accessValue.Value = _access.Value.IsEmpty ? "" : host.Localisation.Resolve(_access.Value);
    }

    /// <summary>The text for a failed call: the reason, in words, never the body.</summary>
    internal LocalisedText ProblemText<T>(ApiResult<T> result) => result.Status switch
    {
        ApiStatus.NoCredentials => LocalisedText.Of("err.no-credentials"),
        ApiStatus.Unauthorized => LocalisedText.Of("err.unauthorized"),
        ApiStatus.NoWebPassword => LocalisedText.Of("err.no-web-password"),
        ApiStatus.CertificateRefused => LocalisedText.Of("err.certificate"),
        ApiStatus.Unreachable => LocalisedText.Of("err.unreachable"),
        ApiStatus.Rejected => LocalisedText.Of("err.rejected", Short(result.Message)),
        _ => LocalisedText.Of("err.failed", Short(result.Message)),
    };

    private static string Short(string text) => text.Length <= 160 ? text : text[..160] + "…";

    // ------------------------------------------------------------------ Connect and Forget

    /// <summary>
    /// Checks the user name and password with one authenticated read, and only then stores them (DPAPI, current user, module entropy). The password is never written anywhere else:
    /// not the settings, the log or a message.
    /// </summary>
    internal async Task<ConnectOutcome> ConnectAsync(string user, string password, CancellationToken ct)
    {
        var api = _api;
        var store = _store;
        if (api is null || store is null || _stopping) return ConnectOutcome.NotStarted;
        user = (user ?? "").Trim();
        if (user.Length == 0 || string.IsNullOrEmpty(password)) return ConnectOutcome.EmptyFields;

        var candidate = new Credentials(user, password);
        var check = await api.VerifyAsync(candidate, ct).ConfigureAwait(false);
        if (!check.Ok)
        {
            _host?.Log.Info("Connect to Sunshine: " + check.Status + ".");
            return check.Status switch
            {
                ApiStatus.Unauthorized => ConnectOutcome.Unauthorized,
                ApiStatus.NoWebPassword => ConnectOutcome.NoWebPassword,
                ApiStatus.CertificateRefused => ConnectOutcome.CertificateRefused,
                ApiStatus.Unreachable => ConnectOutcome.Unreachable,
                _ => ConnectOutcome.Failed,
            };
        }

        try { store.Save(candidate); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _host?.Log.Warn("The credentials could not be stored: " + e.GetType().Name);
            return ConnectOutcome.CouldNotStore;
        }
        _version = check.Value ?? "";
        SetOwn(_hasCredentials, true);
        _needsConnect.Value = false;
        _accessText = LocalisedText.Of("access.connected", _version.Length > 0 ? _version : "?");
        _access.Value = _accessText;
        _host?.Log.Info("Connected to Sunshine: the credentials are stored.");
        _lastRefresh = DateTimeOffset.MinValue;
        Track(Task.Run(async () => { try { await RefreshAllAsync(onlyIfStale: false).ConfigureAwait(false); } catch (Exception e) { LogUnexpected("refresh", e); } }));
        return ConnectOutcome.Connected;
    }

    /// <summary>Removes the credentials file and everything read with it. Nothing is changed in Sunshine.</summary>
    internal bool Forget()
    {
        var store = _store;
        if (store is null) return false;
        try { store.Forget(); }
        catch (IOException e) { _host?.Log.Warn("The credentials file could not be removed: " + e.Message); return false; }
        SetOwn(_hasCredentials, false);
        _needsConnect.Value = true;
        _accessText = LocalisedText.Of("access.none");
        _access.Value = _accessText;
        _version = "";
        _host?.Metrics.Withdraw(PairedMetric);
        ClearLoaded();
        _host?.Log.Info("The Sunshine credentials were removed.");
        _host?.RequestPageRefresh();
        return true;
    }

    // ------------------------------------------------------------------ the web check (no password)

    /// <summary>The look at the web port with no password: is something answering with Sunshine's certificate, and does it want a password?</summary>
    internal async Task CheckWebAsync()
    {
        var api = _api;
        var host = _host;
        if (api is null || host is null || _stopping) return;
        if (_lastSnapshot.State != ServiceState.Running) { _webStatus = null; _web = null; RefreshWebLine(); return; }
        _lastWeb = _deps!.Clock.Now;
        var result = await api.CheckWebAsync(host.StopToken).ConfigureAwait(false);
        _webStatus = result.Status;
        _web = result.Value;
        RefreshWebLine();
    }

    // ------------------------------------------------------------------ one refresh of everything the page lists

    /// <summary>Reads the configuration, the devices and the apps (three authenticated reads) and puts them on the page. Not while the service is off or there is no password.</summary>
    internal async Task RefreshAllAsync(bool onlyIfStale)
    {
        var host = _host;
        if (host is null || _stopping || _deps is null) return;
        if (!await _refreshGate.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            if (_deps.Clock.Now - _lastWeb >= WebEvery) await CheckWebAsync().ConfigureAwait(false);
            if (!_hasCredentials.Value || _lastSnapshot.State != ServiceState.Running) return;
            if (onlyIfStale && _deps.Clock.Now - _lastRefresh < TimeSpan.FromSeconds(10)) return;
            _lastRefresh = _deps.Clock.Now;

            var config = await ApiAsync(a => a.GetConfigAsync(host.StopToken)).ConfigureAwait(false);
            if (config.Ok) { if (config.Value!.Version.Length > 0) { _version = config.Value.Version; NoteAccess(ApiStatus.Ok); } LoadConfig(config.Value!); }
            var devices = await ApiAsync(a => a.ListDevicesAsync(host.StopToken)).ConfigureAwait(false);
            if (devices.Ok) { UpdateDevices(devices.Value!); host.Metrics.Publish(PairedMetric, devices.Value!.Count, MetricUnit.Count); }
            var apps = await ApiAsync(a => a.ListAppsAsync(host.StopToken)).ConfigureAwait(false);
            if (apps.Ok) UpdateApps(apps.Value!);
        }
        finally { _refreshGate.Release(); }
    }

    /// <summary>After Sunshine restarts: waits (up to 30 s) until its web port answers again, then reads everything.</summary>
    private async Task WaitForWebAsync(CancellationToken ct)
    {
        var api = _api;
        var clock = _deps!.Clock;
        if (api is null) return;
        await clock.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);   // the old process needs a moment to let go of the port
        for (int i = 0; i < 30; i++)
        {
            var web = await api.CheckWebAsync(ct).ConfigureAwait(false);
            if (web.Ok) { _web = web.Value; _webStatus = ApiStatus.Ok; RefreshWebLine(); return; }
            await clock.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
    }
}
