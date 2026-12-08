using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rigbay.Abstractions;

namespace Rigbay.Core.Agent;

/// <summary>Limits and clocks of the agent service; tests shorten them.</summary>
public sealed class AgentServiceOptions
{
    /// <summary>The clock of the denial memory and of how long results are kept.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>A "no" to the identical request is answered at once for this long.</summary>
    public TimeSpan DenialMemory { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>A finished request's reply is kept this long for <c>wait</c>.</summary>
    public TimeSpan ResultKeep { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>A dialog nobody answers is closed (as no) after this long (real time).</summary>
    public TimeSpan PendingLimit { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>How long the UI thread may take to start a piece of work before the reply is <c>unavailable</c>.</summary>
    public TimeSpan UiTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// The agent layer (AG1, docs/plan/AG-DESIGN.md): takes a request, checks it, answers reads at once, and for a write asks the owner ONE question in the
/// window, runs the approved actions in order with the same Core code the window uses, keeps the result for <c>wait</c>, and writes one audit line.
/// Nothing is remembered as approved. Independent of WinUI: the window's parts come in through <see cref="IAgentPrompt"/>, the host's
/// <see cref="RigbayHost.UiDispatcher"/> and the ops the app registers.
/// </summary>
public sealed class AgentService : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Func<AgentContext, Task<AgentReply>>> _handlers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingRequest> _finished = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _denials = new(StringComparer.Ordinal);
    private readonly ILog _audit;
    private PendingRequest? _current;
    private bool _disposed;

    public AgentService(RigbayHost host, IAgentPrompt prompt, AgentServiceOptions? options = null)
    {
        Host = host;
        Prompt = prompt;
        Options = options ?? new AgentServiceOptions();
        _audit = host.Log.ForSource("agent");
        CoreOps.Register(this);
    }

    public RigbayHost Host { get; }
    public IAgentPrompt Prompt { get; }
    public AgentServiceOptions Options { get; }

    /// <summary>The kill switch ("Allow agents" in Settings). Null counts as allowed.</summary>
    public Func<bool>? AgentsAllowed { get; set; }

    /// <summary>Extra fields the app adds to <c>status</c> (restart needed, the module operation, the window).</summary>
    public Func<JsonObject>? StatusExtras { get; set; }

    /// <summary>The ops that have a handler.</summary>
    public IReadOnlyCollection<string> RegisteredOps { get { lock (_gate) return _handlers.Keys.ToArray(); } }

    /// <summary>Adds the handler of one op of <see cref="AgentCatalog"/>. An op that is not in the catalog is refused, so <c>describe</c> covers every op.</summary>
    public void Register(string op, Func<AgentContext, Task<AgentReply>> handler)
    {
        var info = AgentCatalog.Find(op) ?? throw new ArgumentException($"'{op}' is not in AgentCatalog: describe it there first", nameof(op));
        if (info.CliOnly) throw new ArgumentException($"'{op}' runs in rigbay.exe only", nameof(op));
        lock (_gate) _handlers[op] = handler;
    }

    /// <summary>The prompt the host should use: questions inside an approved agent action that match what the owner saw are answered yes; the rest go to <paramref name="inner"/>.</summary>
    public IApprovalPrompt WrapPrompt(IApprovalPrompt? inner) => new AgentAwarePrompt(inner, source => Host.Log.ForSource(source));

    // ---------------------------------------------------------------- lines

    /// <summary>One request line in, one reply line out (no line end). Never throws.</summary>
    public async Task<string> HandleLineAsync(string line, AgentCaller caller, CancellationToken cancellationToken)
    {
        string? id = null;
        AgentReply reply;
        try
        {
            var request = Parse(line, out id);
            reply = await HandleAsync(request, caller, cancellationToken).ConfigureAwait(false);
        }
        catch (AgentException ex) { reply = AgentReply.Error(ex.Code, ex.Message, ex.Payload); }
        catch (Exception ex)
        {
            _audit.Error("agent request failed inside Rigbay", ex);
            reply = AgentReply.Error(AgentErrors.Internal, "Rigbay failed while handling the request: " + ex.GetType().Name);
        }
        return Serialize(reply, id);
    }

    /// <summary>The reply as one line, cut to an error when it is larger than <see cref="AgentWire.MaxReplyBytes"/>.</summary>
    public static string Serialize(AgentReply reply, string? id)
    {
        var text = reply.ToJson(id).ToJsonString(JsonOut);
        if (Encoding.UTF8.GetByteCount(text) <= AgentWire.MaxReplyBytes) return text;
        return AgentReply.Error(AgentErrors.Failed, $"The reply is too large ({Encoding.UTF8.GetByteCount(text)} bytes, at most {AgentWire.MaxReplyBytes}); ask for less (filters, tail, one module).")
            .ToJson(id).ToJsonString(JsonOut);
    }

    internal static readonly JsonSerializerOptions JsonOut = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Parses one request line. Throws <see cref="AgentException"/> with <c>bad_request</c> for anything that is not a v2 request.</summary>
    public static AgentRequest Parse(string line, out string? id)
    {
        id = null;
        if (Encoding.UTF8.GetByteCount(line) > AgentWire.MaxRequestBytes) throw new AgentException(AgentErrors.BadRequest, $"The request is longer than {AgentWire.MaxRequestBytes} bytes.");
        JsonNode? node;
        try { node = JsonNode.Parse(line); }
        catch (JsonException ex) { throw new AgentException(AgentErrors.BadRequest, "The request is not valid JSON: " + ex.Message); }
        if (node is not JsonObject o) throw new AgentException(AgentErrors.BadRequest, "The request must be one JSON object.");
        if (o["id"] is JsonValue idValue) id = idValue.TryGetValue<string>(out var s) ? s : idValue.ToJsonString();
        if (o["v"] is not JsonValue v || !v.TryGetValue<int>(out var version) || version != AgentWire.Version)
            throw new AgentException(AgentErrors.BadRequest, $"\"v\" must be {AgentWire.Version}.");
        if (o["op"] is not JsonValue opValue || !opValue.TryGetValue<string>(out var op) || string.IsNullOrWhiteSpace(op))
            throw new AgentException(AgentErrors.BadRequest, "\"op\" must be a text such as \"status\".");
        JsonObject args;
        if (o["args"] is null) args = new JsonObject();
        else if (o["args"] is JsonObject a) args = (JsonObject)a.DeepClone();
        else throw new AgentException(AgentErrors.BadRequest, "\"args\" must be a JSON object.");
        int wait = AgentWire.DefaultWaitSeconds;
        if (o["wait"] is not null)
        {
            if (o["wait"] is not JsonValue w || !w.TryGetValue<double>(out var seconds) || double.IsNaN(seconds) || seconds < 0)
                throw new AgentException(AgentErrors.BadRequest, "\"wait\" must be a number of seconds from 0 to " + AgentWire.MaxWaitSeconds + ".");
            wait = (int)Math.Min(AgentWire.MaxWaitSeconds, Math.Ceiling(seconds));
        }
        return new AgentRequest(id, op, args, wait);
    }

    // ---------------------------------------------------------------- dispatch

    /// <summary>Handles one parsed request.</summary>
    public async Task<AgentReply> HandleAsync(AgentRequest request, AgentCaller caller, CancellationToken cancellationToken)
    {
        var info = AgentCatalog.Find(request.Op);
        if (info is null || info.CliOnly)
            return AgentReply.Error(AgentErrors.UnknownOp, info is null ? $"There is no op '{request.Op}'. describe lists every op." : $"'{request.Op}' runs in rigbay.exe only.");
        if (info.Name != "hello" && !(AgentsAllowed?.Invoke() ?? true))
        {
            if (info.Kind is OpKind.Write) WriteAudit(request.Op, request.Args, null, "", Array.Empty<string>(), caller, "disabled");
            return AgentReply.Error(AgentErrors.Disabled, "Agents are switched off in Rigbay (Settings > General > Allow agents). Only the owner can switch them on.");
        }
        Func<AgentContext, Task<AgentReply>>? handler;
        lock (_gate) _handlers.TryGetValue(info.Name, out handler);
        if (handler is null) return AgentReply.Error(AgentErrors.Unavailable, $"'{request.Op}' is not available in this Rigbay.");
        try
        {
            CheckArgs(info, request.Args);
            return await handler(new AgentContext(this, request, caller, info, cancellationToken)).ConfigureAwait(false);
        }
        catch (AgentException ex) { return AgentReply.Error(ex.Code, ex.Message, ex.Payload); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return AgentReply.Error(AgentErrors.Failed, "The request was cancelled."); }
        catch (Exception ex)
        {
            _audit.Error($"agent op '{request.Op}' failed inside Rigbay", ex);
            return AgentReply.Error(AgentErrors.Internal, $"Rigbay failed while handling '{request.Op}': {ex.GetType().Name}. The log has the details.");
        }
    }

    /// <summary>Required arguments present, types as the catalog says, no unknown names.</summary>
    private static void CheckArgs(OpInfo info, JsonObject args)
    {
        foreach (var (name, value) in args)
        {
            var arg = info.Args.FirstOrDefault(a => a.Name == name)
                ?? throw new AgentException(AgentErrors.BadArgs, $"'{info.Name}' has no argument '{name}'. It takes: {(info.Args.Count == 0 ? "none" : string.Join(", ", info.Args.Select(a => a.Name)))}.");
            if (!TypeFits(arg.Type, value)) throw new AgentException(AgentErrors.BadArgs, $"'{name}' must be {arg.Type}.");
            if (arg.Values is { } allowed && value is JsonValue v && v.TryGetValue<string>(out var s) && !allowed.Contains(s))
                throw new AgentException(AgentErrors.BadArgs, $"'{name}' must be one of: {string.Join(", ", allowed)}.");
        }
        foreach (var arg in info.Args.Where(a => a.Required))
            if (!args.ContainsKey(arg.Name) || (args[arg.Name] is null && arg.Type != "value"))
                throw new AgentException(AgentErrors.BadArgs, $"'{info.Name}' needs '{arg.Name}': {arg.Help}");
    }

    private static bool TypeFits(string type, JsonNode? value) => type switch
    {
        "value" => true,
        "string" => value is null || (value is JsonValue v && v.GetValueKind() == JsonValueKind.String),
        "integer" => value is null || (value is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<double>(out var d) && d == Math.Floor(d)),
        "number" => value is null || (value is JsonValue v && v.GetValueKind() == JsonValueKind.Number),
        "boolean" => value is null || (value is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False),
        "string[]" => value is null || (value is JsonValue s && s.GetValueKind() == JsonValueKind.String)
                      || (value is JsonArray a && a.All(x => x is JsonValue xv && xv.GetValueKind() == JsonValueKind.String)),
        "object" => value is null || value is JsonObject,
        "object[]" => value is JsonArray arr && arr.All(x => x is JsonObject),
        _ => true,
    };

    // ---------------------------------------------------------------- the UI thread

    /// <summary>
    /// Runs <paramref name="work"/> on the UI thread (the host's <see cref="RigbayHost.UiDispatcher"/>; inline when there is none, as in tests and command-line
    /// mode) and returns its result. <c>unavailable</c> when the UI thread does not start it within <see cref="AgentServiceOptions.UiTimeout"/>.
    /// </summary>
    public async Task<T> OnUiAsync<T>(Func<Task<T>> work)
    {
        var dispatcher = Host.UiDispatcher;
        if (dispatcher is null) return await work().ConfigureAwait(false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher(() =>
        {
            started.TrySetResult();
            _ = Pump();
        });
        async Task Pump()
        {
            try { done.TrySetResult(await work()); }
            catch (Exception ex) { done.TrySetException(ex); }
        }
        if (await Task.WhenAny(started.Task, Task.Delay(Options.UiTimeout)).ConfigureAwait(false) != started.Task)
            throw new AgentException(AgentErrors.Unavailable, "The Rigbay window did not answer in time; try again.");
        return await done.Task.ConfigureAwait(false);
    }

    /// <summary>Synchronous work on the UI thread; see <see cref="OnUiAsync{T}(Func{Task{T}})"/>.</summary>
    public Task<T> OnUiAsync<T>(Func<T> work) => OnUiAsync(() => Task.FromResult(work()));

    // ---------------------------------------------------------------- approvals

    /// <summary>
    /// The write path: denial memory, one request at a time, the dialog, the wait, the run, the audit line. Returns the reply for the caller: the
    /// result, <c>pending</c> with the request id, <c>denied</c> or <c>busy</c>.
    /// </summary>
    internal async Task<AgentReply> ProposeAsync(AgentContext context, AgentProposal proposal)
    {
        var request = context.Request;
        var fingerprint = Fingerprint(request.Op, request.Args);
        PendingRequest? pending = null;
        bool start = false;
        string? refused = null;
        DateTimeOffset deniedAt = default;
        lock (_gate)
        {
            Purge();
            if (_disposed) refused = "quitting";
            else if (_denials.TryGetValue(fingerprint, out deniedAt)) refused = "denied";
            else if (_current is { } current)
            {
                if (current.Fingerprint == fingerprint && current.State == RequestState.Asking) pending = current;   // the same request sent again: same id
                else refused = "busy";
            }
            else
            {
                pending = new PendingRequest(NewId(), fingerprint, request.Op, proposal.ModuleId, context.Caller, proposal, request.Args, Options.Time.GetUtcNow());
                _current = pending;
                start = true;
            }
        }
        switch (refused)
        {
            case "quitting":
                return AgentReply.Error(AgentErrors.Unavailable, "Rigbay is quitting.");
            case "denied":
            {
                var ago = (int)Math.Max(0, (Options.Time.GetUtcNow() - deniedAt).TotalSeconds);
                WriteAudit(request.Op, request.Args, proposal.ModuleId, proposal.AuditTargets, proposal.AuditValues, context.Caller, "denied (remembered)");
                return AgentReply.Error(AgentErrors.Denied, $"The owner said no to this exact request {ago} s ago; it is refused for {(int)Options.DenialMemory.TotalSeconds} s without asking again.");
            }
            case "busy":
                WriteAudit(request.Op, request.Args, proposal.ModuleId, proposal.AuditTargets, proposal.AuditValues, context.Caller, "busy");
                return AgentReply.Error(AgentErrors.Busy, "Another agent request is waiting for the owner or running. Try again when it has ended (status shows it).");
        }
        if (start) _ = Task.Run(() => RunRequestAsync(pending!));
        return await WaitForAsync(pending!, request.WaitSeconds, context.CancellationToken).ConfigureAwait(false);
    }

    private async Task<AgentReply> WaitForAsync(PendingRequest pending, int seconds, CancellationToken cancellationToken)
    {
        if (!pending.Done.Task.IsCompleted && seconds > 0)
        {
            try { await pending.Done.Task.WaitAsync(TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { }
        }
        if (pending.Done.Task.IsCompleted) return await pending.Done.Task.ConfigureAwait(false);
        var data = new JsonObject
        {
            ["request"] = pending.Id,
            ["op"] = pending.Op,
            ["asked_at"] = pending.AskedAt.ToString("o"),
            ["state"] = pending.State == RequestState.Asking ? "waiting_for_owner" : "running",
        };
        return AgentReply.Error(AgentErrors.Pending, pending.State == RequestState.Asking
            ? $"The owner has not answered yet; the question stays open in the Rigbay window. Call wait with request {pending.Id} for the outcome."
            : $"The owner approved; the change is still running. Call wait with request {pending.Id} for the outcome.", data);
    }

    private async Task RunRequestAsync(PendingRequest pending)
    {
        AgentReply reply;
        string outcome;
        bool approved = false;
        try
        {
            using var expiry = new CancellationTokenSource(Options.PendingLimit);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(pending.Cancel.Token, expiry.Token);
            try { approved = await Prompt.AskAsync(new AgentApproval(pending.Id, pending.Caller, pending.Op, pending.Proposal.Changes), linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { approved = false; }
            catch (Exception ex) { _audit.Warn("the agent approval dialog failed, treated as no: " + ex.Message); approved = false; }
            lock (_gate)
            {
                if (!approved && expiry.IsCancellationRequested) pending.EndReason ??= "expired";
                if (approved && pending.EndReason is not null) approved = false;   // withdrawn or switched off while the answer was on its way
                if (approved) pending.State = RequestState.Running;                // from here on cancel is refused
            }
        }
        catch (Exception ex) { _audit.Warn("the agent approval failed: " + ex.Message); }

        if (!approved)
        {
            (reply, outcome) = pending.EndReason switch
            {
                "withdrawn" => (AgentReply.Error(AgentErrors.Denied, "The agent withdrew the request before the owner answered."), "withdrawn"),
                "disabled" => (AgentReply.Error(AgentErrors.Disabled, "Agents were switched off while the question was open."), "disabled"),
                "expired" => (AgentReply.Error(AgentErrors.Denied, $"Nobody answered within {(int)Options.PendingLimit.TotalMinutes} minutes; the question was closed."), "expired"),
                "quitting" => (AgentReply.Error(AgentErrors.Unavailable, "Rigbay quit before the owner answered."), "quitting"),
                _ => (AgentReply.Error(AgentErrors.Denied, "The owner said no."), "denied"),
            };
            if (pending.EndReason is null)
                lock (_gate) _denials[pending.Fingerprint] = Options.Time.GetUtcNow();
        }
        else
        {
            try { reply = await RunActionsAsync(pending).ConfigureAwait(false); }
            catch (Exception ex)
            {
                _audit.Error("an approved agent request failed inside Rigbay", ex);
                reply = AgentReply.Error(AgentErrors.Internal, "Rigbay failed while running the approved change: " + ex.GetType().Name);
            }
            outcome = reply.Ok ? "done" : reply.Code ?? "failed";
            if (pending.StepsRan < pending.Proposal.Actions.Count || pending.Proposal.Actions.Count > 1)
                outcome += $" ({pending.StepsRan}/{pending.Proposal.Actions.Count} ran)";
        }
        WriteAudit(pending.Op, pending.Args, pending.ModuleId, pending.Proposal.AuditTargets, pending.Proposal.AuditValues, pending.Caller, outcome);
        lock (_gate)
        {
            pending.State = RequestState.Finished;
            pending.FinishedAt = Options.Time.GetUtcNow();
            _finished[pending.Id] = pending;
            if (ReferenceEquals(_current, pending)) _current = null;
        }
        pending.Done.TrySetResult(reply);
    }

    private async Task<AgentReply> RunActionsAsync(PendingRequest pending)
    {
        var actions = pending.Proposal.Actions;
        var steps = new JsonArray();
        StepResult? failed = null;
        int failedAt = -1;
        StepResult? last = null;
        for (int i = 0; i < actions.Count; i++)
        {
            var action = actions[i];
            StepResult result;
            try { result = await RunOneAsync(action).ConfigureAwait(false); }
            catch (AgentException ex) { result = StepResult.Fail(ex.Code, ex.Message, ex.Payload); }
            catch (Exception ex)
            {
                _audit.Error($"agent action '{action.Label}' failed inside Rigbay", ex);
                result = StepResult.Fail(AgentErrors.Internal, "Rigbay failed while running this step: " + ex.GetType().Name);
            }
            pending.StepsRan = i + 1;
            last = result;
            steps.Add(StepJson(i, action, ran: true, result));
            if (!result.Ok)
            {
                failed = result;
                failedAt = i;
                for (int j = i + 1; j < actions.Count; j++) steps.Add(StepJson(j, actions[j], ran: false, null));
                break;
            }
        }
        if (actions.Count == 1 && !pending.Proposal.AlwaysListSteps && last is not null)
            return last.Ok ? AgentReply.Success(last.Data) : AgentReply.Error(last.Code ?? AgentErrors.Failed, last.Message ?? "The change failed.", last.Data);
        var data = new JsonObject { ["ran"] = pending.StepsRan, ["total"] = actions.Count, ["steps"] = steps };
        if (failed is null) return AgentReply.Success(data);
        return AgentReply.Error(failed.Code ?? AgentErrors.Failed,
            $"Step {failedAt + 1} of {actions.Count} ({actions[failedAt].Label}) did not succeed: {failed.Message}. The steps after it did not run.", data);
    }

    private static JsonObject StepJson(int index, AgentAction action, bool ran, StepResult? result)
    {
        var o = new JsonObject { ["index"] = index, ["action"] = action.Label };
        if (action.Target is not null) o["target"] = action.Target;
        o["ran"] = ran;
        if (result is not null)
        {
            o["ok"] = result.Ok;
            if (!result.Ok) o["code"] = result.Code;
            if (result.Message is not null) o["message"] = result.Message;
            if (result.Data is not null) o["data"] = result.Data.DeepClone();
        }
        return o;
    }

    private async Task<StepResult> RunOneAsync(AgentAction action)
    {
        var scope = action.Scope is { } rule ? new AgentScope(rule) : null;
        try
        {
            if (action.OnUi) return await OnUiAsync(() => RunInScopeAsync(action, scope)).ConfigureAwait(false);
            return await Task.Run(() => RunInScopeAsync(action, scope)).ConfigureAwait(false);
        }
        finally { scope?.Close(); }   // change C: a task the module left running keeps the AsyncLocal, not the right to an answer
    }

    // An async method: the AsyncLocal set here flows into the action's own awaits and is gone for the caller when it returns (no leak onto the UI thread).
    private static async Task<StepResult> RunInScopeAsync(AgentAction action, AgentScope? scope)
    {
        AgentScope.Current = scope;
        return await action.Run(CancellationToken.None);
    }

    // ---------------------------------------------------------------- wait, cancel, status

    /// <summary>The <c>wait</c> op: blocks up to <paramref name="seconds"/> for a request's outcome.</summary>
    internal Task<AgentReply> WaitAsync(string requestId, int seconds, CancellationToken cancellationToken)
    {
        PendingRequest? pending;
        lock (_gate)
        {
            Purge();
            pending = _current is { } c && c.Id == requestId ? c : _finished.GetValueOrDefault(requestId);
        }
        if (pending is null) throw new AgentException(AgentErrors.NotFound, $"There is no request '{requestId}' (results are kept {(int)Options.ResultKeep.TotalMinutes} minutes).");
        return WaitForAsync(pending, seconds, cancellationToken);
    }

    /// <summary>The <c>cancel</c> op: withdraws a request that still waits for the owner.</summary>
    internal async Task<AgentReply> CancelAsync(string requestId)
    {
        PendingRequest? pending;
        bool withdraw = false;
        lock (_gate)
        {
            Purge();
            pending = _current is { } c && c.Id == requestId ? c : _finished.GetValueOrDefault(requestId);
            if (pending is { State: RequestState.Asking, EndReason: null }) { pending.EndReason = "withdrawn"; withdraw = true; }
        }
        if (pending is null) throw new AgentException(AgentErrors.NotFound, $"There is no request '{requestId}'.");
        if (!withdraw)
            throw new AgentException(AgentErrors.Conflict, pending.State == RequestState.Running ? "The owner has approved already; the change is running." : "The request has ended already; wait returns its outcome.");
        pending.Cancel.Cancel();
        try { await pending.Done.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); } catch (TimeoutException) { }
        return AgentReply.Success(new JsonObject { ["request"] = requestId, ["cancelled"] = true });
    }

    /// <summary>The request waiting for the owner or running, for <c>status</c>; null when there is none.</summary>
    public JsonObject? PendingJson()
    {
        lock (_gate)
        {
            if (_current is not { } c) return null;
            return new JsonObject
            {
                ["request"] = c.Id,
                ["op"] = c.Op,
                ["module"] = c.ModuleId,
                ["asked_at"] = c.AskedAt.ToString("o"),
                ["state"] = c.State == RequestState.Asking ? "waiting_for_owner" : "running",
                ["caller"] = c.Caller.Name,
            };
        }
    }

    /// <summary>The owner switched "Allow agents" off: the open question closes (as no) and later requests answer <c>disabled</c>.</summary>
    public void AgentsSwitchedOff()
    {
        PendingRequest? pending;
        lock (_gate)
        {
            pending = _current is { State: RequestState.Asking } c ? c : null;
            if (pending is not null) pending.EndReason ??= "disabled";
        }
        pending?.Cancel.Cancel();
        _audit.Info("agents switched off by the owner");
    }

    private void Purge()
    {
        var now = Options.Time.GetUtcNow();
        foreach (var key in _denials.Where(d => now - d.Value >= Options.DenialMemory).Select(d => d.Key).ToList()) _denials.Remove(key);
        foreach (var key in _finished.Where(f => f.Value.FinishedAt is { } at && now - at >= Options.ResultKeep).Select(f => f.Key).ToList()) _finished.Remove(key);
    }

    private static string NewId() => "r-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    /// <summary>The identity of a request for the denial memory and a re-send: the op and its arguments (keys sorted), not the caller.</summary>
    internal static string Fingerprint(string op, JsonObject args)
    {
        var text = op + "\n" + Canonical(args);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static string Canonical(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject o => "{" + string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => JsonSerializer.Serialize(p.Key) + ":" + Canonical(p.Value))) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(Canonical)) + "]",
        _ => node.ToJsonString(),
    };

    // ---------------------------------------------------------------- audit

    /// <summary>The longest value text in an audit line.</summary>
    public const int AuditValueMax = 200;

    private void WriteAudit(string op, JsonObject args, string? moduleId, string targets, IReadOnlyList<string> values, AgentCaller caller, string outcome)
    {
        var sb = new StringBuilder("agent ").Append(op);
        sb.Append(" module=").Append(moduleId ?? (args["module"] is JsonValue m && m.TryGetValue<string>(out var ms) ? ms : args["id"] is JsonValue i && i.TryGetValue<string>(out var ids) ? ids : "-"));
        if (targets.Length > 0) sb.Append(' ').Append(OneLine(targets, 400));
        if (values.Count > 0) sb.Append(" values=").Append(string.Join(" | ", values.Select(v => OneLine(v, AuditValueMax))));
        sb.Append(' ').Append(caller.AuditText).Append(" -> ").Append(outcome);
        _audit.Info(sb.ToString());
    }

    /// <summary>A value on one line, cut to <paramref name="max"/> characters with "…(n chars)" when longer.</summary>
    public static string OneLine(string text, int max)
    {
        var flat = text.ReplaceLineEndings(" ");
        return flat.Length <= max ? flat : flat[..max] + $"…({flat.Length} chars)";
    }

    public void Dispose()
    {
        PendingRequest? pending;
        lock (_gate)
        {
            _disposed = true;
            pending = _current is { State: RequestState.Asking } c ? c : null;
            if (pending is not null) pending.EndReason ??= "quitting";
        }
        pending?.Cancel.Cancel();
    }

    // ---------------------------------------------------------------- one request

    private enum RequestState { Asking, Running, Finished }

    private sealed class PendingRequest(string id, string fingerprint, string op, string? moduleId, AgentCaller caller, AgentProposal proposal, JsonObject args, DateTimeOffset askedAt)
    {
        public string Id { get; } = id;
        public string Fingerprint { get; } = fingerprint;
        public string Op { get; } = op;
        public string? ModuleId { get; } = moduleId;
        public AgentCaller Caller { get; } = caller;
        public AgentProposal Proposal { get; } = proposal;
        public JsonObject Args { get; } = args;
        public DateTimeOffset AskedAt { get; } = askedAt;
        public CancellationTokenSource Cancel { get; } = new();
        public TaskCompletionSource<AgentReply> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile RequestState State;
        public string? EndReason;
        public DateTimeOffset? FinishedAt;
        public int StepsRan;
    }
}
