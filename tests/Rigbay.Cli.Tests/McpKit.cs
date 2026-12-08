using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Rigbay.Cli;
using Rigbay.Cli.Mcp;

namespace Rigbay.Cli.Tests;

/// <summary>stdin of the server under test: the test pushes bytes, <see cref="Complete"/> is end of file.</summary>
sealed class InputQueue : Stream
{
    readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();
    byte[]? _current;
    int _position;

    public void Push(string text) => _chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(text));
    public void Push(byte[] bytes) => _chunks.Writer.TryWrite(bytes);
    public void Complete() => _chunks.Writer.TryComplete();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_current is null || _position >= _current.Length)
        {
            if (!await _chunks.Reader.WaitToReadAsync(cancellationToken)) return 0;
            if (!_chunks.Reader.TryRead(out _current)) continue;
            _position = 0;
        }
        int n = Math.Min(buffer.Length, _current.Length - _position);
        _current.AsMemory(_position, n).CopyTo(buffer);
        _position += n;
        return n;
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>stdout of the server under test: every byte is kept; each complete line is also handed to the test.</summary>
sealed class OutputLines : Stream
{
    readonly MemoryStream _partial = new();
    readonly List<byte> _all = new();

    public Channel<string> Lines { get; } = Channel.CreateUnbounded<string>();
    public string Everything { get { lock (_all) return Encoding.UTF8.GetString(_all.ToArray()); } }

    public override void Write(byte[] buffer, int offset, int count)
    {
        lock (_all)
        {
            for (int i = offset; i < offset + count; i++)
            {
                _all.Add(buffer[i]);
                if (buffer[i] == (byte)'\n')
                {
                    Lines.Writer.TryWrite(Encoding.UTF8.GetString(_partial.GetBuffer(), 0, (int)_partial.Length));
                    _partial.SetLength(0);
                }
                else _partial.WriteByte(buffer[i]);
            }
        }
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Write(buffer.ToArray(), 0, buffer.Length);
        return ValueTask.CompletedTask;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Write(buffer, offset, count);
        return Task.CompletedTask;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>An <see cref="McpServer"/> on in-memory stdin and stdout, pointed at a test pipe suffix.</summary>
sealed class McpSession : IAsyncDisposable
{
    public const string Modern = "2026-07-28";

    readonly Task<int> _run;
    readonly List<JsonObject> _early = new();
    int _nextId = 1000;

    public McpSession(string suffix, int defaultWait = McpTools.DefaultWaitSeconds)
    {
        var server = new McpServer(Input, Output, TextWriter.Synchronized(Log), new McpOptions(PipeClient.NameFor(suffix), suffix, defaultWait));
        _run = Task.Run(() => server.RunAsync(CancellationToken.None));
    }

    public InputQueue Input { get; } = new();
    public OutputLines Output { get; } = new();
    public StringWriter Log { get; } = new();

    public void SendRaw(string line) => Input.Push(line + "\n");
    public void Send(JsonObject message) => SendRaw(message.ToJsonString());

    /// <summary>The meta of a 2026-07-28 request.</summary>
    public static JsonObject Meta(string version = Modern) => new()
    {
        ["io.modelcontextprotocol/protocolVersion"] = version,
        ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject(),
        ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" },
    };

    public static JsonObject Message(string method, JsonObject? parameters = null, JsonNode? id = null)
    {
        var m = new JsonObject { ["jsonrpc"] = "2.0" };
        if (id is not null) m["id"] = id;
        m["method"] = method;
        if (parameters is not null) m["params"] = parameters;
        return m;
    }

    /// <summary>Sends a request and returns its response (other messages that arrive first are kept for <see cref="Response"/>).</summary>
    public async Task<JsonObject> Request(string method, JsonObject? parameters = null, bool modern = true, int timeoutSeconds = 20)
    {
        var id = Interlocked.Increment(ref _nextId);
        parameters ??= new JsonObject();
        if (modern && parameters["_meta"] is null) parameters["_meta"] = Meta();
        Send(Message(method, parameters, id));
        return await Response(id, timeoutSeconds);
    }

    public Task<JsonObject> Call(string tool, JsonObject? arguments = null, bool modern = true, int timeoutSeconds = 20) =>
        Request("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments ?? new JsonObject() }, modern, timeoutSeconds);

    /// <summary>The response with this id.</summary>
    public async Task<JsonObject> Response(JsonNode id, int timeoutSeconds = 20)
    {
        var key = id.ToJsonString();
        lock (_early)
        {
            var found = _early.FirstOrDefault(m => m["id"]?.ToJsonString() == key);
            if (found is not null) { _early.Remove(found); return found; }
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        while (true)
        {
            var line = await Output.Lines.Reader.ReadAsync(timeout.Token);
            var message = JsonNode.Parse(line)!.AsObject();
            if (message["id"]?.ToJsonString() == key) return message;
            lock (_early) _early.Add(message);
        }
    }

    /// <summary>The next line the server writes, whatever it is.</summary>
    public async Task<JsonNode> Next(int timeoutSeconds = 20)
    {
        lock (_early)
            if (_early.Count > 0) { var first = _early[0]; _early.RemoveAt(0); return first; }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        return JsonNode.Parse(await Output.Lines.Reader.ReadAsync(timeout.Token))!;
    }

    /// <summary>True when no line arrives within the time.</summary>
    public async Task<bool> Quiet(int milliseconds)
    {
        lock (_early) if (_early.Count > 0) return false;
        using var timeout = new CancellationTokenSource(milliseconds);
        try { await Output.Lines.Reader.WaitToReadAsync(timeout.Token); return false; }
        catch (OperationCanceledException) { return true; }
    }

    /// <summary>Closes stdin and returns the exit code once the server ended.</summary>
    public async Task<int> Close(int timeoutSeconds = 30)
    {
        Input.Complete();
        return await _run.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds));
    }

    public async ValueTask DisposeAsync()
    {
        Input.Complete();
        try { await _run.WaitAsync(TimeSpan.FromSeconds(30)); } catch (Exception) { }
    }
}
