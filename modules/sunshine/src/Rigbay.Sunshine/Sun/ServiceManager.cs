namespace Rigbay.Sunshine.Sun;

internal enum ChangeStatus
{
    Done,
    AlreadyThere,
    Busy,
    NoService,
    Failed,
}

/// <summary><see cref="Win32"/> is the service control manager's error when one was given (1058: the service is disabled); zero with <see cref="ChangeStatus.Failed"/> means it did not reach the state in time.</summary>
internal sealed record ChangeResult(ChangeStatus Status, int Win32 = 0);

/// <summary>
/// Starts and stops the Sunshine service through the service control manager and reads the state back. One change at a time. It never touches the
/// program (sunshine.exe) itself: the service starts and ends it. The caller has asked the owner before it gets here.
/// </summary>
internal sealed class ServiceManager
{
    internal static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(500);
    private const int ErrorServiceDisabled = 1058;

    private readonly IServiceControl _services;
    private readonly IClock _clock;
    private readonly string _name;
    private int _busy;

    public ServiceManager(IServiceControl services, IClock clock, string serviceName)
    {
        _services = services;
        _clock = clock;
        _name = serviceName;
    }

    public bool Busy => Volatile.Read(ref _busy) != 0;

    public ServiceSnapshot Query() => _services.Query(_name);

    public async Task<ChangeResult> ChangeAsync(bool on, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return new ChangeResult(ChangeStatus.Busy);
        try
        {
            var now = _services.Query(_name);
            if (!now.Exists) return new ChangeResult(ChangeStatus.NoService);
            if (on && now.State == ServiceState.Running) return new ChangeResult(ChangeStatus.AlreadyThere);
            if (!on && now.State == ServiceState.Stopped) return new ChangeResult(ChangeStatus.AlreadyThere);

            if (on)
            {
                if (now.Start == StartKind.Disabled) return new ChangeResult(ChangeStatus.Failed, ErrorServiceDisabled);
                if (now.State == ServiceState.StopPending && !await WaitForAsync(ServiceState.Stopped, ct).ConfigureAwait(false)) return new ChangeResult(ChangeStatus.Failed);
                int code = _services.Start(_name);
                if (code != 0) return new ChangeResult(ChangeStatus.Failed, code);
                return await WaitForAsync(ServiceState.Running, ct).ConfigureAwait(false) ? new ChangeResult(ChangeStatus.Done) : new ChangeResult(ChangeStatus.Failed);
            }
            else
            {
                int code = _services.Stop(_name);
                if (code == 1062) return new ChangeResult(ChangeStatus.AlreadyThere);   // not started
                if (code != 0) return new ChangeResult(ChangeStatus.Failed, code);
                return await WaitForAsync(ServiceState.Stopped, ct).ConfigureAwait(false) ? new ChangeResult(ChangeStatus.Done) : new ChangeResult(ChangeStatus.Failed);
            }
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    /// <summary>Automatic or Manual. Returns 0 or the Win32 error. The caller has asked.</summary>
    public int SetStart(bool automatic) => _services.SetStartKind(_name, automatic ? StartKind.Automatic : StartKind.Manual);

    private async Task<bool> WaitForAsync(ServiceState wanted, CancellationToken ct)
    {
        for (var waited = TimeSpan.Zero; waited <= Wait; waited += Step)
        {
            if (_services.Query(_name).State == wanted) return true;
            await _clock.Delay(Step, ct).ConfigureAwait(false);
        }
        return _services.Query(_name).State == wanted;
    }
}
