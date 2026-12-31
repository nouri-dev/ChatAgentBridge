using System.Text;
using System.Text.RegularExpressions;

namespace ChatAgentBridge;

public static class Commands
{
    // ---------------------------------------------------------------- init
    public static int Init(string[] args)
    {
        var a = new Args(args);
        var root = Path.GetFullPath(a.ProjectPath);
        if (!Directory.Exists(root))
            throw new BridgeException($"Project folder not found: {a.ProjectPath}");

        var dir = Path.Combine(root, ".chatbridge");
        Directory.CreateDirectory(dir);

        WriteIfMissing(Path.Combine(dir, "PROJECT_CONTEXT.md"), """
            # Project context (keep this short: 1-3k tokens)

            - What this project is:
            - Stack / versions:
            - Architecture and folder responsibilities:
            - Naming and coding conventions:
            - Build command:
            - Test command:
            - Rules the AI must never break:
            - Secrets live in: (name the place, never paste the values)
            """);

        WriteIfMissing(Path.Combine(dir, "config.json"), """
            {
              "budget": 30000,
              "mapTokens": 4000,
              "build": "dotnet build",
              "test": "dotnet test",
              "timeoutSeconds": 600,
              "ignore": []
            }
            """);

        WriteIfMissing(Path.Combine(dir, "ignore.txt"), """
            # One glob per line. These files are never packed.
            # wwwroot/lib/**
            # **/*.min.js
            """);

        // Project memory: decisions + task history (never overwritten).
        var hadDecisions = File.Exists(ProjectMemory.DecisionsPath(root));
        var hadHistory = File.Exists(ProjectMemory.HistoryPath(root));
        ProjectMemory.EnsureTemplates(root);
        Console.WriteLine($"{(hadDecisions ? "kept   " : "created")} {ProjectMemory.DecisionsPath(root)}");
        Console.WriteLine($"{(hadHistory ? "kept   " : "created")} {ProjectMemory.HistoryPath(root)}");

        // Make sure packs/backups can never be committed by accident.
        var gitignore = Path.Combine(root, ".gitignore");
        var existing = File.Exists(gitignore) ? File.ReadAllText(gitignore) : "";
        var additions = new[] { ".chatbridge/", "context-pack.md", "context-pack-part*.md", "CONTINUE_PROJECT.md", "repomix-output.*" }
            .Where(e => !existing.Contains(e)).ToList();
        if (additions.Count > 0)
            File.AppendAllText(gitignore,
                (existing.EndsWith('\n') || existing.Length == 0 ? "" : "\n")
                + string.Join("\n", additions) + "\n");

        RecentProjects.Register(root);
        Console.WriteLine($"Initialized {dir}");
        Console.WriteLine("Next: fill .chatbridge/PROJECT_CONTEXT.md, then run: chatbridge pack . --task \"...\"");
        return 0;
    }

    private static void WriteIfMissing(string path, string content)
    {
        if (File.Exists(path)) { Console.WriteLine($"kept    {path}"); return; }
        File.WriteAllText(path, content + "\n");
        Console.WriteLine($"created {path}");
    }

    // ---------------------------------------------------------------- scan
    public static int Scan(string[] args)
    {
        var a = new Args(args);
        var root = Path.GetFullPath(a.ProjectPath);
        var config = BridgeConfig.Load(root);
        var scan = Scanner.ScanDetailed(root, config);
        var files = scan.Files;

        var rows = files
            .Select(f => (f.RelativePath, Tokens: Util.EstimateTokens(Scanner.ReadText(f))))
            .OrderByDescending(r => r.Tokens)
            .ToList();

        Console.WriteLine($"Files: {rows.Count}   Estimated total tokens: {rows.Sum(r => r.Tokens):N0}");
        Console.WriteLine($"Top {a.GetInt("top", 20)} heaviest files:");
        foreach (var r in rows.Take(a.GetInt("top", 20)))
            Console.WriteLine($"  {r.Tokens,8:N0}  {r.RelativePath}");
        if (scan.Skipped.Count > 0)
        {
            Console.WriteLine($"Skipped ({scan.Skipped.Count}):");
            foreach (var skipped in scan.Skipped)
                Console.WriteLine($"  {skipped.RelativePath} — {skipped.Reason}");
        }
        RecentProjects.Register(root);
        return 0;
    }

    // ---------------------------------------------------------------- pack
    public sealed record PackResult(
        string OutPath, int Tokens, int Budget, List<string> Skipped,
        string Mode = "feature", string DossierId = "",
        string Profile = "generic", string ProfileName = "عمومی",
        string ProfileUrl = "", string Format = "patch");

    public static int Pack(string[] args)
    {
        PackCore(args);
        return 0;
    }

    public static PackResult PackCore(string[] args)
    {
        var a = new Args(args);
        var root = Path.GetFullPath(a.ProjectPath);
        var config = BridgeConfig.Load(root);
        var task = a.Get("task") ?? throw new BridgeException("--task \"...\" is required");
        var mode = PackModes.Get(a.Get("mode"));
        var profile = ChatbotProfiles.Get(a.Get("profile") ?? config.Profile);
        var format = OutputFormats.Get(a.Get("format"));
        var errorText = a.Get("error");
        // Explicit --profile brings its free-tier budget; --budget wins.
        var budget = a.Get("budget") is not null
            ? a.GetInt("budget", config.Budget)
            : a.Get("profile") is not null ? profile.Budget : config.Budget;
        foreach (var suggestion in PromptRepair.Check(task))
            Console.WriteLine($"پیشنهاد بهترشدن درخواست: {suggestion}");
        var mapBudget = a.GetInt("map-tokens", config.MapTokens);
        var outPath = a.Get("out") ?? Path.Combine(root, "context-pack.md");

        var scan = Scanner.ScanDetailed(root, config);
        var files = scan.Files;
        var contents = new Dictionary<string, string>();
        var skippedSecrets = new List<string>(scan.SecretFiles);
        // Files whose *content* looks secret-bearing are kept aside: never
        // auto-selected or mapped, but if the user explicitly ticks one it
        // is included with the secret values masked ([REDACTED]) instead
        // of being refused — the user may not be able to remove a
        // connection string from their code, and the chatbot only needs
        // the structure, never the real password.
        var secretContents = new Dictionary<string, ProjectFile>();
        foreach (var f in files)
        {
            var text = Scanner.ReadText(f);
            if (Scanner.ContainsSecret(text))
            {
                skippedSecrets.Add(f.RelativePath);
                secretContents[f.RelativePath] = f;
                contents[f.RelativePath] = Scanner.RedactSecrets(text);
                continue;
            }
            contents[f.RelativePath] = text;
        }
        files = files.Where(f => !secretContents.ContainsKey(f.RelativePath)).ToList();

        // --- choose full-content files -----------------------------------
        var selected = new List<ProjectFile>();
        var missingSelected = new List<string>();
        var redactedSelected = new List<string>();
        if (a.Get("files") is { } fileList)
        {
            foreach (var name in fileList.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var normalized = name.Replace('\\', '/');
                var match = files.FirstOrDefault(f =>
                    string.Equals(f.RelativePath, normalized, StringComparison.OrdinalIgnoreCase));
                if (match is not null) { selected.Add(match); continue; }
                var secretMatch = secretContents.Values.FirstOrDefault(f =>
                    string.Equals(f.RelativePath, normalized, StringComparison.OrdinalIgnoreCase));
                if (secretMatch is not null)
                {
                    selected.Add(secretMatch);
                    redactedSelected.Add(
                        $"{secretMatch.RelativePath} — با رمز/کلید پوشانده‌شده ([REDACTED]) وارد بسته شد؛ خود فایل دست نخورده است");
                    continue;
                }
                // One bad tick must not kill the whole pack: the file may
                // have been deleted/moved after it was ticked, or be a
                // secret-by-name file (appsettings, .env) that never packs.
                missingSelected.Add(skippedSecrets.Any(s =>
                        string.Equals(s, normalized, StringComparison.OrdinalIgnoreCase))
                    ? $"{normalized} — فایل حساس است (مثل appsettings یا .env) و وارد بسته نمی‌شود"
                    : $"{normalized} — پیدا نشد (حذف یا جابه‌جا شده، یا مسیر پروژه عوض شده) و وارد بسته نشد");
            }
            if (selected.Count == 0 && missingSelected.Count > 0)
                throw new BridgeException(
                    "هیچ‌کدام از فایل‌های انتخاب‌شده وارد بسته نشدند:\n"
                    + string.Join("\n", missingSelected)
                    + "\nفایل دیگری انتخاب کن و دوباره «ساخت بسته» را بزن.");
        }
        if (a.Get("include") is { } include)
        {
            foreach (var pattern in include.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                selected.AddRange(files.Where(f => Util.GlobMatch(pattern, f.RelativePath)));
        }
        selected = selected.DistinctBy(f => f.RelativePath).ToList();

        if (selected.Count == 0)
            selected = AutoSelect(files, contents, task);

        // --- dependency hints: types used by selected files, defined elsewhere
        var typeToFile = new Dictionary<string, string>();
        foreach (var f in files.Where(f => f.Extension == ".cs"))
            foreach (var t in Scanner.DeclaredTypes(contents[f.RelativePath]))
                typeToFile.TryAdd(t, f.RelativePath);

        var hints = new SortedSet<string>();
        var usedTypes = new SortedSet<string>();
        foreach (var f in selected)
            foreach (var word in Regex.Matches(contents[f.RelativePath], @"\b[A-Z]\w{2,}\b")
                         .Select(m => m.Value).Distinct())
            {
                usedTypes.Add(word);
                if (typeToFile.TryGetValue(word, out var where)
                    && selected.All(s => s.RelativePath != where))
                    hints.Add($"{word}  ->  {where}");
            }
        foreach (var t in selected.SelectMany(f => Scanner.DeclaredTypes(contents[f.RelativePath])))
            usedTypes.Add(t);

        // Razor view <-> controller pairing by name.
        var relationHints = new SortedSet<string>();
        foreach (var f in selected)
        {
            var parts = f.RelativePath.Split('/');
            var viewsAt = Array.IndexOf(parts, "Views");
            if (viewsAt >= 0 && viewsAt + 1 < parts.Length && f.Extension == ".cshtml")
            {
                var controller = parts[viewsAt + 1] + "Controller.cs";
                var match = files.FirstOrDefault(x =>
                    string.Equals(Path.GetFileName(x.RelativePath), controller,
                        StringComparison.OrdinalIgnoreCase));
                if (match is not null && selected.All(x => x.RelativePath != match.RelativePath))
                    relationHints.Add($"View {f.RelativePath}  ->  controller {match.RelativePath}");
            }
            if (f.RelativePath.EndsWith("Controller.cs", StringComparison.OrdinalIgnoreCase))
            {
                var area = Path.GetFileNameWithoutExtension(f.RelativePath)[..^"Controller".Length];
                foreach (var view in files.Where(x => x.Extension == ".cshtml"
                             && (x.RelativePath.Contains($"/Views/{area}/", StringComparison.OrdinalIgnoreCase)
                                 || x.RelativePath.StartsWith($"Views/{area}/", StringComparison.OrdinalIgnoreCase))))
                    if (selected.All(x => x.RelativePath != view.RelativePath))
                        relationHints.Add($"Controller {f.RelativePath}  ->  view {view.RelativePath}");
            }
        }

        // DI registrations and EF declarations mentioning the selected types.
        foreach (var f in files.Where(f => f.Extension == ".cs"))
        {
            var name = Path.GetFileName(f.RelativePath);
            foreach (var rawLine in contents[f.RelativePath].Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.Length > 220) continue;
                var mentions = usedTypes.Any(t =>
                    Regex.IsMatch(line, $@"\b{Regex.Escape(t)}\b"));
                if (!mentions) continue;
                if ((name is "Program.cs" or "Startup.cs")
                    && Regex.IsMatch(line, @"\bAdd(Scoped|Transient|Singleton)\b"))
                    relationHints.Add($"DI registration in {f.RelativePath}: {line}");
                else if (Regex.IsMatch(line, @"\bDbSet<|IEntityTypeConfiguration<|OnModelCreating\b"))
                    relationHints.Add($"EF in {f.RelativePath}: {line}");
            }
        }

        // --- build the pack ----------------------------------------------
        var sb = new StringBuilder();
        sb.AppendLine("# Task for the AI assistant");
        sb.AppendLine();
        sb.AppendLine(task);
        sb.AppendLine();
        sb.AppendLine($"## Mode: {mode.Persian} ({mode.Id})");
        sb.AppendLine(mode.Instructions);
        sb.AppendLine();
        sb.AppendLine($"## Chatbot profile: {profile.Name} ({profile.Id})");
        sb.AppendLine(profile.Instructions);
        sb.AppendLine();
        sb.AppendLine($"## Output format: {format.Id}");
        sb.AppendLine(format.Instructions);
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(errorText))
        {
            sb.AppendLine("## Error text");
            sb.AppendLine("```");
            sb.AppendLine(errorText.Trim());
            sb.AppendLine("```");
            sb.AppendLine();
        }
        sb.AppendLine(PackInstructions);

        var projectContext = Path.Combine(root, ".chatbridge", "PROJECT_CONTEXT.md");
        if (File.Exists(projectContext))
        {
            sb.AppendLine("## Project context");
            sb.AppendLine(Util.NormalizeNewlines(File.ReadAllText(projectContext)));
            sb.AppendLine();
        }

        // Project memory: decisions the AI must respect + recent history,
        // so a fresh chatbot does not undo or redo previous work.
        if (ProjectMemory.ReadDecisions(root) is { } decisions)
        {
            sb.AppendLine("## Project decisions (do not change these without asking)");
            sb.AppendLine(decisions);
            sb.AppendLine();
        }
        if (ProjectMemory.ReadHistory(root, count: 5) is { } history)
        {
            sb.AppendLine("## Recent task history");
            sb.AppendLine(history);
            sb.AppendLine();
        }
        // Recent build failures and rejected patches: do not repeat them.
        if (TaskDossier.ReadRecentErrors(root, count: 5) is { } recentErrors)
        {
            sb.AppendLine("## اشتباه‌های قبلی را تکرار نکن (recent errors and rejected patches)");
            sb.AppendLine(recentErrors);
            sb.AppendLine();
        }

        // Repo map (signatures only), capped by its own token budget.
        var map = new StringBuilder();
        foreach (var f in files)
        {
            var sigs = Scanner.Signatures(f, contents[f.RelativePath]);
            if (sigs.Count == 0) continue;
            var chunk = $"### {f.RelativePath}\n" + string.Join("\n", sigs) + "\n";
            if (Util.EstimateTokens(map.ToString() + chunk) > mapBudget) break;
            map.Append(chunk);
        }
        if (map.Length > 0)
        {
            sb.AppendLine("## Repository map (signatures only, bodies omitted)");
            sb.Append(map);
            sb.AppendLine();
        }

        if (hints.Count > 0 || relationHints.Count > 0)
        {
            sb.AppendLine("## Dependency hints (types used by the files below)");
            foreach (var h in relationHints.Take(40)) sb.AppendLine($"- {h}");
            foreach (var h in hints.Take(40)) sb.AppendLine($"- {h}");
            sb.AppendLine();
        }

        // Full files, dropping the least relevant to signature-only if over budget.
        var fullFiles = new List<ProjectFile>(selected);
        string RenderFull() => string.Concat(fullFiles.Select(f =>
            $"## File: {f.RelativePath}\n```\n{contents[f.RelativePath]}\n```\n\n"));
        var dropped = new List<string>();
        while (fullFiles.Count > 1
               && Util.EstimateTokens(sb.ToString() + RenderFull()) > budget)
        {
            dropped.Add(fullFiles[^1].RelativePath);
            fullFiles.RemoveAt(fullFiles.Count - 1);
        }
        sb.Append(RenderFull());

        if (dropped.Count > 0)
        {
            sb.AppendLine("## Also relevant (signatures only, ask if you need the full file)");
            foreach (var rel in dropped)
            {
                var f = files.First(x => x.RelativePath == rel);
                sb.AppendLine($"### {rel}");
                foreach (var s in Scanner.Signatures(f, contents[rel])) sb.AppendLine(s);
            }
            sb.AppendLine();
        }

        var skippedReport = new List<string>();
        skippedReport.AddRange(redactedSelected);
        skippedReport.AddRange(missingSelected);
        skippedReport.AddRange(dropped.Select(d => $"{d} — به‌خاطر بودجهٔ توکن فقط امضایش آمد"));
        // No duplicates (a missing selected secret is already reported
        // above) and no noise about our own generated pack files.
        skippedReport.AddRange(skippedSecrets
            .Where(d => !missingSelected.Concat(redactedSelected).Any(m =>
                m.StartsWith(d + " —", StringComparison.OrdinalIgnoreCase)))
            .Where(d => Path.GetFileName(d) is not
                ("context-pack.md" or "CONTINUE_PROJECT.md")
                && !Path.GetFileName(d).StartsWith("context-pack-part",
                    StringComparison.OrdinalIgnoreCase))
            .Select(d => $"{d} — حساس تشخیص داده شد و وارد بسته نشد"));
        skippedReport.AddRange(scan.Skipped.Select(d => $"{d.RelativePath} — {d.Reason}"));
        if (skippedReport.Count > 0)
        {
            sb.AppendLine("## Files not included in full");
            foreach (var line in skippedReport.Take(60)) sb.AppendLine($"- {line}");
            sb.AppendLine();
        }

        sb.AppendLine("## Task (repeated)");
        sb.AppendLine(task);

        var pack = sb.ToString();
        var tokens = Util.EstimateTokens(pack);
        File.WriteAllText(outPath, pack);

        Console.WriteLine($"Pack written: {outPath}");
        Console.WriteLine($"Estimated tokens: {tokens:N0} / budget {budget:N0}");
        Console.WriteLine($"Full files: {fullFiles.Count}, signature-only: {dropped.Count}, repo map files scanned: {files.Count}");
        if (skippedReport.Count > 0)
        {
            Console.WriteLine($"Skipped / not included in full ({skippedReport.Count}):");
            foreach (var line in skippedReport.Take(60)) Console.WriteLine($"  {line}");
        }
        if (tokens > budget)
            Console.WriteLine("WARNING: still over budget. Narrow --files or raise --budget deliberately.");

        // Task dossier: task + pack now, reply + result on apply.
        var dossierId = TaskDossier.Create(
            root, task, mode, fullFiles.Select(f => f.RelativePath), budget, pack,
            profile.Name, format.Id);
        BridgeConfig.SaveProfile(root, profile.Id);
        Console.WriteLine($"Task dossier: .chatbridge/tasks/{dossierId}");

        if (a.Get("split") is not null)
        {
            var parts = MessageFlow.SplitPack(pack, a.GetInt("split", 12000));
            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
            var stem = Path.GetFileNameWithoutExtension(outPath);
            for (var i = 0; i < parts.Count; i++)
                File.WriteAllText(Path.Combine(dir, $"{stem}-part{i + 1}.md"), parts[i]);
            Console.WriteLine(
                $"Split into {parts.Count} numbered message(s): {stem}-part1.md .. {stem}-part{parts.Count}.md");
            Console.WriteLine("Paste them in order; only the last part asks for the answer.");
        }

        Console.WriteLine("Paste the pack into your web chatbot, save its reply, then: chatbridge apply . --response reply.md");
        RecentProjects.Register(root);
        return new PackResult(outPath, tokens, budget, skippedReport, mode.Id, dossierId,
            profile.Id, profile.Name, profile.Url, format.Id);
    }

    // Persian concept -> English identifier usually used in code.
    private static readonly Dictionary<string, string> PersianSynonyms = new()
    {
        ["نظرات"] = "comment", ["نظر"] = "comment", ["مقاله"] = "article",
        ["کاربر"] = "user", ["مدیر"] = "admin", ["ورود"] = "login",
        ["ثبت نام"] = "register", ["محصول"] = "product", ["سفارش"] = "order",
        ["پرداخت"] = "payment", ["سبد"] = "cart", ["دسته"] = "category",
        ["برچسب"] = "tag", ["جستجو"] = "search", ["صفحه"] = "page",
        ["منو"] = "menu", ["تماس"] = "contact", ["پیام"] = "message",
        ["سوال"] = "question", ["پاسخ"] = "answer", ["پروژه"] = "project",
        ["رزومه"] = "resume", ["گالری"] = "gallery", ["عکس"] = "image",
        ["فایل"] = "file", ["تنظیمات"] = "settings", ["امنیت"] = "security",
        ["رمز"] = "password", ["ایمیل"] = "email", ["اعلان"] = "notification",
        ["گزارش"] = "report", ["داشبورد"] = "dashboard", ["خانه"] = "home",
        ["وبلاگ"] = "blog", ["خبر"] = "news", ["دوره"] = "course",
        ["درس"] = "lesson", ["آزمون"] = "quiz", ["بازی"] = "game",
    };

    private static string NormalizePersian(string text) =>
        text.Replace('ي', 'ی').Replace('ك', 'ک')
            .Replace("\u200c", " ").Replace("\u0640", "");

    /// <summary>Pick files whose name/content match the task keywords: Latin
    /// identifiers, Persian concepts mapped to English identifiers, and
    /// Persian words appearing in file content. --files always wins.</summary>
    private static List<ProjectFile> AutoSelect(
        List<ProjectFile> files, Dictionary<string, string> contents, string task)
    {
        var normalizedTask = NormalizePersian(task);
        var keywords = Regex.Matches(task, @"[A-Za-z][A-Za-z0-9_]{2,}")
            .Select(m => m.Value.ToLowerInvariant())
            .Where(w => w is not ("the" or "and" or "for" or "with" or "add" or "fix" or "make" or "please"))
            .ToHashSet();
        foreach (var (fa, en) in PersianSynonyms)
            if (normalizedTask.Contains(fa)) keywords.Add(en);

        var persianWords = Regex.Matches(normalizedTask, @"[\u0600-\u06FF]{2,}")
            .Select(m => m.Value)
            .Where(w => w is not ("را" or "در" or "به" or "از" or "که" or "این" or "برای"
                or "با" or "شود" or "کن" or "اضافه" or "می" or "های" or "ها" or "یک"))
            .Distinct().ToList();

        if (keywords.Count == 0 && persianWords.Count == 0)
            throw new BridgeException(
                "No keywords in --task to auto-select files. Use --files a.cs,b.cshtml explicitly.");

        var scored = files
            .Select(f =>
            {
                var name = f.RelativePath.ToLowerInvariant();
                var body = contents[f.RelativePath].ToLowerInvariant();
                var score = keywords.Sum(k =>
                    (name.Contains(k) ? 10 : 0) + Math.Min(5, CountOccurrences(body, k)));
                var faBody = NormalizePersian(contents[f.RelativePath]);
                score += persianWords.Sum(w => Math.Min(5, CountOccurrences(faBody, w)));
                return (File: f, Score: score);
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Take(12)
            .Select(x => x.File)
            .ToList();

        if (scored.Count == 0)
            throw new BridgeException("No file matched the task keywords. Use --files explicitly.");
        return scored;
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var i = 0;
        while ((i = text.IndexOf(needle, i, StringComparison.Ordinal)) >= 0)
        {
            count++;
            i += needle.Length;
        }
        return count;
    }

    private const string PackInstructions = """
        ## How to answer (read carefully)

        You are editing an existing project. The repository map shows the whole
        project structure; full content is given only for the relevant files.
        Do not invent files, classes or APIs that are not shown. If you need a
        file that is not included, name it and stop instead of guessing.

        Reply with ONLY patch blocks in exactly this format, no explanations
        inside the blocks:

        <<<FILE relative/path/to/File.cs>>>
        <<<SEARCH>>>
        exact existing text, copied character for character
        <<<REPLACE>>>
        new text
        <<<END>>>

        For a brand-new file:

        <<<CREATE relative/path/to/NewFile.cs>>>
        full file content
        <<<END>>>

        Rules:
        - SEARCH text must appear exactly once in that file. Include enough
          surrounding lines to make it unique.
        - One block per change. Keep changes small and coherent.
        - Never output secrets, passwords, connection strings or API keys.
        - After the blocks you may add a short summary of what changed.

        Anti-duplication rules (important):
        - Before creating a new class, method or service, check the repository
          map: if something similar already exists, extend and reuse it
          instead of creating a duplicate.
        - Follow the pattern of the most similar existing feature in the map.
        - Do not touch files outside the scope of this task.
        - Before deleting or changing a public contract (public method,
          route, model shape), explain why in your summary.
        - If information you need is missing, ask for the exact file instead
          of guessing its content.
        """;

    // --------------------------------------------------------------- apply
    public static int Apply(string[] args)
    {
        var a = new Args(args);
        var root = Path.GetFullPath(a.ProjectPath);
        var config = BridgeConfig.Load(root);
        var responsePath = a.Get("response")
            ?? throw new BridgeException("--response reply.md is required");
        if (!File.Exists(responsePath))
            throw new BridgeException($"Response file not found: {responsePath}");

        var responseText = File.ReadAllText(responsePath);
        var mode = PackModes.Get(a.Get("mode"));
        var dossierId = a.Get("task-dir");

        // Incomplete-reply detection before anything is previewed/applied.
        var check = MessageFlow.CheckReply(responseText);
        foreach (var warning in check.Warnings)
            Console.WriteLine($"هشدار پاسخ ناقص: {warning}");
        if (!check.IsComplete && check.ContinueMessage is not null)
        {
            Console.WriteLine("پیام ادامه برای چت‌بات:");
            Console.WriteLine(check.ContinueMessage);
        }

        List<PlannedChange> plan;
        try
        {
            var patches = Patcher.Parse(responseText);
            if (patches.Count == 0)
                throw new BridgeException(
                    "No patch blocks found. The chatbot must reply with <<<FILE ...>>> blocks (see pack instructions).");
            plan = Patcher.Plan(root, patches); // validates everything before touching disk
        }
        catch (BridgeException ex)
        {
            TaskDossier.AppendError(root, TaskDossier.Categorize(ex.Message), ex.Message);
            throw;
        }
        Patcher.PrintPreview(plan);

        if (a.Has("dry-run"))
        {
            Console.WriteLine("Dry run: nothing was changed.");
            return 0;
        }
        if (!check.IsComplete && !(check.CanForce && a.Has("force-warnings")))
        {
            TaskDossier.AppendError(root, "incomplete",
                string.Join(" ", check.Warnings), plan.Select(p => p.RelativePath));
            throw new BridgeException(check.CanForce
                ? "پاسخ هشدار دارد و اعمال نشد؛ اگر مطمئنی، با --force-warnings دوباره اجرا کن."
                : "پاسخ چت‌بات ناقص است و اعمال نشد؛ پیام ادامه را برایش بفرست و پاسخ کامل را دوباره بده.");
        }
        if (!check.IsComplete)
            Console.WriteLine("هشدارها با --force-warnings نادیده گرفته شدند.");

        if (!a.Has("yes"))
        {
            Console.Write("Apply these changes? [y/N] ");
            var answer = Console.ReadLine()?.Trim().ToLowerInvariant();
            if (answer is not ("y" or "yes"))
            {
                Console.WriteLine("Cancelled. Nothing was changed.");
                return 0;
            }
        }

        var backup = Patcher.Apply(root, plan);
        Console.WriteLine($"Applied {plan.Count} change(s). Backup: {backup}");
        Console.WriteLine("Undo with: chatbridge restore .");
        RecentProjects.Register(root);

        var build = a.Get("build") ?? config.Build;
        var test = a.Get("test") ?? config.Test;
        if (a.Has("no-build")) build = null;
        if (a.Has("no-test")) test = null;

        void LogHistory(string result)
        {
            ProjectMemory.AppendHistory(
                root, a.Get("task"), plan.Select(p => p.RelativePath), result,
                $"{mode.Persian} ({mode.Id})");
            TaskDossier.Complete(root, dossierId, responseText, plan, result, backup);
        }

        // Structured debug loop: parse, compare with the previous failure,
        // count attempts. Never loops by itself; the user approves each fix.
        string FailurePack(string command, int exit, string log)
        {
            log = Scanner.RedactSecrets(log);
        var errors = ErrorParser.Parse(log);
            var comparison = ErrorTracker.RecordFailure(root, errors);
            var attempts = TaskDossier.RecordAttempt(root, dossierId, success: false);
            Console.Error.WriteLine($"مقایسهٔ خطاها با تلاش قبلی: {comparison.SummaryFa()}");
            if (attempts >= 3)
                Console.Error.WriteLine(TaskDossier.TooManyAttemptsWarning);
            var dir = Path.Combine(root, ".chatbridge");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "error-pack.md");
            File.WriteAllText(path, BuildErrorPack(root, command, exit, log,
                plan.Select(x => x.RelativePath), comparison, attempts));
            return path;
        }

        if (build is not null)
        {
            var exit = Util.RunShellCapture(build, root, out var buildLog, config.TimeoutSeconds);
            if (exit != 0)
            {
                LogHistory($"ناموفق — Build شکست خورد (exit {exit})");
                TaskDossier.AppendError(root, "build",
                    $"دستور: {build} (exit {exit})\n{FirstErrorLines(buildLog)}",
                    plan.Select(p => p.RelativePath));
                var errorPack = FailurePack(build, exit, buildLog);
                Console.Error.WriteLine($"BUILD FAILED. Error pack written: {errorPack}");
                Console.Error.WriteLine("Paste it into the chatbot for a fixing patch, or restore the backup.");
                return 2;
            }
        }
        if (test is not null)
        {
            var exit = Util.RunShellCapture(test, root, out var testLog, config.TimeoutSeconds);
            if (exit != 0)
            {
                LogHistory($"ناموفق — تست‌ها شکست خوردند (exit {exit})");
                TaskDossier.AppendError(root, "test",
                    $"دستور: {test} (exit {exit})\n{FirstErrorLines(testLog)}",
                    plan.Select(p => p.RelativePath));
                var errorPack = FailurePack(test, exit, testLog);
                Console.Error.WriteLine($"TESTS FAILED. Error pack written: {errorPack}");
                Console.Error.WriteLine("Paste it into the chatbot for a fixing patch, or restore the backup.");
                return 3;
            }
        }
        if (build is not null || test is not null)
        {
            Console.WriteLine("Build/test passed.");
            ErrorTracker.RecordSuccess(root);
            TaskDossier.RecordAttempt(root, dossierId, success: true);
            LogHistory("موفق — Build/Test پاس شد");
        }
        else
        {
            LogHistory("اعمال شد — بدون Build/Test");
        }
        return 0;
    }

    /// <summary>First error-looking lines of a build/test log, capped.</summary>
    public static string FirstErrorLines(string log)
    {
        var lines = Util.NormalizeNewlines(log).Split('\n')
            .Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var errors = lines.Where(l =>
            l.Contains("error", StringComparison.OrdinalIgnoreCase)
            || l.Contains("FAILED", StringComparison.OrdinalIgnoreCase)).Take(8).ToList();
        return string.Join("\n", errors.Count > 0 ? errors : lines.TakeLast(5));
    }

    // ---------------------------------------------------------- git-status
    public static int GitStatusCommand(string[] args)
    {
        var a = new Args(args);
        var root = Path.GetFullPath(a.ProjectPath);
        var result = GitStatus.Check(root);
        Console.WriteLine(result.Message);
        foreach (var line in result.Changed) Console.WriteLine($"  {line}");
        if (result.Stat.Length > 0)
        {
            Console.WriteLine();
            Console.WriteLine(result.Stat);
        }
        return 0;
    }

    /// <summary>Ready-to-paste failure report (no project access).</summary>
    public static string BuildErrorPack(
        string command, int exitCode, string log, IEnumerable<string> changedFiles) =>
        BuildErrorPack(null, command, exitCode, log, changedFiles, null, 0);

    /// <summary>Error pack v2: structured deduplicated errors, comparison
    /// with the previous attempt, full content of the error files (bounded,
    /// secret-safe) and their relation hints. Fix ONLY these errors.</summary>
    public static string BuildErrorPack(
        string? root, string command, int exitCode, string log,
        IEnumerable<string> changedFiles, ErrorComparison? comparison, int attempts)
    {
        var changed = changedFiles.ToList();
        log = Scanner.RedactSecrets(log);
        var errors = ErrorParser.Parse(log);
        var sb = new StringBuilder();
        sb.AppendLine("# TASK: Fix build/test errors");
        sb.AppendLine();
        sb.AppendLine($"Command: {command}");
        sb.AppendLine($"Exit code: {exitCode}");
        sb.AppendLine($"Changed files in the failed patch: {string.Join(", ", changed)}");
        if (attempts > 0) sb.AppendLine($"Failed attempts for this task so far: {attempts}");
        sb.AppendLine();
        sb.AppendLine("""
            Fix ONLY the errors listed below, with the smallest possible
            change. Check existing types and method signatures before using
            them; do not recreate existing classes. Reply with ONLY patch
            blocks in the same <<<FILE ...>>> / <<<SEARCH>>> / <<<REPLACE>>>
            / <<<END>>> format as before. Do not invent files or APIs; if
            you need a file you cannot see, name it and stop.
            """);
        sb.AppendLine();
        if (attempts >= 3)
            sb.AppendLine($"> {TaskDossier.TooManyAttemptsWarning}");
        if (errors.Count > 0)
        {
            sb.AppendLine($"## Errors ({errors.Count}, deduplicated)");
            for (var i = 0; i < errors.Count; i++)
                sb.AppendLine($"{i + 1}. {errors[i]}");
            sb.AppendLine();
        }
        if (comparison is not null
            && (comparison.New.Count + comparison.Fixed.Count
                + comparison.StillPresent.Count + comparison.Regressed.Count) > 0)
        {
            sb.AppendLine("## Compared with the previous attempt");
            sb.AppendLine(comparison.Detail());
            sb.AppendLine();
        }

        if (root is not null && errors.Count > 0)
        {
            var config = BridgeConfig.Load(root);
            var scan = Scanner.ScanDetailed(root, config);
            var byPath = scan.Files.ToDictionary(
                f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
            var errorFiles = new List<ProjectFile>();
            foreach (var error in errors)
            {
                var rel = Relativize(root, error.File);
                if (byPath.TryGetValue(rel, out var file)
                    && errorFiles.All(f => f.RelativePath != file.RelativePath))
                    errorFiles.Add(file);
                else
                {
                    // Absolute or partial path: match by file name.
                    var name = Path.GetFileName(rel);
                    var match = scan.Files.FirstOrDefault(f =>
                        string.Equals(Path.GetFileName(f.RelativePath), name,
                            StringComparison.OrdinalIgnoreCase));
                    if (match is not null
                        && errorFiles.All(f => f.RelativePath != match.RelativePath))
                        errorFiles.Add(match);
                }
            }

            var spent = 0;
            var included = new List<ProjectFile>();
            foreach (var file in errorFiles.Take(6))
            {
                var text = Scanner.ReadText(file);
                if (Scanner.ContainsSecret(text)) continue;
                var tokens = Util.EstimateTokens(text);
                if (spent + tokens > 14000 && included.Count > 0) break;
                spent += tokens;
                included.Add(file);
                sb.AppendLine($"## File: {file.RelativePath}");
                sb.AppendLine("```");
                sb.AppendLine(text);
                sb.AppendLine("```");
                sb.AppendLine();
            }

            // Relation hints: where the types used in error files live,
            // plus DI/EF lines mentioning them.
            var typeToFile = new Dictionary<string, string>();
            var contents = new Dictionary<string, string>();
            foreach (var f in scan.Files.Where(f => f.Extension == ".cs"))
            {
                var text = Scanner.ReadText(f);
                if (Scanner.ContainsSecret(text)) continue;
                contents[f.RelativePath] = text;
                foreach (var type in Scanner.DeclaredTypes(text))
                    typeToFile.TryAdd(type, f.RelativePath);
            }
            var hints = new SortedSet<string>();
            foreach (var file in included)
            {
                if (!contents.TryGetValue(file.RelativePath, out var text)) continue;
                foreach (var word in Regex.Matches(text, @"\b[A-Z]\w{2,}\b")
                             .Select(m => m.Value).Distinct())
                    if (typeToFile.TryGetValue(word, out var where)
                        && included.All(f => f.RelativePath != where))
                        hints.Add($"{word}  ->  {where}");
            }
            if (hints.Count > 0)
            {
                sb.AppendLine("## Dependency hints");
                foreach (var hint in hints.Take(25)) sb.AppendLine($"- {hint}");
                sb.AppendLine();
            }
        }

        var lines = Util.NormalizeNewlines(log).Split('\n');
        var tail = string.Join("\n", lines.TakeLast(120));
        sb.AppendLine($"## Raw error output (last {Math.Min(120, lines.Length)} lines)");
        sb.AppendLine("```");
        sb.AppendLine(tail);
        sb.AppendLine("```");
        return sb.ToString();
    }

    private static string Relativize(string root, string path)
    {
        var normalized = path.Replace('\\', '/');
        var rootNormalized = Path.GetFullPath(root).Replace('\\', '/').TrimEnd('/');
        return normalized.StartsWith(rootNormalized + "/", StringComparison.OrdinalIgnoreCase)
            ? normalized[(rootNormalized.Length + 1)..]
            : normalized.TrimStart('.', '/');
    }

    // ---------------------------------------------------------- checkpoint
    public static int CheckpointCommand(string[] args)
    {
        var a = new Args(args);
        var root = Path.GetFullPath(a.ProjectPath);
        var outPath = a.Get("out")
            ?? Path.Combine(root, ".chatbridge", "checkpoint.md");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        var pack = Checkpoint.Build(root);
        File.WriteAllText(outPath, pack);
        Console.WriteLine($"Checkpoint written: {outPath}");
        Console.WriteLine($"Estimated tokens: {Util.EstimateTokens(pack):N0}");
        Console.WriteLine("Paste it into the other chatbot to continue exactly where this one stopped.");
        RecentProjects.Register(root);
        return 0;
    }

    // ----------------------------------------------------------------- map
    public static int MapCommand(string[] args)
    {
        var a = new Args(args);
        var root = Path.GetFullPath(a.ProjectPath);
        var outPath = a.Get("out")
            ?? Path.Combine(root, ".chatbridge", "codebase-map.md");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        var map = CodebaseMap.Build(root);
        File.WriteAllText(outPath, map);
        Console.WriteLine($"Codebase map written: {outPath}");
        Console.WriteLine($"Estimated tokens: {Util.EstimateTokens(map):N0}");
        RecentProjects.Register(root);
        return 0;
    }

    // ------------------------------------------------------------ continue
    public static int Continue(string[] args)
    {
        var a = new Args(args);
        var root = Path.GetFullPath(a.ProjectPath);
        var outPath = a.Get("out") ?? Path.Combine(root, "CONTINUE_PROJECT.md");
        var pack = BuildContinuePack(root);
        File.WriteAllText(outPath, pack);
        Console.WriteLine($"Continue pack written: {outPath}");
        Console.WriteLine($"Estimated tokens: {Util.EstimateTokens(pack):N0}");
        Console.WriteLine("Paste it into a fresh chatbot (ChatGPT/Claude/Gemini) to continue without the old chat history.");
        RecentProjects.Register(root);
        return 0;
    }

    /// <summary>Everything a fresh chatbot needs to continue this project:
    /// context, decisions, recent history, repo map and key files.
    /// Same secret exclusions as a normal pack.</summary>
    public static string BuildContinuePack(string root)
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
        sb.AppendLine("# Continue this project");
        sb.AppendLine();
        sb.AppendLine("""
            You are taking over an existing project from another AI assistant.
            Read everything below before suggesting changes. The repository map
            shows what already exists: do not recreate existing classes,
            methods or services; extend them. Do not change the recorded
            project decisions without asking first. If you need a file that is
            not included, name it and stop instead of guessing.

            When you propose code changes, reply with ONLY patch blocks:

            <<<FILE relative/path/to/File.cs>>>
            <<<SEARCH>>>
            exact existing text, copied character for character
            <<<REPLACE>>>
            new text
            <<<END>>>

            For a brand-new file use <<<CREATE relative/path>>> ... <<<END>>>.
            SEARCH text must appear exactly once in that file. Never output
            secrets, passwords, connection strings or API keys. Do not touch
            files outside the task scope, and explain before deleting or
            changing a public contract.
            """);
        sb.AppendLine();

        var projectContext = Path.Combine(root, ".chatbridge", "PROJECT_CONTEXT.md");
        if (File.Exists(projectContext))
        {
            sb.AppendLine("## Project context");
            sb.AppendLine(Util.NormalizeNewlines(File.ReadAllText(projectContext)));
            sb.AppendLine();
        }
        if (ProjectMemory.ReadDecisions(root, tokenCap: 2000) is { } decisions)
        {
            sb.AppendLine("## Project decisions (ask before changing any of these)");
            sb.AppendLine(decisions);
            sb.AppendLine();
        }
        if (ProjectMemory.ReadHistory(root, count: 10, tokenCap: 2500) is { } history)
        {
            sb.AppendLine("## Task history (most recent last)");
            sb.AppendLine(history);
            sb.AppendLine();
        }

        var keyFiles = files
            .Select(f => (File: f,
                Signatures: Scanner.Signatures(f, contents[f.RelativePath]).Count,
                Tokens: Util.EstimateTokens(contents[f.RelativePath])))
            .OrderByDescending(x => x.Signatures)
            .ThenByDescending(x => x.Tokens)
            .Take(15)
            .ToList();
        if (keyFiles.Count > 0)
        {
            sb.AppendLine("## Key files (most declarations first)");
            foreach (var k in keyFiles)
                sb.AppendLine($"- {k.File.RelativePath} ({k.Signatures} declarations, ~{k.Tokens:N0} tokens)");
            sb.AppendLine();
        }

        var map = new StringBuilder();
        foreach (var f in files)
        {
            var sigs = Scanner.Signatures(f, contents[f.RelativePath]);
            if (sigs.Count == 0) continue;
            var chunk = $"### {f.RelativePath}\n" + string.Join("\n", sigs) + "\n";
            if (Util.EstimateTokens(map.ToString() + chunk) > 4000) break;
            map.Append(chunk);
        }
        if (map.Length > 0)
        {
            sb.AppendLine("## Repository map (signatures only, bodies omitted)");
            sb.Append(map);
            sb.AppendLine();
        }

        sb.AppendLine("## Not included");
        sb.AppendLine($"- {secretCount} secret-looking file(s) were excluded entirely; never ask for their values.");
        sb.AppendLine($"- {scan.Skipped.Count} file(s) were skipped (too large, links or unreadable folders).");
        sb.AppendLine();
        sb.AppendLine("Confirm you understood the project, then wait for the next task.");
        return sb.ToString();
    }

    // ------------------------------------------------------------- restore
    public static int Restore(string[] args)
    {
        var a = new Args(args);
        var root = Path.GetFullPath(a.ProjectPath);
        var backupsDir = Path.Combine(root, ".chatbridge", "backups");
        if (!Directory.Exists(backupsDir))
            throw new BridgeException("No backups found.");

        var chosen = a.Get("backup") is { } name
            ? Path.Combine(backupsDir, name)
            : Directory.GetDirectories(backupsDir).OrderByDescending(d => d).FirstOrDefault()
              ?? throw new BridgeException("No backups found.");
        if (!Directory.Exists(chosen))
            throw new BridgeException($"Backup not found: {chosen}");

        var manifest = Path.Combine(chosen, "manifest.txt");
        if (!File.Exists(manifest))
            throw new BridgeException($"Backup has no manifest: {chosen}");

        var failures = new List<string>();
        foreach (var rawLine in File.ReadAllLines(manifest))
        {
            var line = rawLine.TrimEnd('\r', '\n');
            if (line.Trim().Length == 0) continue;
            var parts = line.Split('\t');
            var rel = parts[0].Trim().Replace('\\', '/');
            var existed = parts.Length > 1
                && parts[1].Trim().Equals("existed", StringComparison.OrdinalIgnoreCase);
            try
            {
                var target = Util.ResolveInside(root, rel);
                if (existed)
                {
                    var backupFile = Path.Combine(chosen, rel);
                    if (!File.Exists(backupFile))
                        throw new BridgeException("backup file is missing");
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(backupFile, target, overwrite: true);
                    Console.WriteLine($"restored {rel}");
                }
                else if (File.Exists(target))
                {
                    File.Delete(target);
                    Console.WriteLine($"removed  {rel} (was created by the patch)");
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{rel}: {ex.Message}");
            }
        }
        if (failures.Count > 0)
            throw new BridgeException(
                $"Restore was PARTIAL ({failures.Count} file(s) failed): " +
                $"{string.Join("; ", failures)}. Backup kept at {chosen}.");
        Console.WriteLine($"Restored from {chosen}");
        return 0;
    }
}
