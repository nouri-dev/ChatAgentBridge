namespace ChatAgentBridge;

/// <summary>Dependency-free end-to-end checks: `chatbridge selftest`.
/// Builds a throwaway sample project and exercises pack/apply/restore
/// plus the safety refusals. Used by CI instead of a test framework.</summary>
public static class SelfTest
{
    private static int _passed;
    private static int _failed;

    public static int Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "chatbridge-selftest-" + Guid.NewGuid().ToString("N"));
        // Keep the recent-projects registry inside the throwaway folder so
        // selftest never touches the user's real registry.
        var previousHome = Environment.GetEnvironmentVariable("CHATBRIDGE_HOME");
        Environment.SetEnvironmentVariable("CHATBRIDGE_HOME", Path.Combine(root, "bridge-home"));
        Directory.CreateDirectory(Path.Combine(root, "Controllers"));
        Directory.CreateDirectory(Path.Combine(root, "Models"));
        try
        {
            File.WriteAllText(Path.Combine(root, "Models", "Comment.cs"),
                "namespace Demo.Models;\npublic class Comment\n{\n    public int Id { get; set; }\n    public string Text { get; set; } = \"\";\n}\n");
            File.WriteAllText(Path.Combine(root, "Controllers", "CommentsController.cs"),
                "using Demo.Models;\nnamespace Demo.Controllers;\npublic class CommentsController\n{\n    public Comment Get() => new Comment();\n}\n");
            File.WriteAllText(Path.Combine(root, "appsettings.json"),
                "{ \"ConnectionStrings\": { \"Default\": \"Server=x;Password=hunter2secret\" } }\n");
            File.WriteAllText(Path.Combine(root, ".env"), "API_KEY=sk-1234567890abcdefghij\n");

            Check("init creates config",
                Commands.Init([root]) == 0
                && File.Exists(Path.Combine(root, ".chatbridge", "PROJECT_CONTEXT.md")));

            var packPath = Path.Combine(root, "context-pack.md");
            Check("pack succeeds",
                Commands.Pack([root, "--task", "Add Approved flag to Comment model",
                    "--files", "Models/Comment.cs", "--out", packPath]) == 0);
            var pack = File.ReadAllText(packPath);
            Check("pack contains selected file", pack.Contains("class Comment"));
            Check("pack contains repo map", pack.Contains("CommentsController"));
            Check("pack contains patch protocol", pack.Contains("<<<SEARCH>>>"));
            Check("pack excludes appsettings secret", !pack.Contains("hunter2secret"));
            Check("pack excludes .env secret", !pack.Contains("sk-1234567890"));

            var reply = Path.Combine(root, "reply.md");
            File.WriteAllText(reply, """
                Here is the change:
                <<<FILE Models/Comment.cs>>>
                <<<SEARCH>>>
                    public string Text { get; set; } = "";
                <<<REPLACE>>>
                    public string Text { get; set; } = "";
                    public bool Approved { get; set; }
                <<<END>>>
                <<<CREATE Models/CommentViewModel.cs>>>
                namespace Demo.Models;
                public class CommentViewModel
                {
                    public string Text { get; set; } = "";
                }
                <<<END>>>
                """);

            Check("apply dry-run changes nothing",
                Commands.Apply([root, "--response", reply, "--dry-run", "--no-build", "--no-test"]) == 0
                && !File.ReadAllText(Path.Combine(root, "Models", "Comment.cs")).Contains("Approved"));

            Check("apply writes patch and creates file",
                Commands.Apply([root, "--response", reply, "--yes", "--no-build", "--no-test"]) == 0
                && File.ReadAllText(Path.Combine(root, "Models", "Comment.cs")).Contains("Approved")
                && File.Exists(Path.Combine(root, "Models", "CommentViewModel.cs")));

            Check("restore undoes patch and creation",
                Commands.Restore([root]) == 0
                && !File.ReadAllText(Path.Combine(root, "Models", "Comment.cs")).Contains("Approved")
                && !File.Exists(Path.Combine(root, "Models", "CommentViewModel.cs")));

            Check("path traversal is refused", Throws(() =>
                Patcher.Plan(root, Patcher.Parse(
                    "<<<CREATE ../evil.cs>>>\nclass Evil {}\n<<<END>>>\n"))));

            Check("secret file patch is refused", Throws(() =>
                Patcher.Plan(root, Patcher.Parse(
                    "<<<FILE appsettings.json>>>\n<<<SEARCH>>>\nx\n<<<REPLACE>>>\ny\n<<<END>>>\n"))));

            Check("ambiguous SEARCH is refused", Throws(() =>
            {
                File.WriteAllText(Path.Combine(root, "Models", "Dup.cs"),
                    "class A { int X; int X; }\n");
                Patcher.Plan(root, Patcher.Parse(
                    "<<<FILE Models/Dup.cs>>>\n<<<SEARCH>>>\nint X;\n<<<REPLACE>>>\nint Y;\n<<<END>>>\n"));
            }));

            Check("missing SEARCH is refused", Throws(() =>
                Patcher.Plan(root, Patcher.Parse(
                    "<<<FILE Models/Comment.cs>>>\n<<<SEARCH>>>\nnot present\n<<<REPLACE>>>\nx\n<<<END>>>\n"))));

            const string uiToken = "test-token";
            string UiBody(object value) => System.Text.Json.JsonSerializer.Serialize(value);
            (int Status, string ContentType, string Payload) UiPost(
                string path, string body, string? token = uiToken,
                string? origin = null, string? contentType = "application/json") =>
                Ui.Handle("POST", path, body, root, uiToken, token,
                    "127.0.0.1:5317", origin, contentType);

            var uiPage = Ui.Handle("GET", "/?token=" + uiToken, "", root, uiToken,
                host: "127.0.0.1:5317");
            Check("ui page renders with token",
                uiPage.Status == 200 && uiPage.Payload.Contains("Chat")
                && uiPage.Payload.Contains(uiToken));
            Check("ui page has select-all for the file list",
                uiPage.Payload.Contains("id=\"selectAll\"")
                && uiPage.Payload.Contains("toggleSelectAll")
                && uiPage.Payload.Contains("انتخاب همهٔ موارد"));
            Check("ui page refuses without token",
                Ui.Handle("GET", "/", "", root, uiToken, host: "127.0.0.1:5317").Status == 403);
            // In-process server handle for the desktop shell: starts without
            // a browser, serves the page at its token URL, stops on Dispose.
            var serverPort = 15417 + Random.Shared.Next(2000);
            string serverUrl;
            using (var server = Ui.Start(root, serverPort))
            {
                serverUrl = server.Url;
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                var served = http.GetStringAsync(server.Url).GetAwaiter().GetResult();
                Check("ui server handle serves page at token url",
                    server.Url.Contains("token=") && served.Contains("ChatAgentBridge"));
            }
            var serverStopped = false;
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
                http.GetStringAsync(serverUrl).GetAwaiter().GetResult();
            }
            catch { serverStopped = true; }
            Check("ui server handle stops on dispose", serverStopped);
            var uiScan = UiPost("/api/scan", UiBody(new { path = root }));
            Check("ui scan lists files without secrets",
                uiScan.Status == 200 && uiScan.Payload.Contains("Comment.cs")
                && !uiScan.Payload.Contains("appsettings"));
            // The pack written earlier (context-pack.md in the project root)
            // must not come back in the scan, or select-all would embed the
            // previous pack inside the next one.
            Check("generated pack files are not scanned again",
                !uiScan.Payload.Contains("context-pack.md"));
            var uiPackEmptyTask = UiPost("/api/pack", UiBody(new
            {
                path = root, task = "", budget = 30000,
                files = new[] { "Models/Comment.cs" },
                mode = "feature", errorText = "", profile = "generic",
                format = "patch",
            }));
            Check("ui pack refuses empty task with a clear message",
                uiPackEmptyTask.Status == 400
                && uiPackEmptyTask.Payload.Contains("متن کار خالی است"));
            // One ticked file with a secret-looking value must not kill the
            // whole pack or be refused: it is included with the secret
            // masked, a deleted-after-ticking file is skipped and reported.
            File.WriteAllText(Path.Combine(root, "Controllers", "SecretController.cs"),
                "class SecretController { string Cs = \"Server=x;User Id=sa;Password=hunter2secret\"; }\n");
            var mixedPack = Commands.PackCore([root, "--task", "explain the comment model",
                "--files", "Models/Comment.cs,Controllers/SecretController.cs,Controllers/Gone.cs",
                "--out", Path.Combine(root, ".chatbridge", "mixed-pack.md")]);
            var mixedText = File.ReadAllText(
                Path.Combine(root, ".chatbridge", "mixed-pack.md"));
            Check("pack includes ticked secret file redacted, skips missing",
                mixedPack.Skipped.Any(s => s.Contains("SecretController.cs")
                    && s.Contains("[REDACTED]"))
                && mixedPack.Skipped.Any(s => s.Contains("Gone.cs"))
                && mixedText.Contains("class Comment")
                && mixedText.Contains("class SecretController")
                && !mixedText.Contains("hunter2secret"));
            var onlySecret = Commands.PackCore([root, "--task", "explain",
                "--files", "Controllers/SecretController.cs",
                "--out", Path.Combine(root, ".chatbridge", "only-secret.md")]);
            Check("pack of only a secret-bearing file builds redacted",
                onlySecret.Skipped.Any(s => s.Contains("[REDACTED]"))
                && !File.ReadAllText(Path.Combine(root, ".chatbridge", "only-secret.md"))
                    .Contains("hunter2secret"));
            var uiSearch = UiPost("/api/search",
                UiBody(new { path = root, q = "class Comment" }));
            Check("content search finds file by inner text",
                uiSearch.Status == 200 && uiSearch.Payload.Contains("Comment.cs"));
            var uiRelated = UiPost("/api/related",
                UiBody(new { path = root, files = new[] { "Models/Comment.cs" } }));
            Check("related endpoint suggests controller",
                uiRelated.Status == 200 && uiRelated.Payload.Contains("CommentsController"));
            Check("ui api refuses without token",
                UiPost("/api/scan", UiBody(new { path = root }), token: null).Status == 403);
            Check("ui api refuses bad Origin",
                UiPost("/api/scan", UiBody(new { path = root }),
                    origin: "https://evil.example").Status == 403);
            Check("ui api refuses non-json body",
                UiPost("/api/scan", "path=x", contentType: "text/plain").Status == 415);
            var previewReply =
                "<<<FILE Models/Comment.cs>>>\n<<<SEARCH>>>\n    public int Id { get; set; }\n<<<REPLACE>>>\n    public int Id { get; set; }\n    public bool Approved { get; set; }\n<<<END>>>\n";
            var uiPreview = UiPost("/api/preview", UiBody(new { path = root, response = previewReply }));
            Check("ui preview shows diff and hash",
                uiPreview.Status == 200 && uiPreview.Payload.Contains("Approved")
                && uiPreview.Payload.Contains("previewHash"));
            var uiApplyNoConfirm = UiPost("/api/apply", UiBody(new { path = root, response = "x" }));
            Check("ui apply refuses without confirmation", uiApplyNoConfirm.Status == 400);
            var uiApplyBadHash = UiPost("/api/apply",
                UiBody(new { path = root, response = previewReply, confirm = true, previewHash = "bad" }));
            Check("ui apply refuses preview-hash mismatch", uiApplyBadHash.Status == 400
                && !File.ReadAllText(Path.Combine(root, "Models", "Comment.cs")).Contains("Approved"));

            Check("diff shows duplicate-line removal",
                Patcher.DiffLines("a\nx\nx\nb\n", "a\nx\nb\n")
                    .Count(d => d.Kind == '-' && d.Line == "x") == 1);

            var twoPatches = Patcher.Plan(root, Patcher.Parse(
                "<<<FILE Models/Comment.cs>>>\n<<<SEARCH>>>\n    public int Id { get; set; }\n<<<REPLACE>>>\n    public int Id { get; set; }\n    public bool Approved { get; set; }\n<<<END>>>\n" +
                "<<<FILE Models/Comment.cs>>>\n<<<SEARCH>>>\n    public string Text { get; set; } = \"\";\n<<<REPLACE>>>\n    public string Text { get; set; } = \"\";\n    public bool Reviewed { get; set; }\n<<<END>>>\n"));
            Patcher.Apply(root, twoPatches);
            var commentAfter = File.ReadAllText(Path.Combine(root, "Models", "Comment.cs"));
            Check("two patches to same file both apply",
                commentAfter.Contains("Approved") && commentAfter.Contains("Reviewed"));

            File.WriteAllText(Path.Combine(root, "Models", "Crlf.cs"),
                "class Crlf\r\n{\r\n    int X;\r\n}\r\n");
            Patcher.Apply(root, Patcher.Plan(root, Patcher.Parse(
                "<<<FILE Models/Crlf.cs>>>\n<<<SEARCH>>>\n    int X;\n<<<REPLACE>>>\n    int Y;\n<<<END>>>\n")));
            var crlfRaw = File.ReadAllText(Path.Combine(root, "Models", "Crlf.cs"));
            Check("CRLF newlines are preserved",
                crlfRaw.Contains("int Y;") && crlfRaw.Contains("\r\n")
                && !crlfRaw.Replace("\r\n", "").Contains("\n"));

            File.WriteAllText(Path.Combine(root, "A.txt"), "old\n");
            File.WriteAllText(Path.Combine(root, "blocker"), "not a folder\n");
            var rollbackPlan = new List<PlannedChange>
            {
                new("A.txt", Path.Combine(root, "A.txt"), "old\n", "new\n", false, "old\n", "\n"),
                new("blocker/B.txt", Path.Combine(root, "blocker", "B.txt"), null, "x\n", true),
            };
            Check("rollback restores first file when second write fails",
                Throws(() => Patcher.Apply(root, rollbackPlan))
                && File.ReadAllText(Path.Combine(root, "A.txt")) == "old\n");

            // ---- v0.4 checks ------------------------------------------------
            Directory.CreateDirectory(Path.Combine(root, "Views", "Articles"));
            Directory.CreateDirectory(Path.Combine(root, "Data"));
            Directory.CreateDirectory(Path.Combine(root, "bin"));
            File.WriteAllText(Path.Combine(root, "Views", "Articles", "Index.cshtml"),
                "@model List<Article>\n<h1>مقاله‌ها</h1>\n");
            File.WriteAllText(Path.Combine(root, "Controllers", "ArticlesController.cs"),
                "namespace Demo.Controllers;\npublic class ArticlesController\n{\n    private readonly ICommentService _comments;\n    public Article Latest { get; set; }\n}\n");
            File.WriteAllText(Path.Combine(root, "Program.cs"),
                "var builder = WebApplication.CreateBuilder(args);\nbuilder.Services.AddScoped<ICommentService, CommentService>();\n");
            File.WriteAllText(Path.Combine(root, "Data", "AppDbContext.cs"),
                "namespace Demo.Data;\npublic class AppDbContext\n{\n    public DbSet<Comment> Comments { get; set; }\n    public DbSet<Article> Articles { get; set; }\n}\n");
            File.WriteAllText(Path.Combine(root, "Models", "Article.cs"),
                "namespace Demo.Models;\npublic class Article { public int Id { get; set; } }\n");
            File.WriteAllText(Path.Combine(root, "bin", "Generated.cs"), "class Generated {}\n");
            File.WriteAllText(Path.Combine(root, "Models", "Big.cs"),
                "//" + new string('x', 600 * 1024) + "\nclass Big {}\n");

            var faPackPath = Path.Combine(root, "fa-pack.md");
            Check("Persian-only task auto-selects comment files",
                Commands.Pack([root, "--task", "تأیید نظرات کاربران را اضافه کن",
                    "--out", faPackPath]) == 0
                && File.ReadAllText(faPackPath).Contains("## File: Models/Comment.cs"));

            var hintPackPath = Path.Combine(root, "hint-pack.md");
            Commands.Pack([root, "--task", "Sort articles by date",
                "--files", "Controllers/ArticlesController.cs", "--out", hintPackPath]);
            var hintPack = File.ReadAllText(hintPackPath);
            Check("Razor view/controller hint is included",
                hintPack.Contains("Views/Articles/Index.cshtml"));
            Check("DI registration hint is included",
                hintPack.Contains("DI registration in Program.cs")
                && hintPack.Contains("AddScoped<ICommentService"));
            Check("EF DbSet hint is included",
                hintPack.Contains("EF in Data/AppDbContext.cs")
                && hintPack.Contains("DbSet<Article>"));

            var detailed = Scanner.ScanDetailed(root, BridgeConfig.Load(root));
            Check("skipped large file is reported",
                detailed.Skipped.Any(x => x.RelativePath == "Models/Big.cs"));
            Check("pruned bin folder is not scanned",
                detailed.Files.All(f => !f.RelativePath.StartsWith("bin/"))
                && detailed.Skipped.All(x => !x.RelativePath.StartsWith("bin/")));

            var guardPreview = UiPost("/api/preview",
                UiBody(new { path = root, response = previewReply }));
            var guardHash = System.Text.Json.JsonDocument.Parse(guardPreview.Payload)
                .RootElement.GetProperty("previewHash").GetString();
            File.AppendAllText(Path.Combine(root, "Models", "Comment.cs"), "// edited meanwhile\n");
            var guardApply = UiPost("/api/apply", UiBody(new
            {
                path = root, response = previewReply, confirm = true, previewHash = guardHash,
            }));
            // Decode the JSON error: the payload text itself may escape
            // Persian, the decoded message must carry the refusal reason.
            var guardError = System.Text.Json.JsonDocument.Parse(guardApply.Payload)
                .RootElement.GetProperty("error").GetString() ?? "";
            Check("apply is refused when file changed after preview",
                guardApply.Status == 400 && guardError.Contains("پیش‌نمایش"));

            var errorPack = Commands.BuildErrorPack(
                "dotnet build", 1, "line1\nerror CS1002: ; expected\n",
                ["Models/Comment.cs"]);
            Check("error pack contains command, exit code, files and instruction",
                errorPack.Contains("dotnet build") && errorPack.Contains("Exit code: 1")
                && errorPack.Contains("Models/Comment.cs")
                && errorPack.Contains("<<<SEARCH>>>")
                && errorPack.Contains("error CS1002"));

            // ---- v0.5 checks ------------------------------------------------
            Check("init creates project memory templates",
                File.Exists(ProjectMemory.DecisionsPath(root))
                && File.Exists(ProjectMemory.HistoryPath(root)));
            File.AppendAllText(ProjectMemory.DecisionsPath(root),
                "- **2026-12-29** — دیتابیس SQL Server است\n");
            Commands.Init([root]);
            Check("init never overwrites project memory",
                File.ReadAllText(ProjectMemory.DecisionsPath(root)).Contains("SQL Server"));

            RecentProjects.Register(root);
            RecentProjects.Register(root);
            for (var i = 0; i < 11; i++)
                RecentProjects.Register(Path.Combine(root, "other-" + i));
            var recent = RecentProjects.Load();
            Check("recent projects dedupe, cap at 10, newest first",
                recent.Count == 10
                && recent[0].Path.EndsWith("other-10")
                && recent.Select(e => e.Path).Distinct().Count() == recent.Count);

            var memoryPackPath = Path.Combine(root, "memory-pack.md");
            Commands.Pack([root, "--task", "Comment pinning",
                "--files", "Models/Comment.cs", "--out", memoryPackPath]);
            var memoryPack = File.ReadAllText(memoryPackPath);
            Check("pack includes decisions, history and anti-duplicate rules",
                memoryPack.Contains("SQL Server")
                && memoryPack.Contains("Recent task history")
                && memoryPack.Contains("Before creating a new class"));

            var historyBefore = File.ReadAllText(ProjectMemory.HistoryPath(root));
            var pinReply = Path.Combine(root, "pin-reply.md");
            File.WriteAllText(pinReply,
                "<<<FILE Models/Comment.cs>>>\n<<<SEARCH>>>\n    public bool Reviewed { get; set; }\n<<<REPLACE>>>\n    public bool Reviewed { get; set; }\n    public bool Pinned { get; set; }\n<<<END>>>\n");
            Check("apply appends a task history entry",
                Commands.Apply([root, "--response", pinReply, "--yes",
                    "--no-build", "--no-test", "--task", "Pin comments"]) == 0
                && File.ReadAllText(ProjectMemory.HistoryPath(root)).Length > historyBefore.Length
                && File.ReadAllText(ProjectMemory.HistoryPath(root)).Contains("Pin comments"));

            var continuePath = Path.Combine(root, "CONTINUE_PROJECT.md");
            Check("continue pack has context, decisions, history, map, no secrets",
                Commands.Continue([root, "--out", continuePath]) == 0
                && File.ReadAllText(continuePath).Contains("Project decisions")
                && File.ReadAllText(continuePath).Contains("SQL Server")
                && File.ReadAllText(continuePath).Contains("Pin comments")
                && File.ReadAllText(continuePath).Contains("CommentsController")
                && !File.ReadAllText(continuePath).Contains("hunter2secret")
                && !File.ReadAllText(continuePath).Contains("sk-1234567890"));

            Check("decision endpoint refuses without token",
                UiPost("/api/decision",
                    UiBody(new { path = root, text = "x" }), token: null).Status == 403);
            var decisionPost = UiPost("/api/decision",
                UiBody(new { path = root, text = "رابط کاربری فارسی می‌ماند" }));
            Check("decision endpoint appends to project memory",
                decisionPost.Status == 200
                && File.ReadAllText(ProjectMemory.DecisionsPath(root))
                    .Contains("رابط کاربری فارسی"));

            var tabPage = Ui.Handle("GET", "/?token=" + uiToken, "", root, uiToken,
                host: "127.0.0.1:5317");
            Check("ui page has tabs, recent projects and memory panel",
                tabPage.Status == 200
                && tabPage.Payload.Contains("حافظه و ادامه")
                && tabPage.Payload.Contains("پروژه‌های اخیر")
                && tabPage.Payload.Contains("بستهٔ ادامهٔ کار")
                && !tabPage.Payload.Contains("__RECENT__"));

            // ---- v0.6 checks ------------------------------------------------
            var modeExpectations = new Dictionary<string, string>
            {
                ["feature"] = "Mode: feature development",
                ["bugfix"] = "root cause",
                ["review"] = "ordered by severity",
                ["refactor"] = "Behavior must stay exactly the same",
                ["learn"] = "simple",
            };
            var modesOk = true;
            foreach (var (modeId, expected) in modeExpectations)
            {
                var modePackPath = Path.Combine(root, $"mode-{modeId}.md");
                var modeArgs = new List<string> { root, "--task", "Comment work",
                    "--files", "Models/Comment.cs", "--mode", modeId,
                    "--out", modePackPath };
                if (modeId == "bugfix") { modeArgs.Add("--error"); modeArgs.Add("NullReferenceException at Comment"); }
                Commands.Pack(modeArgs.ToArray());
                var modePack = File.ReadAllText(modePackPath);
                modesOk &= modePack.Contains(expected)
                    && modePack.Contains($"({modeId})")
                    && (modeId != "bugfix" || modePack.Contains("NullReferenceException"));
            }
            Check("each pack mode adds its instructions", modesOk);

            var longText = string.Join("\n",
                Enumerable.Range(1, 60).Select(i => $"line {i} " + new string('x', 40))) + "\n";
            var parts = MessageFlow.SplitPack(longText, 500);
            var reassembled = string.Concat(parts.Select(part =>
                part[(part.IndexOf('\n') + 1)..]));
            Check("split pack parts have numbered prefixes and reassemble",
                parts.Count > 1
                && parts[0].Contains("بخش 1 از")
                && parts[0].Contains("هنوز پاسخ نده")
                && parts[^1].Contains("بخش آخر")
                && parts[^1].Contains("حالا پاسخ بده")
                && reassembled == longText);
            var splitPackPath = Path.Combine(root, "split-pack.md");
            Commands.Pack([root, "--task", "Comment split", "--files", "Models/Comment.cs",
                "--out", splitPackPath, "--split", "2000"]);
            Check("CLI pack --split writes numbered part files",
                File.Exists(Path.Combine(root, "split-pack-part1.md"))
                && File.ReadAllText(Path.Combine(root, "split-pack-part1.md"))
                    .Contains("هنوز پاسخ نده"));

            Check("incomplete reply: unclosed block is detected",
                !MessageFlow.CheckReply(
                    "<<<FILE Models/Comment.cs>>>\n<<<SEARCH>>>\nx\n<<<REPLACE>>>\ny\n").IsComplete);
            Check("incomplete reply: no patch blocks is detected",
                !MessageFlow.CheckReply("Here is my explanation without patches.").IsComplete);
            Check("complete reply has no incompleteness warning",
                MessageFlow.CheckReply(previewReply).IsComplete);
            var incompletePreview = UiPost("/api/preview", UiBody(new
            {
                path = root,
                response = "<<<FILE Models/Comment.cs>>>\n<<<SEARCH>>>\nx\n<<<REPLACE>>>\ny\n",
            }));
            Check("ui preview returns warnings and continue message for cut-off reply",
                incompletePreview.Status == 200
                && incompletePreview.Payload.Contains("warnings")
                && incompletePreview.Payload.Contains("continueMessage")
                && incompletePreview.Payload.Contains("ناقص"));

            var dossierPack = Commands.PackCore([root, "--task", "Star comments",
                "--files", "Models/Comment.cs", "--mode", "feature",
                "--out", Path.Combine(root, "dossier-pack.md")]);
            var dossierDir = Path.Combine(root, ".chatbridge", "tasks", dossierPack.DossierId);
            Check("pack creates a task dossier with task and pack",
                dossierPack.DossierId.Length > 0
                && File.Exists(Path.Combine(dossierDir, "task.md"))
                && File.Exists(Path.Combine(dossierDir, "pack.md"))
                && File.ReadAllText(Path.Combine(dossierDir, "task.md")).Contains("feature"));
            var starReply = Path.Combine(root, "star-reply.md");
            File.WriteAllText(starReply,
                "<<<FILE Models/Comment.cs>>>\n<<<SEARCH>>>\n    public bool Pinned { get; set; }\n<<<REPLACE>>>\n    public bool Pinned { get; set; }\n    public bool Starred { get; set; }\n<<<END>>>\n");
            Check("apply completes the task dossier",
                Commands.Apply([root, "--response", starReply, "--yes", "--no-build",
                    "--no-test", "--task", "Star comments", "--mode", "feature",
                    "--task-dir", dossierPack.DossierId]) == 0
                && File.Exists(Path.Combine(dossierDir, "reply.md"))
                && File.ReadAllText(Path.Combine(dossierDir, "changes.md"))
                    .Contains("Models/Comment.cs")
                && File.Exists(Path.Combine(dossierDir, "result.md")));

            var failReply = Path.Combine(root, "fail-reply.md");
            File.WriteAllText(failReply,
                "<<<FILE Models/Comment.cs>>>\n<<<SEARCH>>>\n    public bool Starred { get; set; }\n<<<REPLACE>>>\n    public bool Starred { get; set; }\n    public bool Flagged { get; set; }\n<<<END>>>\n");
            var buildExit = Commands.Apply([root, "--response", failReply, "--yes",
                "--build", "exit 1", "--no-test", "--task", "Flag comments"]);
            Check("failed build is appended to the error log",
                buildExit == 2
                && File.ReadAllText(TaskDossier.ErrorsPath(root)).Contains("— build"));
            var badReply = Path.Combine(root, "bad-reply.md");
            File.WriteAllText(badReply,
                "<<<FILE Models/Comment.cs>>>\n<<<SEARCH>>>\nnot present at all\n<<<REPLACE>>>\nx\n<<<END>>>\n");
            Check("invalid patch is appended to the mistake log",
                Throws(() => Commands.Apply([root, "--response", badReply,
                    "--yes", "--no-build", "--no-test"]))
                && File.ReadAllText(TaskDossier.ErrorsPath(root))
                    .Contains("missing-search"));
            var warnPackPath = Path.Combine(root, "warn-pack.md");
            Commands.Pack([root, "--task", "Comment warnings",
                "--files", "Models/Comment.cs", "--out", warnPackPath]);
            Check("pack includes recent errors as do-not-repeat warnings",
                File.ReadAllText(warnPackPath).Contains("اشتباه‌های قبلی را تکرار نکن")
                && File.ReadAllText(warnPackPath).Contains("missing-search"));

            var repoDir = Path.Combine(root, "gitrepo");
            Directory.CreateDirectory(repoDir);
            var gitInitExit = Util.RunShellCapture("git init -q", repoDir, out _);
            File.WriteAllText(Path.Combine(repoDir, "new.txt"), "hello\n");
            var gitResult = GitStatus.Check(repoDir);
            Check("git-status lists changed files or degrades gracefully",
                gitInitExit != 0
                    ? gitResult.Message.Length > 0
                    : gitResult.IsRepo && gitResult.Changed.Any(c => c.Contains("new.txt")));
            Check("git endpoint refuses without token and answers with token",
                UiPost("/api/git", UiBody(new { path = repoDir }), token: null).Status == 403
                && UiPost("/api/git", UiBody(new { path = repoDir })).Status == 200
                && Commands.GitStatusCommand([repoDir]) == 0);

            // ---- v0.8 checks ------------------------------------------------
            var deepseekPack = Commands.PackCore([root, "--task",
                "Comment moderation must work and tests must pass",
                "--files", "Models/Comment.cs", "--profile", "deepseek",
                "--out", Path.Combine(root, "deepseek-pack.md")]);
            var claudePackPath = Path.Combine(root, "claude-pack.md");
            Commands.Pack([root, "--task",
                "Comment moderation must work and tests must pass",
                "--files", "Models/Comment.cs", "--profile", "claude",
                "--format", "fullfile", "--out", claudePackPath]);
            var claudePack = File.ReadAllText(claudePackPath);
            Check("chatbot profile sets budget, pack lines and is remembered",
                deepseekPack.Budget == 20000
                && deepseekPack.ProfileUrl == "https://chat.deepseek.com"
                && claudePack.Contains("Chatbot profile: Claude (claude)")
                && claudePack.Contains("multi-file")
                && File.ReadAllText(Path.Combine(root, ".chatbridge", "config.json"))
                    .Contains("\"claude\""));
            Check("fullfile format instructions are in the pack",
                claudePack.Contains("Output format: FULL FILE")
                && claudePack.Contains("<<<FULLFILE relative/path/to/File.cs>>>")
                && claudePack.Contains("Never write placeholders"));

            var parsed = ErrorParser.Parse(
                "C:\\proj\\Controllers\\ArticlesController.cs(45,13): error CS1061: 'Article' does not contain 'Slug' [proj.csproj]\n" +
                "C:\\proj\\Controllers\\ArticlesController.cs(45,13): error CS1061: 'Article' does not contain 'Slug' [proj.csproj]\n" +
                "src/app.ts(12,5): error TS2304: Cannot find name 'foo'.\n" +
                "Traceback (most recent call last):\n" +
                "  File \"main.py\", line 3, in <module>\n" +
                "  File \"app.py\", line 10, in run\n" +
                "ValueError: bad input\n");
            Check("error parser handles CS, tsc, python and dedupes",
                parsed.Count == 3
                && parsed.Any(e => e.Code == "CS1061" && e.Line == 45 && e.Column == 13)
                && parsed.Any(e => e.Code == "TS2304" && e.File == "src/app.ts")
                && parsed.Any(e => e.Code == "ValueError" && e.File == "app.py" && e.Line == 10));

            var errA = new BuildError("CS9001", "Models/Comment.cs", 5, 1, "alpha broken");
            var errB = new BuildError("CS9002", "Models/Comment.cs", 6, 1, "beta broken");
            var errC = new BuildError("CS9003", "Models/Comment.cs", 7, 1, "gamma broken");
            ErrorTracker.RecordFailure(root, [errA, errB]);
            var secondTry = ErrorTracker.RecordFailure(root, [errB]);
            var thirdTry = ErrorTracker.RecordFailure(root, [errA, errB, errC]);
            Check("error comparison reports new, fixed, still-present, regressed",
                secondTry.Fixed.Count == 1 && secondTry.StillPresent.Count == 1
                && thirdTry.Regressed.Count == 1
                && thirdTry.New.Count == 1
                && thirdTry.StillPresent.Count == 1
                && File.Exists(ErrorTracker.StatePath(root)));
            ErrorTracker.RecordSuccess(root);
            Check("error tracker clears current errors on success",
                ErrorTracker.LastErrors(root).Count == 0);

            var errorPackV2 = Commands.BuildErrorPack(root, "dotnet build", 1,
                "Models/Comment.cs(5,1): error CS9001: alpha broken\n",
                ["Models/Comment.cs"], thirdTry, attempts: 3);
            Check("error pack v2 is structured with file content and comparison",
                errorPackV2.Contains("TASK: Fix build/test errors")
                && errorPackV2.Contains("1. CS9001")
                && errorPackV2.Contains("class Comment")
                && errorPackV2.Contains("Regressed")
                && errorPackV2.Contains("مدل را عوض کنی"));

            var checkpointPack = Commands.PackCore([root, "--task",
                "Checkpoint demo task must be visible",
                "--files", "Models/Comment.cs",
                "--out", Path.Combine(root, "checkpoint-pack.md")]);
            var checkpoint = Checkpoint.Build(root);
            var checkpointPath = Path.Combine(root, "checkpoint.md");
            Check("checkpoint handoff has task, problems, rules, next step",
                checkpoint.Contains("Checkpoint demo task")
                && checkpoint.Contains("مشکلات فعلی")
                && checkpoint.Contains("قوانین")
                && checkpoint.Contains("قدم بعدی")
                && Commands.CheckpointCommand([root, "--out", checkpointPath]) == 0
                && File.Exists(checkpointPath));

            var attempts = 0;
            for (var i = 0; i < 3; i++)
                attempts = TaskDossier.RecordAttempt(
                    root, checkpointPack.DossierId, success: false);
            Check("failed attempts are counted per dossier with switch warning",
                attempts == 3
                && TaskDossier.TooManyAttemptsWarning.Contains("مدل را عوض کنی"));

            File.WriteAllText(Path.Combine(root, "Models", "Full.cs"),
                "class Full { int Old; }\n");
            var fullReply =
                "<<<FULLFILE Models/Full.cs>>>\nclass Full\n{\n    int New;\n}\n<<<END>>>\n";
            var fullPreview = UiPost("/api/preview",
                UiBody(new { path = root, response = fullReply }));
            var fullReplyPath = Path.Combine(root, "full-reply.md");
            File.WriteAllText(fullReplyPath, fullReply);
            Check("FULLFILE preview and apply replace the whole file",
                fullPreview.Status == 200
                && fullPreview.Payload.Contains("Models/Full.cs")
                && MessageFlow.CheckReply(fullReply).IsComplete
                && Commands.Apply([root, "--response", fullReplyPath, "--yes",
                    "--no-build", "--no-test"]) == 0
                && File.ReadAllText(Path.Combine(root, "Models", "Full.cs"))
                    .Contains("int New;")
                && !File.ReadAllText(Path.Combine(root, "Models", "Full.cs"))
                    .Contains("int Old;"));
            Check("restore undoes a FULLFILE replacement",
                Commands.Restore([root]) == 0
                && File.ReadAllText(Path.Combine(root, "Models", "Full.cs"))
                    .Contains("int Old;"));

            var lazyCheck = MessageFlow.CheckReply(
                "<<<FULLFILE Models/Full.cs>>>\nclass Full {\n...\n}\n" +
                "// بقیه کد بدون تغییر باقی می‌ماند\n<<<END>>>\n");
            Check("lazy reply with placeholders is detected as incomplete",
                !lazyCheck.IsComplete
                && lazyCheck.Warnings.Any(w => w.Contains("تنبل"))
                && (lazyCheck.ContinueMessage ?? "").Contains("FULLFILE"));

            var tasksApi = UiPost("/api/tasks", UiBody(new { path = root }));
            var taskApi = UiPost("/api/task",
                UiBody(new { path = root, id = checkpointPack.DossierId }));
            Check("tasks API lists dossiers and shows one in detail",
                tasksApi.Status == 200
                && tasksApi.Payload.Contains(checkpointPack.DossierId)
                && taskApi.Status == 200
                && taskApi.Payload.Contains("Checkpoint demo task")
                && UiPost("/api/tasks", UiBody(new { path = root }),
                    token: null).Status == 403);

            File.WriteAllText(Path.Combine(root, "Models", "Dup2.cs"),
                "// TODO merge with Dup\nclass A { int Z; }\n");
            var mapPath = Path.Combine(root, "codebase-map.md");
            Check("codebase map export has types, DbSets, duplicates, TODOs",
                Commands.MapCommand([root, "--out", mapPath]) == 0
                && File.ReadAllText(mapPath).Contains("## Types (C#)")
                && File.ReadAllText(mapPath).Contains("DbSet<Comment>")
                && File.ReadAllText(mapPath).Contains("Duplicate type names")
                && File.ReadAllText(mapPath).Contains("TODO merge with Dup")
                && !File.ReadAllText(mapPath).Contains("hunter2secret"));

            Check("prompt repair flags vague tasks and accepts clear ones",
                PromptRepair.Check("fix").Count >= 2
                && PromptRepair.Check(
                    "در صفحهٔ مقاله‌ها دکمهٔ تأیید نظر برای مدیر باید کار کند و تست‌ها پاس شوند")
                    .Count == 0);

            var v8Page = Ui.Handle("GET", "/?token=" + uiToken, "", root, uiToken,
                host: "127.0.0.1:5317");
            Check("ui page has chatbot profile, start button and tasks tab",
                v8Page.Status == 200
                && v8Page.Payload.Contains("چت‌بات مقصد")
                && v8Page.Payload.Contains("شروع کار با")
                && v8Page.Payload.Contains("وظیفه‌ها")
                && v8Page.Payload.Contains("Checkpoint و ادامه با چت‌بات دیگر"));

            // ---- v0.9 checks ------------------------------------------------
            var hangCommand = OperatingSystem.IsWindows()
                ? "ping -n 10 127.0.0.1 >nul" : "sleep 5";
            var timeoutExit = Util.RunShellCapture(
                hangCommand, root, out var timeoutOutput,
                timeoutSeconds: 1, echo: false);
            Check("hanging build/test command is killed by timeout",
                timeoutExit == Util.TimeoutExitCode
                && timeoutOutput.Contains("Timeout"));

            File.WriteAllText(Path.Combine(root, "Blank.txt"), "a\n\nb\n");
            Patcher.Apply(root, Patcher.Plan(root, Patcher.Parse(
                "<<<FILE Blank.txt>>>\n<<<SEARCH>>>\n\nb\n<<<REPLACE>>>\n\nc\n<<<END>>>\n")));
            Check("intentional blank line in SEARCH survives parsing",
                File.ReadAllText(Path.Combine(root, "Blank.txt")) == "a\n\nc\n");
            Check("CREATE does not add a second trailing newline",
                Patcher.Parse("<<<CREATE X.txt>>>\nline\n\n<<<END>>>\n")[0].Replace
                    == "line\n"
                && Patcher.Parse("<<<CREATE X.txt>>>\nline\n<<<END>>>\n")[0].Replace
                    == "line\n");

            Check("placeholder inside comment or string is not lazy",
                MessageFlow.CheckReply(
                    "<<<FULLFILE Models/Full.cs>>>\nclass Full {\n" +
                    "    // ...\n    string s = \"...\";\n}\n<<<END>>>\n")
                    .IsComplete);

            File.WriteAllText(Path.Combine(root, "Force.txt"), "old\n");
            var forceReply = Path.Combine(root, "force-reply.md");
            File.WriteAllText(forceReply,
                "<<<FULLFILE Force.txt>>>\nnew\n...\n<<<END>>>\n");
            Check("lazy reply needs --force-warnings, then applies",
                MessageFlow.CheckReply(File.ReadAllText(forceReply)).CanForce
                && Throws(() => Commands.Apply([root, "--response", forceReply,
                    "--yes", "--no-build", "--no-test"]))
                && File.ReadAllText(Path.Combine(root, "Force.txt")) == "old\n"
                && Commands.Apply([root, "--response", forceReply, "--yes",
                    "--no-build", "--no-test", "--force-warnings"]) == 0
                && File.ReadAllText(Path.Combine(root, "Force.txt"))
                    .Contains("new"));
            var structuralReply = Path.Combine(root, "structural-reply.md");
            File.WriteAllText(structuralReply,
                "<<<FILE Force.txt>>>\n<<<SEARCH>>>\nnew\n<<<REPLACE>>>\nx\n");
            Check("structural incompleteness cannot be forced",
                Throws(() => Commands.Apply([root, "--response", structuralReply,
                    "--yes", "--no-build", "--no-test", "--force-warnings"])));

            Check("error key is stable across line shifts and numbers",
                new BuildError("CS9001", "Models/Comment.cs", 5, 1,
                    "expected 3 arguments").Key
                == new BuildError("CS9001", "Models/Comment.cs", 9, 1,
                    "expected 5 arguments").Key);

            var secretSamples = new[]
            {
                "Authorization: Bear" + "er abcdef1234567890ABCDEF",
                "client_" + "secret = \"s3cr3t-value-123\"",
                "api_" + "key: \"abcd1234efgh5678\"",
                "Server=db;Database=App;User Id=appuser;",
                "eyJ" + "abcdefghijklmnop.eyJ" + "qrstuvwxyz123456.abc123def456ghi789",
            };
            Check("new secret patterns are detected",
                secretSamples.All(Scanner.ContainsSecret));
            Check("ordinary code is not flagged as secret",
                !Scanner.ContainsSecret(
                    "var apiKey = GetApiKey();\n" +
                    "var header = \"Bearer \" + token;\n" +
                    "// client_secret is read from the vault at runtime\n" +
                    "var count = items.Count;\n"));

            File.WriteAllText(Path.Combine(root, "A2.txt"), "old2\n");
            File.WriteAllText(Path.Combine(root, "blocker2"), "not a folder\n");
            var rollback2Plan = new List<PlannedChange>
            {
                new("A2.txt", Path.Combine(root, "A2.txt"), "old2\n", "new2\n",
                    false, "old2\n", "\n"),
                new("blocker2/B.txt", Path.Combine(root, "blocker2", "B.txt"),
                    null, "x\n", true),
            };
            string? rollbackMessage = null;
            try { Patcher.Apply(root, rollback2Plan); }
            catch (BridgeException ex) { rollbackMessage = ex.Message; }
            Check("rollback restores from backup and reports it",
                rollbackMessage is not null
                && rollbackMessage.Contains("rolled back from backup")
                && File.ReadAllText(Path.Combine(root, "A2.txt")) == "old2\n");

            Parallel.For(0, 20, i => ProjectMemory.AppendHistory(
                root, $"concurrent-{i}", ["Models/Comment.cs"], "موفق"));
            var historyText = File.ReadAllText(ProjectMemory.HistoryPath(root));
            Check("concurrent history appends lose no entries",
                Enumerable.Range(0, 20).All(i =>
                    historyText.Contains($"concurrent-{i}")));

            var related = Relations.Suggest(root, BridgeConfig.Load(root),
                ["Models/Comment.cs"]);
            Check("guidance suggests dependent controller with reason",
                related.Any(r => r.Path.EndsWith("CommentsController.cs")
                    && r.Reason.Length > 0));
            Check("guidance never suggests selected or secret files",
                related.All(r => r.Path != "Models/Comment.cs"
                    && !r.Path.Contains("appsettings") && !r.Path.Contains(".env")));

            var prose = "در فایل Models/Comment.cs این خط را اضافه کن:\n```csharp\n" +
                "    public int Id { get; set; }\n" +
                "    public bool Approved { get; set; }\n" +
                "    public bool AutoFilled { get; set; }\n" +
                "    public string Text { get; set; } = \"\";\n```\n";
            var filled = AutoFill.Convert(root, BridgeConfig.Load(root), prose);
            Check("prose reply auto-converts to anchored patch",
                filled.Patch.Contains("<<<FILE Models/Comment.cs>>>")
                && filled.Patch.Contains("AutoFilled")
                && filled.Notes.Count > 0);

            Check("protected folders cannot be patched",
                Throws(() => Patcher.Plan(root,
                    Patcher.Parse("<<<CREATE .chatbridge/config.json>>>\n{}\n<<<END>>>"))));
            Check("ordinary password assignment is not a secret",
                !Scanner.ContainsSecret("user.Password = model.Password;"));
            Check("secret values are redacted from logs",
                !Scanner.RedactSecrets("Password=\"hunter2secret\"").Contains("hunter2secret"));
            var holeReply = "<<<FULLFILE Models/Comment.cs>>>\n" +
                "namespace Demo.Models;\n// ... existing code ...\n" +
                "    public string Text { get; set; } = \"\";\n<<<END>>>\n";
            var stitched = Stitcher.Stitch(root, holeReply);
            Check("hole stitcher fills from disk between anchors",
                stitched.Reply.Contains("public class Comment")
                && !stitched.Reply.Contains("existing code"));
            Check("token estimate is sane",
                Util.EstimateTokens(new string('a', 400)) == 100
                && Util.EstimateTokens("") == 0);

            Console.WriteLine($"\nSelfTest: {_passed} passed, {_failed} failed");
            return _failed == 0 ? 0 : 1;
        }
        finally
        {
            Environment.SetEnvironmentVariable("CHATBRIDGE_HOME", previousHome);
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    private static void Check(string name, bool condition)
    {
        if (condition) { _passed++; Console.WriteLine($"  PASS  {name}"); }
        else { _failed++; Console.WriteLine($"  FAIL  {name}"); }
    }

    private static bool Throws(Action action)
    {
        try { action(); return false; }
        catch (BridgeException) { return true; }
    }
}
