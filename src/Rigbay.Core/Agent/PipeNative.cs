using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

[assembly: InternalsVisibleTo("Rigbay.Core.Tests")]

namespace Rigbay.Core.Agent;

/// <summary>The Win32 calls .NET does not offer: a pipe that refuses remote clients, the client's process, and the client's integrity level.</summary>
[SupportedOSPlatform("windows")]
internal static class PipeNative
{
    /// <summary>The integrity RID of an elevated token (<c>SECURITY_MANDATORY_HIGH_RID</c>).</summary>
    public const int HighIntegrity = 0x3000;
    public const int MediumIntegrity = 0x2000;

    private const uint PIPE_ACCESS_DUPLEX = 0x00000003;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const uint FILE_FLAG_FIRST_PIPE_INSTANCE = 0x00080000;
    private const uint PIPE_TYPE_BYTE = 0x0, PIPE_READMODE_BYTE = 0x0, PIPE_WAIT = 0x0, PIPE_REJECT_REMOTE_CLIENTS = 0x8;
    private const int PIPE_UNLIMITED_INSTANCES = 255;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenIntegrityLevel = 25;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    /// <summary>
    /// Creates one server instance of <paramref name="name"/> with <paramref name="security"/>, remote clients refused, overlapped.
    /// <paramref name="first"/> adds <c>FILE_FLAG_FIRST_PIPE_INSTANCE</c>: the call fails when anyone else already holds the name.
    /// </summary>
    public static NamedPipeServerStream CreateServer(string name, PipeSecurity security, bool first)
    {
        byte[] descriptor = security.GetSecurityDescriptorBinaryForm();
        var pin = GCHandle.Alloc(descriptor, GCHandleType.Pinned);
        try
        {
            var attributes = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = pin.AddrOfPinnedObject(),
                bInheritHandle = 0,
            };
            uint open = PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | (first ? FILE_FLAG_FIRST_PIPE_INSTANCE : 0);
            uint mode = PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS;
            var handle = CreateNamedPipe(@"\\.\pipe\" + name, open, mode, PIPE_UNLIMITED_INSTANCES, 65536, 65536, 0, ref attributes);
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
            try { return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle); }
            catch { handle.Dispose(); throw; }
        }
        finally { pin.Free(); }
    }

    /// <summary>The connected client's process id and image path; <see cref="AgentCaller.Unknown"/> when Windows does not say.</summary>
    public static AgentCaller Identify(NamedPipeServerStream pipe)
    {
        try
        {
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid)) return AgentCaller.Unknown;
            string path = "";
            using (var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid))
            {
                if (!process.IsInvalid)
                {
                    var text = new StringBuilder(1024);
                    int size = text.Capacity;
                    if (QueryFullProcessImageName(process, 0, text, ref size)) path = text.ToString(0, size);
                }
            }
            var name = path.Length > 0 ? Path.GetFileName(path) : "process " + pid;
            return new AgentCaller((int)pid, name, path, false);
        }
        catch (Exception) { return AgentCaller.Unknown; }
    }

    /// <summary>
    /// The client's integrity RID, read from its own token while impersonating it (<c>ImpersonateNamedPipeClient</c>, the thread token's
    /// <c>TokenIntegrityLevel</c>, <c>RevertToSelf</c>). 0 when it cannot be read (an anonymous client, nothing read yet): treated as untrusted.
    /// </summary>
    public static int ClientIntegrity(NamedPipeServerStream pipe)
    {
        int rid = 0;
        try
        {
            pipe.RunAsClient(() =>
            {
                if (!OpenThreadToken(GetCurrentThread(), TOKEN_QUERY, true, out var token)) return;
                using (token) rid = IntegrityOf(token);
            });
        }
        catch (Exception) { return 0; }
        return rid;
    }

    /// <summary>This process's own integrity RID (used by tests to know what the probe must answer).</summary>
    public static int ProcessIntegrity()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out var token)) return 0;
        using (token) return IntegrityOf(token);
    }

    public static string IntegrityName(int rid) => rid switch
    {
        >= 0x4000 => "system",
        >= HighIntegrity => "high",
        >= MediumIntegrity + 0x100 => "medium plus",
        >= MediumIntegrity => "medium",
        >= 0x1000 => "low",
        _ => "untrusted",
    };

    private static int IntegrityOf(SafeAccessTokenHandle token)
    {
        GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out int size);
        if (size <= 0) return 0;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, size, out _)) return 0;
            var sid = new SecurityIdentifier(Marshal.ReadIntPtr(buffer));   // TOKEN_MANDATORY_LABEL.Label.Sid, e.g. S-1-16-12288
            var text = sid.Value;
            return int.TryParse(text.AsSpan(text.LastIndexOf('-') + 1), out var rid) ? rid : 0;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint pipeMode, int maxInstances, int outBuffer, int inBuffer, uint defaultTimeout, ref SECURITY_ATTRIBUTES attributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenThreadToken(IntPtr thread, uint access, [MarshalAs(UnmanagedType.Bool)] bool openAsSelf, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass, IntPtr info, int length, out int returnLength);
}
