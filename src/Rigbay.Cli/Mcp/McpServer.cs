using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rigbay.Core.Agent;

namespace Rigbay.Cli.Mcp;

/// <summary>What <c>rigbay mcp</c> was started with.</summary>
/// <param name="Pipe">The instance pipe of the running Rigbay (with the test suffix, if any).</param>
/// <param name="Suffix">The test pipe suffix, or null for the owner's Rigbay.</param>
/// <param name="DefaultWait">Seconds a change waits for the owner when the call gives no <c>wait</c>.</param>
internal sealed record McpOptions(string Pipe, string? Suffix, int DefaultWait = McpTools.DefaultWaitSeconds);

/// <summary>A JSON-RPC error raised while handling a request.</summary>
internal sealed class McpError(int code, string message, JsonNode? data = null) : Exception(message)
{
    public int Code { get; } = code;
    public JsonNode? Payload { get; } = data;
}

/// <summary>
/// <c>rigbay mcp</c> (AG2, docs/AGENT.md "MCP"): an MCP server on stdio. JSON-RPC 2.0, one message per line each way; nothing but protocol
/// messages on stdout, diagnostics on stderr. Each tool call becomes one protocol v2 request on Rigbay's instance pipe, so the approval
/// model is AG1's: reads answer at once, every change waits for the owner's Approve in the Rigbay window.
/// <para>
/// Both eras of MCP are served ("dual-era"): the current revision 2026-07-28 (no handshake; every request carries its version and the
/// client's capabilities in <c>_meta</c>; <c>server/discover</c>) and the earlier revisions that open with <c>initialize</c> (2025-11-25 back
/// to 2024-11-05). Requests run concurrently (a change that waits for the owner does not hold up reads); <c>notifications/cancelled</c>
/// stops waiting for one; closing stdin ends the server once the calls in flight have answered.
/// </para>
/// </summary>
internal sealed class McpServer
{
    public static readonly string[] ModernVersions = { "2026-07-28" };
    public static readonly string[] LegacyVersions = { "2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05" };
    public static IReadOnlyList<string> SupportedVersions { get; } = ModernVersions.Concat(LegacyVersions).ToArray();

    public const string MetaVersion = "io.modelcontextprotocol/protocolVersion";
    public const string MetaCapabilities = "io.modelcontextprotocol/clientCapabilities";
    public const string MetaServerInfo = "io.modelcontextprotocol/serverInfo";

    /// <summary>Longest message accepted, in bytes. A longer line is answered with an error and skipped.</summary>
    public const int MaxLineBytes = 4 * 1024 * 1024;

    /// <summary>How long clients may cache <c>tools/list</c> and <c>server/discover</c> (the list only changes with a new rigbay.exe).</summary>
    public const int CacheMilliseconds = 3_600_000;

    public const int ParseError = -32700, InvalidRequest = -32600, MethodNotFound = -32601, InvalidParams = -32602, InternalError = -32603;
    public const int UnsupportedVersion = -32022;

    public const string Instructions =
        "Rigbay is the Windows app on this PC that runs hardware and system modules (fans, power limits, monitoring and more). These tools " +
        "read it and ask it for changes. Start with `status` and `describe`: module ids, verbs and page row ids for the other tools come from " +
        "describe and page_get. Reads answer at once. Every change waits until the owner presses Approve in the Rigbay window, every time; " +
        "when no answer comes within `wait` seconds the result is pending with a request id: call `wait` with it. A no is the error denied: " +
        "do not repeat the identical request. No password, token or key is ever returned. Do not drive the Rigbay window with UI Automation, " +
        "clicks or screenshots: these tools do what the window does. When a tool answers not_running, call app_start.";

    readonly Stream _input;
    readonly Stream _output;
    readonly TextWriter _log;
    readonly McpOptions _options;
    readonly SemaphoreSlim _write = new(1, 1);
    readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlight = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<Task, byte> _running = new();
    volatile string? _negotiated;
    long _next;

    public McpServer(Stream input, Stream output, TextWriter log, McpOptions options)
    {
        _input = input;
        _output = output;
        _log = log;
        _options = options;
    }

    public static JsonObject ServerInfo { get; } = new()
    {
        ["name"] = "rigbay",
        ["title"] = "Rigbay",
        ["version"] = Version(),
    };

    static string Version()
    {
        var v = typeof(McpServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        return v.Split('+')[0];
    }

    /// <summary>Serves stdin and stdout of this process. Anything written to <see cref="Console.Out"/> by mistake goes to stderr.</summary>
    public static async Task<int> RunStdioAsync(McpOptions options, CancellationToken cancellationToken)
    {
        var stdout = Console.OpenStandardOutput();
        Console.SetOut(Console.Error);
        var server = new McpServer(Console.OpenStandardInput(), stdout, Console.Error, options);
        Console.Error.WriteLine($"rigbay mcp {ServerInfo["version"]}: MCP on stdio, Rigbay pipe {options.Pipe}");
        return await server.RunAsync(cancellationToken);
    }

    /// <summary>Reads messages until the input ends, then waits for the calls in flight. Returns the exit code (0).</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var (line, tooLong) in ReadLinesAsync(cancellationToken))
            {
                if (tooLong)
                {
                    await SendAsync(ErrorResponse(null, InvalidRequest, $"The message is longer than {MaxLineBytes} bytes; it was skipped."));
                    continue;
                }
                Track(HandleLineAsync(line!, cancellationToken));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException ex) { _log.WriteLine("rigbay mcp: input closed: " + ex.Message); }
        await Task.WhenAll(_running.Keys.ToArray());
        return 0;
    }

    void Track(Task task)
    {
        if (task.IsCompleted) return;
        _running[task] = 0;
        _ = task.ContinueWith(t => _running.TryRemove(t, out _), TaskScheduler.Default);
    }

    /// <summary>Lines of the input as UTF-8 text (a BOM and a trailing CR removed); a line over <see cref="MaxLineBytes"/> comes as <c>tooLong</c>.</summary>
    async IAsyncEnumerable<(string? Line, bool TooLong)> ReadLinesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        var line = new MemoryStream();
        bool tooLong = false;
        while (true)
        {
            int n = await _input.ReadAsync(buffer, cancellationToken);
            if (n == 0) break;
            int start = 0;
            for (int i = 0; i < n; i++)
            {
                if (buffer[i] != (byte)'\n') continue;
                if (!tooLong && line.Length + (i - start) > MaxLineBytes) tooLong = true;
                if (!tooLong) line.Write(buffer, start, i - start);
                yield return tooLong ? (null, true) : (Decode(line), false);
                line.SetLength(0);
                tooLong = false;
                start = i + 1;
            }
            if (tooLong) continue;
            line.Write(buffer, start, n - start);
            if (line.Length > MaxLineBytes) { tooLong = true; line.SetLength(0); }
        }
        if (tooLong) yield return (null, true);
        else if (line.Length > 0) yield return (Decode(line), false);
    }

    static string Decode(MemoryStream line)
    {
        var text = Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
        return text.TrimStart((char)0xFEFF).TrimEnd('\r');
    }

    async Task HandleLineAsync(string text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch (JsonException ex)
        {
            await SendAsync(ErrorResponse(null, ParseError, "Parse error: " + ex.Message));
            return;
        }
        if (node is JsonArray batch)
        {
            // JSON-RPC batches (MCP 2025-03-26 only, later removed): answered as one array
            if (batch.Count == 0) { await SendAsync(ErrorResponse(null, InvalidRequest, "An empty batch is not a request.")); return; }
            var replies = await Task.WhenAll(batch.Select(m => HandleMessageAsync(m, cancellationToken)));
            var list = replies.Where(r => r is not null).Select(r => (JsonNode)r!).ToArray();
            if (list.Length > 0) await SendAsync(new JsonArray(list));
            return;
        }
        var reply = await HandleMessageAsync(node, cancellationToken);
        if (reply is not null) await SendAsync(reply);
    }

    /// <summary>One message: a request gets its response, a notification and a client's response get none (null).</summary>
    async Task<JsonObject?> HandleMessageAsync(JsonNode? node, CancellationToken cancellationToken)
    {
        if (node is not JsonObject message) return ErrorResponse(null, InvalidRequest, "A message must be a JSON object.");
        bool hasId = message.TryGetPropertyValue("id", out var idNode);
        string? method = message["method"] is JsonValue mv && mv.TryGetValue<string>(out var ms) ? ms : null;
        if (method is null)
        {
            if (message.ContainsKey("result") || message.ContainsKey("error")) return null;   // a response to us: this server sends no requests
            return ErrorResponse(ValidId(idNode), InvalidRequest, "A request needs a method.");
        }
        if (!(message["jsonrpc"] is JsonValue jv && jv.TryGetValue<string>(out var j) && j == "2.0"))
            return hasId ? ErrorResponse(ValidId(idNode), InvalidRequest, "jsonrpc must be \"2.0\".") : null;
        if (!hasId)
        {
            Notification(method, message["params"]);
            return null;
        }
        if (ValidId(idNode) is not { } id) return ErrorResponse(null, InvalidRequest, "id must be a string or a number.");

        var key = id.ToJsonString();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!_inFlight.TryAdd(key, cancel)) return ErrorResponse(id, InvalidRequest, $"Request {key} is still running; ids must not be reused while a request runs.");
        try
        {
            var result = await DispatchAsync(method, message["params"], cancel.Token);
            if (cancel.IsCancellationRequested) return null;   // cancelled by the client: no response
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return null; }
        catch (McpError e) { return ErrorResponse(id, e.Code, e.Message, e.Payload); }
        catch (Exception ex)
        {
            _log.WriteLine($"rigbay mcp: {method} failed: {ex}");
            return ErrorResponse(id, InternalError, $"Internal error in rigbay mcp ({ex.GetType().Name}).");
        }
        finally { _inFlight.TryRemove(key, out _); }
    }

    static JsonNode? ValidId(JsonNode? id) =>
        id is JsonValue v && (v.GetValueKind() is JsonValueKind.String or JsonValueKind.Number) ? id : null;

    void Notification(string method, JsonNode? parameters)
    {
        if (method == "notifications/cancelled" && ValidId(parameters?["requestId"]) is { } requestId
            && _inFlight.TryGetValue(requestId.ToJsonString(), out var cancel))
        {
            try { cancel.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        // notifications/initialized and any other notification: nothing to do
    }

    async Task<JsonObject> DispatchAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        if (parameters is not null and not JsonObject) throw new McpError(InvalidParams, "params must be an object.");
        var p = parameters as JsonObject;

        if (method == "initialize") return Initialize(p);

        // the era of this request: modern when its _meta names a protocol version, else the one initialize agreed (legacy)
        var meta = p?["_meta"] as JsonObject;
        string? version = meta?[MetaVersion] is JsonValue vv && vv.TryGetValue<string>(out var vs) ? vs : null;
        bool modern = false;
        if (version is not null)
        {
            if (!SupportedVersions.Contains(version))
                throw new McpError(UnsupportedVersion, "Unsupported protocol version",
                    new JsonObject { ["supported"] = new JsonArray(SupportedVersions.Select(s => (JsonNode)s).ToArray()), ["requested"] = version });
            modern = ModernVersions.Contains(version);
            if (modern && meta![MetaCapabilities] is not JsonObject)
                throw new McpError(InvalidParams, $"_meta[\"{MetaCapabilities}\"] is required with protocol version {version}.");
        }
        var era = version ?? _negotiated ?? LegacyVersions[0];
        bool structured = modern || string.CompareOrdinal(era, "2025-06-18") >= 0;

        JsonObject result;
        switch (method)
        {
            case "server/discover":
                result = new JsonObject
                {
                    ["supportedVersions"] = new JsonArray(SupportedVersions.Select(s => (JsonNode)s).ToArray()),
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["instructions"] = Instructions,
                    ["ttlMs"] = CacheMilliseconds,
                    ["cacheScope"] = "private",
                };
                modern = true;
                break;
            case "ping":
                result = new JsonObject();
                break;
            case "tools/list":
                result = new JsonObject { ["tools"] = McpTools.List() };
                if (modern) { result["ttlMs"] = CacheMilliseconds; result["cacheScope"] = "private"; }
                break;
            case "tools/call":
            {
                var name = p?["name"] is JsonValue nv && nv.TryGetValue<string>(out var ns) ? ns : throw new McpError(InvalidParams, "params.name (the tool) is required.");
                var op = McpTools.Find(name) ?? throw new McpError(InvalidParams, $"Unknown tool: {name}");
                var arguments = p!["arguments"] switch
                {
                    null => new JsonObject(),
                    JsonObject a => (JsonObject)a.DeepClone(),
                    _ => throw new McpError(InvalidParams, "params.arguments must be an object."),
                };
                result = await CallToolAsync(op, arguments, structured, cancellationToken);
                break;
            }
            default:
                throw new McpError(MethodNotFound, $"Method not found: {method}");
        }
        if (modern)
        {
            result["resultType"] = "complete";
            result["_meta"] = new JsonObject { [MetaServerInfo] = ServerInfo.DeepClone() };
        }
        return result;
    }

    JsonObject Initialize(JsonObject? p)
    {
        var requested = p?["protocolVersion"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        var chosen = requested is not null && LegacyVersions.Contains(requested) ? requested : LegacyVersions[0];
        _negotiated = chosen;
        return new JsonObject
        {
            ["protocolVersion"] = chosen,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = ServerInfo.DeepClone(),
            ["instructions"] = Instructions,
        };
    }

    /// <summary>One tool call: one v2 request on the pipe (or <c>app start</c>, which rigbay.exe runs itself).</summary>
    async Task<JsonObject> CallToolAsync(OpInfo op, JsonObject arguments, bool structured, CancellationToken cancellationToken)
    {
        int? wait = null;
        if (McpTools.TakesWait(op))
        {
            if (arguments.TryGetPropertyValue(McpTools.WaitArgument, out var w))
            {
                arguments.Remove(McpTools.WaitArgument);
                if (w is not null)
                {
                    if (!(w is JsonValue wv && wv.TryGetValue<double>(out var seconds) && seconds >= 0 && seconds <= AgentWire.MaxWaitSeconds))
                        return McpTools.Failure(AgentErrors.BadArgs, $"wait must be seconds from 0 to {AgentWire.MaxWaitSeconds}.", null, structured);
                    wait = (int)Math.Ceiling(seconds);
                }
            }
            wait ??= _options.DefaultWait;
        }

        if (op.Name == "app.start")
        {
            string? appArgs = null;
            if (arguments["app_args"] is { } a)
            {
                if (!(a is JsonValue av && av.TryGetValue<string>(out var text))) return McpTools.Failure(AgentErrors.BadArgs, "app_args must be a text.", null, structured);
                appArgs = text;
            }
            var output = new StringWriter();
            var error = new StringWriter();
            await Launcher.StartAsync(_options.Pipe, _options.Suffix, appArgs, json: true, output, error, cancellationToken);
            var started = output.ToString().Trim();
            return McpTools.Result(started.Length > 0 ? started : CliRun.LocalError(AgentErrors.Failed, error.ToString().Trim()), structured);
        }

        var request = new JsonObject
        {
            ["v"] = AgentWire.Version,
            ["id"] = "mcp-" + Interlocked.Increment(ref _next),
            ["op"] = op.Name,
            ["args"] = arguments,
        };
        if (wait is { } seconds2) request["wait"] = seconds2;
        var timeout = TimeSpan.FromSeconds((wait ?? AgentWire.DefaultWaitSeconds) + 30);
        var reply = await PipeClient.ExchangeAsync(_options.Pipe, request.ToJsonString(), timeout, cancellationToken)
            ?? CliRun.LocalError(AgentErrors.NotRunning, $"Rigbay is not running (nobody answers on the pipe {_options.Pipe}). Call the app_start tool to start it.");
        return McpTools.Result(reply, structured);
    }

    static JsonObject ErrorResponse(JsonNode? id, int code, string message, JsonNode? data = null)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (data is not null) error["data"] = data.DeepClone();
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = error };
    }

    /// <summary>One message, one line, UTF-8, no line breaks inside (the serializer escapes them).</summary>
    async Task SendAsync(JsonNode message)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString(CliRun.Compact) + "\n");
        await _write.WaitAsync();
        try
        {
            await _output.WriteAsync(bytes);
            await _output.FlushAsync();
        }
        catch (IOException ex) { _log.WriteLine("rigbay mcp: output closed: " + ex.Message); }
        finally { _write.Release(); }
    }
}
