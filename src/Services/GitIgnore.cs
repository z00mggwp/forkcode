using System.IO;
using System.Text.RegularExpressions;

namespace ForkCode.Services;

/// <summary>Çalışma klasörünün kökündeki .gitignore kuralları. Git'teki gibi son eşleşen kural geçerlidir.</summary>
public sealed class GitIgnore
{
    private readonly List<(Regex Pattern, bool Negated, bool FoldersOnly)> _rules = new();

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
            _rules.Add((new Regex((anchored ? "^" : "(?:^|/)") + body + "$", RegexOptions.CultureInvariant), negated, foldersOnly));
        }
    }

    public static GitIgnore Load(string root)
    {
        try { return new GitIgnore(File.ReadAllLines(Path.Combine(root, ".gitignore"))); }
        catch (IOException) { return new GitIgnore(Array.Empty<string>()); }
        catch (UnauthorizedAccessException) { return new GitIgnore(Array.Empty<string>()); }
    }

    /// <param name="relative">Köke göre yol; ayırıcı '/' ya da '\' olabilir.</param>
    public bool Ignores(string relative, bool isFolder)
    {
        var path = relative.Replace('\\', '/');
        bool ignored = false;
        foreach (var (pattern, negated, foldersOnly) in _rules)
            if ((isFolder || !foldersOnly) && pattern.IsMatch(path)) ignored = !negated;
        return ignored;
    }
}
