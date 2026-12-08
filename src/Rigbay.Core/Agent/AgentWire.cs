// The agent protocol's fixed facts: version, pipe name, error codes, limits (docs/plan/AG-DESIGN.md, docs/AGENT.md).
// This file has no dependencies: it is compiled into Rigbay.Core and linked into Rigbay.Cli (rigbay.exe), so both sides share one definition.

using System.Text.RegularExpressions;

namespace Rigbay.Core.Agent;

/// <summary>Protocol version 2 on the instance pipe: one JSON object per line each way.</summary>
public static class AgentWire
{
    /// <summary>The protocol version this build speaks (<c>"v":2</c>).</summary>
    public const int Version = 2;

    /// <summary>Longest request line, in bytes (UTF-8, without the line end).</summary>
    public const int MaxRequestBytes = 64 * 1024;

    /// <summary>Most v2 connections open at once; the next one gets <c>busy</c> and is closed.</summary>
    public const int MaxConnections = 4;

    /// <summary>Largest reply, in bytes. Paged ops page; others answer <c>failed</c>.</summary>
    public const int MaxReplyBytes = 1024 * 1024;

    /// <summary>How long a request blocks for the owner's answer when it gives no <c>wait</c>.</summary>
    public const int DefaultWaitSeconds = 90;

    /// <summary>The longest <c>wait</c> accepted.</summary>
    public const int MaxWaitSeconds = 600;

    /// <summary>Seconds the first line may take after the client connects.</summary>
    public const int FirstLineSeconds = 10;

    /// <summary>Seconds a connection may stay idle after a reply before the server closes it.</summary>
    public const int IdleSeconds = 60;

    /// <summary>The environment variable <c>rigbay.exe</c> reads when <c>--pipe-suffix</c> is not given.</summary>
    public const string SuffixVariable = "RIGBAY_PIPE_SUFFIX";

    static readonly Regex SuffixRule = new("^[A-Za-z0-9_-]{1,32}$", RegexOptions.CultureInvariant);

    /// <summary>True for a test pipe suffix Rigbay accepts: letters, digits, <c>_</c> and <c>-</c>, 1 to 32 characters.</summary>
    public static bool IsValidSuffix(string? suffix) => suffix is not null && SuffixRule.IsMatch(suffix);

    /// <summary>
    /// The pipe of the running Rigbay of one user: <c>Rigbay.App.&lt;user SID&gt;</c>, or <c>Rigbay.App.&lt;SID&gt;.&lt;suffix&gt;</c> for a test instance
    /// started with <c>--pipe-suffix</c>. Only the owner's own processes on this machine can open it.
    /// </summary>
    public static string PipeName(string userSid, string? suffix) =>
        "Rigbay.App." + userSid + (string.IsNullOrEmpty(suffix) ? "" : "." + suffix);
}

/// <summary>One error code of the protocol, the exit code <c>rigbay.exe</c> gives for it, and what it means.</summary>
public sealed record AgentErrorInfo(string Code, int Exit, string Meaning);

/// <summary>The stable error codes. Never renamed; new ones may be added.</summary>
public static class AgentErrors
{
    public const string NotRunning = "not_running";
    public const string BadRequest = "bad_request";
    public const string UnknownOp = "unknown_op";
    public const string BadArgs = "bad_args";
    public const string NotFound = "not_found";
    public const string ModuleNotRunning = "module_not_running";
    public const string Denied = "denied";
    public const string Pending = "pending";
    public const string Busy = "busy";
    public const string Conflict = "conflict";
    public const string Disabled = "disabled";
    public const string Failed = "failed";
    public const string Unavailable = "unavailable";
    public const string Internal = "internal";

    /// <summary><c>rigbay.exe</c> exit codes: 0 ok, 1 failed or denied, 2 usage, not found or bad arguments, 3 Rigbay not running, 4 pending.</summary>
    public const int ExitOk = 0, ExitFailed = 1, ExitUsage = 2, ExitNotRunning = 3, ExitPending = 4;

    public static IReadOnlyList<AgentErrorInfo> All { get; } = new[]
    {
        new AgentErrorInfo(NotRunning, ExitNotRunning, "Client side only: nobody listens on the pipe (Rigbay is not running, or another pipe suffix)."),
        new AgentErrorInfo(BadRequest, ExitUsage, "The line is not a JSON object of protocol 2, is longer than 64 KiB, or args is not an object."),
        new AgentErrorInfo(UnknownOp, ExitUsage, "There is no such op."),
        new AgentErrorInfo(BadArgs, ExitUsage, "An argument is missing or wrong, or the value is refused by the row's own checks."),
        new AgentErrorInfo(NotFound, ExitUsage, "No such module, row, verb, metric, request or plan."),
        new AgentErrorInfo(ModuleNotRunning, ExitFailed, "The module exists but is off, failed or unsupported."),
        new AgentErrorInfo(Denied, ExitFailed, "The owner said no or closed the dialog, or said no to the identical request in the last 60 seconds."),
        new AgentErrorInfo(Pending, ExitPending, "The owner has not answered within wait; data.request is the id for the wait op. The dialog stays open."),
        new AgentErrorInfo(Busy, ExitFailed, "Another agent request is waiting for the owner or running, or four agent connections are open."),
        new AgentErrorInfo(Conflict, ExitFailed, "expect differs from the current value, the value moved after the dialog, or the window holds an unapplied edit."),
        new AgentErrorInfo(Disabled, ExitFailed, "\"Allow agents\" is off in Rigbay's Settings (every op but hello)."),
        new AgentErrorInfo(Failed, ExitFailed, "The change ran and failed; data says which steps ran."),
        new AgentErrorInfo(Unavailable, ExitFailed, "Not possible now: no window to ask in, the window did not answer, no registry list yet."),
        new AgentErrorInfo(Internal, ExitFailed, "A bug in Rigbay; it is in the log."),
    };

    /// <summary>The exit code for an error code; an unknown code counts as a failure.</summary>
    public static int ExitCode(string? code) => All.FirstOrDefault(e => e.Code == code)?.Exit ?? ExitFailed;
}
