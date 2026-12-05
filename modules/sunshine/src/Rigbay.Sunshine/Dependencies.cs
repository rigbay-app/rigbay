using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine;

/// <summary>Everything the module takes from the machine, in one place. <see cref="Real"/> is the only code that names the real service and builds the real web client.</summary>
internal sealed class Dependencies
{
    public required IServiceControl Services { get; init; }
    public required IFiles Files { get; init; }
    public required IClock Clock { get; init; }
    public SunshineFlavour Flavour { get; init; } = SunshineFlavour.Sunshine;

    /// <summary>Where the credentials file lives: the module's own data folder is passed in.</summary>
    public required Func<string, ICredentialStore> Credentials { get; init; }

    /// <summary>The tail of the log named by the install.</summary>
    public required Func<SunshineInstall, ILogTail> LogTail { get; init; }

    /// <summary>The web client for this install, given a way to read the stored credentials.</summary>
    public required Func<SunshineInstall, IFiles, Func<Credentials?>, Action<string>?, ISunshineApi> Api { get; init; }

    /// <summary>False in tests: they call <see cref="SunshineModule.PollOnceAsync"/> themselves instead of waiting for a timer.</summary>
    public bool AutoPoll { get; init; } = true;

    public static Dependencies Real() => new()
    {
        Services = new ServiceControl(),
        Files = new RealFiles(),
        Clock = new SystemClock(),
        Credentials = dataDirectory => new DpapiCredentialStore(dataDirectory),
        LogTail = install => new FileLogTail(install.LogFile),
        Api = (install, files, credentials, log) =>
            new SunshineWebClient(install.WebUri, () => PinnedCertificate.FromPem(files.ReadText(install.CertFile)), credentials, log),
    };
}
