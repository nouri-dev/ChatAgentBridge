using System.Text.Json;

namespace ChatAgentBridge;

/// <summary>One process-wide lock for every .chatbridge write (config,
/// history, decisions, errors, dossiers, error state, recent projects).
/// The UI serves requests on the thread pool; without this, two quick
/// clicks could interleave appends and lose entries to IOException.</summary>
public static class ChatBridgeLock
{
    public static readonly object Gate = new();
}

/// <summary>Projects the user worked on recently, so the path never has to be
/// typed twice. Stored as JSON in the user profile
/// (%APPDATA%/ChatAgentBridge/projects.json on Windows), never in a project.
/// CHATBRIDGE_HOME overrides the folder (used by selftest).</summary>
public static class RecentProjects
{
    public sealed record Entry(string Path, string Name, string LastUsed);

    private const int Cap = 10;

    public static string HomeDir
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("CHATBRIDGE_HOME");
            if (!string.IsNullOrWhiteSpace(env)) return env;
            var appData = Environment.GetFolderPath(
                Environment.SpecialFolder.ApplicationData);
            return string.IsNullOrEmpty(appData)
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".chatagentbridge")
                : Path.Combine(appData, "ChatAgentBridge");
        }
    }

    private static string RegistryPath => Path.Combine(HomeDir, "projects.json");

    public static List<Entry> Load()
    {
        try
        {
            if (!File.Exists(RegistryPath)) return [];
            return JsonSerializer.Deserialize<List<Entry>>(
                       File.ReadAllText(RegistryPath),
                       new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                   ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException
                                        or UnauthorizedAccessException)
        {
            return []; // a broken registry must never block the tool
        }
    }

    /// <summary>Remember a project: most recent first, no duplicates, capped.</summary>
    public static List<Entry> Register(string projectPath)
    {
        lock (ChatBridgeLock.Gate)
        {
        var full = Path.GetFullPath(projectPath);
        var name = Path.GetFileName(full.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(name)) name = full;
        var entries = Load()
            .Where(e => !string.Equals(e.Path, full, StringComparison.OrdinalIgnoreCase))
            .ToList();
        entries.Insert(0, new Entry(full, name,
            DateTime.Now.ToString("yyyy-MM-dd HH:mm")));
        entries = entries.Take(Cap).ToList();
        try
        {
            Directory.CreateDirectory(HomeDir);
            File.WriteAllText(RegistryPath,
                JsonSerializer.Serialize(entries,
                    new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Registry is a convenience only; never fail the real command.
        }
        return entries;
        }
    }
}

/// <summary>Durable per-project memory inside .chatbridge/:
/// DECISIONS.md (choices a chatbot must not silently change) and
/// TASK_HISTORY.md (appended automatically after every apply).
/// Together with PROJECT_CONTEXT.md they let a fresh chatbot continue
/// the work without the previous chat history.</summary>
public static class ProjectMemory
{
    public const string DecisionsTemplate = """
        # تصمیم‌های پروژه

        <!-- هر تصمیم مهم معماری یا محصولی را اینجا بنویس تا چت‌بات بعدی
             بدون اجازه عوضش نکند. از رابط گرافیکی هم می‌توانی اضافه کنی. -->
        """;

    public const string HistoryTemplate = """
        # تاریخچهٔ کارها

        <!-- بعد از هر اعمال موفق یا ناموفق، برنامه خودش اینجا ثبت می‌کند. -->
        """;

    public static string DecisionsPath(string root) =>
        Path.Combine(root, ".chatbridge", "DECISIONS.md");

    public static string HistoryPath(string root) =>
        Path.Combine(root, ".chatbridge", "TASK_HISTORY.md");

    /// <summary>Create the memory files if missing; never overwrite.</summary>
    public static void EnsureTemplates(string root)
    {
        lock (ChatBridgeLock.Gate)
        {
        Directory.CreateDirectory(Path.Combine(root, ".chatbridge"));
        if (!File.Exists(DecisionsPath(root)))
            File.WriteAllText(DecisionsPath(root), DecisionsTemplate + "\n");
        if (!File.Exists(HistoryPath(root)))
            File.WriteAllText(HistoryPath(root), HistoryTemplate + "\n");
        }
    }

    /// <summary>Real content of a memory file, or null when it is missing or
    /// still only the untouched template. Capped by token budget.</summary>
    public static string? ReadDecisions(string root, int tokenCap = 1500)
    {
        var path = DecisionsPath(root);
        if (!File.Exists(path)) return null;
        var text = Util.NormalizeNewlines(File.ReadAllText(path));
        if (StripTemplate(text, DecisionsTemplate).Length == 0) return null;
        return CapTokens(text.Trim(), tokenCap);
    }

    /// <summary>The last <paramref name="count"/> history entries
    /// (each starts with "## "), or null when there are none yet.</summary>
    public static string? ReadHistory(string root, int count = 5, int tokenCap = 1500)
    {
        var path = HistoryPath(root);
        if (!File.Exists(path)) return null;
        var text = Util.NormalizeNewlines(File.ReadAllText(path));
        var entries = new List<string>();
        var current = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                if (current.Count > 0) entries.Add(string.Join("\n", current).Trim());
                current = [line];
            }
            else if (current.Count > 0)
            {
                current.Add(line);
            }
        }
        if (current.Count > 0) entries.Add(string.Join("\n", current).Trim());
        if (entries.Count == 0) return null;
        return CapTokens(string.Join("\n\n", entries.TakeLast(count)), tokenCap);
    }

    public static void AppendDecision(string root, string text)
    {
        var clean = OneLine(text);
        if (clean.Length == 0)
            throw new BridgeException("متن تصمیم خالی است.");
        lock (ChatBridgeLock.Gate)
        {
            EnsureTemplates(root);
            File.AppendAllText(DecisionsPath(root),
                $"- **{DateTime.Now:yyyy-MM-dd HH:mm}** — {clean}\n");
        }
    }

    /// <summary>Log one applied patch. Called for success and for
    /// build/test failure alike, so the next chatbot sees what happened.</summary>
    public static void AppendHistory(
        string root, string? task, IEnumerable<string> changedFiles, string result,
        string? mode = null)
    {
        lock (ChatBridgeLock.Gate)
        {
        EnsureTemplates(root);
        var entry =
            $"\n## {DateTime.Now:yyyy-MM-dd HH:mm} — {OneLine(result)}\n" +
            (string.IsNullOrWhiteSpace(task) ? "" : $"- کار: {OneLine(task)}\n") +
            (string.IsNullOrWhiteSpace(mode) ? "" : $"- حالت: {OneLine(mode)}\n") +
            $"- فایل‌ها: {string.Join(", ", changedFiles)}\n" +
            $"- نتیجهٔ Build/Test: {OneLine(result)}\n";
        File.AppendAllText(HistoryPath(root), entry);
        }
    }

    private static string OneLine(string text)
    {
        var clean = Util.NormalizeNewlines(text).Replace("\n", " ").Trim();
        return clean.Length <= 300 ? clean : clean[..300] + "…";
    }

    /// <summary>What remains after removing the exact template lines.</summary>
    private static string StripTemplate(string text, string template)
    {
        var templateLines = template.Split('\n')
            .Select(l => l.Trim()).Where(l => l.Length > 0).ToHashSet();
        return string.Join("\n", text.Split('\n')
            .Where(l => l.Trim().Length > 0 && !templateLines.Contains(l.Trim())))
            .Trim();
    }

    private static string CapTokens(string text, int tokenCap)
    {
        if (Util.EstimateTokens(text) <= tokenCap) return text;
        var kept = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            if (Util.EstimateTokens(string.Join("\n", kept) + "\n" + line) > tokenCap)
                break;
            kept.Add(line);
        }
        return string.Join("\n", kept).TrimEnd()
               + "\n… (به‌خاطر بودجهٔ توکن کوتاه شد)";
    }
}
