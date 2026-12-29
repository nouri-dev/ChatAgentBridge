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
              "ignore": []
            }
            """);

        WriteIfMissing(Path.Combine(dir, "ignore.txt"), """
            # One glob per line. These files are never packed.
            # wwwroot/lib/**
            # **/*.min.js
            """);

        // Make sure packs/backups can never be committed by accident.
        var gitignore = Path.Combine(root, ".gitignore");
        var existing = File.Exists(gitignore) ? File.ReadAllText(gitignore) : "";
        var additions = new[] { ".chatbridge/", "context-pack.md", "repomix-output.*" }
            .Where(e => !existing.Contains(e)).ToList();
        if (additions.Count > 0)
            File.AppendAllText(gitignore,
                (existing.EndsWith('\n') || existing.Length == 0 ? "" : "\n")
                + string.Join("\n", additions) + "\n");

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
        var files = Scanner.Scan(root, config);

        var rows = files
            .Select(f => (f.RelativePath, Tokens: Util.EstimateTokens(Scanner.ReadText(f))))
            .OrderByDescending(r => r.Tokens)
            .ToList();

        Console.WriteLine($"Files: {rows.Count}   Estimated total tokens: {rows.Sum(r => r.Tokens):N0}");
        Console.WriteLine($"Top {a.GetInt("top", 20)} heaviest files:");
        foreach (var r in rows.Take(a.GetInt("top", 20)))
            Console.WriteLine($"  {r.Tokens,8:N0}  {r.RelativePath}");
        return 0;
    }

    // ---------------------------------------------------------------- pack
    public static int Pack(string[] args)
    {
        var a = new Args(args);
        var root = Path.GetFullPath(a.ProjectPath);
        var config = BridgeConfig.Load(root);
        var task = a.Get("task") ?? throw new BridgeException("--task \"...\" is required");
        var budget = a.GetInt("budget", config.Budget);
        var mapBudget = a.GetInt("map-tokens", config.MapTokens);
        var outPath = a.Get("out") ?? Path.Combine(root, "context-pack.md");

        var files = Scanner.Scan(root, config);
        var contents = new Dictionary<string, string>();
        var skippedSecrets = new List<string>();
        foreach (var f in files)
        {
            var text = Scanner.ReadText(f);
            if (Scanner.ContainsSecret(text)) { skippedSecrets.Add(f.RelativePath); continue; }
            contents[f.RelativePath] = text;
        }
        files = files.Where(f => contents.ContainsKey(f.RelativePath)).ToList();

        // --- choose full-content files -----------------------------------
        var selected = new List<ProjectFile>();
        if (a.Get("files") is { } fileList)
        {
            foreach (var name in fileList.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var match = files.FirstOrDefault(f =>
                    string.Equals(f.RelativePath, name.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
                if (match is null)
                    throw new BridgeException($"File not found (or excluded as secret/ignored): {name}");
                selected.Add(match);
            }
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
        foreach (var f in selected)
            foreach (var word in Regex.Matches(contents[f.RelativePath], @"\b[A-Z]\w{2,}\b")
                         .Select(m => m.Value).Distinct())
                if (typeToFile.TryGetValue(word, out var where)
                    && selected.All(s => s.RelativePath != where))
                    hints.Add($"{word}  ->  {where}");

        // --- build the pack ----------------------------------------------
        var sb = new StringBuilder();
        sb.AppendLine("# Task for the AI assistant");
        sb.AppendLine();
        sb.AppendLine(task);
        sb.AppendLine();
        sb.AppendLine(PackInstructions);

        var projectContext = Path.Combine(root, ".chatbridge", "PROJECT_CONTEXT.md");
        if (File.Exists(projectContext))
        {
            sb.AppendLine("## Project context");
            sb.AppendLine(Util.NormalizeNewlines(File.ReadAllText(projectContext)));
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

        if (hints.Count > 0)
        {
            sb.AppendLine("## Dependency hints (types used by the files below)");
            foreach (var h in hints.Take(80)) sb.AppendLine($"- {h}");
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

        sb.AppendLine("## Task (repeated)");
        sb.AppendLine(task);

        var pack = sb.ToString();
        var tokens = Util.EstimateTokens(pack);
        File.WriteAllText(outPath, pack);

        Console.WriteLine($"Pack written: {outPath}");
        Console.WriteLine($"Estimated tokens: {tokens:N0} / budget {budget:N0}");
        Console.WriteLine($"Full files: {fullFiles.Count}, signature-only: {dropped.Count}, repo map files scanned: {files.Count}");
        if (skippedSecrets.Count > 0)
            Console.WriteLine($"Excluded as secret-looking (never packed): {string.Join(", ", skippedSecrets)}");
        if (tokens > budget)
            Console.WriteLine("WARNING: still over budget. Narrow --files or raise --budget deliberately.");
        Console.WriteLine("Paste the pack into your web chatbot, save its reply, then: chatbridge apply . --response reply.md");
        return 0;
    }

    /// <summary>Pick files whose name/content match the task's Latin keywords.
    /// Deliberately simple and explainable; --files always wins.</summary>
    private static List<ProjectFile> AutoSelect(
        List<ProjectFile> files, Dictionary<string, string> contents, string task)
    {
        var keywords = Regex.Matches(task, @"[A-Za-z][A-Za-z0-9_]{2,}")
            .Select(m => m.Value.ToLowerInvariant())
            .Where(w => w is not ("the" or "and" or "for" or "with" or "add" or "fix" or "make" or "please"))
            .Distinct().ToList();

        if (keywords.Count == 0)
            throw new BridgeException(
                "No Latin keywords in --task to auto-select files. Use --files a.cs,b.cshtml explicitly.");

        var scored = files
            .Select(f =>
            {
                var name = f.RelativePath.ToLowerInvariant();
                var body = contents[f.RelativePath].ToLowerInvariant();
                var score = keywords.Sum(k =>
                    (name.Contains(k) ? 10 : 0) + Math.Min(5, CountOccurrences(body, k)));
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

        var patches = Patcher.Parse(File.ReadAllText(responsePath));
        if (patches.Count == 0)
            throw new BridgeException(
                "No patch blocks found. The chatbot must reply with <<<FILE ...>>> blocks (see pack instructions).");

        var plan = Patcher.Plan(root, patches); // validates everything before touching disk
        Patcher.PrintPreview(plan);

        if (a.Has("dry-run"))
        {
            Console.WriteLine("Dry run: nothing was changed.");
            return 0;
        }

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

        var build = a.Get("build") ?? config.Build;
        var test = a.Get("test") ?? config.Test;
        if (a.Has("no-build")) build = null;
        if (a.Has("no-test")) test = null;

        if (build is not null && Util.RunShell(build, root) != 0)
        {
            Console.Error.WriteLine("BUILD FAILED. Send the error output back to the chatbot, or restore the backup.");
            return 2;
        }
        if (test is not null && Util.RunShell(test, root) != 0)
        {
            Console.Error.WriteLine("TESTS FAILED. Send the failing output back to the chatbot, or restore the backup.");
            return 3;
        }
        if (build is not null || test is not null)
            Console.WriteLine("Build/test passed.");
        return 0;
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

        foreach (var line in File.ReadAllLines(manifest).Where(l => l.Length > 0))
        {
            var parts = line.Split('\t');
            var rel = parts[0];
            var existed = parts.Length > 1 && parts[1] == "existed";
            var target = Util.ResolveInside(root, rel);
            if (existed)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(chosen, rel), target, overwrite: true);
                Console.WriteLine($"restored {rel}");
            }
            else if (File.Exists(target))
            {
                File.Delete(target);
                Console.WriteLine($"removed  {rel} (was created by the patch)");
            }
        }
        Console.WriteLine($"Restored from {chosen}");
        return 0;
    }
}
