using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace ChatAgentBridge;

/// <summary>Pack modes: the same context, different instructions per job type.</summary>
public static class PackModes
{
    public sealed record Mode(string Id, string Persian, string Instructions);

    public static readonly List<Mode> All =
    [
        new("feature", "توسعه قابلیت", """
            Mode: feature development. Implement the requested feature following
            the pattern of the most similar existing feature. Reply with patch
            blocks only, as described below.
            """),
        new("bugfix", "رفع باگ", """
            Mode: bugfix. First find the root cause from the error text and the
            code; do not patch symptoms. Make the smallest change that fixes
            the root cause, and say in your summary what the root cause was.
            Reply with patch blocks only, as described below.
            """),
        new("review", "بررسی کد", """
            Mode: code review. Do NOT send patch blocks unless explicitly asked.
            Report the issues you find ordered by severity (critical, major,
            minor), each with the file, the problem and a suggested fix.
            """),
        new("refactor", "بازسازی", """
            Mode: refactor. Behavior must stay exactly the same: no new
            features, no changed outputs, routes or model shapes. Work in
            small safe steps and reply with patch blocks only, as below.
            """),
        new("learn", "آموزش", """
            Mode: learning. Explain the code and the concepts in simple
            Persian, step by step, for a learner. Do NOT change any code and
            do not send patch blocks unless explicitly asked.
            """),
    ];

    public static Mode Get(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return All[0];
        return All.FirstOrDefault(m =>
                   string.Equals(m.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
               ?? throw new BridgeException(
                   $"Unknown --mode '{id}'. Use one of: {string.Join(", ", All.Select(m => m.Id))}");
    }
}

/// <summary>Splitting a big pack into numbered chat messages, and checking
/// whether a chatbot reply was cut off mid-patch.</summary>
public static class MessageFlow
{
    /// <summary>Split at line boundaries only (never inside a line). Each part
    /// carries a Persian prefix; stripping the first line of every part and
    /// concatenating reassembles the original text.</summary>
    public static List<string> SplitPack(string pack, int chunkChars)
    {
        if (chunkChars < 200) chunkChars = 200;
        var text = Util.NormalizeNewlines(pack);
        var lines = new List<string>();
        var start = 0;
        while (start < text.Length)
        {
            var nl = text.IndexOf('\n', start);
            if (nl < 0) { lines.Add(text[start..]); break; }
            lines.Add(text[start..(nl + 1)]);
            start = nl + 1;
        }
        if (lines.Count == 0) lines.Add("");

        // Reserve room for the prefix line so parts stay near the budget.
        var budget = Math.Max(100, chunkChars - 60);
        var chunks = new List<string>();
        var current = new StringBuilder();
        foreach (var line in lines)
        {
            if (current.Length > 0 && current.Length + line.Length > budget)
            {
                chunks.Add(current.ToString());
                current.Clear();
            }
            current.Append(line);
        }
        if (current.Length > 0 || chunks.Count == 0) chunks.Add(current.ToString());

        var parts = new List<string>();
        for (var i = 0; i < chunks.Count; i++)
        {
            var prefix = i < chunks.Count - 1
                ? $"[بخش {i + 1} از {chunks.Count} — هنوز پاسخ نده، بخش بعدی می‌آید]\n"
                : chunks.Count == 1
                    ? "[بخش آخر (۱ از ۱) — حالا پاسخ بده]\n"
                    : $"[بخش آخر ({chunks.Count} از {chunks.Count}) — حالا پاسخ بده]\n";
            parts.Add(prefix + chunks[i]);
        }
        return parts;
    }

    /// <summary>Warnings split in two: structural (unclosed block,
    /// missing SEARCH/REPLACE, no blocks — apply is always refused) and
    /// soft (lazy placeholder — the user may consciously force-apply).</summary>
    public sealed record ReplyCheck(
        List<string> Warnings, string? ContinueMessage, bool HasStructural = false)
    {
        public bool IsComplete => Warnings.Count == 0;
        public bool CanForce => Warnings.Count > 0 && !HasStructural;
    }

    private static readonly Regex BlockStart = new(
        @"<<<(FILE|CREATE|FULLFILE)\s+([^>\r\n]+)>>>", RegexOptions.Compiled);

    // "Lazy" replies: the chatbot skipped part of the file instead of
    // sending it whole. Applying those would silently lose code.
    private static readonly Regex LazyReply = new(
        @"بقیه[ٔ ]*(کد|فایل)?[^\n]{0,20}بدون تغییر|بدون تغییر باقی|rest (of the (code|file) )?(remains |stays )?unchanged|unchanged rest|existing code|keep existing|unchanged code|\.\.\.\s*(rest|remaining|بقیه)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>A bare "..." / "…" line standing alone as code. Lines
    /// inside comments or strings (// ..., # ..., "text ...") are real
    /// content, not placeholders, and must not block the reply.</summary>
    private static bool HasPlaceholderLine(string body)
    {
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.Trim();
            if (line is not ("..." or "…")) continue;
            return true;
        }
        return false;
    }

    /// <summary>Detect a reply cut off mid-patch: unclosed block, FILE block
    /// without SEARCH/REPLACE, or no patch blocks at all.</summary>
    public static ReplyCheck CheckReply(string response)
    {
        var text = Util.NormalizeNewlines(response ?? "");
        var warnings = new List<string>();
        var structural = false;
        var starts = BlockStart.Matches(text);
        if (starts.Count == 0)
        {
            structural = true;
            warnings.Add("هیچ بلوک Patch در پاسخ پیدا نشد؛ شاید پاسخ ناقص است یا چت‌بات قالب را رعایت نکرده است.");
        }
        else
        {
            for (var i = 0; i < starts.Count; i++)
            {
                var from = starts[i].Index + starts[i].Length;
                var to = i + 1 < starts.Count ? starts[i + 1].Index : text.Length;
                var body = text[from..to];
                var path = starts[i].Groups[2].Value.Trim();
                if (!body.Contains("<<<END>>>"))
                {
                    structural = true;
                    warnings.Add($"بلوک {path} بسته نشده است (<<<END>>> ندارد)؛ پاسخ وسط کار قطع شده است.");
                }
                else if (starts[i].Groups[1].Value == "FILE"
                         && (!body.Contains("<<<SEARCH>>>") || !body.Contains("<<<REPLACE>>>")))
                {
                    structural = true;
                    warnings.Add($"بلوک {path} بخش SEARCH یا REPLACE ندارد؛ پاسخ ناقص است.");
                }
            }
            // Lazy placeholders inside a block mean missing code.
            var lazy = LazyReply.IsMatch(text)
                || starts.Cast<Match>().Any(s =>
                {
                    var from = s.Index + s.Length;
                    var end = text.IndexOf("<<<END>>>", from, StringComparison.Ordinal);
                    var body = end > from ? text[from..end] : "";
                    return HasPlaceholderLine(body);
                });
            if (lazy)
                warnings.Add("پاسخ تنبل است: چت‌بات بخشی از کد را با «بقیه بدون تغییر» یا «...» رد کرده؛ فایل کامل لازم است.");
            var lastStart = starts[^1].Index;
            var lastEnd = text.LastIndexOf("<<<END>>>", StringComparison.Ordinal);
            if (lastEnd < lastStart && warnings.Count == 0)
            {
                structural = true;
                warnings.Add("آخرین بلوک پاسخ ناتمام مانده است؛ پاسخ قطع شده است.");
            }
        }

        if (warnings.Count == 0) return new ReplyCheck(warnings, null, structural);
        var tail = text.TrimEnd();
        if (tail.Length > 200) tail = tail[^200..];
        var lazyMessage = warnings.Any(w => w.Contains("تنبل"))
            ? "پاسخت ناقص است: بخشی از کد را با «بقیه بدون تغییر» یا «...» رد کرده‌ای. " +
              "هر فایل تغییرکرده را کامل و خط‌به‌خط با قالب <<<FULLFILE relative/path>>> ... <<<END>>> بفرست؛ " +
              "هیچ بخشی را حذف نکن و هیچ placeholder نگذار."
            : null;
        var continueMessage = lazyMessage ??
            "پاسخت ناقص قطع شد. از دقیقاً همان‌جایی که قطع شد ادامه بده و بقیهٔ " +
            "بلوک‌های Patch را با همان قالب <<<FILE ...>>> / <<<SEARCH>>> / " +
            "<<<REPLACE>>> / <<<END>>> کامل کن؛ بخش‌های قبلی را تکرار نکن.\n" +
            "آخرین قسمت پاسخت این بود:\n```\n" + tail + "\n```";
        return new ReplyCheck(warnings, continueMessage, structural);
    }
}

/// <summary>Per-task dossier under .chatbridge/tasks/: what was asked, the
/// pack that was sent, the reply, the changes and the build/test result.
/// Plus the error/mistake log (.chatbridge/ERRORS.md) whose recent entries
/// ride along in every pack so the chatbot does not repeat them.</summary>
public static class TaskDossier
{
    public static string TasksDir(string root) =>
        Path.Combine(root, ".chatbridge", "tasks");

    public static string ErrorsPath(string root) =>
        Path.Combine(root, ".chatbridge", "ERRORS.md");

    private const string ErrorsTemplate = """
        # خطاها و اشتباه‌های قبلی

        <!-- برنامه خودش اینجا ثبت می‌کند: شکست Build/Test و Patchهای ردشده.
             آخرین موردها در هر بسته به چت‌بات گفته می‌شود تا تکرارشان نکند. -->
        """;

    /// <summary>Create the dossier for a fresh pack; returns its id
    /// (folder name) so apply can complete the same dossier.</summary>
    public static string Create(
        string root, string task, PackModes.Mode mode,
        IEnumerable<string> selectedFiles, int budget, string pack,
        string? profile = null, string? format = null)
    {
        lock (ChatBridgeLock.Gate)
        {
        var slug = Slug(task);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        var id = $"{stamp}-{slug}";
        var dir = Path.Combine(TasksDir(root), id);
        for (var n = 2; Directory.Exists(dir); n++)
        {
            id = $"{stamp}-{slug}-{n}";
            dir = Path.Combine(TasksDir(root), id);
        }
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "task.md"),
            $"# کار\n\n{task}\n\n" +
            $"- حالت: {mode.Persian} ({mode.Id})\n" +
            (profile is null ? "" : $"- چت‌بات: {profile}\n") +
            (format is null ? "" : $"- قالب خروجی: {format}\n") +
            $"- بودجهٔ توکن: {budget:N0}\n" +
            $"- تاریخ: {DateTime.Now:yyyy-MM-dd HH:mm}\n" +
            $"- فایل‌های انتخاب‌شده:\n" +
            string.Join("\n", selectedFiles.Select(f => $"  - {f}")) + "\n");
        File.WriteAllText(Path.Combine(dir, "pack.md"), pack);
        return id;
        }
    }

    /// <summary>Resolve a dossier by id or path; null id means the latest.</summary>
    public static string? ResolveDir(string root, string? idOrPath)
    {
        if (!string.IsNullOrWhiteSpace(idOrPath))
        {
            var candidate = Path.IsPathRooted(idOrPath)
                ? idOrPath
                : Path.Combine(TasksDir(root), idOrPath);
            return Directory.Exists(candidate) ? candidate : null;
        }
        if (!Directory.Exists(TasksDir(root))) return null;
        return Directory.GetDirectories(TasksDir(root))
            .OrderByDescending(d => d).FirstOrDefault();
    }

    /// <summary>Save the reply, change summary and outcome into the dossier.</summary>
    public static void Complete(
        string root, string? idOrPath, string response,
        List<PlannedChange> plan, string result, string? backup)
    {
        lock (ChatBridgeLock.Gate)
        {
        var dir = ResolveDir(root, idOrPath);
        if (dir is null) return;
        File.WriteAllText(Path.Combine(dir, "reply.md"), response);
        var summary = new StringBuilder("# تغییرات اعمال‌شده\n\n");
        foreach (var change in plan)
        {
            var diff = Patcher.DiffLines(change.OriginalContent, change.NewContent);
            summary.AppendLine(
                $"- {(change.IsCreate ? "CREATE" : "MODIFY")} {change.RelativePath} " +
                $"(+{diff.Count(d => d.Kind == '+')} / -{diff.Count(d => d.Kind == '-')})");
        }
        File.WriteAllText(Path.Combine(dir, "changes.md"), summary.ToString());
        File.WriteAllText(Path.Combine(dir, "result.md"),
            $"# نتیجه\n\n- {result}\n- تاریخ: {DateTime.Now:yyyy-MM-dd HH:mm}\n" +
            (backup is null ? "" : $"- پشتیبان: {backup}\n"));
        }
    }

    /// <summary>Record one apply attempt in the dossier; returns the
    /// number of failed attempts so far (for the "switch model or split
    /// the task" warning after repeated failures).</summary>
    public static int RecordAttempt(string root, string? idOrPath, bool success)
    {
        lock (ChatBridgeLock.Gate)
        {
        var dir = ResolveDir(root, idOrPath);
        if (dir is null) return 0;
        try
        {
            File.AppendAllText(Path.Combine(dir, "attempts.md"),
                $"- {DateTime.Now:yyyy-MM-dd HH:mm} — {(success ? "موفق" : "ناموفق")}\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Attempt log must never break apply.
        }
        return AttemptCount(dir);
        }
    }

    public static int AttemptCount(string dossierDir)
    {
        var path = Path.Combine(dossierDir, "attempts.md");
        if (!File.Exists(path)) return 0;
        return File.ReadAllLines(path).Count(l => l.Contains("ناموفق"));
    }

    public const string TooManyAttemptsWarning =
        "سه تلاش ناموفق برای این وظیفه ثبت شده؛ بهتر است مدل را عوض کنی یا وظیفه را کوچک‌تر کنی.";

    /// <summary>Append one failure/mistake. Category is a short machine tag
    /// (build, test, duplicate-create, ambiguous-search, missing-search,
    /// secret, traversal, incomplete, invalid).</summary>
    public static void AppendError(
        string root, string category, string detail, IEnumerable<string>? files = null)
    {
        lock (ChatBridgeLock.Gate)
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ".chatbridge"));
            if (!File.Exists(ErrorsPath(root)))
                File.WriteAllText(ErrorsPath(root), ErrorsTemplate + "\n");
            var entry = new StringBuilder();
            entry.AppendLine($"\n## {DateTime.Now:yyyy-MM-dd HH:mm} — {category}");
            foreach (var line in Util.NormalizeNewlines(detail).Split('\n').Take(12))
                if (line.Trim().Length > 0) entry.AppendLine($"- {line.Trim()}");
            if (files is not null)
                entry.AppendLine($"- فایل‌ها: {string.Join(", ", files)}");
            File.AppendAllText(ErrorsPath(root), entry.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The log must never break the real command.
        }
    }

    /// <summary>The last <paramref name="count"/> error/mistake entries.</summary>
    public static string? ReadRecentErrors(string root, int count = 5)
    {
        var path = ErrorsPath(root);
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
        return string.Join("\n\n", entries.TakeLast(count));
    }

    /// <summary>Classify a rejected patch for the mistake log.</summary>
    public static string Categorize(string message)
    {
        if (message.Contains("already exists")) return "duplicate-create";
        if (message.Contains("appears") && message.Contains("times")) return "ambiguous-search";
        if (message.Contains("SEARCH text not found")) return "missing-search";
        if (message.Contains("secret", StringComparison.OrdinalIgnoreCase)) return "secret";
        if (message.Contains("escapes") || message.Contains("Absolute paths")
            || message.Contains("link (symlink")) return "traversal";
        if (message.Contains("missing <<<SEARCH>>>") || message.Contains("No patch blocks"))
            return "incomplete";
        return "invalid";
    }

    private static string Slug(string task)
    {
        var words = Regex.Matches(task.ToLowerInvariant(), @"[a-z0-9]+")
            .Select(m => m.Value).Take(5).ToList();
        var slug = string.Join("-", words);
        if (slug.Length == 0) slug = "task";
        return slug.Length <= 40 ? slug : slug[..40].TrimEnd('-');
    }
}

/// <summary>Read-only git status for the project: what changed since the
/// last commit. Never commits, pushes or stashes anything.</summary>
public static class GitStatus
{
    public sealed record Result(
        bool IsRepo, string Message, List<string> Changed, string Stat);

    public static Result Check(string root)
    {
        var status = RunGit(root, "status", "--porcelain");
        if (status is null)
            return new Result(false,
                "Git روی این سیستم پیدا نشد یا اجرا نشد.", [], "");
        if (status.Value.Exit != 0)
            return new Result(false,
                "این پوشه مخزن Git نیست (یا هنوز Commit نشده است).", [], "");
        var changed = status.Value.Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.TrimEnd()).ToList();
        var diff = RunGit(root, "diff", "--stat");
        var stat = diff is { Exit: 0 } ? diff.Value.Output.Trim() : "";
        var message = changed.Count == 0
            ? "هیچ تغییری نسبت به آخرین Commit نیست."
            : $"{changed.Count} فایل تغییر کرده یا تازه است.";
        return new Result(true, message, changed, stat);
    }

    private static (int Exit, string Output)? RunGit(string root, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = root,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var process = Process.Start(psi);
            if (process is null) return null;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            return (process.ExitCode,
                stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
                                        or InvalidOperationException or IOException)
        {
            return null; // git missing must be graceful, never a crash
        }
    }
}
