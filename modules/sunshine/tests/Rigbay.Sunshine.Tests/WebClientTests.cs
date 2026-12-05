using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine.Tests;

/// <summary>A small HTTPS server on the loopback with its own self-signed certificate, standing in for Sunshine's web interface. It records every request it reads, so a test can show what was and was not sent.</summary>
internal sealed class FakeSunshineServer : IDisposable
{
    internal sealed record Req(string Method, string Path, Dictionary<string, string> Headers, string Body)
    {
        public string? Header(string name) => Headers.TryGetValue(name.ToLowerInvariant(), out var v) ? v : null;
        public JsonNode? Json => Body.Length == 0 ? null : JsonNode.Parse(Body);
    }

    internal sealed record Reply(int Status, string Body = "{}", string? Location = null)
    {
        public static readonly Reply Drop = new(0);
    }

    private readonly TcpListener _listener;
    private readonly X509Certificate2 _certificate;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly List<Req> _requests = new();

    public FakeSunshineServer(X509Certificate2? certificate = null)
    {
        _certificate = certificate ?? MakeCertificate();
        _listener = new TcpListener(IPAddress.IPv6Any, 0) { Server = { DualMode = true } };
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoop);
    }

    public int Port { get; }
    public Uri BaseUri => new($"https://localhost:{Port}/");
    public byte[] CertificateDer => _certificate.RawData;
    public string CertificatePem => _certificate.ExportCertificatePem();
    public Func<Req, Reply> Handler { get; set; } = _ => new Reply(200);
    public IReadOnlyList<Req> Requests { get { lock (_gate) return _requests.ToArray(); } }

    public static X509Certificate2 MakeCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Sunshine Gamestream Host", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return new X509Certificate2(cert.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.Exportable);
    }

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false); }
            catch (Exception) { return; }
            _ = Task.Run(() => Serve(client));
        }
    }

    private async Task Serve(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var tls = new SslStream(client.GetStream(), false);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, _stop.Token).ConfigureAwait(false);
                var req = await ReadRequest(tls).ConfigureAwait(false);
                if (req is null) return;
                lock (_gate) _requests.Add(req);
                var reply = Handler(req);
                if (reply.Status == 0) return;   // closes the connection without a word
                var body = Encoding.UTF8.GetBytes(reply.Body);
                var head = new StringBuilder($"HTTP/1.1 {reply.Status} X\r\nConnection: close\r\nContent-Length: {body.Length}\r\n");
                if (reply.Location is not null) head.Append("Location: ").Append(reply.Location).Append("\r\n");
                if (body.Length > 0) head.Append("Content-Type: application/json\r\n");
                head.Append("\r\n");
                await tls.WriteAsync(Encoding.ASCII.GetBytes(head.ToString())).ConfigureAwait(false);
                await tls.WriteAsync(body).ConfigureAwait(false);
                await tls.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception) { /* a refused handshake, a closed socket: the test looks at Requests */ }
        }
    }

    private static async Task<Req?> ReadRequest(Stream stream)
    {
        var buffer = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            int n = await stream.ReadAsync(one).ConfigureAwait(false);
            if (n == 0) return null;
            buffer.Add(one[0]);
            int c = buffer.Count;
            if (c >= 4 && buffer[c - 4] == '\r' && buffer[c - 3] == '\n' && buffer[c - 2] == '\r' && buffer[c - 1] == '\n') break;
        }
        var lines = Encoding.ASCII.GetString(buffer.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var first = lines[0].Split(' ');
        var headers = new Dictionary<string, string>();
        foreach (var line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim().ToLowerInvariant()] = line[(colon + 1)..].Trim();
        }
        int length = headers.TryGetValue("content-length", out var l) ? int.Parse(l) : 0;
        var body = new byte[length];
        int got = 0;
        while (got < length)
        {
            int n = await stream.ReadAsync(body.AsMemory(got)).ConfigureAwait(false);
            if (n == 0) break;
            got += n;
        }
        return new Req(first[0], first[1].TrimStart('/'), headers, Encoding.UTF8.GetString(body, 0, got));
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _certificate.Dispose();
    }
}

public class WebClientTests : IDisposable
{
    private static readonly Credentials Good = new("example-user", "example-password-not-real");
    private static string BasicOf(Credentials c) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(c.User + ":" + c.Password));

    private readonly FakeSunshineServer _server = new();
    private readonly List<string> _log = new();
    private Credentials? _stored = Good;
    private SunshineWebClient? _client;

    private SunshineWebClient Client => _client ??= new SunshineWebClient(_server.BaseUri, () => _server.CertificateDer, () => _stored, _log.Add);

    public void Dispose() { _client?.Dispose(); _server.Dispose(); }

    /// <summary>A Sunshine that wants the right password and answers the endpoints with the shapes of its source.</summary>
    private void Sunshine(Func<FakeSunshineServer.Req, FakeSunshineServer.Reply?>? route = null)
    {
        _server.Handler = req =>
        {
            if (req.Header("authorization") != BasicOf(Good)) return new FakeSunshineServer.Reply(401, "{\"status\":false,\"error\":\"Unauthorized\"}");
            return route?.Invoke(req) ?? new FakeSunshineServer.Reply(404, "{\"error\":\"no such call\"}");
        };
    }

    // ------------------------------------------------------------------ construction

    [Theory]
    [InlineData("http://localhost:47990/")]
    [InlineData("https://example.com:47990/")]
    [InlineData("https://127.0.0.1:47990/")]
    [InlineData("https://192.0.2.10:47990/")]
    [InlineData("https://localhost/")]
    [InlineData("https://localhost:443/")]
    public void Only_https_localhost_with_a_port_is_accepted(string uri)
    {
        Assert.Throws<ArgumentException>(() => new SunshineWebClient(new Uri(uri), () => null, () => null));
    }

    [Fact]
    public void Https_localhost_with_a_port_is_accepted()
    {
        using var client = new SunshineWebClient(new Uri("https://localhost:47990/"), () => null, () => null);
    }

    // ------------------------------------------------------------------ the certificate

    [Fact]
    public async Task The_look_with_no_password_sends_no_credentials_and_reads_a_401_as_a_server_that_wants_one()
    {
        Sunshine();
        var result = await Client.CheckWebAsync(CancellationToken.None);
        Assert.True(result.Ok);
        Assert.Equal(new WebState(AuthRequired: true, NoPasswordSet: false), result.Value);
        var request = Assert.Single(_server.Requests);
        Assert.Null(request.Header("authorization"));   // a password is stored, and still none is sent
        Assert.Equal("GET", request.Method);
        Assert.Equal("api/config", request.Path);
    }

    [Fact]
    public async Task A_redirect_to_welcome_means_no_web_password_yet_and_is_not_followed()
    {
        _server.Handler = _ => new FakeSunshineServer.Reply(302, "", "/welcome");
        var result = await Client.CheckWebAsync(CancellationToken.None);
        Assert.True(result.Ok);
        Assert.True(result.Value!.NoPasswordSet);
        Assert.Single(_server.Requests);   // /welcome was not asked for
    }

    [Fact]
    public async Task A_server_with_another_certificate_is_refused_before_any_request_leaves_with_the_password_in_it()
    {
        Sunshine();
        using var other = FakeSunshineServer.MakeCertificate();
        using var client = new SunshineWebClient(_server.BaseUri, () => other.RawData, () => Good, _log.Add);

        var verify = await client.VerifyAsync(Good, CancellationToken.None);
        Assert.Equal(ApiStatus.CertificateRefused, verify.Status);
        Assert.Equal(ApiStatus.CertificateRefused, (await client.GetConfigAsync(CancellationToken.None)).Status);
        Assert.Equal(ApiStatus.CertificateRefused, (await client.CheckWebAsync(CancellationToken.None)).Status);
        Assert.Equal(ApiStatus.CertificateRefused, (await client.SaveConfigAsync(new Dictionary<string, string> { ["a"] = "b" }, CancellationToken.None)).Status);
        Assert.Empty(_server.Requests);   // the server never read a byte of a request: no password, no body
    }

    [Fact]
    public async Task A_certificate_file_that_cannot_be_read_sends_nothing()
    {
        Sunshine();
        using var client = new SunshineWebClient(_server.BaseUri, () => null, () => Good, _log.Add);
        Assert.Equal(ApiStatus.CertificateRefused, (await client.VerifyAsync(Good, CancellationToken.None)).Status);
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task Nothing_listening_is_unreachable()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; }
        using var client = new SunshineWebClient(new Uri($"https://localhost:{port}/"), () => _server.CertificateDer, () => Good);
        Assert.Equal(ApiStatus.Unreachable, (await client.CheckWebAsync(CancellationToken.None)).Status);
    }

    // ------------------------------------------------------------------ authentication

    [Fact]
    public async Task Verify_uses_basic_authentication_and_returns_the_version()
    {
        Sunshine(r => r.Path == "api/config" ? new FakeSunshineServer.Reply(200, "{\"status\":true,\"platform\":\"windows\",\"version\":\"2026.914.0\",\"encoder\":\"\"}") : null);
        var result = await Client.VerifyAsync(Good, CancellationToken.None);
        Assert.True(result.Ok);
        Assert.Equal("2026.914.0", result.Value);
        Assert.Equal(BasicOf(Good), Assert.Single(_server.Requests).Header("authorization"));
    }

    [Fact]
    public async Task A_wrong_password_is_unauthorized_and_nothing_is_stored_by_the_client()
    {
        Sunshine();
        var result = await Client.VerifyAsync(new Credentials("example-user", "wrong"), CancellationToken.None);
        Assert.Equal(ApiStatus.Unauthorized, result.Status);
        Assert.False(result.Ok);
    }

    [Fact]
    public async Task A_401_is_unauthorized_for_every_call()
    {
        _stored = new Credentials("example-user", "stale");
        Sunshine();
        Assert.Equal(ApiStatus.Unauthorized, (await Client.GetConfigAsync(CancellationToken.None)).Status);
        Assert.Equal(ApiStatus.Unauthorized, (await Client.ListDevicesAsync(CancellationToken.None)).Status);
        Assert.Equal(ApiStatus.Unauthorized, (await Client.UnpairAllAsync(CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Without_stored_credentials_a_call_sends_nothing()
    {
        _stored = null;
        Sunshine();
        var result = await Client.GetConfigAsync(CancellationToken.None);
        Assert.Equal(ApiStatus.NoCredentials, result.Status);
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task The_password_and_the_user_name_are_never_in_the_log_lines()
    {
        Sunshine(r => new FakeSunshineServer.Reply(200, "{\"status\":true}"));
        await Client.GetConfigAsync(CancellationToken.None);
        await Client.VerifyAsync(Good, CancellationToken.None);
        Assert.NotEmpty(_log);
        foreach (var line in _log)
        {
            Assert.DoesNotContain(Good.Password, line);
            Assert.DoesNotContain(Good.User, line);
            Assert.DoesNotContain("Basic", line);
        }
    }

    // ------------------------------------------------------------------ CSRF

    [Fact]
    public async Task A_request_carries_no_origin_or_referer_so_sunshine_skips_the_csrf_check()
    {
        Sunshine(r => new FakeSunshineServer.Reply(200, "{\"status\":true}"));
        await Client.UnpairAllAsync(CancellationToken.None);
        var request = Assert.Single(_server.Requests);
        Assert.Null(request.Header("origin"));
        Assert.Null(request.Header("referer"));
        Assert.Null(request.Header("cookie"));
    }

    [Fact]
    public async Task A_sunshine_that_wants_a_token_gets_one_fetched_once_and_the_call_is_repeated_with_it()
    {
        Sunshine(r =>
        {
            if (r.Path == "api/csrf-token") return new FakeSunshineServer.Reply(200, "{\"csrf_token\":\"token-1\"}");
            if (r.Header("x-csrf-token") != "token-1") return new FakeSunshineServer.Reply(403, "{\"status\":false,\"error\":\"CSRF validation failed\"}");
            return new FakeSunshineServer.Reply(200, "{\"status\":true}");
        });
        var result = await Client.UnpairAllAsync(CancellationToken.None);
        Assert.True(result.Ok);
        Assert.Equal(new[] { "api/clients/unpair-all", "api/csrf-token", "api/clients/unpair-all" }, _server.Requests.Select(r => r.Path));
        Assert.Equal("token-1", _server.Requests[2].Header("x-csrf-token"));
        Assert.Equal(BasicOf(Good), _server.Requests[1].Header("authorization"));   // the token call is authenticated too
    }

    [Fact]
    public async Task A_csrf_refusal_that_a_token_does_not_cure_is_reported_not_retried_for_ever()
    {
        Sunshine(r => r.Path == "api/csrf-token" ? new FakeSunshineServer.Reply(200, "{\"csrf_token\":\"t\"}") : new FakeSunshineServer.Reply(403, "{\"error\":\"CSRF validation failed\"}"));
        var result = await Client.UnpairAllAsync(CancellationToken.None);
        Assert.Equal(ApiStatus.Rejected, result.Status);
        Assert.Equal(3, _server.Requests.Count);
    }

    // ------------------------------------------------------------------ configuration

    [Fact]
    public async Task The_configuration_round_trip_keeps_every_key_including_ones_this_module_does_not_know()
    {
        var stored = new JsonObject
        {
            ["status"] = true, ["platform"] = "windows", ["version"] = "2026.914.0",
            ["sunshine_name"] = "EXAMPLE-PC", ["encoder"] = "", ["future_flag"] = true, ["future_number"] = 5, ["future_list"] = new JsonArray("a", "b"),
        };
        JsonNode? posted = null;
        Sunshine(r =>
        {
            if (r.Method == "GET" && r.Path == "api/config") return new FakeSunshineServer.Reply(200, stored.ToJsonString());
            if (r.Method == "POST" && r.Path == "api/config") { posted = r.Json; return new FakeSunshineServer.Reply(200, "{\"status\":true}"); }
            return null;
        });

        var read = await Client.GetConfigAsync(CancellationToken.None);
        Assert.True(read.Ok);
        Assert.Equal("2026.914.0", read.Value!.Version);
        Assert.Equal("windows", read.Value.Platform);
        Assert.DoesNotContain("status", read.Value.Values.Keys);
        Assert.DoesNotContain("version", read.Value.Values.Keys);
        Assert.DoesNotContain("platform", read.Value.Values.Keys);
        Assert.Equal("true", read.Value.Values["future_flag"]);

        var merged = ConfigEdit.Merge(read.Value.Values, new[] { new SettingChange(CuratedSettings.Find("encoder"), "", "nvenc") });
        Assert.True((await Client.SaveConfigAsync(merged, CancellationToken.None)).Ok);

        var body = Assert.IsType<JsonObject>(posted);
        Assert.Equal("nvenc", body["encoder"]!.GetValue<string>());
        Assert.Equal("EXAMPLE-PC", body["sunshine_name"]!.GetValue<string>());
        Assert.NotNull(body["future_flag"]);
        Assert.NotNull(body["future_number"]);
        Assert.NotNull(body["future_list"]);
        Assert.False(body.ContainsKey("status"));
        Assert.False(body.ContainsKey("version"));
        Assert.False(body.ContainsKey("platform"));
        Assert.Equal(merged.Count, body.Count);
    }

    [Fact]
    public async Task A_restart_that_gets_no_answer_is_still_a_restart()
    {
        _server.Handler = _ => FakeSunshineServer.Reply.Drop;
        var result = await Client.RestartAsync(CancellationToken.None);
        Assert.True(result.Ok);
        Assert.Equal("api/restart", Assert.Single(_server.Requests).Path);
    }

    [Fact]
    public async Task A_server_error_is_failed_and_a_client_error_is_rejected_with_its_reason_only()
    {
        Sunshine(r => r.Path == "api/clients/list" ? new FakeSunshineServer.Reply(500, "{\"error\":\"boom\"}") : new FakeSunshineServer.Reply(400, "{\"status\":false,\"error\":\"Invalid PIN format\"}"));
        var failed = await Client.ListDevicesAsync(CancellationToken.None);
        Assert.Equal(ApiStatus.Failed, failed.Status);
        var rejected = await Client.PairAsync("id", "12", "example-phone", CancellationToken.None);
        Assert.Equal(ApiStatus.Rejected, rejected.Status);
        Assert.Equal("Invalid PIN format", rejected.Message);
    }

    // ------------------------------------------------------------------ devices and pairing

    [Fact]
    public async Task Devices_are_listed_enabled_changed_and_unpaired()
    {
        Sunshine(r => r.Path switch
        {
            "api/clients/list" => new FakeSunshineServer.Reply(200, "{\"status\":true,\"named_certs\":[{\"name\":\"example-phone\",\"uuid\":\"u1\",\"enabled\":true},{\"name\":\"example-tv\",\"uuid\":\"u2\",\"enabled\":false}]}"),
            "api/clients/update" or "api/clients/unpair" or "api/clients/unpair-all" => new FakeSunshineServer.Reply(200, "{\"status\":true}"),
            _ => null,
        });
        var list = await Client.ListDevicesAsync(CancellationToken.None);
        Assert.Equal(new[] { new PairedDevice("u1", "example-phone", true), new PairedDevice("u2", "example-tv", false) }, list.Value!);

        Assert.True((await Client.SetDeviceEnabledAsync("u2", true, CancellationToken.None)).Ok);
        var update = _server.Requests.Last().Json!;
        Assert.Equal("u2", update["uuid"]!.GetValue<string>());
        Assert.True(update["enabled"]!.GetValue<bool>());

        Assert.True((await Client.UnpairAsync("u1", CancellationToken.None)).Ok);
        Assert.Equal("u1", _server.Requests.Last().Json!["uuid"]!.GetValue<string>());
        Assert.Equal("api/clients/unpair", _server.Requests.Last().Path);

        Assert.True((await Client.UnpairAllAsync(CancellationToken.None)).Ok);
        Assert.Equal("api/clients/unpair-all", _server.Requests.Last().Path);
    }

    [Fact]
    public async Task Pairing_lists_the_waiting_devices_and_posts_the_pin_with_the_id_and_the_name()
    {
        Sunshine(r => r.Method == "GET" && r.Path == "api/pin"
            ? new FakeSunshineServer.Reply(200, "{\"status\":true,\"pairings\":[{\"id\":\"p1\",\"name\":\"example-phone\",\"address\":\"192.0.2.9\"}]}")
            : r.Method == "POST" && r.Path == "api/pin" ? new FakeSunshineServer.Reply(200, "{\"status\":true}") : null);
        var waiting = await Client.PendingPairingsAsync(CancellationToken.None);
        Assert.Equal(new PendingPairing("p1", "example-phone", "192.0.2.9"), Assert.Single(waiting.Value!));

        Assert.True((await Client.PairAsync("p1", "1234", "My phone", CancellationToken.None)).Ok);
        var body = _server.Requests.Last().Json!;
        Assert.Equal("p1", body["pairing_id"]!.GetValue<string>());
        Assert.Equal("1234", body["pin"]!.GetValue<string>());
        Assert.Equal("My phone", body["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_pin_that_sunshine_turns_down_is_a_rejection_with_the_status_false_reason()
    {
        Sunshine(r => new FakeSunshineServer.Reply(200, "{\"status\":false}"));
        var result = await Client.PairAsync("p1", "0000", "x", CancellationToken.None);
        Assert.Equal(ApiStatus.Rejected, result.Status);
        Assert.Equal("status false", result.Message);
    }

    // ------------------------------------------------------------------ apps

    [Fact]
    public async Task Apps_keep_their_unknown_keys_and_save_and_delete_by_index_and_the_running_app_can_be_closed()
    {
        Sunshine(r => r.Method switch
        {
            "GET" when r.Path == "api/apps" => new FakeSunshineServer.Reply(200, "{\"apps\":[{\"name\":\"Desktop\",\"future\":1},{\"name\":\"Game\",\"cmd\":\"game.exe\"}],\"env\":{}}"),
            "POST" when r.Path is "api/apps" or "api/apps/close" => new FakeSunshineServer.Reply(200, "{\"status\":true}"),
            "DELETE" when r.Path.StartsWith("api/apps/", StringComparison.Ordinal) => new FakeSunshineServer.Reply(200, "{\"status\":true}"),
            _ => null,
        });
        var apps = (await Client.ListAppsAsync(CancellationToken.None)).Value!;
        Assert.Equal(new[] { 0, 1 }, apps.Select(a => a.Index));
        Assert.Equal("Game", apps[1].Name);
        Assert.Equal(1, apps[0].Json["future"]!.GetValue<int>());

        var edited = (JsonObject)apps[1].Json.DeepClone();
        edited["cmd"] = "other.exe";
        Assert.True((await Client.SaveAppAsync(1, edited, CancellationToken.None)).Ok);
        var saved = _server.Requests.Last().Json!;
        Assert.Equal(1, saved["index"]!.GetValue<int>());
        Assert.Equal("other.exe", saved["cmd"]!.GetValue<string>());

        Assert.True((await Client.DeleteAppAsync(0, CancellationToken.None)).Ok);
        Assert.Equal("DELETE", _server.Requests.Last().Method);
        Assert.Equal("api/apps/0", _server.Requests.Last().Path);

        Assert.True((await Client.CloseAppAsync(CancellationToken.None)).Ok);
        Assert.Equal("api/apps/close", _server.Requests.Last().Path);
    }

    [Fact]
    public async Task Every_call_goes_to_the_one_server_and_only_to_paths_under_api()
    {
        Sunshine(r => new FakeSunshineServer.Reply(200, "{\"status\":true,\"named_certs\":[],\"pairings\":[],\"apps\":[]}"));
        var ct = CancellationToken.None;
        await Client.GetConfigAsync(ct);
        await Client.ListDevicesAsync(ct);
        await Client.PendingPairingsAsync(ct);
        await Client.ListAppsAsync(ct);
        await Client.CloseAppAsync(ct);
        await Client.UnpairAllAsync(ct);
        Assert.All(_server.Requests, r => Assert.StartsWith("api/", r.Path));
        Assert.DoesNotContain(_server.Requests, r => r.Path.Contains("serverinfo", StringComparison.OrdinalIgnoreCase));
    }
}
