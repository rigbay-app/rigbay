using System.Text;
using Rigbay.Cli;
using Rigbay.Core.Agent;
using Xunit;

namespace Rigbay.Cli.Tests;

/// <summary><c>rigbay skill</c> and the committed docs/agent-skill/SKILL.md.</summary>
public sealed class SkillTests
{
    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Rigbay.sln"))) return dir.FullName;
        throw new InvalidOperationException("Rigbay.sln not found above " + AppContext.BaseDirectory);
    }

    static async Task<(int Exit, string Out, string Err)> Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        int exit = await CliRun.RunAsync(args, output, error, new StringReader(""), _ => null);
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public void The_committed_SKILL_md_is_what_rigbay_skill_generates()
    {
        var path = Path.Combine(RepoRoot(), "docs", "agent-skill", "SKILL.md");
        var committed = File.ReadAllText(path).Replace("\r\n", "\n");
        var generated = Skill.Generate();
        Assert.True(committed == generated,
            "docs/agent-skill/SKILL.md differs from what rigbay skill generates. Regenerate it: " +
            @"dotnet run --project src\Rigbay.Cli -- skill --out docs\agent-skill\SKILL.md");
    }

    [Fact]
    public void The_skill_names_every_command_with_an_example_every_error_code_and_the_approval_rule()
    {
        var text = Skill.Generate();
        Assert.StartsWith("---\nname: rigbay\ndescription: ", text);
        foreach (var op in AgentCatalog.Ops)
        {
            Assert.True(Skill.Examples.ContainsKey(op.Name), $"Skill.Examples has no example for {op.Name}");
            Assert.Contains($"`rigbay {op.Cli}", text);
            Assert.Contains($"Example: `rigbay {op.Cli} {Skill.Examples[op.Name]}`", text);
        }
        foreach (var e in AgentErrors.All) Assert.Contains($"| `{e.Code}` | {e.Exit} |", text);
        Assert.Contains("Every change waits for the owner in the Rigbay window", text);
        Assert.Contains("rigbay wait <request> --json", text);
        Assert.Contains("rigbay status --json", text);
        Assert.Contains("rigbay describe --json", text);
        Assert.Contains("Never drive the Rigbay window", text);
        Assert.Contains("Secrets never leave", text);
        Assert.DoesNotContain("\r", text);
        Assert.All(text, c => Assert.True(c < 128, $"non-ASCII character U+{(int)c:X4} in the skill"));
    }

    [Fact]
    public async Task Rigbay_skill_prints_it_and_writes_it_as_UTF8_without_a_BOM()
    {
        var printed = await Run("skill");
        Assert.Equal(0, printed.Exit);
        Assert.Equal(Skill.Generate(), printed.Out);

        var file = Path.Combine(Path.GetTempPath(), "rigbay-skill-test-" + Guid.NewGuid().ToString("N"), "rigbay", "SKILL.md");
        try
        {
            var written = await Run("skill", "--out", file);
            Assert.Equal(0, written.Exit);
            var bytes = File.ReadAllBytes(file);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
            Assert.Equal(Skill.Generate(), Encoding.UTF8.GetString(bytes));
        }
        finally { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(file))!, recursive: true); }

        Assert.Equal(2, (await Run("skill", "extra")).Exit);
        Assert.Equal(2, (await Run("skill", "--wait", "5")).Exit);
        var help = await Run("skill", "--help");
        Assert.Equal(0, help.Exit);
        Assert.Contains("rigbay skill [--out <file>]", help.Out);
    }

    [Fact]
    public async Task Rigbay_mcp_help_and_option_errors_are_answered_locally()
    {
        var help = await Run("mcp", "--help");
        Assert.Equal(0, help.Exit);
        Assert.Contains("claude mcp add rigbay -- \"C:\\Program Files\\Rigbay\\rigbay.exe\" mcp", help.Out);
        Assert.Contains("\"mcpServers\"", help.Out);
        Assert.Equal(0, (await Run("help", "mcp")).Exit);
        Assert.Equal(2, (await Run("mcp", "--wait", "9999")).Exit);
        Assert.Equal(2, (await Run("mcp", "--out", "x")).Exit);
        Assert.Equal(2, (await Run("--pipe-suffix", "bad.suffix", "mcp")).Exit);
        Assert.Equal(2, (await Run("mcp", "now")).Exit);
        var mcp = CliRun.FindLocal(new[] { "--pipe-suffix", "t1", "mcp", "--wait", "20" }, _ => null)!;
        Assert.Equal(("mcp", "t1", 20), (mcp.Name, mcp.Suffix, mcp.Wait));
        Assert.Equal("t2", CliRun.FindLocal(new[] { "mcp" }, n => n == AgentWire.SuffixVariable ? "t2" : null)!.Suffix);
        Assert.Null(CliRun.FindLocal(new[] { "--wait", "5", "page", "set", "m", "r", "mcp" }, _ => null));
        var all = await Run("help");
        Assert.Contains("mcp [--wait <s>]", all.Out);
        Assert.Contains("skill [--out <file>]", all.Out);
    }
}
