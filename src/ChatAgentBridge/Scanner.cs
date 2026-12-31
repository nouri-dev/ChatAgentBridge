using System.Text.RegularExpressions;

namespace ChatAgentBridge;

public sealed record ProjectFile(string RelativePath, string FullPath, long Bytes)
{
    public string Extension => Path.GetExtension(RelativePath).ToLowerInvariant();
}

public sealed record SkippedFile(string RelativePath, string Reason);

public sealed record ScanResult(
    List<ProjectFile> Files, List<SkippedFile> Skipped, List<string> SecretFiles);

/// <summary>Finds text source files, always excluding build output,
/// dependencies and anything that looks like a secret.</summary>
public static class Scanner
{
    private static readonly HashSet<string> SkippedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "bin", "obj", "node_modules", ".chatbridge",
        "packages", "TestResults", ".next", "dist", "build", "vendor",
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".cshtml", ".razor", ".csproj", ".sln", ".slnx", ".props", ".targets",
        ".js", ".ts", ".jsx", ".tsx", ".css", ".scss", ".html", ".htm",
        ".json", ".xml", ".md", ".txt", ".yml", ".yaml", ".toml", ".ini",
        ".py", ".java", ".go", ".rs", ".php", ".rb", ".sql", ".sh", ".ps1",
        ".gitignore", ".editorconfig", ".resx",
    };

    // Files that must never be packed or patched by a chatbot reply.
    private static readonly string[] SecretNamePatterns =
    [
        ".env", ".env.*", "*.pem", "*.key", "*.pfx", "*.p12", "*.cer",
        "secrets.json", "*secrets*.json", "appsettings*.json",
        "id_rsa*", "*.pubxml.user", "*.user", "repomix-output.*",
        ".repomixignore", "credentials*", "*.kdbx",
        // Our own generated packs: never scan/select/pack them again, or
        // select-all embeds the previous pack inside the next one.
        "context-pack.md", "context-pack-part*.md", "CONTINUE_PROJECT.md",
    ];

    // Content that marks a file as containing a credential. Such files are
    // excluded from packs entirely; the pattern is never printed back.
    // Values are required (a bare variable name like `apiKey = GetKey()`
    // is ordinary code, not a secret): quoted literals or digit-bearing
    // tokens only for the generic key patterns.
    private static readonly Regex SecretContent = new(
        @"(BEGIN (RSA |EC |OPENSSH )?PRIVATE KEY" +
        @"|ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-[A-Za-z0-9]{20,}" +
        @"|AKIA[0-9A-Z]{16}" +
        @"|Password\s*=\s*[""'][^""']{4,}[""']|Pwd\s*=\s*[""'][^""']{4,}[""']" +
        @"|Password\s*=\s*[A-Za-z0-9_!@#$%^&*+-]*\d[A-Za-z0-9_!@#$%^&*+-]{7,}" +
        @"|Bearer\s+[A-Za-z0-9._~+/=-]{16,}" +
        @"|client_secret\s*[:=]\s*[""'][^""'\s]{8,}[""']" +
        @"|client_secret\s*[:=]\s*[A-Za-z0-9_-]*\d[A-Za-z0-9_-]{7,}" +
        @"|api[_-]?key\s*[:=]\s*[""'][A-Za-z0-9._-]{12,}[""']" +
        @"|api[_-]?key\s*[:=]\s*[A-Za-z0-9_-]*\d[A-Za-z0-9_-]{11,}" +
        @"|(Server|Data Source)\s*=[^;\n]+;[^\n]*(User Id|Uid)\s*=\s*[^;\s]+;" +
        @"|eyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,})",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool IsSecretPath(string relativePath)
    {
        var name = Path.GetFileName(relativePath);
        return SecretNamePatterns.Any(p =>
            Util.GlobMatch(p, name) || Util.GlobMatch(p, relativePath));
    }

    public static bool ContainsSecret(string content) => SecretContent.IsMatch(content);

    /// <summary>Mask secret-looking values in text leaving the tool
    /// (build logs, error packs, Repomix output, and explicitly ticked
    /// secret-bearing files). The extra passes catch the tail of a
    /// connection string ("...;Password=value") that the detection
    /// pattern only matches up to the user id.</summary>
    public static string RedactSecrets(string text)
    {
        var masked = SecretContent.Replace(text, "[REDACTED]");
        masked = Regex.Replace(masked,
            @"(?i)\b(Password|Pwd)=[^;""'\s]+", "$1=[REDACTED]");
        masked = Regex.Replace(masked,
            @"(?i)\b(Server|Data Source)\s*=[^""'\n]*", "[REDACTED]");
        return masked;
    }

    public static List<ProjectFile> Scan(string root, BridgeConfig config) =>
        ScanDetailed(root, config).Files;

    /// <summary>Manual walk: prunes build/dependency folders before descending,
    /// skips links, tolerates unreadable folders and records what was skipped
    /// (large files, links, unreadable folders) instead of hiding it.</summary>
    public static ScanResult ScanDetailed(string root, BridgeConfig config)
    {
        var fullRoot = Path.GetFullPath(root);
        if (!Directory.Exists(fullRoot))
            throw new BridgeException($"Project folder not found: {root}");

        var extraIgnore = LoadIgnoreFile(fullRoot).Concat(config.Ignore).ToList();
        var files = new List<ProjectFile>();
        var skipped = new List<SkippedFile>();
        var secretFiles = new List<string>();
        var pending = new Stack<string>();
        pending.Push(fullRoot);

        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(dir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                skipped.Add(new SkippedFile(
                    Util.Relative(fullRoot, dir), "پوشه قابل خواندن نیست"));
                continue;
            }

            foreach (var entry in entries)
            {
                var rel = Util.Relative(fullRoot, entry);
                var name = Path.GetFileName(entry);
                FileAttributes attrs;
                try { attrs = File.GetAttributes(entry); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    skipped.Add(new SkippedFile(rel, "قابل خواندن نیست"));
                    continue;
                }
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    skipped.Add(new SkippedFile(rel, "لینک (symlink/junction) رد شد"));
                    continue;
                }
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    if (SkippedDirs.Contains(name)) continue; // prune: never descend
                    if (extraIgnore.Any(pat => Util.GlobMatch(pat, rel) || Util.GlobMatch(pat, name)))
                        continue;
                    pending.Push(entry);
                    continue;
                }

                if (IsSecretPath(rel)) { secretFiles.Add(rel); continue; }
                if (extraIgnore.Any(pat => Util.GlobMatch(pat, rel) || Util.GlobMatch(pat, name)))
                    continue;
                var ext = Path.GetExtension(rel);
                if (!TextExtensions.Contains(ext)
                    && name is not (".gitignore" or ".editorconfig" or "Dockerfile"))
                    continue;
                var info = new FileInfo(entry);
                if (info.Length > 512 * 1024)
                {
                    skipped.Add(new SkippedFile(rel,
                        $"بزرگ‌تر از ۵۱۲ کیلوبایت ({info.Length / 1024:N0} KB)"));
                    continue;
                }
                files.Add(new ProjectFile(rel, entry, info.Length));
            }
        }

        return new ScanResult(
            files.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToList(),
            skipped.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToList(),
            secretFiles.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static List<string> LoadIgnoreFile(string root)
    {
        var patterns = new List<string>();
        foreach (var name in new[] { ".chatbridgeignore", Path.Combine(".chatbridge", "ignore.txt") })
        {
            var path = Path.Combine(root, name);
            if (!File.Exists(path)) continue;
            patterns.AddRange(File.ReadAllLines(path)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith('#')));
        }
        return patterns;
    }

    public static string ReadText(ProjectFile file) =>
        Util.NormalizeNewlines(File.ReadAllText(file.FullPath));

    /// <summary>Extract a compact signature map of one file: type and member
    /// declarations without bodies. This is the cheap "repo map" layer.</summary>
    public static List<string> Signatures(ProjectFile file, string content)
    {
        var result = new List<string>();
        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.Length > 220) continue;
            if (IsSignatureLine(file.Extension, line))
                result.Add(line.TrimEnd('{').TrimEnd());
            if (result.Count >= 60) break;
        }
        return result;
    }

    private static bool IsSignatureLine(string ext, string line) => ext switch
    {
        ".cs" => Regex.IsMatch(line,
            @"^(public|private|protected|internal|static|sealed|abstract|partial|async|override|virtual|readonly|record|class|interface|enum|struct|namespace)\b.*(\(|;|\{|=>|class |interface |record |enum |struct |namespace )")
            && !line.Contains('=') || Regex.IsMatch(line, @"^(namespace|public (sealed |abstract |partial |static )?(class|interface|record|enum|struct))\b"),
        ".cshtml" or ".razor" => line.StartsWith("@model") || line.StartsWith("@inject")
            || line.StartsWith("@page") || line.Contains("<partial"),
        ".js" or ".ts" or ".jsx" or ".tsx" => Regex.IsMatch(line,
            @"^(export )?(async )?(function|class|const \w+ = (async )?\()"),
        ".css" or ".scss" => line.EndsWith('{') && !line.StartsWith('@'),
        _ => false,
    };

    /// <summary>Type names declared in a C# file (for dependency hints).</summary>
    public static IEnumerable<string> DeclaredTypes(string content) =>
        Regex.Matches(content, @"\b(?:class|interface|record|enum|struct)\s+([A-Z]\w*)")
            .Select(m => m.Groups[1].Value).Distinct();
}
