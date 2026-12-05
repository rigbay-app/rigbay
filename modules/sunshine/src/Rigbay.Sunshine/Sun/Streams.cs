using System.Text;
using System.Text.RegularExpressions;

namespace Rigbay.Sunshine.Sun;

/// <summary>
/// Tells from Sunshine's own log how many clients are streaming. Why the log: this version's web API has no field for it (checked in confighttp.cpp:
/// the only status calls are the paired-client list and the pending pairings), the plain-HTTP <c>serverinfo</c> on the stream port says only that an
/// app is running (it stays "busy" after a client leaves) and is not on the web port the module is allowed to use, and a stream is carried by UDP,
/// so the TCP connections show nothing while it runs. The log has one line each time a client joins or leaves the control stream
/// (<c>CLIENT CONNECTED</c>, <c>CLIENT DISCONNECTED</c>) at the default level "info". When the level hides them the module says so and publishes nothing for it.
/// </summary>
internal sealed class StreamTracker
{
    // [2026-11-29 11:11:06.029]: Info: CLIENT CONNECTED
    private static readonly Regex InfoLine = new(@"^\[[^\]]*\]:\s*Info:\s*(?<m>.*?)\s*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Clients on the control stream now (joined minus left, never below zero).</summary>
    public int Connected { get; private set; }

    public bool Streaming => Connected > 0;

    public void Reset() => Connected = 0;

    /// <summary>Takes one line of the log. Returns true when the count changed.</summary>
    public bool Apply(string line)
    {
        var m = InfoLine.Match(line);
        if (!m.Success) return false;
        var text = m.Groups["m"].Value;
        int before = Connected;

        if (text.Equals("CLIENT CONNECTED", StringComparison.Ordinal)) Connected++;
        else if (text.Equals("CLIENT DISCONNECTED", StringComparison.Ordinal)) Connected = Math.Max(0, Connected - 1);
        // A client that vanished without saying goodbye: "<address>: Ping Timeout" and its session is stopped (no DISCONNECTED line follows).
        else if (text.EndsWith(": Ping Timeout", StringComparison.Ordinal)) Connected = Math.Max(0, Connected - 1);
        // The first lines of a new log: Sunshine just started, nobody can be connected.
        else if (text.StartsWith("Sunshine version:", StringComparison.Ordinal)) Connected = 0;

        return Connected != before;
    }
}

/// <summary>
/// Reads the end of a file that another program keeps writing: opened with <c>FileShare.ReadWrite</c> so Sunshine is never blocked, only new bytes are read,
/// a line is handed out only when it is complete, and a log that was replaced (Sunshine restarted, the old one was renamed) or cut short starts over.
/// </summary>
internal sealed class FileLogTail : ILogTail
{
    internal const long InitialWindow = 2 * 1024 * 1024;
    private const int IdentityBytes = 64;

    private readonly string _path;
    private long _position;
    private byte[]? _identity;
    private byte[] _carry = Array.Empty<byte>();
    private bool _known;

    public FileLogTail(string path) => _path = path;

    public LogRead ReadNew()
    {
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = stream.Length;
            var identity = ReadIdentity(stream, length);
            bool restarted = false;

            if (!_known || length < _position || !Compatible(_identity, identity))
            {
                restarted = true;
                _position = Math.Max(0, length - InitialWindow);
                _carry = Array.Empty<byte>();
                _known = true;
                _identity = identity;
                // Starting inside the file: the first line is cut, so skip to the next line start.
                if (_position > 0) _carry = SkipPartialLine(stream, ref _position, length);
            }
            else if (identity.Length > (_identity?.Length ?? 0)) _identity = identity;

            if (length == _position) return new LogRead(Array.Empty<string>(), restarted, true);

            long start = _position;
            if (length - start > InitialWindow) start = length - InitialWindow;   // far behind: only the newest part matters
            stream.Seek(start, SeekOrigin.Begin);
            var chunk = new byte[length - start];
            int read = 0;
            while (read < chunk.Length)
            {
                int n = stream.Read(chunk, read, chunk.Length - read);
                if (n <= 0) break;
                read += n;
            }
            _position = start + read;

            var all = new byte[_carry.Length + read];
            Buffer.BlockCopy(_carry, 0, all, 0, _carry.Length);
            Buffer.BlockCopy(chunk, 0, all, _carry.Length, read);
            int lastNewline = Array.LastIndexOf(all, (byte)'\n');
            if (lastNewline < 0) { _carry = all; return new LogRead(Array.Empty<string>(), restarted, true); }
            _carry = all[(lastNewline + 1)..];

            var text = Encoding.UTF8.GetString(all, 0, lastNewline);
            var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToArray();
            return new LogRead(lines, restarted, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The log is not there (yet) or cannot be read: next time it appears it counts as a new file.
            bool was = _known;
            _known = false;
            return new LogRead(Array.Empty<string>(), was, false);
        }
    }

    private static byte[] ReadIdentity(FileStream stream, long length)
    {
        int n = (int)Math.Min(IdentityBytes, length);
        var buffer = new byte[n];
        stream.Seek(0, SeekOrigin.Begin);
        int read = 0;
        while (read < n)
        {
            int got = stream.Read(buffer, read, n - read);
            if (got <= 0) break;
            read += got;
        }
        return read == n ? buffer : buffer[..read];
    }

    /// <summary>The first bytes of a log are Sunshine's own start-up line, so a file whose beginning is not the beginning we saw is another file. A growing file only gets longer.</summary>
    private static bool Compatible(byte[]? old, byte[] now)
    {
        if (old is null) return false;
        int n = Math.Min(old.Length, now.Length);
        for (int i = 0; i < n; i++) if (old[i] != now[i]) return false;
        return true;
    }

    private static byte[] SkipPartialLine(FileStream stream, ref long position, long length)
    {
        stream.Seek(position, SeekOrigin.Begin);
        var window = new byte[Math.Min(4096, length - position)];
        int n = stream.Read(window, 0, window.Length);
        int newline = Array.IndexOf(window, (byte)'\n', 0, n);
        if (newline < 0) return Array.Empty<byte>();
        position += newline + 1;
        return Array.Empty<byte>();
    }
}
