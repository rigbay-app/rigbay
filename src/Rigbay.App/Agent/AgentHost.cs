using System.Text.Json.Nodes;
using Rigbay.App.Services;
using Rigbay.Core.Agent;

namespace Rigbay.App.Agent;

/// <summary>
/// The agent layer of the window (AG1): one <see cref="AgentService"/> on the core, the app's ops, the owner's dialog, the kill switch from
/// Settings, and the module approval prompt wrapped so that a question inside an approved agent action that matches what the owner approved
/// is answered without a second dialog. It answers on the instance pipe (<see cref="InstanceServer"/>).
/// </summary>
static class AgentHost
{
    public static AgentService? Service { get; private set; }

    /// <summary>Creates the service; call after <c>core.UiDispatcher</c> and the approval prompt are set.</summary>
    public static AgentService Create()
    {
        var core = Host.Core;
        var service = new AgentService(core, new AgentPrompt());
        service.AgentsAllowed = () => AppState.Settings.AllowAgents;
        service.StatusExtras = () => new JsonObject
        {
            ["restart_required"] = InstallServices.Manager.RestartRequired,
            ["module_operation"] = InstallServices.Manager.Operation is { } op
                ? new JsonObject { ["id"] = op.Id, ["kind"] = op.Kind.ToString().ToLowerInvariant(), ["phase"] = op.Phase.ToString().ToLowerInvariant() }
                : null,
            ["window_in_use"] = Host.Window?.InUse ?? false,
            ["pipe"] = InstanceServer.PipeName,
        };
        AppOps.Register(service);
        core.ApprovalPrompt = service.WrapPrompt(core.ApprovalPrompt);
        Service = service;
        return service;
    }

    /// <summary>"Allow agents" in Settings: off ends a question that is open and every request that waits.</summary>
    public static void SetAllowed(bool allowed)
    {
        AppState.Settings.AllowAgents = allowed;
        AppState.Save();
        AppLog.Info("agents " + (allowed ? "allowed" : "switched off") + " in Settings");
        if (!allowed) Service?.AgentsSwitchedOff();
    }

    public static void Dispose()
    {
        Service?.Dispose();
        Service = null;
    }
}
