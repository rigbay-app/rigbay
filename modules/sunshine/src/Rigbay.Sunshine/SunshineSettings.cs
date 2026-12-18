namespace Rigbay.Sunshine;

/// <summary>
/// The module's settings file (<c>%LOCALAPPDATA%\Rigbay\modules\sunshine\settings.json</c>, plain text): the owner's own choices for this page and nothing
/// from Sunshine. The web user name and password are NOT here: they are in their own DPAPI-protected file (<c>credentials.dat</c>) in the same folder.
/// </summary>
public sealed class SunshineSettings
{
    /// <summary>One notification when a device starts streaming and one when it stops. On by default.</summary>
    public bool NotifyStreaming { get; set; } = true;

    /// <summary>The virtual display chosen for streaming: a device instance ID (ROOT\...), or empty for none.</summary>
    public string VddDevice { get; set; } = "";

    /// <summary>The owner turned the virtual display rule on. Counts only together with a matching <see cref="VddApproval"/>.</summary>
    public bool VddFollow { get; set; }

    /// <summary>The owner's approval of the rule for <see cref="VddDevice"/>: its hash sealed with DPAPI (base64). Anything else counts as not approved.</summary>
    public string VddApproval { get; set; } = "";

    /// <summary>When the rule disabled the device: the start time of that Windows session (UTC ticks), so the device is enabled again when the rule ends. 0 = it did not.</summary>
    public long VddDisabledBoot { get; set; }

    /// <summary>The device the rule disabled (with <see cref="VddDisabledBoot"/>): only this one is ever enabled again when the rule ends.</summary>
    public string VddDisabledDevice { get; set; } = "";

    /// <summary>Windows answered "restart required" in the Windows session that started at this time (UTC ticks): nothing more is tried until it restarts. 0 = no.</summary>
    public long VddRestartBoot { get; set; }
}
