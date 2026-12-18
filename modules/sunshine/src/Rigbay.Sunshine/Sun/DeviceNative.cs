using System.Runtime.InteropServices;

namespace Rigbay.Sunshine.Sun;

/// <summary>
/// The device manager through cfgmgr32, for software display devices only. Each member refuses an instance ID that is not <c>ROOT\...</c> before it calls
/// Windows. A disable is polite (the driver may refuse), shows no UI and lasts until Windows restarts: the device's state at rest stays as it was installed.
/// </summary>
internal sealed class DeviceControl : IDeviceControl
{
    private const int CrSuccess = 0x00, CrNoSuchDevnode = 0x0D, CrRemoveVetoed = 0x17, CrBufferSmall = 0x1A, CrNeedRestart = 0x22, CrNotDisableable = 0x28;
    private const uint LocateNormal = 0x0;                     // CM_LOCATE_DEVNODE_NORMAL: present devices only
    private const uint IdListPresent = 0x100, IdListClass = 0x200;   // CM_GETIDLIST_FILTER_PRESENT | CM_GETIDLIST_FILTER_CLASS
    private const uint DisableUiNotOk = 0x4;                   // CM_DISABLE_UI_NOT_OK; polite, not persistent
    private const uint DnRootEnumerated = 0x1, DnStarted = 0x8, DnNeedRestart = 0x100, DnHasProblem = 0x400;
    private const uint ProblemNeedRestart = 14, ProblemDisabled = 22;
    private const uint PropTypeString = 0x12, PropTypeGuid = 0x0D;

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid FmtId;
        public uint Pid;
    }

    // DEVPKEY_Device_DeviceDesc (2), DEVPKEY_Device_ClassGuid (10), DEVPKEY_Device_FriendlyName (14).
    private static readonly Guid DeviceProps = new("a45c254e-df1c-4efd-8020-67d146a850e0");

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_PropertyW(uint devInst, ref DevPropKey key, out uint type, byte[]? buffer, ref uint size, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_ListW(string filter, char[] buffer, uint length, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Enable_DevNode(uint devInst, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Disable_DevNode(uint devInst, uint flags);

    public IReadOnlyList<DisplayDevice> ListSoftwareDisplays()
    {
        var filter = VddPolicy.DisplayClass.ToString("B");
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (CM_Get_Device_ID_List_SizeW(out uint length, filter, IdListClass | IdListPresent) != CrSuccess || length == 0) return Array.Empty<DisplayDevice>();
            var buffer = new char[length];
            int cr = CM_Get_Device_ID_ListW(filter, buffer, length, IdListClass | IdListPresent);
            if (cr == CrBufferSmall) continue;   // a device arrived in between
            if (cr != CrSuccess) return Array.Empty<DisplayDevice>();
            var list = new List<DisplayDevice>();
            foreach (var id in new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries))
                if (VddPolicy.IdAllowed(id) && Find(id) is { } device) list.Add(device);
            return list;
        }
        return Array.Empty<DisplayDevice>();
    }

    public DisplayDevice? Find(string instanceId)
    {
        if (!VddPolicy.IdAllowed(instanceId)) return null;
        if (CM_Locate_DevNodeW(out uint dn, instanceId, LocateNormal) != CrSuccess) return null;
        if (CM_Get_DevNode_Status(out uint status, out uint problem, dn, 0) != CrSuccess) return null;
        var name = StringProperty(dn, 14) ?? StringProperty(dn, 2) ?? instanceId;
        var classGuid = GuidProperty(dn, 10) ?? Guid.Empty;
        DeviceState state;
        if ((status & DnNeedRestart) != 0 || ((status & DnHasProblem) != 0 && problem == ProblemNeedRestart)) state = DeviceState.NeedsRestart;
        else if ((status & DnHasProblem) != 0 && problem == ProblemDisabled) state = DeviceState.Disabled;
        else if ((status & DnHasProblem) != 0) state = DeviceState.Problem;
        else state = (status & DnStarted) != 0 ? DeviceState.Started : DeviceState.Problem;
        return new DisplayDevice(instanceId, name, classGuid, (status & DnRootEnumerated) != 0, state, (status & DnHasProblem) != 0 ? (int)problem : 0);
    }

    public DeviceActionResult Enable(string instanceId) => Act(instanceId, dn => CM_Enable_DevNode(dn, 0));

    public DeviceActionResult Disable(string instanceId) => Act(instanceId, dn => CM_Disable_DevNode(dn, DisableUiNotOk));

    private DeviceActionResult Act(string instanceId, Func<uint, int> call)
    {
        // The whole allow-list again, on the device as Windows describes it now (class Display, root-enumerated), whoever asks.
        if (!VddPolicy.IdAllowed(instanceId)) return new DeviceActionResult(DeviceActionStatus.NotAllowed);
        var device = Find(instanceId);
        if (device is null) return new DeviceActionResult(DeviceActionStatus.NotFound);
        if (!VddPolicy.Allows(device)) return new DeviceActionResult(DeviceActionStatus.NotAllowed);
        int located = CM_Locate_DevNodeW(out uint dn, instanceId, LocateNormal);
        if (located == CrNoSuchDevnode) return new DeviceActionResult(DeviceActionStatus.NotFound, located);
        if (located != CrSuccess) return new DeviceActionResult(DeviceActionStatus.Failed, located);
        int cr = call(dn);
        return cr switch
        {
            CrSuccess => new DeviceActionResult(DeviceActionStatus.Done),
            CrNoSuchDevnode => new DeviceActionResult(DeviceActionStatus.NotFound, cr),
            CrRemoveVetoed or CrNotDisableable => new DeviceActionResult(DeviceActionStatus.Refused, cr),
            CrNeedRestart => new DeviceActionResult(DeviceActionStatus.NeedsRestart, cr),
            _ => new DeviceActionResult(DeviceActionStatus.Failed, cr),
        };
    }

    private static byte[]? Property(uint dn, uint pid, uint wantedType)
    {
        var key = new DevPropKey { FmtId = DeviceProps, Pid = pid };
        uint size = 0;
        int cr = CM_Get_DevNode_PropertyW(dn, ref key, out _, null, ref size, 0);
        if (cr != CrBufferSmall || size == 0 || size > 4096) return null;
        var buffer = new byte[size];
        cr = CM_Get_DevNode_PropertyW(dn, ref key, out uint type, buffer, ref size, 0);
        return cr == CrSuccess && type == wantedType ? buffer[..(int)size] : null;
    }

    private static string? StringProperty(uint dn, uint pid)
    {
        var bytes = Property(dn, pid, PropTypeString);
        if (bytes is null) return null;
        var text = System.Text.Encoding.Unicode.GetString(bytes).TrimEnd('\0');
        return text.Length == 0 ? null : text;
    }

    private static Guid? GuidProperty(uint dn, uint pid)
    {
        var bytes = Property(dn, pid, PropTypeGuid);
        return bytes is { Length: 16 } ? new Guid(bytes) : null;
    }
}
