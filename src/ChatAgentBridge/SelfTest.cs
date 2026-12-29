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

            Check("token estimate is sane",
                Util.EstimateTokens(new string('a', 400)) == 100
                && Util.EstimateTokens("") == 0);

            Console.WriteLine($"\nSelfTest: {_passed} passed, {_failed} failed");
            return _failed == 0 ? 0 : 1;
        }
        finally
        {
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
