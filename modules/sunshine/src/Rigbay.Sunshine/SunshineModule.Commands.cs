using System.Text;
using Rigbay.Abstractions;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine;

public sealed partial class SunshineModule
{
    private void RegisterCommands(IHostServices host)
    {
        // Host API 0.1.4: say what each verb does. status only reads (the service, the log tail). on and off start or stop the Windows service of Sunshine (a system change, not
        // hardware); the preview is a fixed text, never a look at whether Sunshine is on now, and the opposite verb is the undo. There is no verb that pairs a device, changes a
        // setting or touches an app: those are the owner's own acts on the page.
        host.Commands.Register(new CommandInfo("status", "cmd.status") { Access = VerbAccess.ReadOnly, UsageKey = "cmd.status-usage" }, StatusCommandAsync);
        host.Commands.Register(new CommandInfo("on", "cmd.on")
        {
            Access = VerbAccess.Writes,
            Effect = new HardwareEffect("effect.verb-on") { Kind = EffectKind.SystemSetting },
            UsageKey = "cmd.on-usage",
            Preview = args => args.Count == 0 ? LocalisedText.Of("preview.turn-on") : null,
            UndoVerb = "off",
        }, ctx => ChangeCommandAsync(ctx, wanted: true));
        host.Commands.Register(new CommandInfo("off", "cmd.off")
        {
            Access = VerbAccess.Writes,
            Effect = new HardwareEffect("effect.verb-off") { Kind = EffectKind.SystemSetting },
            UsageKey = "cmd.off-usage",
            Preview = args => args.Count == 0 ? LocalisedText.Of("preview.turn-off") : null,
            UndoVerb = "on",
        }, ctx => ChangeCommandAsync(ctx, wanted: false));
    }

    // ------------------------------------------------------------------ rigbay sunshine status

    private async Task<CommandResult> StatusCommandAsync(CommandContext ctx)
    {
        var host = _host;
        if (host is null) return CommandResult.Failed("");
        var loc = host.Localisation;
        if (ctx.Args.Count != 0) return CommandResult.Usage(loc.T("cmd.status-usage"));

        try { await PollOnceAsync(act: false).ConfigureAwait(false); } catch (Exception e) { LogUnexpected("status poll", e); }   // reads only, the rule acts at its own poll
        var snapshot = _lastSnapshot;
        if (!snapshot.Exists) return CommandResult.Failed(loc.T("state.no-service"));

        var text = new StringBuilder();
        string state = snapshot.State switch
        {
            ServiceState.Running => loc.T("word.on"),
            ServiceState.StartPending => loc.T("state.starting"),
            ServiceState.StopPending => loc.T("state.stopping"),
            _ => loc.T("word.off"),
        };
        text.AppendLine(loc.F("cmd.status-service", state, loc.T(snapshot.Start == StartKind.Automatic ? "word.automatic" : snapshot.Start == StartKind.Disabled ? "word.disabled" : "word.manual")));
        if (snapshot.State == ServiceState.Running)
        {
            if (_logHidden) text.AppendLine(loc.T("cmd.status-no-log"));
            else text.AppendLine(loc.F("cmd.status-streaming", loc.T(_tracker.Streaming ? "word.yes" : "word.no"), _tracker.Connected));
            if (_install is { } install) text.AppendLine(loc.F("cmd.status-web", install.WebPort));
        }
        if (ChosenDevice() is { } vdd)
        {
            var key = DeviceStateKey(vdd, out var args);
            text.AppendLine(loc.F("cmd.status-vdd", _vddDevice?.Name ?? vdd, vdd, args is null ? loc.T(key) : loc.F(key, args), RuleWord(host)));
        }
        else text.AppendLine(loc.T("cmd.status-vdd-none"));
        text.Append(loc.F("cmd.status-access", loc.T(_hasCredentials.Value ? "word.yes" : "word.no")));
        return CommandResult.Ok(text.ToString());
    }

    // ------------------------------------------------------------------ rigbay sunshine on|off

    private async Task<CommandResult> ChangeCommandAsync(CommandContext ctx, bool wanted)
    {
        var host = _host;
        if (host is null) return CommandResult.Failed("");
        var loc = host.Localisation;
        if (ctx.Args.Count != 0) return CommandResult.Usage(loc.T(wanted ? "cmd.on-usage" : "cmd.off-usage"));

        var outcome = await RequestChangeAsync(wanted, Origin.Verb, ctx.CancellationToken).ConfigureAwait(false);
        switch (outcome.Status)
        {
            case RequestStatus.NotRunning: return CommandResult.Failed(loc.T("cmd.not-running"));
            case RequestStatus.NoService: return CommandResult.Failed(loc.T("state.no-service"));
            case RequestStatus.AlreadyThere: return CommandResult.Ok(loc.T(wanted ? "cmd.already-on" : "cmd.already-off"));   // changed nothing: no undo
            case RequestStatus.Busy: return CommandResult.Failed(loc.T("cmd.busy"));
            case RequestStatus.Declined: return CommandResult.Failed(loc.T("cmd.not-confirmed"));
            case RequestStatus.Failed: return CommandResult.Failed(loc.F("cmd.failed", outcome.Win32 == 1058 ? loc.T("err.disabled") : outcome.Win32 != 0 ? new System.ComponentModel.Win32Exception(outcome.Win32).Message : loc.T("err.timeout")));
        }
        // A run that changed the service reports the way back: the opposite verb, which takes no argument.
        return CommandResult.Ok(loc.T(wanted ? "cmd.turned-on" : outcome.EndedStream ? "cmd.turned-off-stream" : "cmd.turned-off")) with { UndoArgs = Array.Empty<string>() };
    }
}
