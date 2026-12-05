using System.Text.Json.Nodes;

namespace Rigbay.Sunshine.Sun;

// The module talks to the machine through these interfaces only, so every test runs on fakes (no real service, no real network, no real file of Sunshine's).

internal enum ServiceState { Stopped, StartPending, StopPending, Running, Other }

internal enum StartKind { Automatic, Manual, Disabled, Other }

/// <summary>What the service control manager says about one service. <see cref="ImagePath"/> is the raw "binary path" of the service (the quoted program and its arguments).</summary>
internal sealed record ServiceSnapshot(bool Exists, ServiceState State, StartKind Start, string ImagePath)
{
    public static readonly ServiceSnapshot Missing = new(false, ServiceState.Other, StartKind.Other, "");
    public bool IsRunning => Exists && State is ServiceState.Running or ServiceState.StartPending;
}

internal interface IServiceControl
{
    ServiceSnapshot Query(string serviceName);

    /// <summary>StartService. Returns 0 or the Win32 error (1056, already running, counts as 0 for the caller).</summary>
    int Start(string serviceName);

    /// <summary>ControlService(STOP). Returns 0 or the Win32 error (1062, not started).</summary>
    int Stop(string serviceName);

    /// <summary>Sets the start type to Automatic or Manual only. Returns 0 or the Win32 error.</summary>
    int SetStartKind(string serviceName, StartKind start);
}

internal interface IClock
{
    DateTimeOffset Now { get; }
    Task Delay(TimeSpan span, CancellationToken ct);
}

internal sealed class SystemClock : IClock
{
    public DateTimeOffset Now => DateTimeOffset.UtcNow;
    public Task Delay(TimeSpan span, CancellationToken ct) => Task.Delay(span, ct);
}

/// <summary>Reads files of Sunshine's folders (read only). A missing or unreadable file is null, never an exception.</summary>
internal interface IFiles
{
    bool Exists(string path);
    string? ReadText(string path);
    byte[]? ReadBytes(string path);
}

/// <summary>The web user name and password of Sunshine. Never printed: <see cref="ToString"/> says nothing.</summary>
internal sealed record Credentials(string User, string Password)
{
    public override string ToString() => "Credentials";
}

/// <summary>Where the module keeps the credentials: one DPAPI-protected file in its own data folder.</summary>
internal interface ICredentialStore
{
    bool Exists { get; }
    Credentials? Load();
    void Save(Credentials credentials);
    void Forget();
}

// ------------------------------------------------------------------ the web interface

internal enum ApiStatus
{
    Ok,
    /// <summary>No credentials are stored: nothing was sent.</summary>
    NoCredentials,
    /// <summary>HTTP 401: user name or password refused.</summary>
    Unauthorized,
    /// <summary>A redirect to /welcome: Sunshine has no web password yet.</summary>
    NoWebPassword,
    /// <summary>The server did not show Sunshine's own certificate (or the certificate file is not readable): nothing was sent.</summary>
    CertificateRefused,
    /// <summary>Nothing answered on the web port (Sunshine is off, restarting, or on another port).</summary>
    Unreachable,
    /// <summary>Sunshine answered 4xx with a reason (a bad PIN format, a CSRF failure, an index out of range).</summary>
    Rejected,
    /// <summary>Any other failure (5xx, a body that is not what this version sends).</summary>
    Failed,
}

internal sealed record ApiResult<T>(ApiStatus Status, T? Value = default, string Message = "", int HttpStatus = 0)
{
    public bool Ok => Status == ApiStatus.Ok;
    public static ApiResult<T> Success(T value) => new(ApiStatus.Ok, value);
    public static ApiResult<T> Fail(ApiStatus status, string message = "", int http = 0) => new(status, default, message, http);
    public ApiResult<U> As<U>() => new(Status, default, Message, HttpStatus);
}

/// <summary>The answer of an unauthenticated look at the web port: the server answered, with Sunshine's certificate, and wanted credentials.</summary>
internal sealed record WebState(bool AuthRequired, bool NoPasswordSet);

internal sealed record ConfigSnapshot(IReadOnlyDictionary<string, string> Values, string Version, string Platform);

internal sealed record PairedDevice(string Uuid, string Name, bool Enabled);

internal sealed record PendingPairing(string Id, string Name, string Address);

/// <summary>One entry of apps.json as Sunshine sends it. <see cref="Json"/> is the whole object, so a key this module does not know survives an edit.</summary>
internal sealed record AppEntry(int Index, JsonObject Json)
{
    public string Name => Json["name"]?.GetValue<string>() ?? "";
}

/// <summary>Sunshine's web interface. Every call goes to https://localhost:&lt;web port&gt; and only when the server shows Sunshine's own certificate.</summary>
internal interface ISunshineApi
{
    /// <summary>An unauthenticated read: is something answering with Sunshine's certificate, and does it ask for a password?</summary>
    Task<ApiResult<WebState>> CheckWebAsync(CancellationToken ct);

    /// <summary>One authenticated read with the given credentials (the Connect check); nothing is stored.</summary>
    Task<ApiResult<string>> VerifyAsync(Credentials credentials, CancellationToken ct);

    Task<ApiResult<ConfigSnapshot>> GetConfigAsync(CancellationToken ct);
    Task<ApiResult<bool>> SaveConfigAsync(IReadOnlyDictionary<string, string> allValues, CancellationToken ct);
    Task<ApiResult<bool>> RestartAsync(CancellationToken ct);

    Task<ApiResult<IReadOnlyList<PairedDevice>>> ListDevicesAsync(CancellationToken ct);
    Task<ApiResult<bool>> SetDeviceEnabledAsync(string uuid, bool enabled, CancellationToken ct);
    Task<ApiResult<bool>> UnpairAsync(string uuid, CancellationToken ct);
    Task<ApiResult<bool>> UnpairAllAsync(CancellationToken ct);
    Task<ApiResult<IReadOnlyList<PendingPairing>>> PendingPairingsAsync(CancellationToken ct);
    Task<ApiResult<bool>> PairAsync(string pairingId, string pin, string deviceName, CancellationToken ct);

    Task<ApiResult<IReadOnlyList<AppEntry>>> ListAppsAsync(CancellationToken ct);
    Task<ApiResult<bool>> SaveAppAsync(int index, JsonObject app, CancellationToken ct);
    Task<ApiResult<bool>> DeleteAppAsync(int index, CancellationToken ct);
    Task<ApiResult<bool>> CloseAppAsync(CancellationToken ct);
}

/// <summary>Reads what Sunshine appended to its log since the last call (tail only).</summary>
internal interface ILogTail
{
    /// <summary>New complete lines since the last call, and whether the file is a different one from before (restarted or rotated: the caller starts counting again).</summary>
    LogRead ReadNew();
}

internal sealed record LogRead(IReadOnlyList<string> Lines, bool Restarted, bool Readable);
