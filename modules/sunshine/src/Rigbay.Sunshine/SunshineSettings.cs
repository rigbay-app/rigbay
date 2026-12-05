namespace Rigbay.Sunshine;

/// <summary>
/// The module's settings file (<c>%LOCALAPPDATA%\Rigbay\modules\sunshine\settings.json</c>, plain text): the owner's own choices for this page and nothing
/// from Sunshine. The web user name and password are NOT here: they are in their own DPAPI-protected file (<c>credentials.dat</c>) in the same folder.
/// </summary>
public sealed class SunshineSettings
{
    /// <summary>One notification when a device starts streaming and one when it stops. On by default.</summary>
    public bool NotifyStreaming { get; set; } = true;
}
