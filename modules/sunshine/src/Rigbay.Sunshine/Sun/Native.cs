using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Rigbay.Sunshine.Sun;

/// <summary>The service control manager (advapi32), directly, with no extra package.</summary>
internal sealed class ServiceControl : IServiceControl
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryConfig = 0x0001, ServiceChangeConfig = 0x0002, ServiceQueryStatus = 0x0004, ServiceStart = 0x0010, ServiceStop = 0x0020;
    private const uint ServiceNoChange = 0xFFFFFFFF;
    private const uint ServiceControlStop = 0x00000001;
    private const int ErrorServiceDoesNotExist = 1060, ErrorServiceAlreadyRunning = 1056;

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryServiceConfig
    {
        public uint ServiceType, StartType, ErrorControl;
        public IntPtr BinaryPathName, LoadOrderGroup;
        public uint TagId;
        public IntPtr Dependencies, ServiceStartName, DisplayName;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, IntPtr buffer, uint size, out uint needed);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryServiceConfigW(IntPtr service, IntPtr buffer, uint size, out uint needed);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ChangeServiceConfigW(IntPtr service, uint serviceType, uint startType, uint errorControl, string? binaryPath,
        string? loadOrderGroup, IntPtr tagId, string? dependencies, string? startName, string? password, string? displayName);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool StartServiceW(IntPtr service, uint argc, IntPtr argv);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr service, uint control, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    public ServiceSnapshot Query(string serviceName)
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var svc = OpenServiceW(scm, serviceName, ServiceQueryConfig | ServiceQueryStatus);
            if (svc == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                if (error == ErrorServiceDoesNotExist) return ServiceSnapshot.Missing;
                throw new Win32Exception(error);
            }
            try
            {
                var state = ServiceState.Other;
                IntPtr buffer = Marshal.AllocHGlobal(256);
                try
                {
                    if (QueryServiceStatusEx(svc, 0, buffer, 256, out _))
                    {
                        // SERVICE_STATUS_PROCESS: type, current state, ...
                        state = Marshal.ReadInt32(buffer, 4) switch
                        {
                            1 => ServiceState.Stopped,
                            2 => ServiceState.StartPending,
                            3 => ServiceState.StopPending,
                            4 => ServiceState.Running,
                            _ => ServiceState.Other,
                        };
                    }
                }
                finally { Marshal.FreeHGlobal(buffer); }

                var start = StartKind.Other;
                string image = "";
                QueryServiceConfigW(svc, IntPtr.Zero, 0, out uint needed);   // ask for the size
                if (needed is > 0 and < 65536)
                {
                    IntPtr cfg = Marshal.AllocHGlobal((int)needed);
                    try
                    {
                        if (QueryServiceConfigW(svc, cfg, needed, out _))
                        {
                            var config = Marshal.PtrToStructure<QueryServiceConfig>(cfg);
                            start = config.StartType switch { 2 => StartKind.Automatic, 3 => StartKind.Manual, 4 => StartKind.Disabled, _ => StartKind.Other };
                            image = Marshal.PtrToStringUni(config.BinaryPathName) ?? "";
                        }
                    }
                    finally { Marshal.FreeHGlobal(cfg); }
                }
                return new ServiceSnapshot(true, state, start, image);
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    public int Start(string serviceName) => With(serviceName, ServiceStart, svc =>
    {
        if (StartServiceW(svc, 0, IntPtr.Zero)) return 0;
        int error = Marshal.GetLastWin32Error();
        return error == ErrorServiceAlreadyRunning ? 0 : error;
    });

    public int Stop(string serviceName) => With(serviceName, ServiceStop, svc => ControlService(svc, ServiceControlStop, out _) ? 0 : Marshal.GetLastWin32Error());

    public int SetStartKind(string serviceName, StartKind start)
    {
        uint kind = start switch { StartKind.Automatic => 2u, StartKind.Manual => 3u, _ => throw new ArgumentOutOfRangeException(nameof(start), "only Automatic and Manual can be set") };
        // Only the start type changes: every other argument is "no change".
        return With(serviceName, ServiceChangeConfig | ServiceQueryConfig, svc =>
            ChangeServiceConfigW(svc, ServiceNoChange, kind, ServiceNoChange, null, null, IntPtr.Zero, null, null, null, null) ? 0 : Marshal.GetLastWin32Error());
    }

    private static int With(string serviceName, uint access, Func<IntPtr, int> action)
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return Marshal.GetLastWin32Error();
        try
        {
            var svc = OpenServiceW(scm, serviceName, access);
            if (svc == IntPtr.Zero) return Marshal.GetLastWin32Error();
            try { return action(svc); }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }
}

/// <summary>Reads files, read only. It is only ever given paths that come from the service's image path and from <c>sunshine.conf</c>.</summary>
internal sealed class RealFiles : IFiles
{
    public bool Exists(string path)
    {
        try { return File.Exists(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    public string? ReadText(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    public byte[]? ReadBytes(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return memory.ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }
}

/// <summary>
/// The credentials, protected with Windows DPAPI for the current user plus an entropy value that belongs to this module, in one file in the module's own data
/// folder. Another Windows user cannot read the file, and neither can another program that does not pass the module's entropy. They are never in the settings,
/// the log, a note, a test fixture or a screenshot.
/// </summary>
internal sealed class DpapiCredentialStore : ICredentialStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Rigbay.Sunshine.credentials.v1");

    private readonly string _file;

    public DpapiCredentialStore(string dataDirectory) => _file = Path.Combine(dataDirectory, "credentials.dat");

    public bool Exists => File.Exists(_file);

    public Credentials? Load()
    {
        byte[] sealedBytes;
        try { sealedBytes = File.ReadAllBytes(_file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        byte[]? plain = null;
        try
        {
            plain = Dpapi.Transform(sealedBytes, Entropy, protect: false);
            if (plain is null) return null;
            using var doc = JsonDocument.Parse(plain);
            var user = doc.RootElement.GetProperty("u").GetString();
            var password = doc.RootElement.GetProperty("p").GetString();
            return string.IsNullOrEmpty(user) || string.IsNullOrEmpty(password) ? null : new Credentials(user, password);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
        finally { if (plain is not null) Array.Clear(plain); }
    }

    public void Save(Credentials credentials)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(new { u = credentials.User, p = credentials.Password });
        try
        {
            var sealedBytes = Dpapi.Transform(plain, Entropy, protect: true) ?? throw new IOException("Windows could not protect the credentials.");
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var temp = _file + ".tmp";
            File.WriteAllBytes(temp, sealedBytes);
            File.Move(temp, _file, overwrite: true);
        }
        finally { Array.Clear(plain); }
    }

    public void Forget()
    {
        try { if (File.Exists(_file)) File.Delete(_file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new IOException("The credentials file could not be removed.", e); }
    }
}

/// <summary>Windows DPAPI for the current user, no UI (CRYPTPROTECT_UI_FORBIDDEN), with an entropy value that belongs to one use of this module.</summary>
internal static class Dpapi
{
    private const uint UiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    public static byte[]? Transform(byte[] input, byte[] entropy, bool protect)
    {
        var inHandle = GCHandle.Alloc(input, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        var output = new DataBlob();
        try
        {
            var inBlob = new DataBlob { Size = input.Length, Data = inHandle.AddrOfPinnedObject() };
            var entropyBlob = new DataBlob { Size = entropy.Length, Data = entropyHandle.AddrOfPinnedObject() };
            bool ok = protect
                ? CryptProtectData(ref inBlob, null, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
            if (!ok) return null;
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        finally
        {
            if (output.Data != IntPtr.Zero)
            {
                // The protected or plain bytes Windows allocated: wipe, then free.
                var wipe = new byte[output.Size];
                Marshal.Copy(wipe, 0, output.Data, output.Size);
                LocalFree(output.Data);
            }
            inHandle.Free();
            entropyHandle.Free();
        }
    }
}

/// <summary>
/// The owner's approval of the virtual display rule, sealed with DPAPI (current user, entropy <c>Rigbay.Sunshine.vdd-approval.v1</c>) and stored as base64 in the
/// settings. A hand-edited settings file (a copied hash, another device's seal, any text) does not unseal to the rule text and so never counts as approved.
/// </summary>
internal sealed class DpapiApprovalSeal : IApprovalSeal
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Rigbay.Sunshine.vdd-approval.v1");

    public string? Seal(string text)
    {
        var sealedBytes = Dpapi.Transform(Encoding.UTF8.GetBytes(text), Entropy, protect: true);
        return sealedBytes is null ? null : Convert.ToBase64String(sealedBytes);
    }

    public string? Unseal(string? sealedText)
    {
        if (string.IsNullOrEmpty(sealedText) || sealedText.Length > 8192) return null;
        byte[] sealedBytes;
        try { sealedBytes = Convert.FromBase64String(sealedText); }
        catch (FormatException) { return null; }
        var plain = Dpapi.Transform(sealedBytes, Entropy, protect: false);
        return plain is null ? null : Encoding.UTF8.GetString(plain);
    }
}
