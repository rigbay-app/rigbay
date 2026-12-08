using System.Text.Json.Nodes;
using Rigbay.Abstractions;

namespace Rigbay.Core.Agent;

/// <summary>The process on the other end of the pipe, as Windows reports it. It tells the owner who asks; it is not a security boundary.</summary>
/// <param name="ProcessId">From <c>GetNamedPipeClientProcessId</c>; 0 when unknown.</param>
/// <param name="Name">The program's file name, or "unknown program".</param>
/// <param name="Path">The program's full path, or empty.</param>
/// <param name="Elevated">True when the caller's token is High integrity or above (checked by impersonating it).</param>
public sealed record AgentCaller(int ProcessId, string Name, string Path, bool Elevated)
{
    public static AgentCaller Unknown { get; } = new(0, "unknown program", "", false);

    /// <summary>For the audit line: name, pid and path.</summary>
    public string AuditText => $"caller={Name} pid={ProcessId} path={(Path.Length > 0 ? Path : "?")}";
}

/// <summary>A parsed request line.</summary>
/// <param name="Id">The client's own id, echoed in the reply; may be null.</param>
/// <param name="Op">The op name.</param>
/// <param name="Args">The arguments (never null).</param>
/// <param name="WaitSeconds">How long a write may wait for the owner before the reply is <c>pending</c>.</param>
public sealed record AgentRequest(string? Id, string Op, JsonObject Args, int WaitSeconds);

/// <summary>The answer to one request.</summary>
public sealed class AgentReply
{
    private AgentReply(bool ok, JsonNode? data, string? code, string? message)
    {
        Ok = ok;
        Data = data;
        Code = code;
        Message = message;
    }

    public bool Ok { get; }
    public JsonNode? Data { get; }
    public string? Code { get; }
    public string? Message { get; }

    public static AgentReply Success(JsonNode? data) => new(true, data, null, null);
    public static AgentReply Error(string code, string message, JsonNode? data = null) => new(false, data, code, message);

    /// <summary>The reply line's object; <paramref name="id"/> is the request's id (omitted when null). The data is copied, so a reply can be sent twice.</summary>
    public JsonObject ToJson(string? id)
    {
        var o = new JsonObject { ["v"] = AgentWire.Version };
        if (id is not null) o["id"] = id;
        o["ok"] = Ok;
        if (!Ok) o["error"] = new JsonObject { ["code"] = Code, ["message"] = Message };
        o["data"] = Data?.DeepClone();
        return o;
    }
}

/// <summary>Thrown by an op handler for an expected refusal; the service turns it into an error reply with that code.</summary>
public sealed class AgentException(string code, string message, JsonNode? data = null) : Exception(message)
{
    public string Code { get; } = code;
    public JsonNode? Payload { get; } = data;
}

/// <summary>One block of the agent approval dialog: one change the owner approves.</summary>
/// <param name="Title">The bold first line ("Fan studio · Fan mode", "Install Fan studio 0.2.0").</param>
public sealed record AgentChange(string Title)
{
    /// <summary>A command line, shown as is (a verb run).</summary>
    public string? Command { get; init; }

    /// <summary>The value now, in full (a long text is shown whole, scrollable); null when the change has no before/after.</summary>
    public string? From { get; init; }

    /// <summary>The new value, in full.</summary>
    public string? To { get; init; }

    /// <summary>What the change does to the machine (the row's or verb's effect text), or null.</summary>
    public string? EffectText { get; init; }

    /// <summary>The kind of <see cref="EffectText"/>, which picks the words "Changes your hardware" / "Changes a Windows setting".</summary>
    public EffectKind? EffectKind { get; init; }

    /// <summary>Further lines: the verb's preview, its undo, a button's own question, declarations, a SHA-256.</summary>
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

/// <summary>What the dialog shows for one request.</summary>
/// <param name="RequestId">The request id (also what <c>wait</c> and <c>cancel</c> take).</param>
/// <param name="Caller">Who asks.</param>
/// <param name="Op">The op.</param>
/// <param name="Changes">The changes, in the order they will run.</param>
public sealed record AgentApproval(string RequestId, AgentCaller Caller, string Op, IReadOnlyList<AgentChange> Changes);

/// <summary>The window's side: shows the one dialog of a request and returns the owner's answer.</summary>
public interface IAgentPrompt
{
    /// <summary>
    /// Shows the dialog and waits. True: Approve. False: Deny, the dialog was closed, or it could not be shown. When <paramref name="cancellationToken"/>
    /// fires (the agent withdrew the request, agents were switched off, it expired) the dialog closes and the answer is false.
    /// </summary>
    Task<bool> AskAsync(AgentApproval approval, CancellationToken cancellationToken);
}

/// <summary>Which of the module's own questions an approved action may answer yes to (AG-DESIGN section 6).</summary>
/// <param name="ModuleId">The module the action runs in.</param>
/// <param name="Kind">The kind the question must have; null accepts any kind (a verb that declared none: H1's rule).</param>
/// <param name="EffectText">For a row: the question's effect text must equal this (the row's own effect key, resolved); null for a verb.</param>
/// <param name="Revert">For a row: true when the action is a revert (the question must be a revert question), false otherwise.</param>
/// <param name="Detail">When set, the question's detail must be exactly this text (a revert whose exact values the owner saw).</param>
public sealed record ScopeRule(string ModuleId, EffectKind? Kind, string? EffectText, bool Revert, string? Detail = null);

/// <summary>The outcome of one action of an approved request.</summary>
public sealed record StepResult(bool Ok, string? Code, string? Message, JsonNode? Data)
{
    public static StepResult Done(JsonNode? data = null, string? message = null) => new(true, null, message, data);
    public static StepResult Fail(string code, string message, JsonNode? data = null) => new(false, code, message, data);
}

/// <summary>One action of a request: what to run once the owner approved.</summary>
public sealed class AgentAction
{
    /// <summary>For the reply's step list and the audit line ("set group/row", "verb demo-fan max").</summary>
    public required string Label { get; init; }

    /// <summary>The row id or verb name the step reports.</summary>
    public string? Target { get; init; }

    /// <summary>The module question this action may answer, or null for none.</summary>
    public ScopeRule? Scope { get; init; }

    /// <summary>True to start the work on the UI thread, as the window does for a row.</summary>
    public bool OnUi { get; init; } = true;

    /// <summary>The work. Runs inside the agent scope when <see cref="Scope"/> is set.</summary>
    public required Func<CancellationToken, Task<StepResult>> Run { get; init; }
}

/// <summary>What a write handler hands to the service: the dialog's blocks, the actions, and the audit words.</summary>
public sealed class AgentProposal
{
    public string? ModuleId { get; init; }
    public required IReadOnlyList<AgentChange> Changes { get; init; }
    public required IReadOnlyList<AgentAction> Actions { get; init; }

    /// <summary>Rows, verb lines or ids for the audit line.</summary>
    public string AuditTargets { get; init; } = "";

    /// <summary>The new values for the audit line (each cut to 200 characters by the service).</summary>
    public IReadOnlyList<string> AuditValues { get; init; } = Array.Empty<string>();

    /// <summary>True for a change set (page.apply): the reply lists every step even when all went well.</summary>
    public bool AlwaysListSteps { get; init; }
}
