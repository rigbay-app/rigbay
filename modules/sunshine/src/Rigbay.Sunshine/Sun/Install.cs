using System.Globalization;

namespace Rigbay.Sunshine.Sun;

/// <summary>
/// Which program this module drives. Only Sunshine is supported; the service and program names are in one record so a fork with other names
/// (Apollo: <c>ApolloService</c>) would be one more value, not a search through the code.
/// </summary>
internal sealed record SunshineFlavour(string ServiceName, string ExeName, string ConfigFolder = "config")
{
    public static readonly SunshineFlavour Sunshine = new("SunshineService", "sunshine.exe");
}

/// <summary>Where this machine's Sunshine lives and which ports and files it names. Everything comes from the service and from <c>sunshine.conf</c>; no path is typed in code.</summary>
internal sealed record SunshineInstall(
    SunshineFlavour Flavour,
    string InstallDirectory,
    string ConfigDirectory,
    string ConfigFile,
    int StreamPort,
    int WebPort,
    string CertFile,
    string LogFile,
    string? MinLogLevel)
{
    public Uri WebUri => new($"https://localhost:{WebPort.ToString(CultureInfo.InvariantCulture)}/");

    /// <summary>
    /// True when this version writes the lines that tell when a client connects and disconnects: Sunshine's log level "info" (the default, 2) or a
    /// more detailed one. A level of "warning" or above hides them, and then no stream can be seen from the log.
    /// </summary>
    public bool LogShowsStreams => MinLogLevel is null || LogLevels.ShowsInfo(MinLogLevel);
}

internal static class LogLevels
{
    /// <summary>Sunshine accepts the words verbose, debug, info, warning, error, fatal, none and the numbers 0 to 6 (info is 2, the default).</summary>
    public static bool ShowsInfo(string value)
    {
        var v = value.Trim().ToLowerInvariant();
        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return n <= 2;
        return v is "verbose" or "debug" or "info";
    }
}

/// <summary>Reads <c>key = value</c> lines the way Sunshine's own file looks: blank lines and lines starting with # are skipped, the first = splits.</summary>
internal static class ConfParser
{
    public static Dictionary<string, string> Parse(string? text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(text)) return map;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            if (key.Length == 0) continue;
            map[key] = line[(eq + 1)..].Trim();
        }
        return map;
    }
}

internal sealed record ProbeOutcome(bool Supported, string ReasonKey, SunshineInstall? Install);

/// <summary>The read-only probe: does the service exist, where is Sunshine, and what does its configuration file say about ports and files.</summary>
internal static class InstallProbe
{
    public const int DefaultStreamPort = 47989;
    public const string DefaultCert = @"credentials\cacert.pem";
    public const string DefaultLog = "sunshine.log";

    public static ProbeOutcome Probe(IServiceControl services, IFiles files, SunshineFlavour flavour)
    {
        var service = services.Query(flavour.ServiceName);
        if (!service.Exists) return new ProbeOutcome(false, "probe.no-service", null);
        return new ProbeOutcome(true, "", Read(service, files, flavour));
    }

    /// <summary>Builds the install description from the service's image path and the configuration file. Missing keys take Sunshine's defaults.</summary>
    public static SunshineInstall Read(ServiceSnapshot service, IFiles files, SunshineFlavour flavour)
    {
        var exe = ProgramOf(service.ImagePath, files);
        var exeDir = exe is null ? "" : Path.GetDirectoryName(exe) ?? "";
        var installDir = exeDir;
        // The service program sits in <install>\tools\sunshinesvc.exe and starts <install>\sunshine.exe.
        if (exeDir.Length > 0 && string.Equals(Path.GetFileName(exeDir), "tools", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(exeDir);
            if (!string.IsNullOrEmpty(parent) && files.Exists(Path.Combine(parent, flavour.ExeName))) installDir = parent;
        }

        var configDir = installDir.Length == 0 ? flavour.ConfigFolder : Path.Combine(installDir, flavour.ConfigFolder);
        var configFile = Path.Combine(configDir, "sunshine.conf");
        var conf = ConfParser.Parse(files.ReadText(configFile));

        int port = conf.TryGetValue("port", out var p) && int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is >= 1024 and <= 65000 ? n : DefaultStreamPort;
        var cert = conf.TryGetValue("cert", out var c) && c.Length > 0 ? c : DefaultCert;
        var log = conf.TryGetValue("log_path", out var l) && l.Length > 0 ? l : DefaultLog;
        conf.TryGetValue("min_log_level", out var level);

        return new SunshineInstall(flavour, installDir, configDir, configFile, port, port + 1,
            Resolve(configDir, cert), Resolve(configDir, log), string.IsNullOrWhiteSpace(level) ? null : level);
    }

    /// <summary>A relative file name in <c>sunshine.conf</c> is relative to the configuration folder.</summary>
    internal static string Resolve(string configDir, string path)
    {
        path = path.Trim().Trim('"');
        return Path.IsPathRooted(path) ? path : Path.Combine(configDir, path);
    }

    /// <summary>The program of a service's image path: <c>"C:\Program Files\X\a.exe" -arg</c> or an unquoted path ending in .exe, with or without arguments.</summary>
    internal static string? ProgramOf(string imagePath, IFiles files)
    {
        var s = (imagePath ?? "").Trim();
        if (s.Length == 0) return null;
        if (s[0] == '"')
        {
            int end = s.IndexOf('"', 1);
            return end > 1 ? s[1..end] : null;
        }
        // Unquoted: the path may contain spaces. Take the shortest prefix that ends in .exe and exists; else up to the first .exe.
        int from = 0;
        while (true)
        {
            int at = s.IndexOf(".exe", from, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return s;
            var candidate = s[..(at + 4)];
            if (files.Exists(candidate) || at + 4 >= s.Length || s[at + 4] == ' ') return candidate;
            from = at + 4;
        }
    }
}
