using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Rigbay.Sunshine.Sun;

// The virtual display rule (0.1.2): a software display device (an IddCx driver such as "Virtual Display Driver") is enabled while Sunshine runs,
// disabled while it is off, and taken off the desktop while Sunshine runs and nobody streams. Everything here is pure (no Windows call), so the
// rules are tested on fakes. Design: modules/sunshine/docs/VDD-DESIGN.md.

/// <summary>What the device manager says about one device.</summary>
internal enum DeviceState
{
    /// <summary>Enabled and its driver runs.</summary>
    Started,
    /// <summary>Disabled (problem 22, CM_PROB_DISABLED).</summary>
    Disabled,
    /// <summary>Windows wants a restart before the device changes (DN_NEED_RESTART or problem 14).</summary>
    NeedsRestart,
    /// <summary>Any other problem code, or not started without one.</summary>
    Problem,
}

/// <summary>One present device of the device tree. <see cref="RootEnumerated"/> is the status flag DN_ROOT_ENUMERATED (software, not a bus).</summary>
internal sealed record DisplayDevice(string InstanceId, string Name, Guid ClassGuid, bool RootEnumerated, DeviceState State, int ProblemCode = 0);

internal enum DeviceActionStatus
{
    Done,
    AlreadyThere,
    /// <summary>The device is not present (CR_NO_SUCH_DEVNODE).</summary>
    NotFound,
    /// <summary>The allow-list refused it; nothing was called.</summary>
    NotAllowed,
    /// <summary>The driver or Windows refused (CR_REMOVE_VETOED, CR_NOT_DISABLEABLE).</summary>
    Refused,
    /// <summary>Windows needs a restart to finish (CR_NEED_RESTART, or the status read back says so).</summary>
    NeedsRestart,
    Failed,
    /// <summary>Not called: the module is stopping.</summary>
    Stopping,
}

/// <summary><see cref="Code"/> is the CONFIGRET (CR_*) Windows gave, 0 when none.</summary>
internal sealed record DeviceActionResult(DeviceActionStatus Status, int Code = 0)
{
    public bool Ok => Status is DeviceActionStatus.Done or DeviceActionStatus.AlreadyThere;
}

/// <summary>Which devices the rule may name, list or touch. The only place that decides it.</summary>
internal static class VddPolicy
{
    /// <summary>GUID_DEVCLASS_DISPLAY: display adapters (the class of an IddCx virtual display, and of every real graphics card).</summary>
    public static readonly Guid DisplayClass = new("4d36e968-e325-11ce-bfc1-08002be10318");

    private static readonly Regex Shape = new(@"^ROOT\\[A-Za-z0-9_&.\-]+\\[A-Za-z0-9_&.\-]+$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// True for an instance ID of the form <c>ROOT\&lt;enumerator&gt;\&lt;instance&gt;</c>: a software-enumerated device. A <c>PCI\...</c> device (the real graphics
    /// cards: disabling one could leave the PC with no picture), a USB device or anything with odd characters is refused before any call is made.
    /// </summary>
    public static bool IdAllowed(string? instanceId) =>
        instanceId is { Length: > 5 and <= 200 } && instanceId.StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase) && Shape.IsMatch(instanceId);

    /// <summary>The whole check, on a fresh read: present, of class Display, a ROOT\ instance ID and root-enumerated.</summary>
    public static bool Allows(DisplayDevice? device) =>
        device is not null && IdAllowed(device.InstanceId) && device.ClassGuid == DisplayClass && device.RootEnumerated;

    /// <summary>
    /// The instance ID of a display adapter from its interface path as <c>DisplayConfigGetDeviceInfo(GET_ADAPTER_NAME)</c> gives it:
    /// <c>\\?\ROOT#DISPLAY#0000#{5b45201d-f2f2-4f3b-85bb-30ff1f953599}</c> is <c>ROOT\DISPLAY\0000</c>. Null when the path is not of that form.
    /// </summary>
    public static string? AdapterInstanceId(string? devicePath)
    {
        if (string.IsNullOrEmpty(devicePath)) return null;
        var path = devicePath.StartsWith(@"\\?\", StringComparison.Ordinal) ? devicePath[4..] : devicePath;
        int guid = path.LastIndexOf("#{", StringComparison.Ordinal);
        if (guid <= 0) return null;
        var id = path[..guid].Replace('#', '\\');
        return id.Length == 0 ? null : id;
    }

    public static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// What the owner approves for one device. The text names the device and the three actions; <see cref="Version"/> changes when a later version of the
/// module changes what the rule does, which ends every approval given before.
/// </summary>
internal static class VddRule
{
    public const string Version = "sunshine-vdd/1";

    public static string Text(string instanceId) => Version + "|device:" + instanceId.ToUpperInvariant() + "|enable-before-start|disable-after-stop|detach-while-idle";

    public static string Hash(string instanceId) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Text(instanceId)))).ToLowerInvariant();
}

/// <summary>Whether Sunshine holds a display configuration it applied for a stream, as far as its log tells.</summary>
internal enum HoldState
{
    /// <summary>Nothing applied, or the last revert went through.</summary>
    Free,
    /// <summary>Applied (or about to be: the API was busy and Sunshine retries), or a revert failed or could not run.</summary>
    Held,
    /// <summary>A revert started; it counts as done when no failure line follows within <see cref="DisplayHoldTracker.Settle"/>.</summary>
    RevertTried,
    /// <summary>The log does not say (it cannot be read, or it was replaced and its first line is not in what was read).</summary>
    Unknown,
}

/// <summary>
/// Follows Sunshine's display hold from its log. Sunshine 2026.914 writes "Display device configuration applied successfully." when it changed the layout for a
/// stream (src/display_device.cpp). A successful revert writes no line of its own: libdisplaydevice (src/windows/settings_manager_revert.cpp) writes "Trying to
/// revert applied display device settings. API is available: true" and returns Ok silently; only a failure writes an error and then Sunshine's
/// "Failed to revert display device configuration". So a revert counts as done when no failure line follows within <see cref="Settle"/>.
/// </summary>
internal sealed class DisplayHoldTracker
{
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(10);

    private static readonly Regex Line = new(@"^\[[^\]]*\]:\s*(?<level>Info|Warning|Error|Fatal):\s*(?<m>.*?)\s*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Failure lines of the revert path (libdisplaydevice settings_manager_revert.cpp at 6e9722f, and Sunshine's own warning).
    private static readonly string[] RevertFailures =
    {
        "Failed to revert display device configuration",
        "Retrieved current topology is invalid",
        "Trying to revert to an invalid initial topology",
        "Trying to revert modified settings using invalid topology",
        "Failed to change topology to:",
        "Failed to save reverted settings",
        "failed to revert topology in revertSettings",
    };

    private HoldState _state = HoldState.Unknown;
    private DateTimeOffset _triedAt;

    /// <summary>The hold now; a tried revert that nobody contradicted for <see cref="Settle"/> is free.</summary>
    public HoldState Now(DateTimeOffset now)
    {
        if (_state == HoldState.RevertTried && now - _triedAt >= Settle) _state = HoldState.Free;
        return _state;
    }

    /// <summary>The log was replaced or could not be read: nothing is known until Sunshine's first line or an apply or revert says so.</summary>
    public void Forget() => _state = HoldState.Unknown;

    /// <summary>Takes one line, read at <paramref name="seenAt"/> (the module's clock, not the line's time stamp).</summary>
    public void Apply(string line, DateTimeOffset seenAt)
    {
        var m = Line.Match(line);
        if (!m.Success) return;
        var text = m.Groups["m"].Value;

        if (text.StartsWith("Sunshine version:", StringComparison.Ordinal)) _state = HoldState.Free;   // a new process: a state left from before is reverted at start and says so below
        else if (text.StartsWith("Display device configuration applied successfully", StringComparison.Ordinal)) _state = HoldState.Held;
        else if (text.StartsWith("Display device configuration API is temporarily unavailable", StringComparison.Ordinal)) _state = HoldState.Held;
        else if (text.StartsWith("Trying to revert applied display device settings", StringComparison.Ordinal))
        {
            if (text.EndsWith("API is available: true", StringComparison.Ordinal)) { _state = HoldState.RevertTried; _triedAt = seenAt; }
            else _state = HoldState.Held;   // "API is available: false": Sunshine retries later
        }
        else if (RevertFailures.Any(f => text.StartsWith(f, StringComparison.Ordinal))) _state = HoldState.Held;   // whatever came before: the layout may still be Sunshine's
    }
}

// ------------------------------------------------------------------ the display layout

/// <summary>One active path: <see cref="AdapterId"/> is the instance ID of its adapter, <see cref="SourceMode"/> the index of its source mode (-1 when none).</summary>
internal sealed record ActivePath(int Index, string AdapterId, uint TargetId, int SourceMode, int X, int Y, int Width, int Height);

/// <summary>A display target Windows sees as connected (QDC_ALL_PATHS, target available), active or not.</summary>
internal sealed record ConnectedTarget(string AdapterId, uint TargetId);

/// <summary>One read of the display configuration. <see cref="Raw"/> is the native layer's own copy of the arrays, handed back to it to apply a plan.</summary>
internal sealed record LayoutRead(bool Ok, IReadOnlyList<ActivePath> Active, IReadOnlyList<ConnectedTarget> Connected, object? Raw = null)
{
    public static readonly LayoutRead Failed = new(false, Array.Empty<ActivePath>(), Array.Empty<ConnectedTarget>());

    public bool OnDesktop(string deviceId) => Active.Any(p => VddPolicy.Same(p.AdapterId, deviceId));

    public bool OthersConnected(string deviceId) => !HasUnknown && Connected.Any(t => !VddPolicy.Same(t.AdapterId, deviceId));

    /// <summary>
    /// A path or target on an adapter whose name Windows did not give (GET_ADAPTER_NAME failed, or a path of another form): it might be the device's own,
    /// so a read with one counts as not fully read: no disable, no detach.
    /// </summary>
    public bool HasUnknown => Active.Any(p => string.IsNullOrEmpty(p.AdapterId)) || Connected.Any(t => string.IsNullOrEmpty(t.AdapterId));

    /// <summary>The device's paths are the only active ones.</summary>
    public bool OnlyDisplay(string deviceId) => Active.Count > 0 && Active.All(p => VddPolicy.Same(p.AdapterId, deviceId));
}

/// <summary>Where one source mode goes.</summary>
internal sealed record SourcePlacement(int SourceMode, int X, int Y);

/// <summary>The paths to keep (indices into the read) and the new position of each source they use.</summary>
internal sealed record LayoutPlan(IReadOnlyList<int> KeepPaths, IReadOnlyList<SourcePlacement> Positions);

internal enum DetachVerdict
{
    /// <summary>A plan was made.</summary>
    Plan,
    /// <summary>The device has no active path: nothing to do.</summary>
    NotOnDesktop,
    /// <summary>The device is the only display: never left without one.</summary>
    OnlyDisplay,
    /// <summary>The device's source is the primary (at 0,0): the primary is kept, so nothing is done.</summary>
    Primary,
    /// <summary>The read failed or has no primary.</summary>
    Unreadable,
}

/// <summary>
/// The layout without the device, as Settings "Disconnect this display" would leave it: the primary keeps (0,0), every other source goes to its right in its
/// current left-to-right order with its top edge at 0. Modes, resolutions and refresh rates stay what they are.
/// </summary>
internal static class LayoutPlanner
{
    public static (DetachVerdict Verdict, LayoutPlan? Plan) Detach(LayoutRead read, string deviceId)
    {
        if (!read.Ok || read.HasUnknown) return (DetachVerdict.Unreadable, null);   // an unnamed adapter might be the device's own: never counted as another display
        if (!read.OnDesktop(deviceId)) return (DetachVerdict.NotOnDesktop, null);
        var keep = read.Active.Where(p => !VddPolicy.Same(p.AdapterId, deviceId)).ToList();
        if (keep.Count == 0) return (DetachVerdict.OnlyDisplay, null);

        // Sources the kept paths use (a clone shares one), each once.
        var sources = keep.Where(p => p.SourceMode >= 0).GroupBy(p => p.SourceMode).Select(g => g.First()).ToList();
        var primary = read.Active.FirstOrDefault(p => p.SourceMode >= 0 && p.X == 0 && p.Y == 0);
        if (primary is null) return (DetachVerdict.Unreadable, null);
        if (!sources.Any(s => s.SourceMode == primary.SourceMode)) return (DetachVerdict.Primary, null);   // only the device's paths use the primary source

        var positions = new List<SourcePlacement> { new(primary.SourceMode, 0, 0) };
        int x = primary.Width;
        foreach (var s in sources.Where(s => s.SourceMode != primary.SourceMode).OrderBy(s => s.X).ThenBy(s => s.Y))
        {
            positions.Add(new SourcePlacement(s.SourceMode, x, 0));
            x += s.Width;
        }
        return (DetachVerdict.Plan, new LayoutPlan(keep.Select(p => p.Index).ToList(), positions));
    }
}

/// <summary>Counts attempts in a sliding window: the <see cref="Max"/>th within <see cref="Window"/> pauses until <see cref="Reset"/>.</summary>
internal sealed class AttemptWindow
{
    public const int Max = 3;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private readonly List<DateTimeOffset> _at = new();

    public bool Paused { get; private set; }

    /// <summary>Records one attempt. Returns true when this one paused the window.</summary>
    public bool Add(DateTimeOffset now)
    {
        _at.RemoveAll(t => now - t > Window);
        _at.Add(now);
        if (Paused || _at.Count < Max) return false;
        Paused = true;
        return true;
    }

    public void Reset()
    {
        _at.Clear();
        Paused = false;
    }
}
