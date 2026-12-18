using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Rigbay.Sunshine.Tests;

/// <summary>What the code can and cannot say: the files it never opens, the one place each risky thing happens, the manifest and the icons.</summary>
public class HygieneTests
{
    private static string SourceFolder => Path.Combine(AppContext.BaseDirectory, "source");
    private static IEnumerable<string> SourceFiles => Directory.GetFiles(SourceFolder, "*.cs", SearchOption.AllDirectories);
    private static string Name(string path) => Path.GetFileName(path);

    /// <summary>The code of a file without comment lines (a line that starts with // or ///).</summary>
    private static string Code(string path) => string.Join("\n", File.ReadAllLines(path).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    private static IEnumerable<(string File, string Code)> AllCode => SourceFiles.Select(f => (Name(f), Code(f)));

    [Fact]
    public void The_source_is_there_to_be_scanned()
    {
        Assert.True(SourceFiles.Count() >= 14);
        Assert.Contains(SourceFiles, f => Name(f) == "WebClient.cs");
    }

    // ------------------------------------------------------------------ files Sunshine keeps private

    [Fact]
    public void The_code_never_names_the_private_key_or_the_state_file()
    {
        // The task: never read sunshine_state.json or credentials\cakey.pem. The code names neither (comments aside), so it cannot open them.
        foreach (var (file, code) in AllCode)
        {
            foreach (var word in new[] { "sunshine_state", "cakey", "privkey", "file_state", ".key\"", "PRIVATE KEY", "ExportPkcs8", "ExportRSAPrivateKey", "PrivateKey" })
                Assert.False(code.Contains(word, StringComparison.OrdinalIgnoreCase), $"{file} mentions '{word}'");
        }
    }

    [Fact]
    public void The_module_reads_only_the_configuration_the_certificate_and_the_log_and_writes_only_its_own_credentials_file()
    {
        // Reading: Native.cs (RealFiles, the DPAPI file), Streams.cs (the log tail). Nobody else opens a file.
        var openers = new[] { "File.Read", "File.Open", "File.ReadLines", "File.Copy", "File.Move", "File.Write", "File.Append", "File.Delete", "FileStream", "StreamReader", "StreamWriter", "Directory.Delete" };
        foreach (var (file, code) in AllCode.Where(c => c.File is not ("Native.cs" or "Streams.cs")))
            foreach (var word in openers)
                Assert.False(code.Contains(word, StringComparison.Ordinal), $"{file} uses {word}");

        // Writing: only the credentials file of Native.cs. Nothing in Sunshine's folders is written or deleted by the module.
        var native = AllCode.Single(c => c.File == "Native.cs").Code;
        Assert.Single(Regex.Matches(native, @"File\.WriteAllBytes"));
        Assert.DoesNotContain("File.WriteAllText", native);
        var streams = AllCode.Single(c => c.File == "Streams.cs").Code;
        Assert.DoesNotContain("FileAccess.Write", streams);
        Assert.DoesNotContain("FileMode.Create", streams);
        Assert.Contains("FileAccess.Read", streams);
    }

    [Fact]
    public void Sunshines_configuration_and_apps_are_changed_only_through_its_web_interface()
    {
        foreach (var (file, code) in AllCode)
            Assert.DoesNotContain("apps.json", code);
        var named = AllCode.Where(c => c.Code.Contains("\"sunshine.conf\"", StringComparison.Ordinal)).Select(c => c.File).ToList();
        Assert.Equal(new[] { "Install.cs" }, named);
    }

    // ------------------------------------------------------------------ the one place

    [Fact]
    public void Http_is_made_in_the_web_client_only_and_only_to_localhost()
    {
        foreach (var (file, code) in AllCode.Where(c => c.File != "WebClient.cs"))
        {
            Assert.DoesNotContain("HttpClient", code);
            Assert.DoesNotContain("SocketsHttpHandler", code);
            Assert.DoesNotContain("WebRequest", code);
            Assert.DoesNotContain("TcpClient", code);
            Assert.DoesNotContain("Socket(", code);
        }
        foreach (var (file, code) in AllCode)
        {
            Assert.DoesNotContain("http://", Regex.Replace(code, @"http://schemas\.microsoft\.com/[A-Za-z0-9/]*", ""));   // the XAML namespace of the Connect form is not an address
            Assert.DoesNotContain("127.0.0.1", code);
            Assert.DoesNotContain("0.0.0.0", code);
            foreach (Match m in Regex.Matches(code, "\"(https://[^\"]*)\""))
                Assert.True(m.Groups[1].Value.StartsWith("https://localhost", StringComparison.Ordinal) || m.Groups[1].Value is "https://docs.lizardbyte.dev/projects/sunshine/" or "https://moonlight-stream.org/", $"{file}: {m.Value}");
        }
        var web = AllCode.Single(c => c.File == "WebClient.cs").Code;
        Assert.Contains("UseProxy = false", web);
        Assert.Contains("AllowAutoRedirect = false", web);
        Assert.Contains("RemoteCertificateValidationCallback", web);
        Assert.DoesNotContain("ServerCertificateCustomValidationCallback", web);
        Assert.DoesNotContain("DangerousAcceptAnyServerCertificateValidator", web);
        Assert.DoesNotContain("return true;", Regex.Match(web, @"private bool ValidateServerCertificate[\s\S]*?\n    }").Value);
    }

    [Fact]
    public void The_only_endpoints_are_the_web_interfaces_api_and_never_the_stream_port_calls()
    {
        var web = AllCode.Single(c => c.File == "WebClient.cs").Code;
        var paths = Regex.Matches(web, "\"(api/[^\"]*)\"").Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.NotEmpty(paths);
        var literals = Regex.Matches(web, "\"([^\"\n]*)\"").Select(m => m.Groups[1].Value).ToList();
        foreach (var word in new[] { "serverinfo", "launch", "resume", "appasset", "applist", "pair?", "unpair?" })
            Assert.DoesNotContain(literals, l => l.Contains(word, StringComparison.OrdinalIgnoreCase));   // the Moonlight protocol on the stream port is not this module's business
    }

    [Fact]
    public void A_process_is_started_in_one_place_to_open_the_localhost_page_and_never_through_a_shell()
    {
        foreach (var (file, code) in AllCode)
        {
            bool starts = code.Contains("Process.Start", StringComparison.Ordinal) || code.Contains("ProcessStartInfo", StringComparison.Ordinal);
            if (file == "SunshineModule.Page.cs")
            {
                Assert.Single(Regex.Matches(code, "Process\\.Start"));
                Assert.Contains("install.WebUri.AbsoluteUri", code);
                Assert.DoesNotContain("cmd.exe", code);
                Assert.DoesNotContain("powershell", code, StringComparison.OrdinalIgnoreCase);
            }
            else Assert.False(starts, file + " starts a process");
        }
    }

    [Fact]
    public void Services_are_started_stopped_and_reconfigured_only_in_the_native_layer_and_asked_for_only_by_the_service_manager()
    {
        foreach (var (file, code) in AllCode.Where(c => c.File != "Native.cs"))
        {
            Assert.DoesNotContain("ControlService", code);
            Assert.DoesNotContain("StartService", code);
            Assert.DoesNotContain("ChangeServiceConfig", code);
            Assert.DoesNotContain("DeleteService", code);
            Assert.DoesNotContain("CreateService", code);
        }
        foreach (var (file, code) in AllCode.Where(c => c.File is not ("Native.cs" or "Contracts.cs" or "ServiceManager.cs")))
        {
            // DisplayNative.cs starts the thread of its hidden window: that is not the service.
            var checkedCode = code.Replace("Process.Start(", "").Replace(file == "DisplayNative.cs" ? "_thread.Start(" : "\0", "");
            Assert.False(Regex.IsMatch(checkedCode, @"\.(Start|Stop|SetStartKind)\("), $"{file} calls the service control directly");
        }
        Assert.DoesNotContain("Registry", string.Join("\n", AllCode.Select(c => c.Code)));
        Assert.DoesNotContain("Environment.Exit", string.Join("\n", AllCode.Select(c => c.Code)));
    }

    [Fact]
    public void The_service_name_is_in_one_record_and_the_program_names_nowhere_else()
    {
        var all = AllCode.ToList();
        Assert.Equal(new[] { "Install.cs" }, all.Where(c => c.Code.Contains("\"SunshineService\"", StringComparison.Ordinal)).Select(c => c.File));
        Assert.Equal(new[] { "Install.cs" }, all.Where(c => c.Code.Contains("\"sunshine.exe\"", StringComparison.Ordinal)).Select(c => c.File));
    }

    // ------------------------------------------------------------------ secrets

    [Fact]
    public void The_password_is_read_only_where_it_is_sent_or_sealed_and_never_written_to_a_log_or_a_message()
    {
        foreach (var (file, code) in AllCode)
        {
            if (file is not ("WebClient.cs" or "Native.cs" or "Contracts.cs"))
                Assert.False(Regex.IsMatch(code, @"\.Password\b"), $"{file} reads a password");

            // No log line, text or toast names the secret.
            foreach (var line in code.Split('\n').Where(l => l.Contains("Log.", StringComparison.Ordinal) || l.Contains("_log?", StringComparison.Ordinal) || l.Contains("Toast", StringComparison.Ordinal) || l.Contains("Literal(", StringComparison.Ordinal)))
            {
                Assert.False(Regex.IsMatch(line, @"\bpassword\b|\.User\b|Credentials\(|\bcreds\b", RegexOptions.IgnoreCase), $"{file}: {line.Trim()}");
            }
        }
    }

    [Fact]
    public void Credentials_are_sealed_with_dpapi_for_the_current_user_with_the_modules_own_entropy_and_no_prompt()
    {
        var native = AllCode.Single(c => c.File == "Native.cs").Code;
        Assert.Contains("CryptProtectData", native);
        Assert.Contains("CryptUnprotectData", native);
        Assert.Contains("Rigbay.Sunshine.credentials.v1", native);
        Assert.Contains("UiForbidden", native);
        Assert.DoesNotContain("CRYPTPROTECT_LOCAL_MACHINE", native, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LocalMachine", native);
    }

    [Fact]
    public void The_settings_file_has_the_choices_and_a_sealed_approval_and_no_secret()
    {
        var props = typeof(SunshineSettings).GetProperties().Select(p => p.Name).ToList();
        Assert.Equal(new[] { "NotifyStreaming", "VddDevice", "VddFollow", "VddApproval", "VddDisabledBoot", "VddDisabledDevice", "VddRestartBoot" }, props);
        // The approval is stored only as the seal's output; the rule's hash is compared after unsealing, never stored in the clear.
        var vdd = AllCode.Single(c => c.File == "SunshineModule.Vdd.cs").Code;
        Assert.Contains("_settings.VddApproval = sealedHash", vdd);
        Assert.DoesNotContain("VddApproval = VddRule", vdd);
    }

    // ------------------------------------------------------------------ the virtual display: devices and the layout

    private static readonly string[] AllowedLibraries = { "advapi32.dll", "crypt32.dll", "kernel32.dll", "cfgmgr32.dll", "user32.dll" };

    [Fact]
    public void Native_calls_go_to_the_listed_windows_libraries_only()
    {
        foreach (var (file, code) in AllCode)
        {
            foreach (Match m in Regex.Matches(code, @"(DllImport|LibraryImport)\(\s*""(?<lib>[^""]+)"""))
                Assert.Contains(m.Groups["lib"].Value.ToLowerInvariant(), AllowedLibraries);
            if (file is not ("Native.cs" or "DeviceNative.cs" or "DisplayNative.cs"))
                Assert.False(Regex.IsMatch(code, @"DllImport|LibraryImport|NativeLibrary"), file + " calls native code");
        }
    }

    [Fact]
    public void Devices_are_enabled_and_disabled_in_one_native_file_and_never_for_good()
    {
        foreach (var (file, code) in AllCode)
        {
            foreach (var word in new[] { "CM_DISABLE_PERSIST", "CM_DISABLE_ABSOLUTE", "CM_DISABLE_HARDWARE", "CM_Uninstall", "CM_Set_DevNode", "SetupDi", "DiInstall", "pnputil", "devcon" })
                Assert.False(code.Contains(word, StringComparison.OrdinalIgnoreCase), $"{file} names {word}");
            bool callsDevNode = code.Contains("CM_Enable_DevNode", StringComparison.Ordinal) || code.Contains("CM_Disable_DevNode", StringComparison.Ordinal);
            Assert.True(!callsDevNode || file == "DeviceNative.cs", file + " enables or disables a device");
            bool asks = Regex.IsMatch(code, @"Devices\.(Enable|Disable)\(");
            Assert.True(!asks || file == "SunshineModule.Vdd.cs", file + " asks for a device change");
        }
        var device = AllCode.Single(c => c.File == "DeviceNative.cs").Code;
        Assert.Contains("DisableUiNotOk = 0x4", device);   // the one flag: polite, so a device in use refuses
        Assert.Contains("VddPolicy.Allows(device)", device);   // the native layer refuses a device the allow-list refuses, whoever asks
    }

    [Fact]
    public void The_display_layout_is_changed_in_one_native_file_by_dropping_paths_only()
    {
        foreach (var (file, code) in AllCode)
        {
            foreach (var word in new[] { "ChangeDisplaySettings", "SDC_TOPOLOGY", "SdcTopology", "FORCE_MODE_ENUMERATION", "ForceModeEnumeration", "SDC_RESET", "SdcReset", "0x1000" })
                Assert.False(code.Contains(word, StringComparison.OrdinalIgnoreCase), $"{file} names {word}");
            bool sets = code.Contains("SetDisplayConfig", StringComparison.Ordinal);
            Assert.True(!sets || file == "DisplayNative.cs", file + " calls SetDisplayConfig");
            bool asks = Regex.IsMatch(code, @"Layout\.(Apply|Validate)\(");
            Assert.True(!asks || file == "SunshineModule.Vdd.cs", file + " asks for a layout change");
        }
        var display = AllCode.Single(c => c.File == "DisplayNative.cs").Code;
        Assert.Contains("SdcUseSuppliedDisplayConfig = 0x20, SdcValidate = 0x40, SdcApply = 0x80, SdcSaveToDatabase = 0x200, SdcAllowChanges = 0x400", display);
    }

    [Fact]
    public void The_password_box_is_cleared_before_anything_else_happens_and_the_click_cannot_throw()
    {
        var form = AllCode.Single(c => c.File == "ConnectForm.cs").Code;
        int clear = form.IndexOf("Set(_passwordBox, \"Password\", \"\")", StringComparison.Ordinal);
        int submit = form.IndexOf("_submit(", StringComparison.Ordinal);
        Assert.True(clear > 0 && submit > clear, "the box is emptied before the check starts");
        Assert.Contains("catch (Exception)", form);
        Assert.Contains("PasswordBox", form);   // a masked box, not a text box
        Assert.DoesNotContain("TextBox x:Name=\"PasswordBox\"", form);
    }

    // ------------------------------------------------------------------ manifest and files

    private static JsonElement Manifest() => JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "module", "module.json"))).RootElement.Clone();

    [Fact]
    public void The_manifest_is_valid_and_within_the_hosts_limits()
    {
        var m = Manifest();
        Assert.Equal(1, m.GetProperty("manifestVersion").GetInt32());
        Assert.Equal("sunshine", m.GetProperty("id").GetString());
        Assert.Matches(@"^\d+\.\d+\.\d+$", m.GetProperty("version").GetString());
        Assert.Equal("network", m.GetProperty("group").GetString());
        Assert.Equal(">=0.1.4 <0.2", m.GetProperty("hostApi").GetString());
        Assert.InRange(m.GetProperty("name").GetString()!.Length, 1, 60);
        Assert.InRange(m.GetProperty("description").GetString()!.Length, 1, 200);
        Assert.Equal(typeof(SunshineModule).FullName, m.GetProperty("entry").GetProperty("type").GetString());
        Assert.Equal(typeof(SunshineModule).Assembly.GetName().Name + ".dll", m.GetProperty("entry").GetProperty("assembly").GetString());
        Assert.Equal("icon.svg", m.GetProperty("icon").GetString());
        Assert.False(m.TryGetProperty("probePaths", out _), "the install folder is read from the service, not guessed");
        foreach (var field in new[] { "network", "registry", "services" })
            foreach (var entry in m.GetProperty("requires").GetProperty(field).EnumerateArray())
                Assert.InRange(entry.GetString()!.Length, 1, 200);
    }

    [Fact]
    public void The_manifest_declares_what_the_module_really_touches()
    {
        var m = Manifest();
        Assert.True(m.GetProperty("requires").GetProperty("admin").GetBoolean());
        Assert.Empty(m.GetProperty("requires").GetProperty("registry").EnumerateArray());
        var services = m.GetProperty("requires").GetProperty("services").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Equal(3, services.Count);
        Assert.StartsWith("SunshineService", services[0]);
        Assert.Contains(@"ROOT\ only, never a graphics card", services[1]);
        Assert.Contains("only after you approve the rule", services[1]);
        Assert.StartsWith("Windows display layout", services[2]);
        Assert.Contains("only after you approve the rule", services[2]);
        var network = Assert.Single(m.GetProperty("requires").GetProperty("network").EnumerateArray().Select(e => e.GetString()!));
        Assert.Contains("https://localhost", network);
        Assert.Contains("certificate", network);
    }

    [Theory]
    [InlineData("icon.svg")]
    [InlineData("icon-glyph.svg")]
    [InlineData("icon-unsupported.svg")]
    public void The_icons_are_plain_drawings_the_host_accepts(string file)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "module", file);
        Assert.True(File.Exists(path), file);
        var text = File.ReadAllText(path);
        var doc = XDocument.Parse(text);   // well-formed
        Assert.DoesNotContain("<script", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<image", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<style", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("url(", text);
        if (file != "icon-glyph.svg") Assert.Equal("0 0 208 208", doc.Root!.Attribute("viewBox")!.Value);
    }

    [Fact]
    public void The_name_and_description_in_the_language_files_match_the_manifest()
    {
        var m = Manifest();
        var en = FakeLocalisation.Load("en");
        Assert.Equal(m.GetProperty("name").GetString(), en["module.sunshine.name"]);
        Assert.Equal(m.GetProperty("description").GetString(), en["module.sunshine.description"]);
        var vi = FakeLocalisation.Load("vi");
        Assert.Equal("Stream game", vi["module.sunshine.name"]);
    }

    [Fact]
    public void The_manifest_the_sources_and_the_language_files_name_no_real_address_or_account()
    {
        var files = SourceFiles.Concat(Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "lang"))).Append(Path.Combine(AppContext.BaseDirectory, "module", "module.json"));
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            // Only documentation addresses (RFC 5737: 192.0.2.x, 198.51.100.x, 203.0.113.x) and the loopback in a comment are allowed.
            foreach (Match m in Regex.Matches(text, @"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b"))
                Assert.True(m.Value.StartsWith("192.0.2.", StringComparison.Ordinal) || m.Value.StartsWith("198.51.100.", StringComparison.Ordinal) || m.Value.StartsWith("203.0.113.", StringComparison.Ordinal) || m.Value.StartsWith("2026.", StringComparison.Ordinal) || m.Value == "127.0.0.1", $"{Name(file)}: {m.Value}");
        }
    }

    // ------------------------------------------------------------------ language

    [Fact]
    public void Every_key_starts_with_the_module_prefix_and_vietnamese_has_its_marks()
    {
        var en = FakeLocalisation.Load("en");
        Assert.All(en.Keys, k => Assert.StartsWith("module.sunshine.", k));
        var vi = FakeLocalisation.Load("vi");
        Assert.Matches("[àáảãạăằắẳẵặâầấẩẫậèéẻẽẹêềếểễệìíỉĩịòóỏõọôồốổỗộơờớởỡợùúủũụưừứửữựỳýỷỹỵđ]", vi["module.sunshine.row.on.help"]);
        Assert.All(new[] { "module.sunshine.name", "module.sunshine.row.on.header" }, k => Assert.False(string.IsNullOrWhiteSpace(vi[k])));
    }

    [Fact]
    public void Every_problem_and_approval_text_is_a_plain_sentence_in_both_languages()
    {
        foreach (var language in new[] { "en", "vi" })
        {
            var lang = FakeLocalisation.Load(language);
            foreach (var key in lang.Keys.Where(k => k.StartsWith("module.sunshine.err.", StringComparison.Ordinal) || k.StartsWith("module.sunshine.effect.", StringComparison.Ordinal) || k.StartsWith("module.sunshine.detail.", StringComparison.Ordinal)))
                Assert.True(lang[key].Length > 14, key);
        }
    }

    [Fact]
    public void The_approval_texts_say_that_turning_off_ends_a_stream_and_that_a_restart_does()
    {
        var en = FakeLocalisation.Load("en");
        foreach (var key in new[] { "effect.turn-off-streaming", "detail.turn-off-streaming", "effect.page-toggle-streaming", "detail.restart-streaming", "detail.restart-only-streaming" })
            Assert.Contains("stream", en["module.sunshine." + key], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ends", en["module.sunshine.effect.page-toggle-streaming"]);
        Assert.Contains("ends", en["module.sunshine.effect.page-toggle-streaming-vdd"]);
        Assert.Contains("ends", en["module.sunshine.detail.turn-off-streaming-vdd"]);
        Assert.Contains("ends", en["module.sunshine.effect.turn-off-streaming"]);
        Assert.Contains("ends", en["module.sunshine.detail.restart-streaming"]);
    }
}
