using Rigbay.Abstractions;

namespace Rigbay.Core.Agent;

/// <summary>
/// The context of one action of a request the owner approved (AG-DESIGN section 6). It flows with the action's async work (<see cref="AsyncLocal{T}"/>,
/// like H1's <c>CallScope</c>) and lets the module's own approval question be answered yes when it is about exactly what the owner saw: the same module,
/// for a row its own effect (text and kind), for a verb the declared kind; at most three answers per action. It is closed by a flag when the action ends
/// (change C): a task the module started during the action keeps the <see cref="AsyncLocal{T}"/>, but a question it asks later gets the normal dialog.
/// </summary>
internal sealed class AgentScope
{
    private static readonly AsyncLocal<AgentScope?> CurrentScope = new();
    private readonly object _gate = new();
    private readonly ScopeRule _rule;
    private int _remaining;
    private bool _closed;

    public AgentScope(ScopeRule rule, int maxAnswers = 3)
    {
        _rule = rule;
        _remaining = maxAnswers;
    }

    public static AgentScope? Current { get => CurrentScope.Value; set => CurrentScope.Value = value; }

    public ScopeRule Rule => _rule;

    public bool IsClosed { get { lock (_gate) return _closed; } }

    public void Close() { lock (_gate) _closed = true; }

    /// <summary>Yes when the question matches the rule and the scope is open with answers left; the count goes down. Otherwise false (ask normally).</summary>
    public bool TryAnswer(ApprovalRequest request)
    {
        lock (_gate)
        {
            if (_closed || _remaining <= 0) return false;
            if (request.Plan is not null) return false;                                   // a plan's own approval is never answered here
            if (!string.Equals(request.ModuleId, _rule.ModuleId, StringComparison.Ordinal)) return false;
            if (_rule.Kind is { } kind && request.Kind != kind) return false;
            if (_rule.EffectText is { } text)
            {
                // a row: its own effect, and a revert question only for a revert action
                if (request.IsRevert != _rule.Revert) return false;
                if (!string.Equals(request.EffectText, text, StringComparison.Ordinal)) return false;
            }
            else if (request.IsRevert) return false;                                      // a verb: H1 answers no revert question either
            if (_rule.Detail is { } detail && !string.Equals(request.Detail, detail, StringComparison.Ordinal)) return false;
            _remaining--;
            return true;
        }
    }
}

/// <summary>
/// Wraps the app's approval prompt: inside an open <see cref="AgentScope"/> a matching question is answered yes and logged; every other question goes to
/// the real dialog. <see cref="RigbayHost.RequestApprovalTextAsync"/> is unchanged (H1's plan-step check still runs before the prompt is asked).
/// </summary>
internal sealed class AgentAwarePrompt(IApprovalPrompt? inner, Func<string, ILog> logFor) : IApprovalPrompt
{
    public IApprovalPrompt? Inner { get; } = inner;

    public Task<bool> ConfirmAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        if (AgentScope.Current is { } scope && scope.TryAnswer(request))
        {
            logFor(request.ModuleId).Info($"agent: the approved request answered '{request.EffectText}'{(string.IsNullOrEmpty(request.Detail) ? "" : " | " + request.Detail)} with yes"
                + (scope.Rule.EffectText is null && scope.Rule.Kind is null ? " (the verb declared no effect kind)" : ""));
            return Task.FromResult(true);
        }
        return Inner is null ? Task.FromResult(false) : Inner.ConfirmAsync(request, cancellationToken);
    }
}
