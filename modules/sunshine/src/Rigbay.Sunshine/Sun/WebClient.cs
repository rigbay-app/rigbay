using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Rigbay.Sunshine.Sun;

/// <summary>
/// The one class that talks to Sunshine's web interface. What it does and does not do, from Sunshine's own source (<c>confighttp.cpp</c>, 2026.914):
/// <list type="bullet">
/// <item>Authentication is HTTP Basic on every request (there is no session or cookie; the login page of the browser is the browser's Basic prompt).</item>
/// <item>CSRF protection is checked on every request that changes something, and passes without a token when the request carries neither an <c>Origin</c> nor a
/// <c>Referer</c> header, which is what a program that is not a browser sends. This client sends neither. If a Sunshine ever answers "CSRF" anyway, it fetches
/// <c>/api/csrf-token</c> (authenticated) once and repeats the request with <c>X-CSRF-Token</c>.</item>
/// <item>The address is always <c>https://localhost:&lt;web port&gt;</c> (the constructor refuses anything else), and a connection is accepted only when the server shows
/// the very certificate in the file <c>sunshine.conf</c> names (default <c>credentials\cacert.pem</c>, the public certificate; the private key is never opened).
/// Any other certificate ends the connection before one byte of the request, including the password, is sent.</item>
/// <item>No proxy, no redirect is followed (a redirect to /welcome means Sunshine has no web password yet), the response is read as JSON only, and no body is ever logged.</item>
/// </list>
/// </summary>
internal sealed class SunshineWebClient : ISunshineApi, IDisposable
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PairTimeout = TimeSpan.FromSeconds(45);   // the PIN call stays open while Moonlight finishes (Sunshine's ping timeout, 10 s by default)
    private static readonly TimeSpan RestartTimeout = TimeSpan.FromSeconds(6);

    private readonly Uri _baseUri;
    private readonly Func<byte[]?> _pinned;
    private readonly Func<Credentials?> _credentials;
    private readonly Action<string>? _log;
    private readonly HttpClient _http;
    private string? _csrfToken;

    /// <param name="baseUri">Must be <c>https://localhost:&lt;port&gt;/</c>.</param>
    /// <param name="pinnedCertificate">The raw (DER) bytes of the certificate Sunshine shows, read from its certificate file; null when it cannot be read (then nothing is sent).</param>
    /// <param name="credentials">The stored credentials, or null.</param>
    /// <param name="log">Short messages without any body, password or user name.</param>
    public SunshineWebClient(Uri baseUri, Func<byte[]?> pinnedCertificate, Func<Credentials?> credentials, Action<string>? log = null)
    {
        if (baseUri.Scheme != Uri.UriSchemeHttps || !string.Equals(baseUri.Host, "localhost", StringComparison.OrdinalIgnoreCase) || baseUri.IsDefaultPort)
            throw new ArgumentException("Only https://localhost:<port> is allowed.", nameof(baseUri));
        _baseUri = baseUri;
        _pinned = pinnedCertificate;
        _credentials = credentials;
        _log = log;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromSeconds(30),
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                RemoteCertificateValidationCallback = ValidateServerCertificate,
            },
        };
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Dispose() => _http.Dispose();

    /// <summary>True only when the server's certificate is byte for byte the one in Sunshine's certificate file. The chain and the name do not matter (it is self-signed).</summary>
    private bool ValidateServerCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null) return false;
        var pinned = _pinned();
        if (pinned is null || pinned.Length == 0) return false;
        return certificate.GetRawCertData().AsSpan().SequenceEqual(pinned);
    }

    // ------------------------------------------------------------------ the raw call

    private sealed record Raw(ApiStatus Status, int Http, JsonNode? Json, string Text, string Error);

    private async Task<Raw> CallAsync(HttpMethod method, string path, JsonNode? body, bool needsAuth, Credentials? overrideCredentials, TimeSpan? timeout, CancellationToken ct, bool anonymous = false)
    {
        var creds = anonymous ? null : overrideCredentials ?? _credentials();
        if (needsAuth && creds is null) return new Raw(ApiStatus.NoCredentials, 0, null, "", "");
        if (_pinned() is not { Length: > 0 }) return new Raw(ApiStatus.CertificateRefused, 0, null, "", "certificate file not readable");

        var first = await SendAsync(method, path, body, creds, timeout, csrf: null, ct).ConfigureAwait(false);
        if (first.Status == ApiStatus.Rejected && first.Error.Contains("CSRF", StringComparison.OrdinalIgnoreCase) && creds is not null && path != "api/csrf-token")
        {
            // A Sunshine that insists on the token: get one (authenticated) and repeat once.
            var token = await SendAsync(HttpMethod.Get, "api/csrf-token", null, creds, timeout, csrf: null, ct).ConfigureAwait(false);
            if (token.Status == ApiStatus.Ok && token.Json?["csrf_token"]?.GetValue<string>() is { Length: > 0 } t)
            {
                _csrfToken = t;
                return await SendAsync(method, path, body, creds, timeout, _csrfToken, ct).ConfigureAwait(false);
            }
        }
        return first;
    }

    private async Task<Raw> SendAsync(HttpMethod method, string path, JsonNode? body, Credentials? creds, TimeSpan? timeout, string? csrf, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(_baseUri, path));
        if (creds is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(creds.User + ":" + creds.Password)));
        if (csrf is not null) request.Headers.TryAddWithoutValidation("X-CSRF-Token", csrf);
        if (method != HttpMethod.Get) request.Content = new StringContent(body?.ToJsonString() ?? "{}", Encoding.UTF8, "application/json");

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutSource.CancelAfter(timeout ?? DefaultTimeout);
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutSource.Token).ConfigureAwait(false);
            int code = (int)response.StatusCode;
            string text = await response.Content.ReadAsStringAsync(timeoutSource.Token).ConfigureAwait(false);
            if (text.Length > 4_000_000) return new Raw(ApiStatus.Failed, code, null, "", "response too large");
            _log?.Invoke($"{method} {path} -> {code}");

            if (code == 401) return new Raw(ApiStatus.Unauthorized, code, null, "", "");
            if (code is >= 300 and < 400) return new Raw(ApiStatus.NoWebPassword, code, null, "", "");
            JsonNode? json = null;
            string error = "";
            if (text.Length > 0 && (response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                try { json = JsonNode.Parse(text); } catch (JsonException) { json = null; }
                error = json is JsonObject o && o["error"] is JsonValue ev && ev.TryGetValue<string>(out var es) ? es : "";
            }
            if (code is >= 200 and < 300) return new Raw(ApiStatus.Ok, code, json, text, "");
            if (code is >= 400 and < 500) return new Raw(ApiStatus.Rejected, code, json, "", error.Length > 0 ? error : "HTTP " + code);
            return new Raw(ApiStatus.Failed, code, json, "", error.Length > 0 ? error : "HTTP " + code);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log?.Invoke($"{method} {path} -> timeout");
            return new Raw(ApiStatus.Unreachable, 0, null, "", "timeout");
        }
        catch (HttpRequestException e)
        {
            bool tls = e.InnerException is AuthenticationException || e.InnerException?.InnerException is AuthenticationException;
            _log?.Invoke($"{method} {path} -> {(tls ? "certificate refused" : "no connection")}");
            return tls ? new Raw(ApiStatus.CertificateRefused, 0, null, "", "certificate") : new Raw(ApiStatus.Unreachable, 0, null, "", e.InnerException?.GetType().Name ?? "connection");
        }
        catch (IOException)
        {
            return new Raw(ApiStatus.Unreachable, 0, null, "", "connection closed");
        }
    }

    private static ApiResult<T> Failure<T>(Raw raw) => ApiResult<T>.Fail(raw.Status, raw.Error, raw.Http);

    // ------------------------------------------------------------------ ISunshineApi

    public async Task<ApiResult<WebState>> CheckWebAsync(CancellationToken ct)
    {
        // Unauthenticated on purpose (no Authorization header is sent, whatever is stored): a server with a password answers 401, one without answers a
        // redirect to /welcome; either way the certificate was checked before the request left.
        var raw = await CallAsync(HttpMethod.Get, "api/config", null, needsAuth: false, overrideCredentials: null, null, ct, anonymous: true).ConfigureAwait(false);
        return raw.Status switch
        {
            ApiStatus.Unauthorized => ApiResult<WebState>.Success(new WebState(AuthRequired: true, NoPasswordSet: false)),
            ApiStatus.NoWebPassword => ApiResult<WebState>.Success(new WebState(AuthRequired: false, NoPasswordSet: true)),
            ApiStatus.Ok => ApiResult<WebState>.Success(new WebState(AuthRequired: false, NoPasswordSet: false)),
            _ => Failure<WebState>(raw),
        };
    }

    public async Task<ApiResult<string>> VerifyAsync(Credentials credentials, CancellationToken ct)
    {
        var raw = await CallAsync(HttpMethod.Get, "api/config", null, needsAuth: true, credentials, null, ct).ConfigureAwait(false);
        if (raw.Status != ApiStatus.Ok) return Failure<string>(raw);
        return ApiResult<string>.Success(raw.Json?["version"]?.GetValue<string>() ?? "");
    }

    public async Task<ApiResult<ConfigSnapshot>> GetConfigAsync(CancellationToken ct)
    {
        var raw = await CallAsync(HttpMethod.Get, "api/config", null, needsAuth: true, null, null, ct).ConfigureAwait(false);
        if (raw.Status != ApiStatus.Ok) return Failure<ConfigSnapshot>(raw);
        if (raw.Json is not JsonObject o) return ApiResult<ConfigSnapshot>.Fail(ApiStatus.Failed, "unexpected answer", raw.Http);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        string version = "", platform = "";
        foreach (var (key, value) in o)
        {
            // status, platform and version are Sunshine's own additions to the answer; the web page strips them before it saves, and so does this.
            if (key == "version") { version = AsText(value); continue; }
            if (key == "platform") { platform = AsText(value); continue; }
            if (key == "status") continue;
            values[key] = AsText(value);
        }
        return ApiResult<ConfigSnapshot>.Success(new ConfigSnapshot(values, version, platform));
    }

    private static string AsText(JsonNode? node) => node switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => node.ToJsonString(),
    };

    public async Task<ApiResult<bool>> SaveConfigAsync(IReadOnlyDictionary<string, string> allValues, CancellationToken ct)
    {
        var body = new JsonObject();
        foreach (var (key, value) in allValues) body[key] = JsonValue.Create(value);
        var raw = await CallAsync(HttpMethod.Post, "api/config", body, needsAuth: true, null, null, ct).ConfigureAwait(false);
        return StatusTrue(raw);
    }

    public async Task<ApiResult<bool>> RestartAsync(CancellationToken ct)
    {
        var raw = await CallAsync(HttpMethod.Post, "api/restart", null, needsAuth: true, null, RestartTimeout, ct).ConfigureAwait(false);
        // Sunshine may not answer at all ("we may not return from this call" in its source): a closed connection or silence after the request is how a restart looks.
        if (raw.Status is ApiStatus.Unreachable) return ApiResult<bool>.Success(true);
        if (raw.Status == ApiStatus.Ok) return ApiResult<bool>.Success(true);
        return Failure<bool>(raw);
    }

    public async Task<ApiResult<IReadOnlyList<PairedDevice>>> ListDevicesAsync(CancellationToken ct)
    {
        var raw = await CallAsync(HttpMethod.Get, "api/clients/list", null, needsAuth: true, null, null, ct).ConfigureAwait(false);
        if (raw.Status != ApiStatus.Ok) return Failure<IReadOnlyList<PairedDevice>>(raw);
        var list = new List<PairedDevice>();
        if (raw.Json?["named_certs"] is JsonArray array)
            foreach (var item in array.OfType<JsonObject>())
                list.Add(new PairedDevice(Str(item, "uuid"), Str(item, "name"), item["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var enabled) ? enabled : true));
        return ApiResult<IReadOnlyList<PairedDevice>>.Success(list);
    }

    public async Task<ApiResult<bool>> SetDeviceEnabledAsync(string uuid, bool enabled, CancellationToken ct)
    {
        var raw = await CallAsync(HttpMethod.Post, "api/clients/update", new JsonObject { ["uuid"] = uuid, ["enabled"] = enabled }, needsAuth: true, null, null, ct).ConfigureAwait(false);
        return StatusTrue(raw);
    }

    public async Task<ApiResult<bool>> UnpairAsync(string uuid, CancellationToken ct)
    {
        var raw = await CallAsync(HttpMethod.Post, "api/clients/unpair", new JsonObject { ["uuid"] = uuid }, needsAuth: true, null, null, ct).ConfigureAwait(false);
        return StatusTrue(raw);
    }

    public async Task<ApiResult<bool>> UnpairAllAsync(CancellationToken ct)
    {
        var raw = await CallAsync(HttpMethod.Post, "api/clients/unpair-all", null, needsAuth: true, null, null, ct).ConfigureAwait(false);
        return StatusTrue(raw);
    }

    public async Task<ApiResult<IReadOnlyList<PendingPairing>>> PendingPairingsAsync(CancellationToken ct)
    {
        var raw = await CallAsync(HttpMethod.Get, "api/pin", null, needsAuth: true, null, null, ct).ConfigureAwait(false);
        if (raw.Status != ApiStatus.Ok) return Failure<IReadOnlyList<PendingPairing>>(raw);
        var list = new List<PendingPairing>();
        if (raw.Json?["pairings"] is JsonArray array)
            foreach (var item in array.OfType<JsonObject>()) list.Add(new PendingPairing(Str(item, "id"), Str(item, "name"), Str(item, "address")));
        return ApiResult<IReadOnlyList<PendingPairing>>.Success(list);
    }

    public async Task<ApiResult<bool>> PairAsync(string pairingId, string pin, string deviceName, CancellationToken ct)
    {
        var raw = await CallAsync(HttpMethod.Post, "api/pin", new JsonObject { ["pairing_id"] = pairingId, ["pin"] = pin, ["name"] = deviceName }, needsAuth: true, null, PairTimeout, ct).ConfigureAwait(false);
        return StatusTrue(raw);
    }

    public async Task<ApiResult<IReadOnlyList<AppEntry>>> ListAppsAsync(CancellationToken ct)
    {
        var raw = await CallAsync(HttpMethod.Get, "api/apps", null, needsAuth: true, null, null, ct).ConfigureAwait(false);
        if (raw.Status != ApiStatus.Ok) return Failure<IReadOnlyList<AppEntry>>(raw);
        var list = new List<AppEntry>();
        if (raw.Json?["apps"] is JsonArray array)
            for (int i = 0; i < array.Count; i++)
                if (array[i] is JsonObject app) list.Add(new AppEntry(i, (JsonObject)app.DeepClone()));
        return ApiResult<IReadOnlyList<AppEntry>>.Success(list);
    }

    public async Task<ApiResult<bool>> SaveAppAsync(int index, JsonObject app, CancellationToken ct)
    {
        var body = (JsonObject)app.DeepClone();
        body["index"] = index;
        var raw = await CallAsync(HttpMethod.Post, "api/apps", body, needsAuth: true, null, null, ct).ConfigureAwait(false);
        return StatusTrue(raw);
    }

    public async Task<ApiResult<bool>> DeleteAppAsync(int index, CancellationToken ct)
    {
        var raw = await CallAsync(HttpMethod.Delete, "api/apps/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture), null, needsAuth: true, null, null, ct).ConfigureAwait(false);
        return StatusTrue(raw);
    }

    public async Task<ApiResult<bool>> CloseAppAsync(CancellationToken ct)
    {
        var raw = await CallAsync(HttpMethod.Post, "api/apps/close", null, needsAuth: true, null, null, ct).ConfigureAwait(false);
        return StatusTrue(raw);
    }

    private static ApiResult<bool> StatusTrue(Raw raw)
    {
        if (raw.Status != ApiStatus.Ok) return Failure<bool>(raw);
        // Sunshine answers {"status": true} or {"status": false}; a missing field on a 200 is a success of the older kind.
        if (raw.Json is JsonObject o && o["status"] is JsonValue v && v.TryGetValue<bool>(out var ok) && !ok)
            return ApiResult<bool>.Fail(ApiStatus.Rejected, "status false", raw.Http);
        return ApiResult<bool>.Success(true);
    }

    private static string Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
}

/// <summary>Reads the first certificate out of Sunshine's certificate file (the public part only: the file is the one <c>sunshine.conf</c> names as <c>cert</c>, never the key).</summary>
internal static class PinnedCertificate
{
    private static readonly Regex Block = new(@"-----BEGIN CERTIFICATE-----(?<b64>[A-Za-z0-9+/=\s]+?)-----END CERTIFICATE-----", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>The DER bytes of the first certificate in PEM text, or null when there is none.</summary>
    public static byte[]? FromPem(string? pem)
    {
        if (string.IsNullOrEmpty(pem)) return null;
        var m = Block.Match(pem);
        if (!m.Success) return null;
        try
        {
            var der = Convert.FromBase64String(Regex.Replace(m.Groups["b64"].Value, @"\s+", ""));
            // Make sure it is a certificate and not any base64 text.
            using var cert = new X509Certificate2(der);
            return cert.RawData;
        }
        catch (Exception e) when (e is FormatException or System.Security.Cryptography.CryptographicException) { return null; }
    }
}
