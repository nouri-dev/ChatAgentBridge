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
            Check("ui page refuses without token",
                Ui.Handle("GET", "/", "", root, uiToken, host: "127.0.0.1:5317").Status == 403);
            var uiScan = UiPost("/api/scan", UiBody(new { path = root }));
            Check("ui scan lists files without secrets",
                uiScan.Status == 200 && uiScan.Payload.Contains("Comment.cs")
                && !uiScan.Payload.Contains("appsettings"));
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
