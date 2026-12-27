using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using ForkCode.Controls;
using ForkCode.Services;
using Xunit;

namespace ForkCode.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("forkcode-test-").FullName;
    public string this[string rel] => System.IO.Path.Combine(Path, rel);
    public void Dispose()
    {
        foreach (var d in Directory.GetDirectories(Path)) if (new DirectoryInfo(d).LinkTarget != null) Directory.Delete(d); // the link, not its target
        Directory.Delete(Path, true);
    }
}

public class ApprovalTests
{
    [Theory]
    [InlineData("run_command")] [InlineData("delete_file")] [InlineData("screenshot")] [InlineData("mouse_click")]
    [InlineData("type_text")] [InlineData("press_keys")] [InlineData("a_tool_added_later")]
    public void Anything_that_acts_is_asked_unless_full_auto(string tool)
    {
        Assert.True(Approvals.Needed("ask", tool));
        Assert.True(Approvals.Needed("edits", tool));
        Assert.True(Approvals.Needed("nonsense", tool));
        Assert.False(Approvals.Needed("full", tool));
    }

    [Theory]
    [InlineData("src/a.cs", false)] [InlineData(".git/hooks/pre-commit", true)] [InlineData("sub\\.GIT\\config", true)]
    [InlineData(".vscode/tasks.json", true)] [InlineData("settings.json", false)] [InlineData(".env", true)] [InlineData(".gitignore", false)]
    public void Edits_that_run_code_are_asked(string path, bool asked) => Assert.Equal(asked, Approvals.Needed("edits", "edit_file", path));

    [Theory]
    [InlineData("README.md", false)] [InlineData(".env", true)] [InlineData("app/.env.local", true)] [InlineData(".env.example", false)]
    [InlineData("certs/site.PEM", true)] [InlineData("environment.ts", false)]
    public void Reading_secrets_is_asked(string path, bool asked) => Assert.Equal(asked, Approvals.Needed("edits", "read_file", path));

    [Fact]
    public void The_default_is_not_full_auto() => Assert.Equal(Approvals.Edits, new AppSettings().Approval);
}

public class SecretTests
{
    [Fact]
    public void Keys_are_encrypted_in_the_settings_and_come_back()
    {
        var s = new AppSettings();
        s.Providers["openai"] = new ProviderConfig { ApiKey = "test-key-123" };
        var json = JsonSerializer.Serialize(s);
        Assert.DoesNotContain("test-key-123", json);
        Assert.Contains("dpapi:", json);
        Assert.Equal("test-key-123", JsonSerializer.Deserialize<AppSettings>(json)!.Providers["openai"].ApiKey);
    }

    [Fact]
    public void A_plain_key_from_an_older_version_is_read() =>
        Assert.Equal("old", JsonSerializer.Deserialize<ProviderConfig>("""{"ApiKey":"old"}""")!.ApiKey);

    [Fact]
    public void A_key_of_another_account_is_dropped() => Assert.Equal("", SecretConverter.Unprotect("dpapi:AAAA"));
}

public class ToolTests
{
    [Theory]
    [InlineData("..\\x.txt")] [InlineData("C:\\Windows\\win.ini")] [InlineData("a/../../x")] [InlineData("\\\\server\\share\\x")]
    public void Paths_outside_the_folder_are_refused(string path)
    {
        using var t = new TempDir();
        Assert.Throws<ToolException>(() => new ToolExecutor(t.Path).Resolve(path));
    }

    [Fact]
    public void A_junction_does_not_lead_outside()
    {
        using var inside = new TempDir();
        using var outside = new TempDir();
        File.WriteAllText(outside["secret.txt"], "needle");
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{inside["link"]}\" \"{outside.Path}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!)
            p.WaitForExit();
        Assert.True(File.Exists(inside["link\\secret.txt"]));
        var x = new ToolExecutor(inside.Path);
        Assert.Throws<ToolException>(() => x.ReadFile("link/secret.txt", null, null));
        Assert.Throws<ToolException>(() => x.Resolve("link/new.txt"));
        Assert.Equal("No matches.", x.Search("needle", null, null));
    }

    [Fact]
    public void Search_does_not_show_secrets()
    {
        using var t = new TempDir();
        File.WriteAllText(t[".env"], "TOKEN=abc");
        File.WriteAllText(t["a.txt"], "TOKEN here");
        var hits = new ToolExecutor(t.Path).Search("TOKEN", null, null);
        Assert.Contains("a.txt", hits);
        Assert.DoesNotContain("abc", hits);
    }

    [Theory]
    [InlineData("*.cs", "a.cs,src/deep/c.cs,src/b.cs")]
    [InlineData("**/*.cs", "a.cs,src/deep/c.cs,src/b.cs")]
    [InlineData("src/**/*.cs", "src/deep/c.cs,src/b.cs")]
    [InlineData("src/*.cs", "src/b.cs")]
    [InlineData("*.{ts,md}", "src/d.ts,src/e.md")]
    public void Search_understands_the_globs_models_write(string glob, string expected)
    {
        using var t = new TempDir();
        Directory.CreateDirectory(t["src\\deep"]);
        foreach (var f in new[] { "a.cs", "src\\b.cs", "src\\deep\\c.cs", "src\\d.ts", "src\\e.md" })
            File.WriteAllText(t[f], "needle");
        var found = new ToolExecutor(t.Path).Search("needle", null, glob)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(':')[0]);
        Assert.Equal(expected.Split(',').Order(StringComparer.Ordinal), found.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Reading_past_the_end_says_how_long_the_file_is()
    {
        using var t = new TempDir();
        File.WriteAllText(t["a.txt"], "one\ntwo\n");
        Assert.Equal("(file has only 2 lines)", new ToolExecutor(t.Path).ReadFile("a.txt", 10, null));
    }

    [Fact]
    public void An_edit_keeps_windows_line_endings()
    {
        using var t = new TempDir();
        var x = new ToolExecutor(t.Path);
        Assert.Equal("a\r\nX\r\nY\r\nc\r\n", x.PreviewEdit("a\r\nb\r\nc\r\n", "b", "X\nY"));
        Assert.Equal("Q\r\nc\r\n", x.PreviewEdit("a\r\nb\r\nc\r\n", "a\nb", "Q"));
    }

    [Theory]
    [InlineData("aa", "a")] [InlineData("abc", "z")] [InlineData("abc", "")]
    public void An_edit_that_is_not_unique_is_refused(string text, string old)
    {
        using var t = new TempDir();
        Assert.Throws<ToolException>(() => new ToolExecutor(t.Path).PreviewEdit(text, old, "x"));
    }

    [Fact]
    public async Task A_cmd_command_keeps_its_quotes()
    {
        using var t = new TempDir();
        var output = await new ToolExecutor(t.Path).RunCommandAsync("echo \"two words\"", 30, _ => { }, CancellationToken.None, "cmd");
        Assert.Contains("\"two words\"", output);
        Assert.DoesNotContain("\\\"", output);
    }

    [Fact]
    public void A_long_file_is_cut_between_lines_and_says_where_to_go_on()
    {
        using var t = new TempDir();
        File.WriteAllLines(t["a.txt"], Enumerable.Range(1, 1000).Select(i => $"line {i} " + new string('x', 100)));
        var text = new ToolExecutor(t.Path).ReadFile("a.txt", null, null);
        var next = int.Parse(Regex.Match(text, @"start_line=(\d+)").Groups[1].Value);
        Assert.Contains($"line {next - 1} " + new string('x', 100), text);
        Assert.DoesNotContain($"line {next} ", text);
        Assert.Contains($"line {next} ", new ToolExecutor(t.Path).ReadFile("a.txt", next, null));
    }

    [Theory]
    [InlineData("cd sub", "C:\\work\\sub")] [InlineData("cd..", "C:\\")] [InlineData("CD ..", "C:\\")]
    [InlineData("cd \"two words\"", "C:\\work\\two words")] [InlineData("cd /d D:\\x", "D:\\x")] [InlineData("Set-Location .\\a", "C:\\work\\a")]
    [InlineData("cd a; dir", null)] [InlineData("cd a && dir", null)] [InlineData("cd $env:TEMP", null)] [InlineData("cdk deploy", null)] [InlineData("cd", null)]
    public void The_terminal_follows_a_plain_cd(string command, string? expected) =>
        Assert.Equal(expected, ToolExecutor.CdTarget(command, "C:\\work"));

    [Fact]
    public void Long_output_keeps_its_end()
    {
        var s = ToolExecutor.TruncateMiddle("START" + new string('x', 50_000) + "error at the end");
        Assert.StartsWith("START", s);
        Assert.EndsWith("error at the end", s);
        Assert.True(s.Length < 17_000);
        Assert.Equal("short", ToolExecutor.TruncateMiddle("short"));
    }
}

public class TextFileTests
{
    public static TheoryData<byte[]> Files => new()
    {
        Encoding.UTF8.GetBytes("ğüş\r\n"),
        new byte[] { 0xEF, 0xBB, 0xBF, (byte)'a' },
        new byte[] { 0xFF, 0xFE, (byte)'a', 0 },
        new byte[] { (byte)'a', 0xFC, (byte)'b' }, // ü in the Windows code pages, not valid UTF-8
        Array.Empty<byte>(),
    };

    [Theory, MemberData(nameof(Files))]
    public void Reading_and_writing_changes_no_byte(byte[] bytes)
    {
        using var t = new TempDir();
        File.WriteAllBytes(t["f"], bytes);
        var (text, encoding) = TextFile.Read(t["f"]);
        TextFile.Write(t["f"], text, encoding);
        Assert.Equal(bytes, File.ReadAllBytes(t["f"]));
    }

    [Fact]
    public void A_character_the_code_page_lacks_is_not_lost()
    {
        using var t = new TempDir();
        TextFile.Write(t["f"], "日本", TextFile.Decode([0xFC]).Encoding);
        Assert.Equal("日本", TextFile.Read(t["f"]).Text);
    }
}

public class UsageTests
{
    [Fact]
    public void Reads_the_shapes_providers_send()
    {
        var openrouter = JsonNode.Parse("""{"prompt_tokens":1200,"completion_tokens":30,"cost":0.0042,"prompt_tokens_details":{"cached_tokens":1000}}""");
        Assert.Equal(new TokenUsage(1200, 1000, 30, 0.0042), TokenUsage.FromOpenAi(openrouter));
        Assert.Equal(new TokenUsage(10, 4, 1), TokenUsage.FromOpenAi(JsonNode.Parse("""{"prompt_tokens":10,"completion_tokens":1,"prompt_cache_hit_tokens":4,"prompt_tokens_details":null}""")));
        Assert.Null(TokenUsage.FromOpenAi(null));
    }

    [Theory]
    [InlineData(999, "999")] [InlineData(1500, "1.5k")] [InlineData(38_200, "38k")] [InlineData(1_250_000, "1.25M")]
    public void Shortens_numbers(long n, string s) => Assert.Equal(s, UsageMeter.Short(n));

    [Fact]
    public void Shows_a_cost_only_when_one_was_reported()
    {
        var m = new UsageMeter();
        m.Add(new(1000, 0, 100));
        Assert.DoesNotContain("$", m.Label);
        m.Add(new(2000, 0, 100, 0.05));
        Assert.Contains("$0.05", m.Label);
        Assert.Equal(2100, m.Context);
    }
}

public class PasswordFieldTests
{
    [Fact]
    public void The_key_field_has_a_hint_and_an_accessible_name()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var box = new PasswordBox();
                var field = PasswordField.Create(box, "API key");
                var hint = field.Children.OfType<TextBlock>().Single();

                Assert.Equal("API key", AutomationProperties.GetName(box));
                Assert.Equal("API key", hint.Text);
                Assert.False(hint.IsHitTestVisible);
                Assert.Equal(Visibility.Visible, hint.Visibility);

                box.Password = "sk-test";
                Assert.Equal(Visibility.Collapsed, hint.Visibility);

                box.Password = "";
                Assert.Equal(Visibility.Visible, hint.Visibility);
            }
            catch (Exception e)
            {
                error = e;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(error);
    }
}

public class LanguageTests
{
    private static string Source([CallerFilePath] string me = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(me)!, "..", "src"));

    private static HashSet<string> Keys()
    {
        var keys = new HashSet<string>();
        foreach (var f in Directory.GetFiles(Source(), "*", SearchOption.AllDirectories).Where(f => !Regex.IsMatch(f, @"\\(bin|obj)\\")))
        {
            if (f.EndsWith(".cs"))
                foreach (Match m in Regex.Matches(File.ReadAllText(f), @"\bL\.[TF]\(""((?:[^""\\]|\\.)*)"""))
                    keys.Add(m.Groups[1].Value.Replace("\\n", "\n").Replace("\\\"", "\"").Replace("\\\\", "\\"));
            else if (f.EndsWith(".xaml"))
                foreach (Match m in Regex.Matches(File.ReadAllText(f), @"\{c:T '((?:[^'\\]|\\.)*)'\}"))
                    keys.Add(System.Net.WebUtility.HtmlDecode(Regex.Replace(m.Groups[1].Value, @"\\(.)", "$1")));
        }
        return keys;
    }

    public static TheoryData<string> Languages => new(L.Available.Where(l => l != "tr"));

    [Theory, MemberData(nameof(Languages))]
    public void Every_text_is_translated(string language)
    {
        var map = L.Load(language);
        var keys = Keys();
        Assert.True(keys.Count > 250);
        Assert.Empty(keys.Where(k => !map.ContainsKey(k)));
        Assert.Empty(map.Keys.Where(k => !keys.Contains(k)));
    }

    [Theory, MemberData(nameof(Languages))]
    public void Placeholders_and_edges_match(string language)
    {
        foreach (var (k, v) in L.Load(language))
        {
            string[] Holes(string s) => Regex.Matches(s, @"\{\d\}").Select(m => m.Value).Order().ToArray();
            Assert.Equal(Holes(k), Holes(v));
            Assert.Equal(k.EndsWith(' '), v.EndsWith(' '));
        }
    }
}

public class UpdateCheckTests
{
    [Theory]
    [InlineData("{\"tag_name\":\"v1.2.0\"}", "1.2.0")]
    [InlineData("{\"tag_name\":\"v1.1.0\"}", null)]
    [InlineData("{\"tag_name\":\"v1.0.9\"}", null)]
    [InlineData("{\"tag_name\":\"nightly\"}", null)]
    [InlineData("{\"message\":\"rate limited\"}", null)]
    [InlineData("[]", null)]
    public void Only_a_newer_tag_counts(string json, string? expected) =>
        Assert.Equal(expected, UpdateCheck.Newer(json, new Version(1, 1, 0, 0))?.ToString(3));

    private sealed class Fake(string body, List<HttpRequestMessage> seen) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            seen.Add(request);
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task The_request_carries_nothing_about_the_user()
    {
        var seen = new List<HttpRequestMessage>();
        Assert.Equal("9.0.0", (await UpdateCheck.NewerAsync(new Version(1, 1, 0), new Fake("{\"tag_name\":\"v9.0.0\"}", seen)))?.ToString(3));
        var request = Assert.Single(seen);
        Assert.Equal(UpdateCheck.Latest, request.RequestUri!.ToString());
        Assert.Equal("ForkCode", request.Headers.UserAgent.ToString());
        Assert.Null(request.Content);
        Assert.Null(request.Headers.Authorization);
    }

    [Fact]
    public async Task A_broken_answer_is_quietly_no_update() =>
        Assert.Null(await UpdateCheck.NewerAsync(new Version(1, 1, 0), new Fake("<html>", [])));
}

public class GitIgnoreTests
{
    private static readonly GitIgnore Rules = new(["# comment", "/generated/", "*.log", "!keep.log", "docs/**/*.tmp"]);

    [Theory]
    [InlineData("generated", true, true)]
    [InlineData("src/generated", true, false)]
    [InlineData("generated", false, false)]
    [InlineData("src\\debug.log", false, true)]
    [InlineData("src/keep.log", false, false)]
    [InlineData("docs/a.tmp", false, true)]
    [InlineData("docs/x/y/a.tmp", false, true)]
    [InlineData("a.tmp", false, false)]
    public void Matches_like_git(string path, bool folder, bool ignored) => Assert.Equal(ignored, Rules.Ignores(path, folder));

    [Theory]
    [InlineData("Bin", true, true)]
    [InlineData("src/bin", true, true)]
    [InlineData("tin", true, false)]
    [InlineData("a1.tmp", false, false)]
    [InlineData("ax.tmp", false, true)]
    public void Understands_bracket_patterns(string path, bool folder, bool ignored) =>
        Assert.Equal(ignored, new GitIgnore(["[Bb]in/", "a[!0-9].tmp"]).Ignores(path, folder));

    [Fact]
    public void Nested_files_apply_below_their_folder_and_win_over_the_root()
    {
        var root = Directory.CreateTempSubdirectory("forkcode-ignore-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "web"));
            File.WriteAllText(Path.Combine(root, ".gitignore"), "*.log\n");
            File.WriteAllText(Path.Combine(root, "web", ".gitignore"), "/out/\n!keep.log\n");
            var rules = GitIgnore.Load(root);

            Assert.True(rules.Ignores("web/out", true));
            Assert.False(rules.Ignores("out", true));
            Assert.False(rules.Ignores("web\\keep.log", false));
            Assert.True(rules.Ignores("web/other.log", false));
            Assert.True(rules.Ignores("keep.log", false));
        }
        finally { Directory.Delete(root, true); }
    }
}
