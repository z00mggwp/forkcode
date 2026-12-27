using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Anthropic.Models.Messages;

namespace ForkCode.Services;

public sealed class ToolException(string message) : Exception(message);

/// <summary>Agent'ın dosya sistemi ve shell üzerinde çalışan araçları.</summary>
public sealed class ToolExecutor(string root)
{
    private const int MaxOutput = 30_000;
    public string Root { get; } = Path.GetFullPath(root);

    // ---------------- Tool tanımları (Claude'a gönderilen şema) ----------------
    public static readonly string[] ReadOnlyTools = ["list_dir", "read_file", "search", "screenshot", "list_windows", "notify_user"];

    private static readonly List<(string Name, string Desc, object Props, string[] Required)> Specs = [];

    /// <summary>OpenAI uyumlu sağlayıcılar için aynı araçlar ("type":"function" şeması).</summary>
    public static System.Text.Json.Nodes.JsonArray OpenAiDefinitions()
    {
        if (Specs.Count == 0) Definitions();
        var arr = new System.Text.Json.Nodes.JsonArray();
        foreach (var (name, desc, props, required) in Specs)
        {
            var req = new System.Text.Json.Nodes.JsonArray();
            foreach (var r in required) req.Add(r);
            arr.Add(new System.Text.Json.Nodes.JsonObject
            {
                ["type"] = "function",
                ["function"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["name"] = name,
                    ["description"] = desc,
                    ["parameters"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(props)),
                        ["required"] = req,
                    },
                },
            });
        }
        return arr;
    }
    public static List<ToolUnion> Definitions() =>
    [
        Make("list_dir", "List files and folders in a directory of the workspace (non-recursive unless depth > 1).",
            new { path = Str("Directory path relative to workspace root. Use '.' for root."), depth = Int("Recursion depth, 1-4. Default 1.") },
            ["path"]),
        Make("read_file", "Read a text file from the workspace. Returns lines prefixed with line numbers.",
            new { path = Str("File path relative to workspace root."), start_line = Int("Optional 1-based first line."), end_line = Int("Optional 1-based last line (inclusive).") },
            ["path"]),
        Make("write_file", "Create a new file or fully overwrite an existing one. Prefer edit_file for small changes to existing files.",
            new { path = Str("File path relative to workspace root."), content = Str("Full file content.") },
            ["path", "content"]),
        Make("edit_file", "Replace an exact string in a file. old_string must match exactly once (include surrounding lines to make it unique).",
            new { path = Str("File path relative to workspace root."), old_string = Str("Exact text to replace."), new_string = Str("Replacement text.") },
            ["path", "old_string", "new_string"]),
        Make("delete_file", "Delete a file from the workspace.",
            new { path = Str("File path relative to workspace root.") },
            ["path"]),
        Make("search", "Search file contents in the workspace with a regular expression. Returns path:line: text matches.",
            new { pattern = Str("Regex pattern (.NET syntax)."), path = Str("Optional sub-directory to search in."), file_glob = Str("Optional file filter like *.cs, *.{ts,tsx} or src/**/*.cs") },
            ["pattern"]),
        Make("run_command", "Run a PowerShell command in the workspace root (Windows). Use for builds, tests, git, package managers. Non-interactive only.",
            new { command = Str("PowerShell command line."), timeout_seconds = Int("Timeout in seconds, default 120, max 600.") },
            ["command"]),
        Make("notify_user", "Tell the user something important while you keep working: a finding, a problem, a risk, or a decision they should know about. " +
                            "It is shown prominently outside the work log, and work continues after it. Do not use it for routine narration " +
                            "(\"let me look at X\") or for your final answer.",
            new { message = Str("The message, in the user's language. Markdown allowed. Keep it short and concrete.") },
            ["message"]),

        // ---- Bilgisayar kullanımı (Windows masaüstü) ----
        Make("screenshot", "Take a screenshot and see it. Give an app (process name like 'chrome', 'notepad', or part of a window title) to capture only that window; leave it empty to capture the whole screen. Coordinates for mouse_click/scroll refer to the most recent screenshot's pixels.",
            new { app = Str("Optional process name or window title. Empty = full screen.") },
            []),
        Make("list_windows", "List visible top-level windows on the desktop as 'process | title (size)'.",
            new { },
            []),
        Make("focus_window", "Bring a window to the foreground (restore it if minimized).",
            new { app = Str("Process name or part of the window title.") },
            ["app"]),
        Make("mouse_click", "Click at a pixel position of the most recent screenshot. Take a new screenshot after the UI changes.",
            new { x = Int("X in screenshot pixels."), y = Int("Y in screenshot pixels."), button = Str("left (default), right or middle."), double_click = Bool("Double-click instead of single click.") },
            ["x", "y"]),
        Make("type_text", "Type text into the focused control, as if from the keyboard. Newlines press Enter.",
            new { text = Str("Text to type.") },
            ["text"]),
        Make("press_keys", "Press a key or shortcut. Combine with '+', separate sequential presses with spaces. Examples: 'enter', 'ctrl+s', 'alt+tab', 'win+r', 'ctrl+shift+esc', 'down down enter'.",
            new { keys = Str("Keys to press.") },
            ["keys"]),
        Make("scroll", "Scroll the mouse wheel at a pixel position of the most recent screenshot.",
            new { x = Int("X in screenshot pixels."), y = Int("Y in screenshot pixels."), direction = Str("up, down, left or right."), amount = Int("Wheel notches, default 3.") },
            ["x", "y", "direction"]),
    ];

    public static readonly string[] ComputerTools = ["screenshot", "list_windows", "focus_window", "mouse_click", "type_text", "press_keys", "scroll"];

    private static object Str(string d) => new { type = "string", description = d };
    private static object Int(string d) => new { type = "integer", description = d };
    private static object Bool(string d) => new { type = "boolean", description = d };

    private static ToolUnion Make(string name, string desc, object props, string[] required)
    {
        lock (Specs) if (!Specs.Any(s => s.Name == name)) Specs.Add((name, desc, props, required));
        var el = JsonSerializer.SerializeToElement(props);
        var dict = el.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        return new Tool
        {
            Name = name,
            Description = desc,
            // Büyük girdiler (dosya içeriği) üretilirken parça parça gelsin; doğrulamayı biz yapıyoruz.
            EagerInputStreaming = true,
            InputSchema = new() { Properties = dict, Required = required },
        };
    }

    // ---------------- Yardımcılar ----------------
    public string Resolve(string rel)
    {
        if (string.IsNullOrWhiteSpace(rel)) rel = ".";
        var full = Path.GetFullPath(Path.IsPathRooted(rel) ? rel : Path.Combine(Root, rel));
        var rootWithSep = Root.EndsWith(Path.DirectorySeparatorChar) ? Root : Root + Path.DirectorySeparatorChar;
        if (!full.Equals(Root, StringComparison.OrdinalIgnoreCase) && !full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new ToolException($"Path is outside the workspace: {rel}");
        // Klasörün içindeki bir bağlantı (junction / symlink) dışarıyı gösteriyor olabilir
        var realRoot = RealPath(Root).TrimEnd(Path.DirectorySeparatorChar);
        var real = RealPath(full);
        if (!real.Equals(realRoot, StringComparison.OrdinalIgnoreCase) && !real.StartsWith(realRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ToolException($"Path leads outside the workspace through a link: {rel}");
        return full;
    }

    /// <summary>Yoldaki tüm bağlantıları izler; henüz olmayan son parçalar olduğu gibi kalır.</summary>
    private static string RealPath(string full, int depth = 0)
    {
        if (depth > 20) throw new ToolException("Too many links in path.");
        var root = Path.GetPathRoot(full)!;
        var cur = root;
        var parts = full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            cur = Path.Combine(cur, parts[i]);
            FileSystemInfo info = Directory.Exists(cur) ? new DirectoryInfo(cur) : new FileInfo(cur);
            if (info.LinkTarget is null) continue;
            var target = info.ResolveLinkTarget(false)?.FullName ?? throw new ToolException("Broken link in path.");
            return RealPath(Path.GetFullPath(Path.Combine([target, .. parts[(i + 1)..]])), depth + 1);
        }
        return cur;
    }

    private static bool IsLink(string dir) => new DirectoryInfo(dir).LinkTarget != null;

    public string Rel(string full) => Path.GetRelativePath(Root, full).Replace('\\', '/');

    public static string? GetStr(IReadOnlyDictionary<string, JsonElement> input, string key) =>
        input.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static int? GetInt(IReadOnlyDictionary<string, JsonElement> input, string key)
    {
        if (!input.TryGetValue(key, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return (int)Math.Round(d);
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s)) return (int)Math.Round(s);
        return null;
    }

    public static bool GetBool(IReadOnlyDictionary<string, JsonElement> input, string key) =>
        input.TryGetValue(key, out var v) && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && v.GetString() == "true"));

    public static int RequireInt(IReadOnlyDictionary<string, JsonElement> input, string key) =>
        GetInt(input, key) ?? throw new ToolException($"Missing required integer parameter '{key}'.");

    public static string Require(IReadOnlyDictionary<string, JsonElement> input, string key) =>
        GetStr(input, key) ?? throw new ToolException($"Missing required string parameter '{key}'.");

    private static string Truncate(string s) =>
        s.Length <= MaxOutput ? s : s[..MaxOutput] + $"\n… [{s.Length - MaxOutput} characters cut]";

    /// <summary>Komut çıktısı: hata çoğu zaman en sonda, o yüzden baş ve son kalır, orta kesilir.</summary>
    public static string TruncateMiddle(string s, int head = 4_000, int tail = 12_000) =>
        s.Length <= head + tail ? s : $"{s[..head]}\n… [{s.Length - head - tail} characters cut] …\n{s[^tail..]}";

    // ---------------- Uygulamalar ----------------
    public string ListDir(string rel, int depth)
    {
        var dir = Resolve(rel);
        if (!Directory.Exists(dir)) throw new ToolException($"Directory not found: {rel}");
        depth = Math.Clamp(depth, 1, 4);
        var sb = new StringBuilder();
        int count = 0;
        void Walk(string d, int level, string indent)
        {
            if (count > 1000) return;
            foreach (var sub in Directory.GetDirectories(d).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(sub);
                if (Models.FileNode.IgnoredDirs.Contains(name) || IsLink(sub)) continue;
                sb.AppendLine($"{indent}{name}/"); count++;
                if (level < depth) Walk(sub, level + 1, indent + "  ");
            }
            foreach (var f in Directory.GetFiles(d).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                sb.AppendLine($"{indent}{Path.GetFileName(f)}  ({new FileInfo(f).Length} B)"); count++;
            }
        }
        Walk(dir, 1, "");
        return sb.Length == 0 ? "(empty directory)" : Truncate(sb.ToString());
    }

    public string ReadFile(string rel, int? start, int? end)
    {
        var path = Resolve(rel);
        if (!File.Exists(path)) throw new ToolException($"File not found: {rel}");
        if (new FileInfo(path).Length > 5_000_000) throw new ToolException("File is larger than 5 MB.");
        var lines = TextFile.Read(path).Text.Replace("\r\n", "\n").Split('\n');
        if (lines.Length > 0 && lines[^1].Length == 0) lines = lines[..^1];
        int s = Math.Max(1, start ?? 1);
        int e = Math.Min(lines.Length, end ?? Math.Min(lines.Length, s + 1999));
        if (lines.Length > 0 && s > lines.Length) return $"(file has only {lines.Length} lines)";
        var sb = new StringBuilder();
        for (int i = s; i <= e; i++)
        {
            // Stop at a whole line and say where to go on, so no line is lost without the model knowing.
            if (i > s && sb.Length + lines[i - 1].Length > MaxOutput) { e = i - 1; break; }
            sb.Append(i.ToString().PadLeft(5)).Append('\t').AppendLine(lines[i - 1]);
        }
        if (lines.Length == 0) return "(empty file)";
        var text = Truncate(sb.ToString()); // one line alone can be too long
        return e < lines.Length ? $"{text}\n… (file has {lines.Length} lines; continue with start_line={e + 1})" : text;
    }

    /// <summary>edit_file sonucunu diske yazmadan hesaplar (diff/onay için).</summary>
    public string PreviewEdit(string text, string oldStr, string newStr)
    {
        if (oldStr.Length == 0) throw new ToolException("old_string must not be empty.");
        if (!text.Contains(oldStr) && text.Contains("\r\n") && !oldStr.Contains("\r\n"))
        {
            oldStr = oldStr.Replace("\n", "\r\n");
            newStr = newStr.Replace("\n", "\r\n");
        }
        newStr = TextFile.MatchLineEndings(newStr, text);
        int first = text.IndexOf(oldStr, StringComparison.Ordinal);
        if (first < 0) throw new ToolException("old_string not found in file. Read the file again and copy the text exactly.");
        if (text.IndexOf(oldStr, first + 1, StringComparison.Ordinal) >= 0)
            throw new ToolException("old_string matches more than once. Include more surrounding context.");
        return text[..first] + newStr + text[(first + oldStr.Length)..];
    }

    public string Search(string pattern, string? rel, string? glob)
    {
        Regex rx;
        try { rx = new Regex(pattern, RegexOptions.Compiled, TimeSpan.FromSeconds(2)); }
        catch (ArgumentException ex) { throw new ToolException("Invalid regex: " + ex.Message); }

        var dir = Resolve(rel ?? ".");
        var sb = new StringBuilder();
        int hits = 0;
        foreach (var file in EnumerateFiles(dir, GlobFilter(glob), GitIgnore.Load(Root)))
        {
            if (hits >= 200) break;
            try
            {
                if (new FileInfo(file) is { Length: > 2_000_000 } or { LinkTarget: not null } || Approvals.IsSecret(file)) continue;
                int n = 0;
                foreach (var line in File.ReadLines(file))
                {
                    n++;
                    if (line.Contains('\0')) break; // binary
                    if (rx.IsMatch(line))
                    {
                        sb.AppendLine($"{Rel(file)}:{n}: {(line.Length > 300 ? line[..300] + "…" : line.Trim())}");
                        if (++hits >= 200) break;
                    }
                }
            }
            catch { }
        }
        if (hits == 0) return "No matches.";
        if (hits >= 200) sb.AppendLine("… (limited to 200 results)");
        return Truncate(sb.ToString());
    }

    /// <summary>
    /// Modellerin yazdığı desenler: <c>*.cs</c>, <c>*.{ts,tsx}</c>, <c>src/**/*.cs</c>. Bölü işareti olmayan desen
    /// dosya adına, olan köke göre yola uygulanır. Directory.GetFiles bunların çoğunu anlamaz.
    /// </summary>
    private Func<string, bool> GlobFilter(string? glob)
    {
        if (string.IsNullOrWhiteSpace(glob)) return _ => true;
        var pattern = glob.Trim().Replace('\\', '/');
        if (pattern.StartsWith("./", StringComparison.Ordinal)) pattern = pattern[2..];
        bool byPath = pattern.Contains('/');
        var body = Regex.Escape(pattern.TrimStart('/'))
            .Replace(@"\*\*/", "(?:.*/)?")
            .Replace(@"\*\*", ".*")
            .Replace(@"\*", "[^/]*")
            .Replace(@"\?", "[^/]");
        // Regex.Escape "{" işaretini kaçırır ama "}" işaretini olduğu gibi bırakır.
        body = Regex.Replace(body, @"\\\{([^{}]*)}", m => "(?:" + m.Groups[1].Value.Replace(",", "|") + ")");
        var rx = new Regex("^" + body + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return file => rx.IsMatch(byPath ? Rel(file) : Path.GetFileName(file));
    }

    private IEnumerable<string> EnumerateFiles(string dir, Func<string, bool> wanted, GitIgnore ignore)
    {
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            string[] files = [], dirs = [];
            try { files = Directory.GetFiles(d); dirs = Directory.GetDirectories(d); } catch { }
            // .gitignore'daki dosyalar aranmaz; model o klasörü adıyla isterse klasörün kendisi yine aranır.
            foreach (var f in files)
                if (wanted(f) && !ignore.Ignores(Path.GetRelativePath(Root, f), false)) yield return f;
            foreach (var sub in dirs)
                if (!Models.FileNode.IgnoredDirs.Contains(Path.GetFileName(sub)) && !IsLink(sub)
                    && !ignore.Ignores(Path.GetRelativePath(Root, sub), true)) stack.Push(sub);
        }
    }

    /// <summary>
    /// The folder a plain "cd somewhere" asks for, or null when the line is anything else. Each command runs in its own
    /// shell, so the terminal panel has to remember the folder itself.
    /// </summary>
    public static string? CdTarget(string command, string current)
    {
        var m = Regex.Match(command.Trim(), @"^(?:cd|chdir|sl|set-location)(?:\s+(?:/d\s+)?|(?=\.\.|\\))(?<p>""[^""]+""|'[^']+'|[^;&|<>""'$%]+)$", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        var path = m.Groups["p"].Value.Trim().Trim('"', '\'');
        if (path == "-" || path.StartsWith('/')) return null;
        if (path == "~" || path.StartsWith("~\\") || path.StartsWith("~/"))
            path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..];
        if (path.Length == 2 && path[1] == ':') path += "\\";
        return Path.GetFullPath(path, current);
    }

    /// <param name="shell">powershell | pwsh | cmd. Agent her zaman powershell kullanır; terminal paneli ayardaki kabuğu.</param>
    public async Task<string> RunCommandAsync(string command, int timeoutSec, Action<string> onOutput, CancellationToken ct, string shell = "powershell", string? directory = null)
    {
        timeoutSec = Math.Clamp(timeoutSec, 5, 600);
        var psi = new ProcessStartInfo(shell switch { "pwsh" => "pwsh.exe", "cmd" => "cmd.exe", _ => "powershell.exe" })
        {
            WorkingDirectory = directory ?? Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (shell == "cmd")
        {
            // cmd does not read the \" that ArgumentList writes for a quote; /s takes off only the outer pair.
            psi.Arguments = "/d /s /c \"chcp 65001>nul & " + command + "\"";
        }
        else
        {
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add("[Console]::OutputEncoding=[Text.Encoding]::UTF8; " + command);
        }

        var output = new StringBuilder();
        using var proc = new Process { StartInfo = psi };
        DataReceivedEventHandler handler = (_, e) =>
        {
            if (e.Data is null) return;
            lock (output) output.AppendLine(e.Data);
            onOutput(e.Data);
        };
        proc.OutputDataReceived += handler;
        proc.ErrorDataReceived += handler;
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
        try
        {
            await proc.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            ct.ThrowIfCancellationRequested();
            lock (output) return TruncateMiddle(output + $"\n[Timed out after {timeoutSec}s, process killed]");
        }
        proc.WaitForExit(); // stream'lerin bitmesini bekle
        lock (output)
            return TruncateMiddle($"{output}\n[exit code {proc.ExitCode}]");
    }
}
