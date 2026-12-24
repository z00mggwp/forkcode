using System.IO;
using System.Text.RegularExpressions;

namespace ForkCode.Services;

/// <summary>
/// .gitignore kuralları. Git'teki gibi son eşleşen kural geçerlidir ve alt klasördeki dosya üsttekini ezer.
/// </summary>
public sealed class GitIgnore
{
    private readonly List<(Regex Pattern, bool Negated, bool FoldersOnly)> _rules = new();

    private readonly string? _root;
    private readonly Dictionary<string, GitIgnore> _folders = new();

    public GitIgnore(IEnumerable<string> lines)
    {
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.Length == 0 || line[0] == '#') continue;
            bool negated = line[0] == '!';
            if (negated) line = line[1..];
            bool foldersOnly = line.EndsWith('/');
            if (foldersOnly) line = line[..^1];
            // Başta ya da ortada bölü işareti olan desen köke bağlıdır.
            bool anchored = line.Contains('/');
            line = line.TrimStart('/');
            if (line.Length == 0) continue;
            var body = Regex.Escape(line)
                .Replace(@"\*\*/", "(?:.*/)?")
                .Replace(@"\*\*", ".*")
                .Replace(@"\*", "[^/]*")
                .Replace(@"\?", "[^/]");
            // [Bb]in/ gibi köşeli parantezler (Visual Studio'nun .gitignore'u). Regex.Escape yalnız "[" işaretini kaçırır.
            body = Regex.Replace(body, @"\\\[(!?)([^\]]+)]", m => (m.Groups[1].Length > 0 ? "[^/" : "[") + m.Groups[2].Value + "]");
            _rules.Add((new Regex((anchored ? "^" : "(?:^|/)") + body + "$", RegexOptions.CultureInvariant), negated, foldersOnly));
        }
    }

    /// <summary>Kökteki ve alt klasörlerdeki .gitignore dosyaları; her biri ilk gerektiğinde okunur.</summary>
    public static GitIgnore Load(string root) => new(root, Array.Empty<string>());

    private GitIgnore(string root, IEnumerable<string> lines) : this(lines) => _root = root;

    private static GitIgnore Read(string folder)
    {
        try { return new GitIgnore(File.ReadAllLines(Path.Combine(folder, ".gitignore"))); }
        catch (IOException) { return new GitIgnore(Array.Empty<string>()); }
        catch (UnauthorizedAccessException) { return new GitIgnore(Array.Empty<string>()); }
    }

    /// <param name="relative">Köke göre yol; ayırıcı '/' ya da '\' olabilir.</param>
    public bool Ignores(string relative, bool isFolder)
    {
        var path = relative.Replace('\\', '/');
        if (_root == null) return Apply(path, isFolder, false);
        var parts = path.Split('/');
        bool ignored = false;
        for (int depth = 0; depth < parts.Length; depth++)
        {
            var folder = string.Join('/', parts, 0, depth);
            if (!_folders.TryGetValue(folder, out var rules))
                _folders[folder] = rules = Read(Path.Combine(_root, folder));
            ignored = rules.Apply(string.Join('/', parts, depth, parts.Length - depth), isFolder, ignored);
        }
        return ignored;
    }

    private bool Apply(string path, bool isFolder, bool ignored)
    {
        foreach (var (pattern, negated, foldersOnly) in _rules)
            if ((isFolder || !foldersOnly) && pattern.IsMatch(path)) ignored = !negated;
        return ignored;
    }
}
