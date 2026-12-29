using System.Text;
using System.Text.RegularExpressions;

namespace ChatAgentBridge;

/// <summary>One task dossier as shown in the task workspace tab.</summary>
public sealed record TaskSummary(
    string Id, string Date, string Task, string Mode, string Status, int Attempts);

/// <summary>Lists and reads the per-task dossiers under .chatbridge/tasks/
/// so the user can see what was asked, sent, replied and decided — the
/// conversation memory lives here, not in any chatbot's history.</summary>
public static class TaskWorkspace
{
    public static List<TaskSummary> List(string root)
    {
        var dir = TaskDossier.TasksDir(root);
        if (!Directory.Exists(dir)) return [];
        return Directory.GetDirectories(dir)
            .OrderByDescending(d => d)
            .Select(d => Summarize(d))
            .ToList();
    }

    private static TaskSummary Summarize(string dir)
    {
        var id = Path.GetFileName(dir);
        var taskText = ReadIfExists(Path.Combine(dir, "task.md"));
        var task = "";
        var mode = "";
        var date = "";
        foreach (var line in taskText.Split('\n'))
        {
            if (line.StartsWith("- حالت:")) mode = line["- حالت:".Length..].Trim();
            else if (line.StartsWith("- تاریخ:")) date = line["- تاریخ:".Length..].Trim();
        }
        var body = taskText.Split('\n')
            .SkipWhile(l => l.StartsWith('#') || l.Trim().Length == 0)
            .TakeWhile(l => !l.StartsWith("- حالت:"))
            .Select(l => l.Trim()).Where(l => l.Length > 0);
        task = string.Join(" ", body);
        if (task.Length > 160) task = task[..160] + "…";
        if (date.Length == 0 && id.Length >= 15)
            date = $"{id[..4]}-{id[4..6]}-{id[6..8]} {id[9..11]}:{id[11..13]}";

        var result = ReadIfExists(Path.Combine(dir, "result.md"));
        var status = result.Length == 0
            ? "در انتظار پاسخ/اعمال"
            : result.Contains("ناموفق") ? "ناموفق"
            : result.Contains("موفق") ? "موفق"
            : "اعمال شد";
        return new TaskSummary(id, date, task, mode, status,
            TaskDossier.AttemptCount(dir));
    }

    /// <summary>Task + reply + changes + result of one dossier, bounded.</summary>
    public static string Detail(string root, string id)
    {
        var dir = TaskDossier.ResolveDir(root, id)
            ?? throw new BridgeException($"Task dossier not found: {id}");
        // ResolveDir accepts paths; keep reads inside the tasks folder.
        var tasksFull = Path.GetFullPath(TaskDossier.TasksDir(root));
        if (!Path.GetFullPath(dir).StartsWith(tasksFull, StringComparison.OrdinalIgnoreCase))
            throw new BridgeException($"Task dossier not found: {id}");
        var sb = new StringBuilder();
        foreach (var (file, title) in new[]
                 {
                     ("task.md", "کار"), ("changes.md", "تغییرات"),
                     ("result.md", "نتیجه"), ("attempts.md", "تلاش‌ها"),
                     ("reply.md", "پاسخ چت‌بات"),
                 })
        {
            var text = ReadIfExists(Path.Combine(dir, file));
            if (text.Length == 0) continue;
            sb.AppendLine($"## {title}");
            sb.AppendLine(text.Length > 6000 ? text[..6000] + "\n… (کوتاه شد)" : text);
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }

    private static string ReadIfExists(string path) =>
        File.Exists(path) ? Util.NormalizeNewlines(File.ReadAllText(path)) : "";
}

/// <summary>Checkpoint handoff: everything a different chatbot needs to pick
/// up exactly where the previous one stopped — latest task, what is done,
/// what is not, current problems, rules and the next step. Built from real
/// dossier/history/git/error data, never from chat history.</summary>
public static class Checkpoint
{
    public static string Build(string root)
    {
        root = Path.GetFullPath(root);
        var sb = new StringBuilder();
        sb.AppendLine("# Checkpoint — ادامهٔ کار با چت‌بات دیگر");
        sb.AppendLine();
        sb.AppendLine("""
            This project was already in progress with another AI assistant.
            Below is the exact state. Do not recreate existing classes,
            methods or services; extend what exists. Do not change the
            recorded decisions without asking. If you need a file that is
            not included, name it and stop instead of guessing.

            When you propose code changes, reply with ONLY patch blocks:
            <<<FILE relative/path>>> / <<<SEARCH>>> exact existing text /
            <<<REPLACE>>> new text / <<<END>>>, and <<<CREATE relative/path>>>
            ... <<<END>>> for new files. SEARCH must appear exactly once.
            Never output secrets, passwords, connection strings or API keys.
            """);
        sb.AppendLine();

        var projectContext = Path.Combine(root, ".chatbridge", "PROJECT_CONTEXT.md");
        if (File.Exists(projectContext))
        {
            sb.AppendLine("## Project context");
            sb.AppendLine(Util.NormalizeNewlines(File.ReadAllText(projectContext)));
            sb.AppendLine();
        }

        var latest = TaskWorkspace.List(root).FirstOrDefault();
        var latestDir = TaskDossier.ResolveDir(root, null);
        sb.AppendLine("## وظیفهٔ جاری (current task)");
        if (latest is not null && latestDir is not null)
        {
            sb.AppendLine($"- کار: {latest.Task}");
            sb.AppendLine($"- حالت: {latest.Mode} — وضعیت: {latest.Status} — تلاش‌های ناموفق: {latest.Attempts}");
            var changes = ReadBounded(Path.Combine(latestDir, "changes.md"), 2000);
            if (changes.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("### انجام‌شده در این وظیفه (done)");
                sb.AppendLine(changes);
            }
            var result = ReadBounded(Path.Combine(latestDir, "result.md"), 1000);
            if (result.Length > 0)
            {
                sb.AppendLine("### نتیجهٔ آخرین تلاش (last result)");
                sb.AppendLine(result);
            }
        }
        else
        {
            sb.AppendLine("- هنوز وظیفه‌ای ثبت نشده است.");
        }
        sb.AppendLine();

        if (ProjectMemory.ReadHistory(root, count: 5) is { } history)
        {
            sb.AppendLine("## کارهای قبلی (recent task history)");
            sb.AppendLine(history);
            sb.AppendLine();
        }

        var lastErrors = ErrorTracker.LastErrors(root);
        sb.AppendLine("## مشکلات فعلی (current problems)");
        if (lastErrors.Count > 0)
        {
            sb.AppendLine("خطاهای Build/Test که هنوز باز هستند:");
            foreach (var e in lastErrors.Take(20)) sb.AppendLine($"- {e}");
        }
        else
        {
            sb.AppendLine("- خطای باز ثبت‌شده‌ای نیست.");
        }
        if (TaskDossier.ReadRecentErrors(root, count: 3) is { } recent)
        {
            sb.AppendLine();
            sb.AppendLine("اشتباه‌های اخیر را تکرار نکن:");
            sb.AppendLine(recent);
        }
        sb.AppendLine();

        var git = GitStatus.Check(root);
        sb.AppendLine("## فایل‌های تغییرکرده نسبت به آخرین Commit (uncommitted changes)");
        sb.AppendLine(git.Message);
        foreach (var line in git.Changed.Take(40)) sb.AppendLine($"- {line}");
        sb.AppendLine();

        sb.AppendLine("## قوانین (rules)");
        if (ProjectMemory.ReadDecisions(root) is { } decisions)
            sb.AppendLine(decisions);
        sb.AppendLine("- کلاس‌ها و سرویس‌های موجود را دوباره نساز؛ همان‌ها را گسترش بده.");
        sb.AppendLine("- فایل‌های خارج از محدودهٔ وظیفه را تغییر نده.");
        sb.AppendLine("- قبل از حذف یا تغییر قرارداد عمومی (متد عمومی، مسیر، شکل مدل) دلیلش را بگو.");
        sb.AppendLine();

        sb.AppendLine("## قدم بعدی (next step)");
        sb.AppendLine(lastErrors.Count > 0
            ? "اول خطاهای باز بالا را با کوچک‌ترین تغییر ممکن رفع کن و فقط Patch برگردان."
            : latest is { Status: "ناموفق" }
                ? "آخرین تلاش ناموفق بوده؛ علت را از نتیجهٔ بالا پیدا کن و ادامه بده."
                : "وضعیت را تأیید کن و منتظر وظیفهٔ بعدی بمان؛ چیزی را خودسرانه تغییر نده.");
        return sb.ToString();
    }

    private static string ReadBounded(string path, int maxChars)
    {
        if (!File.Exists(path)) return "";
        var text = Util.NormalizeNewlines(File.ReadAllText(path)).Trim();
        return text.Length > maxChars ? text[..maxChars] + "\n… (کوتاه شد)" : text;
    }
}

/// <summary>Exports a bounded, secret-safe codebase map to
/// .chatbridge/codebase-map.md: folders, types with member counts, Razor
/// pages, DI registrations, EF DbSets, largest files, duplicate type
/// names and TODO/FIXME markers.</summary>
public static class CodebaseMap
{
    public static string Build(string root)
    {
        root = Path.GetFullPath(root);
        var config = BridgeConfig.Load(root);
        var scan = Scanner.ScanDetailed(root, config);
        var contents = new Dictionary<string, string>();
        var secretCount = scan.SecretFiles.Count;
        foreach (var f in scan.Files)
        {
            var text = Scanner.ReadText(f);
            if (Scanner.ContainsSecret(text)) { secretCount++; continue; }
            contents[f.RelativePath] = text;
        }
        var files = scan.Files.Where(f => contents.ContainsKey(f.RelativePath)).ToList();

        var sb = new StringBuilder();
        sb.AppendLine("# Codebase map");
        sb.AppendLine();
        sb.AppendLine($"- Generated: {DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"- Files: {files.Count} (secret-looking excluded: {secretCount}, skipped: {scan.Skipped.Count})");
        sb.AppendLine();

        sb.AppendLine("## Folders");
        foreach (var group in files
                     .GroupBy(f => f.RelativePath.Contains('/')
                         ? f.RelativePath[..f.RelativePath.LastIndexOf('/')]
                         : "(root)")
                     .OrderByDescending(g => g.Count()).Take(40))
            sb.AppendLine($"- {group.Key}/ — {group.Count()} file(s)");
        sb.AppendLine();

        var typeFiles = new Dictionary<string, List<string>>();
        var typeRows = new List<string>();
        foreach (var f in files.Where(f => f.Extension == ".cs"))
        {
            var members = Scanner.Signatures(f, contents[f.RelativePath]).Count;
            foreach (var type in Scanner.DeclaredTypes(contents[f.RelativePath]))
            {
                if (!typeFiles.TryGetValue(type, out var list))
                    typeFiles[type] = list = [];
                list.Add(f.RelativePath);
                typeRows.Add($"- {type} — {f.RelativePath} ({members} declarations in file)");
            }
        }
        sb.AppendLine("## Types (C#)");
        foreach (var row in typeRows.Take(200)) sb.AppendLine(row);
        if (typeRows.Count > 200) sb.AppendLine($"- … and {typeRows.Count - 200} more");
        sb.AppendLine();

        var duplicates = typeFiles.Where(kv => kv.Value.Count > 1).ToList();
        if (duplicates.Count > 0)
        {
            sb.AppendLine("## ⚠ Duplicate type names (possible duplicated code)");
            foreach (var (type, where) in duplicates.Take(40))
                sb.AppendLine($"- {type}: {string.Join(", ", where)}");
            sb.AppendLine();
        }

        var razor = files.Where(f => f.Extension is ".cshtml" or ".razor").ToList();
        if (razor.Count > 0)
        {
            sb.AppendLine("## Razor pages/views");
            foreach (var f in razor.Take(100))
            {
                var model = contents[f.RelativePath].Split('\n')
                    .Select(l => l.Trim())
                    .FirstOrDefault(l => l.StartsWith("@model") || l.StartsWith("@page"));
                sb.AppendLine($"- {f.RelativePath}{(model is null ? "" : $"  ({model})")}");
            }
            sb.AppendLine();
        }

        var di = new List<string>();
        var dbSets = new List<string>();
        foreach (var f in files.Where(f => f.Extension == ".cs"))
        {
            foreach (var raw in contents[f.RelativePath].Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.Length > 220) continue;
                if (Regex.IsMatch(line, @"\bAdd(Scoped|Transient|Singleton)\b"))
                    di.Add($"- {f.RelativePath}: {line}");
                if (Regex.IsMatch(line, @"\bDbSet<"))
                    dbSets.Add($"- {f.RelativePath}: {line}");
            }
        }
        if (di.Count > 0)
        {
            sb.AppendLine("## DI registrations");
            foreach (var row in di.Take(60)) sb.AppendLine(row);
            sb.AppendLine();
        }
        if (dbSets.Count > 0)
        {
            sb.AppendLine("## EF DbSets");
            foreach (var row in dbSets.Take(60)) sb.AppendLine(row);
            sb.AppendLine();
        }

        sb.AppendLine("## Largest files (estimated tokens)");
        foreach (var f in files
                     .Select(f => (f.RelativePath,
                         Tokens: Util.EstimateTokens(contents[f.RelativePath])))
                     .OrderByDescending(x => x.Tokens).Take(20))
            sb.AppendLine($"- {f.RelativePath} — ~{f.Tokens:N0}");
        sb.AppendLine();

        var todos = new List<string>();
        foreach (var f in files)
        {
            var lines = contents[f.RelativePath].Split('\n');
            for (var i = 0; i < lines.Length && todos.Count < 60; i++)
                if (Regex.IsMatch(lines[i], @"\b(TODO|FIXME|HACK)\b"))
                    todos.Add($"- {f.RelativePath}:{i + 1} {lines[i].Trim()}");
        }
        if (todos.Count > 0)
        {
            sb.AppendLine("## TODO / FIXME");
            foreach (var row in todos) sb.AppendLine(row);
            sb.AppendLine();
        }
        return sb.ToString();
    }
}
