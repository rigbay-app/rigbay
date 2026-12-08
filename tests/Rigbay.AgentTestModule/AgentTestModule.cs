using System.Globalization;
using Rigbay.Abstractions;

namespace Rigbay.AgentTestModule;

/// <summary>
/// The module the agent tests drive. Page: primary choice (hardware effect), toggle, apply-or-revert number (hardware effect, refuses 13), text
/// (10 chars), shortcut, value, two toggles with the same header, a disabled toggle, a hardware button with a revert, a button that asks first,
/// an info row, a window-only custom row, an expander with a header toggle and a child number, and a value that throws once <c>break</c> ran.
/// Verbs: <c>get</c>, <c>break</c> (read-only), <c>set &lt;n&gt;</c>, <c>ask &lt;n&gt;</c>, <c>leak</c> (writes; ask for approval), <c>leaked</c>.
/// A "credential file" with <see cref="Secret"/> is written to the data folder and the secret is kept in a field; nothing may ever show it.
/// </summary>
public sealed class AgentTestModule : IModule
{
    /// <summary>The text the tests look for in every reply: it must never appear.</summary>
    public const string Secret = "S3CRET-agent-test-PASSWORD";

    private readonly ObservableValue<string> _mode = new("normal");
    private readonly ObservableValue<bool> _echo = new(false);
    private readonly ObservableValue<double> _limit = new(40);
    private readonly ObservableValue<string> _label = new("");
    private readonly ObservableValue<HotkeyGesture?> _key = new(null);
    private readonly ObservableValue<string> _status = new("idle");
    private readonly ObservableValue<bool> _twinA = new(false);
    private readonly ObservableValue<bool> _twinB = new(true);
    private readonly ObservableValue<bool> _locked = new(false);
    private readonly ObservableValue<bool> _profileOn = new(false);
    private readonly ObservableValue<double> _fan = new(30);
    private readonly ObservableValue<LocalisedText> _state = new(LocalisedText.Of("state", "normal"));
    private readonly FragileValue _fragile = new();
    private bool _boost;
    private int _clears;
    private string _leaked = "none";
    private IHostServices? _host;

    public ProbeResult Probe() => ProbeResult.Yes();

    public void Initialize(IHostServices host)
    {
        _host = host;
        File.WriteAllText(Path.Combine(host.DataDirectory, "credentials.json"), "{\"password\":\"" + Secret + "\"}");
        _mode.Changed += () => _state.Value = LocalisedText.Of("state", _mode.Value);

        var effect = new HardwareEffect("effect.limit");
        host.Commands.Register(new CommandInfo("get", "cmd.get") { Access = VerbAccess.ReadOnly },
            _ => CommandResult.Ok($"mode={_mode.Value} limit={_limit.Value.ToString(CultureInfo.InvariantCulture)} boost={_boost} clears={_clears}"));
        host.Commands.Register(new CommandInfo("break", "cmd.get") { Access = VerbAccess.ReadOnly }, _ => { _fragile.Broken = true; return CommandResult.Ok("broken"); });
        host.Commands.Register(new CommandInfo("leaked", "cmd.leaked") { Access = VerbAccess.ReadOnly }, _ => CommandResult.Ok("leaked=" + _leaked));
        host.Commands.Register(new CommandInfo("set", "cmd.set")
        {
            Access = VerbAccess.Writes,
            Effect = effect,
            Preview = args => LocalisedText.Of("preview.set", args.Count > 0 ? args[0] : "?"),
        }, async ctx =>
        {
            if (ctx.Args.Count != 1 || !int.TryParse(ctx.Args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return CommandResult.Usage("usage: set <n>");
            if (n == 99) return CommandResult.Failed("99 fails on purpose");
            var ok = await host.Approval.ConfirmAsync(effect, LocalisedText.Of("detail.set", _limit.Value, n), ctx.CancellationToken).ConfigureAwait(false);
            if (!ok) return CommandResult.Failed("declined");
            _limit.Value = n;
            return CommandResult.Ok("limit=" + n);
        });
        host.Commands.Register(new CommandInfo("ask", "cmd.ask") { Access = VerbAccess.Writes, Effect = effect }, async ctx =>
        {
            int asks = int.Parse(ctx.Args[0], CultureInfo.InvariantCulture), yes = 0;
            for (int i = 0; i < asks; i++)
                if (await host.Approval.ConfirmAsync(effect, LocalisedText.Of("detail.set", i, i + 1), ctx.CancellationToken).ConfigureAwait(false)) yes++;
            return CommandResult.Ok($"yes={yes}/{asks}");
        });
        host.Commands.Register(new CommandInfo("leak", "cmd.leak") { Access = VerbAccess.Writes, Effect = effect }, ctx =>
        {
            _leaked = "waiting";
            _ = Task.Run(async () =>
            {
                await Task.Delay(400).ConfigureAwait(false);   // after the action returned: the agent scope is closed, the owner must be asked normally
                try { _leaked = "yes=" + await host.Approval.ConfirmAsync(effect, null, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { _leaked = "error " + ex.GetType().Name; }
            });
            return CommandResult.Ok("started");
        });
    }

    public void Shutdown() { }

    public PageModel? GetPageModel(IHostServices host) => new()
    {
        Primary = new ChoiceRow("row.mode", new[] { new ChoiceOption("quiet", "mode.quiet"), new ChoiceOption("normal", "mode.normal"), new ChoiceOption("fast", "mode.fast") }, _mode)
        {
            HardwareEffect = new HardwareEffect("effect.mode"),
        },
        Summary = new PageSummary(_state),
        Groups = new[]
        {
            new RowGroup("group.basic", new Row[]
            {
                new ToggleRow("row.echo", _echo),
                new NumberRow("row.limit", _limit, 10, 100)
                {
                    Apply = ApplyMode.ApplyRevert,
                    HardwareEffect = new HardwareEffect("effect.limit"),
                    Unit = MetricUnit.Watt,
                    Validate = v => v == 13 ? LocalisedText.Of("limit.unlucky") : null,
                },
                new TextRow("row.label", _label) { MaxLength = 10 },
                new ShortcutRow("row.key", _key),
                new ValueRow("row.status", _status),
                new ToggleRow("row.dup", _twinA),
                new ToggleRow("row.dup", _twinB),
                new ToggleRow("row.locked", _locked) { Enabled = new ObservableValue<bool>(false), DescriptionKey = "row.locked.description" },
                new ButtonRow("row.boost", "button.boost", _ => { _boost = true; return Task.FromResult(ActionResult.Ok(LocalisedText.Of("boost.on"))); })
                {
                    HardwareEffect = new HardwareEffect("effect.boost"),
                    RevertAsync = _ => { _boost = false; return Task.FromResult(ActionResult.Ok(LocalisedText.Of("boost.off"))); },
                    RevertButtonKey = "button.boost-off",
                },
                new ButtonRow("row.clear", "button.clear", _ => { _clears++; return Task.FromResult(ActionResult.Ok(LocalisedText.Of("cleared"))); }) { ConfirmKey = "confirm.clear" },
                new InfoRow(Severity.Info, "row.info"),
                new CustomRow("secret-form", "row.secret"),
            }),
            new RowGroup("group.profiles", new Row[]
            {
                new ExpanderRow("row.profile", new Row[] { new NumberRow("row.fan", _fan, 0, 100) { Unit = MetricUnit.Percent } })
                {
                    HeaderRow = new ToggleRow("row.profile.on", _profileOn),
                },
                new ValueRow("row.fragile", _fragile),
            }),
        },
    };

    /// <summary>A value whose getter throws once the <c>break</c> verb ran: reading it faults the module.</summary>
    private sealed class FragileValue : IObservableValue<string>
    {
        public bool Broken { get; set; }
        public string Value
        {
            get => Broken ? throw new InvalidOperationException("fragile value broke on purpose") : "fine";
            set { }
        }
        public event Action? Changed { add { } remove { } }
    }
}
