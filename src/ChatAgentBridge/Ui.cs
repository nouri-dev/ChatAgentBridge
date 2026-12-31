using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ChatAgentBridge;

/// <summary>
/// Local web UI: `chatbridge ui [projectPath] [--port 5317]`
/// Binds to 127.0.0.1 only. Nothing leaves the machine; the chatbot step
/// is still manual copy/paste by the user.
/// </summary>
public static class Ui
{
    public static int Run(string[] args)
    {
        var a = new Args(args);
        using var server = Start(a.ProjectPath, a.GetInt("port", 5317));

        Console.WriteLine($"ChatAgentBridge UI: {server.Url}");
        Console.WriteLine("Press Ctrl+C to stop. The UI is local only (127.0.0.1) and the link above carries a one-run token; do not share it.");
        TryOpenBrowser(server.Url);

        using var stopped = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stopped.Set();
        };
        stopped.Wait();
        return 0;
    }

    /// <summary>Start the UI server in-process (used by the desktop shell):
    /// no browser is opened and nothing blocks. Dispose to stop.</summary>
    public static UiServer Start(string projectPath, int port = 5317)
    {
        var startPath = Path.GetFullPath(projectPath);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var listener = new HttpListener();
        var firstPort = port;
        while (true)
        {
            listener.Prefixes.Clear();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try { listener.Start(); break; }
            catch (HttpListenerException) when (port < firstPort + 20) { port++; }
        }

        var server = new UiServer(listener, port, token);
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException
                    or ObjectDisposedException or InvalidOperationException)
                {
                    break; // listener stopped/disposed
                }
                var boundPort = port;
                _ = Task.Run(() => Serve(context, startPath, token, boundPort));
            }
        });
        return server;
    }

    private static void TryOpenBrowser(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS())
                Process.Start("open", url);
            else
                Process.Start("xdg-open", url);
        }
        catch { /* user can open the printed URL manually */ }
    }

    private const int MaxBodyBytes = 2 * 1024 * 1024;

    private static void Serve(HttpListenerContext context, string startPath, string token, int port)
    {
        try
        {
            var request = context.Request;
            string body = "";
            int status; string contentType; string payload;
            if (request.ContentLength64 > MaxBodyBytes)
            {
                (status, contentType, payload) = (413, "application/json; charset=utf-8",
                    Json(new { error = "request body too large" }));
            }
            else
            {
                if (request.HasEntityBody)
                {
                    using var ms = new MemoryStream();
                    var buffer = new byte[81920];
                    int read;
                    while ((read = request.InputStream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        ms.Write(buffer, 0, read);
                        if (ms.Length > MaxBodyBytes) break;
                    }
                    body = Encoding.UTF8.GetString(ms.ToArray());
                }
                (status, contentType, payload) = Handle(
                    request.HttpMethod, request.Url?.PathAndQuery ?? "/", body, startPath,
                    token, request.Headers["X-ChatBridge-Token"],
                    request.Headers["Host"], request.Headers["Origin"],
                    request.ContentType, port);
            }
            var bytes = Encoding.UTF8.GetBytes(payload);
            context.Response.StatusCode = status;
            context.Response.ContentType = contentType;
            context.Response.ContentLength64 = bytes.Length;
            context.Response.OutputStream.Write(bytes, 0, bytes.Length);
        }
        catch (Exception ex)
        {
            try
            {
                var bytes = Encoding.UTF8.GetBytes(Json(new { error = ex.Message }));
                context.Response.StatusCode = 500;
                context.Response.ContentType = "application/json; charset=utf-8";
                context.Response.OutputStream.Write(bytes, 0, bytes.Length);
            }
            catch { /* connection already gone */ }
        }
        finally
        {
            try { context.Response.Close(); } catch { }
        }
    }

    /// <summary>Pure request handler, exercised by selftest without a socket.</summary>
    public static (int Status, string ContentType, string Payload) Handle(
        string method, string path, string body, string startPath, string token,
        string? providedToken = null, string? host = null, string? origin = null,
        string? contentType = null, int port = 5317)
    {
        try
        {
            var queryIndex = path.IndexOf('?');
            var query = queryIndex >= 0 ? path[(queryIndex + 1)..] : "";
            if (queryIndex >= 0) path = path[..queryIndex];

            if (host is not null
                && !string.Equals(host, $"127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(host, $"localhost:{port}", StringComparison.OrdinalIgnoreCase))
                return Forbidden("bad Host");
            if (origin is not null && host is not null
                && !string.Equals(origin, $"http://{host}", StringComparison.OrdinalIgnoreCase))
                return Forbidden("bad Origin");

            if (method == "GET" && path == "/")
            {
                var queryToken = query.Split('&')
                    .Select(part => part.Split('=', 2))
                    .Where(part => part.Length == 2 && part[0] == "token")
                    .Select(part => Uri.UnescapeDataString(part[1]))
                    .FirstOrDefault();
                if (!TokenEquals(queryToken, token))
                    return Forbidden("missing or bad token; open the link printed in the console");
                return (200, "text/html; charset=utf-8",
                    Page.Replace("__START_PATH__", JsonEncoded(startPath))
                        .Replace("__RECENT__", JsonSerializer.Serialize(
                            RecentProjects.Load().Select(e => new { path = e.Path, name = e.Name })))
                        .Replace("__TOKEN__", token));
            }

            if (method != "POST")
                return (404, "application/json; charset=utf-8", Json(new { error = "not found" }));
            if (body.Length > MaxBodyBytes)
                return (413, "application/json; charset=utf-8", Json(new { error = "request body too large" }));
            if (contentType is null
                || !contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
                return (415, "application/json; charset=utf-8", Json(new { error = "expected application/json" }));
            if (!TokenEquals(providedToken, token))
                return Forbidden("missing or bad token");

            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            var root = doc.RootElement;
            var project = Path.GetFullPath(GetString(root, "path") ?? startPath);
            var config = BridgeConfig.Load(project);

            switch (path)
            {
                case "/api/recent":
                {
                    return Ok(new { recent = RecentList() });
                }
                case "/api/init":
                {
                    Commands.Init([project]);
                    return Ok(new
                    {
                        ok = true,
                        message = "پروژه آماده شد؛ حافظهٔ پروژه هم در .chatbridge ساخته شد.",
                        recent = RecentList(),
                    });
                }
                case "/api/scan":
                {
                    var scan = Scanner.ScanDetailed(project, config);
                    RecentProjects.Register(project);
                    var files = scan.Files
                        .Select(f => new
                        {
                            path = f.RelativePath,
                            tokens = Util.EstimateTokens(Scanner.ReadText(f)),
                        })
                        .OrderByDescending(f => f.tokens)
                        .ToList();
                    return Ok(new
                    {
                        files,
                        totalTokens = files.Sum(f => f.tokens),
                        skipped = scan.Skipped
                            .Select(x => new { path = x.RelativePath, reason = x.Reason })
                            .ToList(),
                        recent = RecentList(),
                        profile = config.Profile ?? "generic",
                    });
                }
                case "/api/repomix":
                {
                    // Optional helper integration: use Repomix only if the
                    // user already installed it; never download anything.
                    var probe = Util.RunShellCapture("repomix --version", project,
                        out var version, 30, echo: false);
                    if (probe != 0)
                        return Ok(new
                        {
                            installed = false,
                            message = "Repomix نصب نیست. برای نصب اختیاری در PowerShell بزن: npm install -g repomix — برنامه بدون آن هم کامل کار می‌کند.",
                        });
                    var outFile = Path.Combine(project, ".chatbridge", "repomix-pack.md");
                    Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
                    // Relative output path, no quotes: an absolute quoted
                    // path gets mangled by cmd.exe /c argument quoting on
                    // Windows (Repomix then tries to mkdir a path with a
                    // quote inside it). Ignore Visual Studio/build/library
                    // folders so locked .vs files and bootstrap/jquery do
                    // not bloat or break the pack.
                    var exit = Util.RunShellCapture(
                        "repomix --output .chatbridge/repomix-pack.md --style markdown"
                        + " --ignore **/.vs/**,**/bin/**,**/obj/**,**/wwwroot/lib/**,.chatbridge/**,**/*.user",
                        project, out var log, 300, echo: false);
                    if (exit != 0 || !File.Exists(outFile))
                        return Ok(new
                        {
                            installed = true,
                            message = "Repomix خطا داد. خلاصهٔ خطا: " + CleanToolLog(log)
                                + " — دکمهٔ اصلی «ساخت بسته» بدون Repomix هم کار می‌کند.",
                        });
                    var pack = Scanner.RedactSecrets(File.ReadAllText(outFile));
                    var tokens = Util.EstimateTokens(pack);
                    return Ok(new
                    {
                        installed = true,
                        version = version.Trim(),
                        pack,
                        tokens,
                        message = $"بستهٔ کامل پروژه با Repomix ساخته شد (حدود {tokens:N0} توکن) و در .chatbridge/repomix-pack.md ذخیره شد؛ متن آن در کادر پایین است. قبل از ارسال، اسرار را خودت هم یک نگاه بینداز.",
                    });
                }
                case "/api/autofill":
                {
                    var response = GetString(root, "response") ?? "";
                    var result = AutoFill.Convert(project, config, response);
                    return Ok(new { patch = result.Patch, notes = result.Notes });
                }
                case "/api/stitch":
                {
                    var response = GetString(root, "response") ?? "";
                    var result = Stitcher.Stitch(project, response);
                    return Ok(new { reply = result.Reply, notes = result.Notes, holePack = result.HolePack });
                }
                case "/api/search":
                {
                    var q = GetString(root, "q") ?? "";
                    var hits = q.Length < 2 ? [] : Scanner.Scan(project, config)
                        .Where(f => Scanner.ReadText(f)
                            .Contains(q, StringComparison.OrdinalIgnoreCase))
                        .Select(f => f.RelativePath).Take(50).ToList();
                    return Ok(new { hits });
                }
                case "/api/related":
                {
                    var selected = GetStringArray(root, "files");
                    var related = Relations.Suggest(project, config, selected)
                        .Select(r => new { path = r.Path, reason = r.Reason, tokens = r.Tokens })
                        .ToList();
                    return Ok(new { related });
                }
                case "/api/pack":
                {
                    var task = GetString(root, "task");
                    if (string.IsNullOrWhiteSpace(task))
                        throw new BridgeException(
                            "متن کار خالی است؛ بنویس چه کاری می‌خواهی انجام شود تا بسته ساخته شود.");
                    var budget = GetInt(root, "budget", config.Budget);
                    var selected = GetStringArray(root, "files");
                    var outFile = Path.Combine(project, ".chatbridge", "ui-pack.md");
                    Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
                    var packArgs = new List<string> { project, "--task", task,
                        "--budget", budget.ToString(), "--out", outFile,
                        "--mode", GetString(root, "mode") ?? "feature",
                        "--profile", GetString(root, "profile") ?? "generic",
                        "--format", GetString(root, "format") ?? "patch" };
                    if (GetString(root, "errorText") is { Length: > 0 } errorText)
                    {
                        packArgs.Add("--error");
                        packArgs.Add(errorText);
                    }
                    if (selected.Count > 0)
                    {
                        packArgs.Add("--files");
                        packArgs.Add(string.Join(",", selected));
                    }
                    var result = Commands.PackCore(packArgs.ToArray());
                    var pack = Scanner.RedactSecrets(File.ReadAllText(outFile));
                    return Ok(new
                    {
                        pack,
                        tokens = Util.EstimateTokens(pack),
                        budget,
                        skipped = result.Skipped,
                        mode = result.Mode,
                        dossierId = result.DossierId,
                        profile = result.Profile,
                        profileName = result.ProfileName,
                        profileUrl = result.ProfileUrl,
                        format = result.Format,
                        suggestions = PromptRepair.Check(task),
                        recent = RecentList(),
                    });
                }
                case "/api/split":
                {
                    var text = GetString(root, "text") ?? "";
                    var chunk = GetInt(root, "chunk", 12000);
                    return Ok(new { parts = MessageFlow.SplitPack(text, chunk) });
                }
                case "/api/preview":
                {
                    var response = GetString(root, "response") ?? "";
                    var check = MessageFlow.CheckReply(response);
                    try
                    {
                        var plan = PlanFrom(project, root);
                        return Ok(new
                        {
                            changes = plan.Select(Describe).ToList(),
                            previewHash = PreviewHash(project, response, plan),
                            warnings = check.Warnings,
                            canForce = check.CanForce,
                            continueMessage = check.ContinueMessage,
                        });
                    }
                    catch (BridgeException) when (!check.IsComplete)
                    {
                        // Cut-off reply: show warnings + ready continue
                        // message instead of a bare error.
                        return Ok(new
                        {
                            changes = new List<object>(),
                            previewHash = "",
                            warnings = check.Warnings,
                            canForce = check.CanForce,
                            continueMessage = check.ContinueMessage,
                        });
                    }
                }
                case "/api/apply":
                {
                    if (!GetBool(root, "confirm"))
                        throw new BridgeException("Apply needs explicit confirmation.");
                    var replyCheck = MessageFlow.CheckReply(
                        GetString(root, "response") ?? "");
                    if (!replyCheck.IsComplete
                        && !(replyCheck.CanForce && GetBool(root, "forceWarnings")))
                        throw new BridgeException(replyCheck.CanForce
                            ? "پاسخ هشدار دارد؛ اگر مطمئنی، گزینهٔ «با وجود هشدار اعمال کن» را بزن."
                            : "پاسخ چت‌بات ناقص است و اعمال نشد؛ پیام ادامه را برایش بفرست.");
                    var plan = PlanFrom(project, root);
                    var expectedHash = PreviewHash(project, GetString(root, "response") ?? "", plan);
                    var provided = GetString(root, "previewHash") ?? "";
                    if (!TokenEquals(provided, expectedHash))
                    {
                        var replyPart = expectedHash.Split('.')[0];
                        if (provided.StartsWith(replyPart + ".", StringComparison.Ordinal))
                            throw new BridgeException(
                                "فایل پروژه بعد از پیش‌نمایش تغییر کرده است؛ دوباره پیش‌نمایش بگیر و بعد اعمال کن.");
                        throw new BridgeException(
                            "Reply changed after preview (or no preview was taken). Preview again, then apply.");
                    }
                    var backup = Patcher.Apply(project, plan);
                    RecentProjects.Register(project);
                    var log = new StringBuilder();
                    log.AppendLine($"Applied {plan.Count} change(s). Backup: {backup}");
                    var exit = 0;
                    string? failedCommand = null;
                    var failedKind = "build";
                    var ranAny = false;
                    if (GetBool(root, "build") && config.Build is not null)
                    {
                        ranAny = true;
                        exit = RunLogged(config.Build, project, log, config.TimeoutSeconds);
                        if (exit != 0) { failedCommand = config.Build; failedKind = "build"; }
                    }
                    if (exit == 0 && GetBool(root, "test") && config.Test is not null)
                    {
                        ranAny = true;
                        exit = RunLogged(config.Test, project, log, config.TimeoutSeconds);
                        if (exit != 0) { failedCommand = config.Test; failedKind = "test"; }
                    }
                    log.AppendLine(exit == 0 ? "Done." : $"Command failed with exit code {exit}.");
                    var mode = PackModes.Get(GetString(root, "mode"));
                    var resultText = exit != 0
                        ? $"ناموفق — Build/Test شکست خورد (exit {exit})"
                        : ranAny ? "موفق — Build/Test پاس شد"
                        : "اعمال شد — بدون Build/Test";
                    ProjectMemory.AppendHistory(project, GetString(root, "task"),
                        plan.Select(x => x.RelativePath), resultText,
                        $"{mode.Persian} ({mode.Id})");
                    TaskDossier.Complete(project, GetString(root, "dossierId"),
                        GetString(root, "response") ?? "", plan, resultText, backup);
                    string? errorPack = null;
                    string? errorSummary = null;
                    var attempts = 0;
                    if (failedCommand is not null)
                    {
                        TaskDossier.AppendError(project, failedKind,
                            $"دستور: {failedCommand} (exit {exit})\n{Commands.FirstErrorLines(log.ToString())}",
                            plan.Select(x => x.RelativePath));
                        var errors = ErrorParser.Parse(log.ToString());
                        var comparison = ErrorTracker.RecordFailure(project, errors);
                        attempts = TaskDossier.RecordAttempt(
                            project, GetString(root, "dossierId"), success: false);
                        errorSummary = comparison.SummaryFa()
                            + (attempts >= 3
                                ? "\n" + TaskDossier.TooManyAttemptsWarning : "");
                        log.AppendLine("مقایسهٔ خطاها با تلاش قبلی: " + errorSummary);
                        errorPack = Commands.BuildErrorPack(project, failedCommand,
                            exit, log.ToString(), plan.Select(x => x.RelativePath),
                            comparison, attempts);
                        var dir = Path.Combine(project, ".chatbridge");
                        Directory.CreateDirectory(dir);
                        File.WriteAllText(Path.Combine(dir, "error-pack.md"), errorPack);
                    }
                    else if (ranAny)
                    {
                        ErrorTracker.RecordSuccess(project);
                        TaskDossier.RecordAttempt(
                            project, GetString(root, "dossierId"), success: true);
                    }
                    return Ok(new
                    {
                        ok = exit == 0,
                        exitCode = exit,
                        log = log.ToString(),
                        errorPack,
                        errorSummary,
                        attempts,
                        recent = RecentList(),
                    });
                }
                case "/api/decision":
                {
                    var text = GetString(root, "text")
                        ?? throw new BridgeException("متن تصمیم خالی است.");
                    ProjectMemory.AppendDecision(project, text);
                    return Ok(new { ok = true, message = "تصمیم در حافظهٔ پروژه ثبت شد." });
                }
                case "/api/continue":
                {
                    var pack = Commands.BuildContinuePack(project);
                    RecentProjects.Register(project);
                    return Ok(new
                    {
                        pack,
                        tokens = Util.EstimateTokens(pack),
                        recent = RecentList(),
                    });
                }
                case "/api/errors":
                {
                    return Ok(new
                    {
                        errors = TaskDossier.ReadRecentErrors(project, count: 10) ?? "",
                    });
                }
                case "/api/git":
                {
                    var git = GitStatus.Check(project);
                    return Ok(new
                    {
                        isRepo = git.IsRepo,
                        message = git.Message,
                        changed = git.Changed,
                        stat = git.Stat,
                    });
                }
                case "/api/checkpoint":
                {
                    var pack = Checkpoint.Build(project);
                    RecentProjects.Register(project);
                    return Ok(new
                    {
                        pack,
                        tokens = Util.EstimateTokens(pack),
                        recent = RecentList(),
                    });
                }
                case "/api/tasks":
                {
                    var tasks = TaskWorkspace.List(project)
                        .Select(x => new
                        {
                            id = x.Id, date = x.Date, task = x.Task,
                            mode = x.Mode, status = x.Status, attempts = x.Attempts,
                        }).ToList();
                    return Ok(new { tasks });
                }
                case "/api/task":
                {
                    var id = GetString(root, "id")
                        ?? throw new BridgeException("شناسهٔ وظیفه لازم است.");
                    return Ok(new { detail = TaskWorkspace.Detail(project, id) });
                }
                case "/api/map":
                {
                    var map = CodebaseMap.Build(project);
                    var dir = Path.Combine(project, ".chatbridge");
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "codebase-map.md"), map);
                    RecentProjects.Register(project);
                    return Ok(new
                    {
                        map,
                        tokens = Util.EstimateTokens(map),
                        recent = RecentList(),
                    });
                }
                case "/api/restore":
                {
                    Commands.Restore([project]);
                    return Ok(new { ok = true, message = "Latest backup restored." });
                }
                default:
                    return (404, "application/json; charset=utf-8", Json(new { error = "not found" }));
            }
        }
        catch (BridgeException ex)
        {
            return (400, "application/json; charset=utf-8", Json(new { error = ex.Message }));
        }
    }

    private static List<PlannedChange> PlanFrom(string project, JsonElement root)
    {
        var response = GetString(root, "response")
            ?? throw new BridgeException("Chatbot reply text is required.");
        try
        {
            var patches = Patcher.Parse(response);
            if (patches.Count == 0)
                throw new BridgeException("No patch blocks found in the reply.");
            return Patcher.Plan(project, patches);
        }
        catch (BridgeException ex)
        {
            // Rejected patches go to the mistake log so the next pack warns
            // the chatbot not to repeat them.
            TaskDossier.AppendError(project, TaskDossier.Categorize(ex.Message), ex.Message);
            throw;
        }
    }

    private static object Describe(PlannedChange change)
    {
        var diff = Patcher.DiffLines(change.OriginalContent, change.NewContent);
        return new
        {
            path = change.RelativePath,
            kind = change.IsCreate ? "CREATE" : "MODIFY",
            removed = diff.Where(d => d.Kind == '-').Select(d => d.Line).Take(200).ToList(),
            added = diff.Where(d => d.Kind == '+').Select(d => d.Line).Take(200).ToList(),
            truncated = Math.Max(0, diff.Count - 200),
        };
    }

    /// <summary>Binds apply to both the previewed reply and the on-disk
    /// content of every target file at preview time.</summary>
    private static string PreviewHash(string project, string response, List<PlannedChange> plan)
    {
        static string Hash(string text) => Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        var replyHash = Hash(project + "\n" + response);
        var filesHash = Hash(string.Join("\n", plan.Select(c =>
            c.RelativePath + ":" + (c.OriginalRawContent is null
                ? "<absent>"
                : Hash(c.OriginalRawContent)))));
        return replyHash + "." + filesHash;
    }

    private static bool TokenEquals(string? provided, string expected) =>
        provided is not null
        && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(expected));

    private static (int, string, string) Forbidden(string message) =>
        (403, "application/json; charset=utf-8", Json(new { error = message }));

    private static int RunLogged(
        string command, string workingDirectory, StringBuilder log, int timeoutSeconds)
    {
        log.AppendLine($"> {command}");
        var exit = Util.RunShellCapture(command, workingDirectory, out var output,
            timeoutSeconds, echo: false);
        log.Append(output);
        return exit;
    }

    private static (int, string, string) Ok(object value) =>
        (200, "application/json; charset=utf-8", Json(value));

    private static List<object> RecentList() =>
        RecentProjects.Load()
            .Select(e => (object)new { path = e.Path, name = e.Name, lastUsed = e.LastUsed })
            .ToList();

    // Relaxed escaping keeps Persian error messages readable instead of
    // \uXXXX sequences (the default encoder escapes all non-ASCII).
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string Json(object value) => JsonSerializer.Serialize(value, JsonOptions);

    // The start path lands inside an HTML attribute/script context:
    // escape anything that could break out of it (</script>, U+2028/29).
    private static string JsonEncoded(string value) =>
        JsonSerializer.Serialize(value)[1..^1]
            .Replace("<", "\\u003c").Replace(">", "\\u003e")
            .Replace("&", "\\u0026")
            .Replace("\u2028", "\\u2028").Replace("\u2029", "\\u2029");

    /// <summary>Strip ANSI color/spinner codes from an external tool's
    /// output and keep only the lines that explain a failure, so the UI
    /// never dumps thousands of garbled progress lines at the user.</summary>
    private static string CleanToolLog(string log)
    {
        var clean = System.Text.RegularExpressions.Regex.Replace(
            log, "\u001b\\[[0-9;?]*[A-Za-z]", "");
        var lines = clean.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0
                && (l.Contains("Error", StringComparison.OrdinalIgnoreCase)
                    || l.Contains("Failed", StringComparison.OrdinalIgnoreCase)
                    || l.Contains("ENOENT", StringComparison.OrdinalIgnoreCase)
                    || l.Contains("EBUSY", StringComparison.OrdinalIgnoreCase)))
            .Distinct()
            .Take(3)
            .ToList();
        return lines.Count > 0
            ? string.Join(" | ", lines)
            : "جزئیات خطا مشخص نیست.";
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static int GetInt(JsonElement root, string name, int fallback) =>
        root.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : fallback;

    private static bool GetBool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static List<string> GetStringArray(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!).ToList()
            : [];

    private const string Page = """
        <!DOCTYPE html>
        <html lang="fa" dir="rtl">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>ChatAgentBridge</title>
        <style>
          :root{--bg:#071426;--card:#0d2138;--line:#1d3a5c;--text:#eaf4ff;--muted:#9db8d2;--lime:#B7FF00;--blue:#0C8FE6}
          *{box-sizing:border-box} body{margin:0;background:var(--bg);color:var(--text);font-family:Tahoma,Arial,sans-serif}
          main{max-width:980px;margin:0 auto;padding:20px}
          h1{font-size:24px} h1 span{color:var(--lime)} h2{font-size:17px;margin:0 0 12px}
          .card{background:var(--card);border:1px solid var(--line);border-radius:14px;padding:16px;margin:14px 0}
          label{display:block;color:var(--muted);font-size:13px;margin:10px 0 6px}
          input[type=text],input[type=number],textarea,select{width:100%;background:#081a2e;color:var(--text);border:1px solid var(--line);border-radius:9px;padding:10px;font-family:inherit}
          textarea{min-height:110px;direction:ltr;text-align:left;font-family:Consolas,monospace;font-size:12px}
          button{background:var(--lime);color:#10240a;border:0;border-radius:9px;padding:10px 18px;font-weight:bold;cursor:pointer;margin:8px 0 0 8px}
          button.secondary{background:var(--blue);color:white} button:disabled{opacity:.45;cursor:default}
          .row{display:flex;gap:12px;flex-wrap:wrap}.row>div{flex:1;min-width:180px}
          #files{max-height:260px;overflow:auto;border:1px solid var(--line);border-radius:9px;padding:8px;direction:ltr;text-align:left}
          #files label{display:flex;gap:8px;align-items:center;color:var(--text);margin:4px 0;font-family:Consolas,monospace;font-size:12px}
          .tok{color:var(--muted);margin-inline-start:auto}
          pre{background:#05101f;border:1px solid var(--line);border-radius:9px;padding:12px;overflow:auto;direction:ltr;text-align:left;font-size:12px;max-height:340px;white-space:pre-wrap}
          .del{color:#ff8f8f}.add{color:var(--lime)} .muted{color:var(--muted);font-size:13px}
          .step{display:inline-block;background:var(--blue);color:#fff;border-radius:50%;width:24px;height:24px;text-align:center;line-height:24px;margin-inline-end:8px}
          nav.tabs{display:flex;gap:8px;flex-wrap:wrap;margin:16px 0 4px}
          nav.tabs button{background:var(--card);color:var(--muted);border:1px solid var(--line);margin:0}
          nav.tabs button.active{background:var(--lime);color:#10240a;border-color:var(--lime)}
          .panel{display:none}.panel.active{display:block}
          .chips{display:flex;gap:8px;flex-wrap:wrap;margin:8px 0}
          .chip{background:#081a2e;color:var(--text);border:1px solid var(--line);border-radius:999px;padding:6px 14px;margin:0;font-weight:normal}
          .chip:hover{border-color:var(--lime)}
        </style>
        </head>
        <body>
        <main>
          <h1>Chat<span>Agent</span>Bridge</h1>
          <button class="secondary" id="langToggle" onclick="toggleLang()">English</button>
          <p class="muted">با چت‌بات ارزان مثل ایجنت کار کن: بستهٔ Context بساز، در چت‌بات پیست کن، پاسخ را برگردان، Diff را ببین و با تأیید خودت اعمال کن. هیچ چیزی خودکار ارسال نمی‌شود.</p>
          <p class="muted" id="status"></p>
          <div class="card" id="desktopBanner" style="display:none;border-color:var(--lime)">
            <b>پاسخ چت‌بات در کلیپ‌بورد پیدا شد.</b>
            <button onclick="useClipboardReply()">بیار توی بخش بررسی تغییرات</button>
            <button class="secondary" onclick="$('desktopBanner').style.display='none'">نه، لازم نیست</button>
          </div>
          <nav class="tabs">
            <button id="tabbtn-project" class="active" onclick="showTab('project')">پروژه و اسکن</button>
            <button id="tabbtn-pack" onclick="showTab('pack')">ساخت بسته</button>
            <button id="tabbtn-review" onclick="showTab('review')">بررسی تغییرات</button>
            <button id="tabbtn-memory" onclick="showTab('memory')">حافظه و ادامه</button>
            <button id="tabbtn-tasks" onclick="showTab('tasks');loadTasks()">وظیفه‌ها</button>
            <button id="tabbtn-git" onclick="showTab('git')">تغییرات Git</button>
          </nav>

          <section class="card panel active" id="panel-project">
            <h2><span class="step">۱</span>پروژه</h2>
            <label>پروژه‌های اخیر</label>
            <div class="chips" id="recent"></div>
            <label>مسیر پوشهٔ پروژه</label>
            <input type="text" id="path" value="__START_PATH__" dir="ltr">
            <button class="secondary" id="pickFolder" style="display:none" onclick="pickFolderDesktop()">انتخاب پوشه</button>
            <button class="secondary" onclick="initProject()">آماده‌سازی پروژه</button>
            <button onclick="scan()">اسکن فایل‌ها</button>
            <span class="muted">اسکن هنگام انتخاب پروژه خودکار انجام می‌شود؛ این دکمه برای اسکن دستی دوباره است.</span>
            <p class="muted" id="scanInfo"></p>
            <div class="muted" id="skippedInfo"></div>
            <label>قالب‌های آمادهٔ بخش‌های پروژه</label>
            <div class="chips" id="presets"></div>
            <label>جستجو در فایل‌ها (اسم یا متن داخل فایل)</label>
            <input type="text" id="filter" oninput="renderFiles()">
            <p class="muted" id="tokenMeter"></p>
            <label style="display:flex;gap:8px;align-items:center;color:var(--text);font-size:14px;margin:10px 0 6px">
              <input type="checkbox" id="selectAll" onchange="toggleSelectAll(this.checked)" disabled>
              <span id="selectAllLabel">انتخاب همهٔ موارد</span>
            </label>
            <div id="files" onchange="updateMeter();suggestRelated()"><span class="muted">اول اسکن کن.</span></div>
            <div id="relatedBox" style="display:none;margin-top:10px">
              <b>فایل‌های وابستهٔ پیشنهادی</b>
              <span class="muted">— این‌ها به انتخابت وصل‌اند؛ اضافه‌کردنشان بسته را کامل‌تر می‌کند.</span>
              <div id="relatedList"></div>
              <button class="secondary" onclick="addAllRelated()">افزودن همهٔ پیشنهادها</button>
            </div>
          </section>

          <section class="card panel" id="panel-pack">
            <h2><span class="step">۲</span>ساخت بسته برای چت‌بات</h2>
            <div class="row">
              <div><label>چت‌بات مقصد (پروفایل)</label>
              <select id="profile" onchange="profileChanged()">
                <option value="generic">عمومی</option>
                <option value="chatgpt">ChatGPT</option>
                <option value="gemini">Gemini</option>
                <option value="claude">Claude</option>
                <option value="deepseek">DeepSeek</option>
              </select></div>
              <div><label>قالب پاسخ</label>
              <select id="format">
                <option value="patch">Patch (فقط تغییرات)</option>
                <option value="fullfile">فایل کامل</option>
                <option value="explain">فقط توضیح</option>
              </select></div>
            </div>
            <label>حالت بسته</label>
            <select id="mode">
              <option value="feature">توسعه قابلیت</option>
              <option value="bugfix">رفع باگ</option>
              <option value="review">بررسی کد</option>
              <option value="refactor">بازسازی</option>
              <option value="learn">آموزش</option>
            </select>
            <label>کاری که می‌خواهی انجام شود (فارسی هم می‌شود؛ مثلاً «تأیید نظرات کاربران»)</label>
            <input type="text" id="task" placeholder="Add Approved flag to Comment model and admin approve action">
            <label>متن خطا (برای حالت رفع باگ)</label>
            <textarea id="errorText" style="min-height:60px" placeholder="متن خطای Build یا اجرا را اینجا پیست کن"></textarea>
            <div class="row">
              <div><label>بودجهٔ توکن</label><input type="number" id="budget" value="30000"></div>
            </div>
            <button onclick="pack()">ساخت بسته</button>
            <button class="secondary" onclick="copyPack()">کپی بسته</button>
            <button class="secondary" id="startChat" onclick="startWithChatbot()">شروع کار با چت‌بات</button>
            <button class="secondary" onclick="repomixPack()">بستهٔ کامل با Repomix (اختیاری)</button>
            <div class="muted" id="taskSuggestions"></div>
            <p class="muted" id="packInfo"></p>
            <div class="muted" id="packSkipped"></div>
            <textarea id="packText" placeholder="بستهٔ Context اینجا می‌آید؛ کپی کن و در ChatGPT / Claude / Gemini پیست کن."></textarea>
            <div class="row">
              <div><label>اندازهٔ هر پیام (کاراکتر)</label><input type="number" id="chunk" value="12000"></div>
            </div>
            <button class="secondary" onclick="splitPack()">تقسیم به پیام‌ها</button>
            <p class="muted">اگر بسته در یک پیام چت‌بات جا نمی‌شود، به پیام‌های شماره‌دار تقسیمش کن و به‌ترتیب بفرست؛ فقط بخش آخر پاسخ می‌خواهد.</p>
            <div id="parts"></div>
          </section>

          <section class="card panel" id="panel-review">
            <h2><span class="step">۳</span>پاسخ چت‌بات</h2>
            <label>پاسخ کامل چت‌بات را اینجا پیست کن</label>
            <textarea id="reply" oninput="previewHash='';$('diff').innerHTML='';" placeholder="<<<FILE Models/Comment.cs>>> ..."></textarea>
            <button class="secondary" onclick="preview()">پیش‌نمایش تغییرات</button>
            <button class="secondary" onclick="autoFill()">تبدیل خودکار پاسخ متنی به Patch</button>
            <button class="secondary" onclick="stitchHoles()">دوخت جای خالی‌های پاسخ</button>
            <div class="muted" id="autoFillNotes"></div>
            <div id="replyWarnings"></div>
            <div id="diff"></div>
            <h2 style="margin-top:18px"><span class="step">۴</span>اعمال</h2>
            <label><input type="checkbox" id="build" checked> بعد از اعمال Build بگیر</label>
            <label><input type="checkbox" id="test" checked> تست‌ها را اجرا کن</label>
            <label id="forceWarningsLabel" style="display:none"><input type="checkbox" id="forceWarnings"> با وجود هشدار اعمال کن</label>
            <button onclick="applyPatch()">تأیید و اعمال تغییرات</button>
            <button class="secondary" onclick="restore()">برگرداندن آخرین پشتیبان</button>
            <button class="secondary" id="copyError" style="display:none" onclick="copyErrorPack()">کپی بستهٔ خطا برای چت‌بات</button>
            <pre id="log"></pre>
          </section>

          <section class="card panel" id="panel-memory">
            <h2>حافظهٔ پروژه و ادامهٔ کار با چت‌بات دیگر</h2>
            <p class="muted">تصمیم‌های مهم در <span dir="ltr">.chatbridge/DECISIONS.md</span> ثبت می‌شوند و در هر بسته به چت‌بات گفته می‌شود؛ تاریخچهٔ کارها هم بعد از هر اعمال خودکار در <span dir="ltr">TASK_HISTORY.md</span> نوشته می‌شود.</p>
            <label>تصمیم جدید (مثلاً: «دیتابیس SQL Server است و عوض نمی‌شود»)</label>
            <input type="text" id="decision" placeholder="تصمیمی که چت‌بات نباید بدون اجازه عوض کند">
            <button class="secondary" onclick="addDecision()">ثبت تصمیم</button>
            <p class="muted" id="decisionInfo"></p>
            <label>بستهٔ ادامهٔ کار: برای وقتی می‌خواهی با یک چت‌بات تازه ادامه بدهی</label>
            <button onclick="continuePack()">ساخت بستهٔ ادامهٔ کار</button>
            <button class="secondary" onclick="checkpointPack()">Checkpoint و ادامه با چت‌بات دیگر</button>
            <button class="secondary" onclick="codebaseMap()">نقشهٔ کدبیس</button>
            <button class="secondary" onclick="copyContinue()">کپی بستهٔ ادامه</button>
            <p class="muted" id="continueInfo"></p>
            <textarea id="continueText" placeholder="بستهٔ ادامهٔ کار اینجا می‌آید؛ کپی کن و در چت‌بات جدید پیست کن."></textarea>
            <label>خطاها و اشتباه‌های اخیر (در هر بسته به چت‌بات گفته می‌شود تا تکرارشان نکند)</label>
            <button class="secondary" onclick="loadErrors()">نمایش خطاها و اشتباه‌های اخیر</button>
            <pre id="errorsText" dir="rtl" style="text-align:right"></pre>
          </section>
          <section class="card panel" id="panel-tasks">
            <h2>وظیفه‌ها</h2>
            <p class="muted">پروندهٔ هر کار: چه خواسته شد، چه پاسخی آمد، چه تغییری اعمال شد و نتیجه چه بود. حافظهٔ مکالمه اینجاست، نه در تاریخچهٔ چت‌بات.</p>
            <div class="row">
              <div><label>فیلتر وضعیت</label>
              <select id="taskFilter" onchange="renderTasks()">
                <option value="">همه</option>
                <option value="موفق">موفق</option>
                <option value="ناموفق">ناموفق</option>
                <option value="در انتظار پاسخ/اعمال">در انتظار پاسخ/اعمال</option>
                <option value="اعمال شد">اعمال شد</option>
              </select></div>
            </div>
            <button onclick="loadTasks()">به‌روزرسانی</button>
            <div id="taskList"></div>
            <pre id="taskDetail" dir="rtl" style="text-align:right"></pre>
          </section>
          <section class="card panel" id="panel-git">
            <h2>تغییرات Git</h2>
            <p class="muted">فایل‌های تغییرکرده نسبت به آخرین Commit؛ فقط خواندنی است و هیچ Commit یا Push خودکاری انجام نمی‌شود.</p>
            <button onclick="refreshGit()">به‌روزرسانی</button>
            <p class="muted" id="gitInfo"></p>
            <div id="gitChanged" dir="ltr" style="text-align:left"></div>
            <pre id="gitStat"></pre>
          </section>
        </main>
        <script>
          let allFiles = [];
          let previewHash = '';
          let errorPack = '';
          let dossierId = '';
          let packParts = [];
          let continueMessage = '';
          const TOKEN = '__TOKEN__';
          const $ = id => document.getElementById(id);
          const I18N = {
            'پروژه و اسکن':'Project & Scan','ساخت بسته':'Build Pack','بررسی تغییرات':'Review Changes',
            'وظیفه‌ها':'Tasks','حافظه و ادامه':'Memory & Continue','تغییرات Git':'Git Changes',
            'مسیر پوشهٔ پروژه':'Project folder path','انتخاب پوشه':'Choose folder','اسکن فایل‌ها':'Scan files',
            'آماده‌سازی پروژه':'Initialize project','پروژه‌های اخیر':'Recent projects',
            'جستجو در فایل‌ها (اسم یا متن داخل فایل)':'Search files (name or content)',
            'قالب‌های آمادهٔ بخش‌های پروژه':'Project area presets','فایل‌های وابستهٔ پیشنهادی':'Suggested dependent files',
            'افزودن همهٔ پیشنهادها':'Add all suggestions','افزودن':'Add',
            'ساخت بسته برای چت‌بات':'Build a pack for the chatbot','حالت بسته':'Pack mode',
            'توسعه قابلیت':'Feature','رفع باگ':'Bugfix','بررسی کد':'Review','بازسازی':'Refactor','آموزش':'Learn',
            'قالب پاسخ':'Reply format','عمومی':'Generic','فایل کامل':'Full file','فقط توضیح':'Explain only',
            'بودجهٔ توکن':'Token budget','متن خطا (برای حالت رفع باگ)':'Error text (bugfix mode)',
            'شروع کار با چت‌بات':'Start with chatbot','بستهٔ کامل با Repomix (اختیاری)':'Full pack with Repomix (optional)',
            'تقسیم به پیام‌ها':'Split into messages','اندازهٔ هر پیام (کاراکتر)':'Message size (characters)',
            'پاسخ چت‌بات':'Chatbot reply','پاسخ کامل چت‌بات را اینجا پیست کن':'Paste the full chatbot reply here',
            'تبدیل خودکار پاسخ متنی به Patch':'Convert prose reply to patch','دوخت جای خالی‌های پاسخ':'Stitch reply holes',
            'با وجود هشدار اعمال کن':'Apply despite warnings','بعد از اعمال Build بگیر':'Build after apply',
            'تست‌ها را اجرا کن':'Run tests','تأیید و اعمال تغییرات':'Approve & apply changes',
            'برگرداندن آخرین پشتیبان':'Restore latest backup',
            'حافظهٔ پروژه و ادامهٔ کار با چت‌بات دیگر':'Project memory & continuing with another chatbot',
            'ثبت تصمیم':'Save decision','ساخت بستهٔ ادامهٔ کار':'Build continue pack',
            'نقشهٔ کدبیس':'Codebase map','نمایش خطاها و اشتباه‌های اخیر':'Show recent errors & mistakes',
            'فیلتر وضعیت':'Status filter','همه':'All','موفق':'Succeeded','ناموفق':'Failed',
            'در انتظار پاسخ/اعمال':'Waiting','مشاهده پرونده':'View dossier',
            'اسکن هنگام انتخاب پروژه خودکار انجام می‌شود؛ این دکمه برای اسکن دستی دوباره است.':'Scanning runs automatically when you pick a project; this button rescans manually.',
            'با چت‌بات ارزان مثل ایجنت کار کن: بستهٔ Context بساز، در چت‌بات پیست کن، پاسخ را برگردان، Diff را ببین و با تأیید خودت اعمال کن. هیچ چیزی خودکار ارسال نمی‌شود.':'Work with a cheap chatbot like an agent: build a context pack, paste it, bring the reply back, review the diff and apply with your approval. Nothing is sent automatically.'
          };
          let lang = localStorage.getItem('cab-lang') || 'fa';
          function applyLang(){
            document.documentElement.lang = lang;
            document.documentElement.dir = lang === 'fa' ? 'rtl' : 'ltr';
            $('langToggle').textContent = lang === 'fa' ? 'English' : 'فارسی';
            const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
            const nodes = [];
            while (walker.nextNode()) nodes.push(walker.currentNode);
            for (const n of nodes) {
              const key = (n.__fa ??= n.textContent.trim());
              if (I18N[key]) n.textContent = lang === 'en' ? I18N[key] : key;
            }
            document.querySelectorAll('[placeholder]').forEach(el => {
              const key = (el.__faPh ??= el.placeholder);
              if (I18N[key]) el.placeholder = lang === 'en' ? I18N[key] : key;
            });
            updateSelectAll();
          }
          function toggleLang(){
            lang = lang === 'fa' ? 'en' : 'fa';
            localStorage.setItem('cab-lang', lang);
            applyLang();
          }

          async function api(url, data) {
            const r = await fetch(url, {method:'POST', headers:{'Content-Type':'application/json','X-ChatBridge-Token':TOKEN}, body: JSON.stringify(data)});
            const j = await r.json();
            if (!r.ok) throw new Error(j.error || r.status);
            return j;
          }
          function showError(e){
            // Show the error where the user is looking, not only in the
            // page-top status line (easy to miss from the pack tab, which
            // made a failed pack look like "nothing happened").
            const msg = 'خطا: ' + e.message;
            $('status').textContent = msg;
            $('log').textContent = msg;
            const info = $('packInfo');
            info.textContent = msg;
            info.style.color = '#ff8f8f';
            info.scrollIntoView({behavior:'smooth', block:'center'});
          }
          function packMessage(msg){
            const info = $('packInfo');
            info.textContent = msg;
            info.style.color = '';
          }
          function showTab(name){
            for (const t of ['project','pack','review','memory','tasks','git']) {
              $('panel-' + t).classList.toggle('active', t === name);
              $('tabbtn-' + t).classList.toggle('active', t === name);
            }
          }
          function renderRecent(list){
            if (!list) return;
            $('recent').innerHTML = list.length
              ? list.map(r => '<button class="chip" title="' + escapeHtml(r.path) + '" onclick="pickProject(this)" data-path="' + escapeHtml(r.path) + '">' + escapeHtml(r.name) + '</button>').join('')
              : '<span class="muted">هنوز پروژه‌ای ثبت نشده؛ مسیر را وارد و اسکن کن.</span>';
          }
          function pickProject(btn){ $('path').value = btn.dataset.path; scan(); }
          renderRecent(__RECENT__);
          // Auto-scan: no button press needed when a project is already set,
          // picked from recent, chosen in the folder picker, or typed.
          if ($('path').value) scan();
          setInterval(() => {
            if (document.visibilityState === 'visible' && $('path').value.trim())
              scan(true);
          }, 20000);
          $('budget')?.addEventListener('input', updateMeter);
          let pathTimer = null;
          $('path').addEventListener('input', () => {
            clearTimeout(pathTimer);
            pathTimer = setTimeout(() => { if ($('path').value.trim()) scan(); }, 900);
          });
          async function initProject(){
            try{ const j = await api('/api/init', {path:$('path').value}); $('status').textContent = j.message; renderRecent(j.recent); }
            catch(e){ showError(e); }
          }
          async function scan(silent){
            try{
              const j = await api('/api/scan', {path:$('path').value});
              allFiles = j.files;
              $('scanInfo').textContent = j.files.length + ' فایل، حدود ' + j.totalTokens.toLocaleString() + ' توکن در کل پروژه. فایل‌های حساس خودکار کنار گذاشته شده‌اند.';
              $('skippedInfo').innerHTML = (j.skipped && j.skipped.length)
                ? 'ردشده‌ها:<br>' + j.skipped.map(x => escapeHtml(x.path) + ' — ' + escapeHtml(x.reason)).join('<br>')
                : '';
              renderFiles(); renderPresets(); renderRecent(j.recent);
              if (j.profile) { $('profile').value = j.profile; profileChanged(false); }
            }catch(e){ if(!silent) showError(e); }
          }
          const PRESETS = [
            ['مقاله‌ها','article'],['نظرات','comment'],['کاربران','user'],
            ['مدیریت','admin'],['ورود و امنیت','login|auth|identity'],
            ['محصولات','product'],['سفارش‌ها','order'],['دسته‌بندی','categor'],
            ['داشبورد','dashboard'],['وبلاگ','blog'],['بازی','game'],
            ['تنظیمات','setting'],['ایمیل','email|mail'],['جستجو','search']];
          function renderPresets(){
            $('presets').innerHTML = PRESETS
              .filter(([,pat]) => allFiles.some(f => new RegExp(pat,'i').test(f.path)))
              .map(([label,pat]) => '<button class="chip" onclick="applyPreset(this)" data-pat="' + pat + '">' + label + '</button>')
              .join('') || '<span class="muted">بعد از اسکن، قالب‌های بخش‌های پروژه اینجا می‌آیند.</span>';
          }
          function applyPreset(btn){
            const re = new RegExp(btn.dataset.pat,'i');
            allFiles.filter(f=>re.test(f.path)).forEach(f=>tickFile(f.path));
            updateMeter(); suggestRelated();
          }
          function updateMeter(){
            const checked = [...document.querySelectorAll('#files input:checked')].map(x=>x.value);
            const tokens = allFiles.filter(f=>checked.includes(f.path))
              .reduce((s,f)=>s+f.tokens,0);
            const budget = +($('budget')?.value || 30000);
            $('tokenMeter').textContent = checked.length
              ? checked.length + ' فایل انتخاب شده، حدود ' + tokens.toLocaleString() +
                ' توکن از بودجهٔ ' + budget.toLocaleString() +
                (tokens > budget ? ' — از بودجه بیشتر است؛ فایل کم کن یا بودجه را بالا ببر.' : ' — داخل بودجه است.')
              : 'هنوز فایلی انتخاب نشده است.';
            updateSelectAll();
          }
          function visibleFileBoxes(){
            return [...document.querySelectorAll('#files input[type=checkbox]')];
          }
          // Master checkbox above the file list: ticks/unticks every item
          // currently shown, so with a search filter active it means
          // "all shown items" and the label says so with the count.
          function updateSelectAll(){
            const box = $('selectAll');
            if (!box) return;
            const visible = visibleFileBoxes();
            const checkedVisible = visible.filter(x => x.checked).length;
            box.disabled = visible.length === 0;
            box.checked = visible.length > 0 && checkedVisible === visible.length;
            box.indeterminate = checkedVisible > 0 && checkedVisible < visible.length;
            const filtered = $('filter').value.trim().length > 0;
            $('selectAllLabel').textContent = lang === 'en'
              ? (filtered
                  ? 'Select all shown items (' + visible.length + ')'
                  : 'Select all items (' + visible.length + ' files)')
              : (filtered
                  ? 'انتخاب همهٔ موارد نمایش‌داده‌شده (' + visible.length + ')'
                  : 'انتخاب همهٔ موارد (' + visible.length + ' فایل)');
          }
          function toggleSelectAll(on){
            visibleFileBoxes().forEach(x => { x.checked = on; });
            updateMeter(); suggestRelated();
          }
          let searchTimer = null, contentHits = null;
          function renderFiles(){
            const q = $('filter').value.toLowerCase();
            const checked = new Set([...document.querySelectorAll('#files input:checked')].map(x=>x.value));
            if (q.length >= 2 && !allFiles.some(f=>f.path.toLowerCase().includes(q))) {
              clearTimeout(searchTimer);
              searchTimer = setTimeout(async () => {
                try{
                  const j = await api('/api/search', {path:$('path').value, q});
                  contentHits = new Set(j.hits || []);
                  renderFiles();
                }catch(e){}
              }, 500);
            } else if (!q) contentHits = null;
            $('files').innerHTML = allFiles
              .filter(f => !q || f.path.toLowerCase().includes(q) ||
                (contentHits && contentHits.has(f.path)))
              .map(f => '<label><input type="checkbox" value="' + escapeHtml(f.path) + '"' + (checked.has(f.path)?' checked':'') + '> ' + escapeHtml(f.path) + '<span class="tok">' + f.tokens.toLocaleString() + '</span></label>')
              .join('') || '<span class="muted">فایلی نیست.</span>';
            updateMeter();
          }
          let relatedTimer = null, lastRelated = [];
          function suggestRelated(){
            clearTimeout(relatedTimer);
            relatedTimer = setTimeout(async () => {
              const files = [...document.querySelectorAll('#files input:checked')].map(x=>x.value);
              // Nothing left to suggest once everything is selected
              // (e.g. via select-all); skip the related-files request.
              if (!files.length || files.length >= allFiles.length) {
                $('relatedBox').style.display='none'; return;
              }
              try{
                const j = await api('/api/related', {path:$('path').value, files});
                lastRelated = j.related || [];
                $('relatedBox').style.display = lastRelated.length ? '' : 'none';
                $('relatedList').innerHTML = lastRelated.map(r =>
                  '<div class="card" style="margin:6px 0;padding:8px">' +
                  '<b dir="ltr">' + escapeHtml(r.path) + '</b> <span class="tok">' + r.tokens.toLocaleString() + ' توکن</span><br>' +
                  '<span class="muted">' + escapeHtml(r.reason) + '</span> ' +
                  '<button class="secondary" onclick="addRelated(this)" data-path="' + escapeHtml(r.path) + '">افزودن</button></div>'
                ).join('');
              }catch(e){ /* guidance is optional; stay quiet */ }
            }, 400);
          }
          function tickFile(path){
            const box = [...document.querySelectorAll('#files input')].find(x=>x.value===path);
            if (box) box.checked = true;
            else {
              const label = document.createElement('label');
              label.innerHTML = '<input type="checkbox" checked> ' + escapeHtml(path);
              label.querySelector('input').value = path;
              $('files').prepend(label);
            }
          }
          function addRelated(btn){ tickFile(btn.dataset.path); suggestRelated(); }
          function addAllRelated(){ lastRelated.forEach(r=>tickFile(r.path)); suggestRelated(); }
          async function pack(){
            if (!$('task').value.trim()) {
              packMessage('اول بنویس چه کاری می‌خواهی انجام شود؛ بدون متن کار، بسته ساخته نمی‌شود.');
              $('packInfo').style.color = '#ff8f8f';
              $('task').focus();
              return;
            }
            if (!$('path').value.trim()) {
              packMessage('اول مسیر پوشهٔ پروژه را در تب «پروژه و اسکن» انتخاب کن.');
              $('packInfo').style.color = '#ff8f8f';
              showTab('project');
              return;
            }
            // A budget in the millions (extra zeros) makes a pack no
            // chatbot can read; cap it and say so in the result message.
            let budgetNote = '';
            if (+$('budget').value > 200000) {
              $('budget').value = 200000;
              budgetNote = ' بودجهٔ توکن خیلی بزرگ بود و روی 200,000 گذاشته شد؛ برای کار معمولی 30,000 کافی است.';
            }
            try{
              packMessage('در حال ساخت بسته…');
              const files = [...document.querySelectorAll('#files input:checked')].map(x=>x.value);
              const j = await api('/api/pack', {path:$('path').value, task:$('task').value, budget:+$('budget').value, files, mode:$('mode').value, errorText:$('errorText').value, profile:$('profile').value, format:$('format').value});
              lastProfileUrl = j.profileUrl || '';
              $('taskSuggestions').innerHTML = (j.suggestions && j.suggestions.length)
                ? 'پیشنهاد بهترشدن درخواست:<br>' + j.suggestions.map(escapeHtml).join('<br>')
                : '';
              dossierId = j.dossierId || '';
              $('packText').value = j.pack;
              packMessage('بسته ساخته شد: حدود ' + j.tokens.toLocaleString() + ' توکن از بودجهٔ ' + j.budget.toLocaleString() +
                '. متن بسته در کادر پایین است و در فایل .chatbridge/ui-pack.md داخل پوشهٔ پروژه هم ذخیره شد. «کپی بسته» را بزن و در چت‌بات پیست کن.' + budgetNote);
              $('packSkipped').innerHTML = (j.skipped && j.skipped.length)
                ? 'کامل نیامده‌اند:<br>' + j.skipped.map(x => escapeHtml(x)).join('<br>')
                : '';
              renderRecent(j.recent);
            }catch(e){ showError(e); }
          }
          async function splitPack(){
            try{
              const j = await api('/api/split', {path:$('path').value, text:$('packText').value, chunk:+$('chunk').value});
              packParts = j.parts;
              $('parts').innerHTML = packParts.map((part, i) =>
                '<div class="card"><label><input type="checkbox" id="sent-' + i + '"> بخش ' + (i+1) + ' از ' + packParts.length + ' ارسال شد</label>' +
                '<button class="secondary" onclick="copyPart(' + i + ')">کپی بخش ' + (i+1) + '</button>' +
                '<pre>' + escapeHtml(part) + '</pre></div>').join('');
            }catch(e){ showError(e); }
          }
          let lastProfileUrl = '';
          let allTasks = [];
          const PROFILES = {
            generic:{name:'عمومی',url:'',budget:30000,chunk:12000},
            chatgpt:{name:'ChatGPT',url:'https://chatgpt.com',budget:30000,chunk:12000},
            gemini:{name:'Gemini',url:'https://gemini.google.com',budget:40000,chunk:16000},
            claude:{name:'Claude',url:'https://claude.ai',budget:30000,chunk:12000},
            deepseek:{name:'DeepSeek',url:'https://chat.deepseek.com',budget:20000,chunk:8000}
          };
          function profileChanged(applyDefaults = true){
            const p = PROFILES[$('profile').value] || PROFILES.generic;
            if (applyDefaults) { $('budget').value = p.budget; $('chunk').value = p.chunk; }
            $('startChat').textContent = p.url ? 'شروع کار با ' + p.name : 'ساخت و کپی بسته';
          }
          async function startWithChatbot(){
            await pack();
            if (!$('packText').value) return;
            try{
              await navigator.clipboard.writeText($('packText').value);
            }catch(e){
              packMessage('بسته ساخته شد ولی کپی خودکار نشد؛ متن کادر پایین را دستی انتخاب و کپی کن.');
              $('packText').select();
              return;
            }
            const p = PROFILES[$('profile').value] || PROFILES.generic;
            const url = lastProfileUrl || p.url;
            packMessage('بسته کپی شد.' + (url ? ' صفحهٔ ' + p.name + ' باز شد؛ فقط پیست کن و بفرست.' : ' در چت‌بات پیست کن.'));
            if (url) window.open(url, '_blank');
          }
          async function checkpointPack(){
            try{
              const j = await api('/api/checkpoint', {path:$('path').value});
              $('continueText').value = j.pack;
              $('continueInfo').textContent = 'Checkpoint آماده است (حدود ' + j.tokens.toLocaleString() + ' توکن): وضعیت وظیفه، انجام‌شده/نشده، مشکلات و قدم بعدی. کپی کن و در چت‌بات دیگر پیست کن.';
              renderRecent(j.recent);
            }catch(e){ showError(e); }
          }
          async function codebaseMap(){
            try{
              const j = await api('/api/map', {path:$('path').value});
              $('continueText').value = j.map;
              $('continueInfo').textContent = 'نقشهٔ کدبیس در .chatbridge/codebase-map.md ذخیره شد (حدود ' + j.tokens.toLocaleString() + ' توکن).';
              renderRecent(j.recent);
            }catch(e){ showError(e); }
          }
          async function loadTasks(){
            try{
              const j = await api('/api/tasks', {path:$('path').value});
              allTasks = j.tasks || [];
              renderTasks();
            }catch(e){ showError(e); }
          }
          function renderTasks(){
            const filter = $('taskFilter').value;
            const rows = allTasks.filter(x => !filter || x.status === filter);
            $('taskList').innerHTML = rows.length
              ? rows.map(x => '<div class="card"><b>' + escapeHtml(x.task || x.id) + '</b><br>' +
                  '<span class="muted">' + escapeHtml(x.date) + ' — ' + escapeHtml(x.mode) +
                  ' — وضعیت: ' + escapeHtml(x.status) +
                  (x.attempts ? ' — تلاش ناموفق: ' + x.attempts : '') + '</span><br>' +
                  '<button class="secondary" onclick="showTask(this)" data-id="' + escapeHtml(x.id) + '">مشاهده پرونده</button></div>').join('')
              : '<p class="muted">وظیفه‌ای با این وضعیت نیست. با ساخت اولین بسته، پرونده‌اش اینجا می‌آید.</p>';
          }
          async function showTask(btn){
            try{
              const j = await api('/api/task', {path:$('path').value, id:btn.dataset.id});
              $('taskDetail').textContent = j.detail;
            }catch(e){ showError(e); }
          }
          async function copyPart(i){
            await navigator.clipboard.writeText(packParts[i]);
            $('packInfo').textContent = 'بخش ' + (i+1) + ' کپی شد؛ در چت‌بات پیست کن و تیک ارسالش را بزن.';
          }
          async function copyPack(){
            if (!$('packText').value) {
              packMessage('هنوز بسته‌ای ساخته نشده؛ اول متن کار را بنویس و «ساخت بسته» را بزن.');
              $('packInfo').style.color = '#ff8f8f';
              return;
            }
            try{
              await navigator.clipboard.writeText($('packText').value);
              packMessage('کپی شد. حالا در چت‌بات پیست کن.');
            }catch(e){
              packMessage('کپی خودکار نشد؛ متن کادر پایین را دستی انتخاب و کپی کن.');
              $('packText').select();
            }
          }
          async function repomixPack(){
            try{
              packMessage('در حال ساخت بسته با Repomix…');
              const j = await api('/api/repomix', {path:$('path').value});
              packMessage(j.message || '');
              if (j.pack) $('packText').value = j.pack;
            }catch(e){ showError(e); }
          }
          async function autoFill(){
            try{
              const j = await api('/api/autofill', {path:$('path').value, response:$('reply').value});
              $('autoFillNotes').innerHTML = (j.notes||[]).map(escapeHtml).join('<br>');
              if (j.patch) { $('reply').value = j.patch; preview(); }
            }catch(e){ showError(e); }
          }
          async function stitchHoles(){
            try{
              const j = await api('/api/stitch', {path:$('path').value, response:$('reply').value});
              $('autoFillNotes').innerHTML = (j.notes||[]).map(escapeHtml).join('<br>');
              if (j.holePack) { $('packText').value = j.holePack; }
              if (j.reply) { $('reply').value = j.reply; preview(); }
            }catch(e){ showError(e); }
          }
          async function preview(){
            try{
              const j = await api('/api/preview', {path:$('path').value, response:$('reply').value});
              previewHash = j.previewHash;
              continueMessage = j.continueMessage || '';
              $('forceWarningsLabel').style.display = j.canForce ? '' : 'none';
              if (!j.canForce) $('forceWarnings').checked = false;
              $('replyWarnings').innerHTML = (j.warnings && j.warnings.length)
                ? '<p class="del">' + j.warnings.map(escapeHtml).join('<br>') + '</p>' +
                  '<button class="secondary" onclick="copyContinueMessage()">کپی پیام ادامه برای چت‌بات</button>'
                : '';
              $('diff').innerHTML = j.changes.map(c =>
                '<pre><b>' + escapeHtml(c.kind + ' ' + c.path) + '</b>\n' +
                c.removed.map(l=>'<span class="del">- ' + escapeHtml(l) + '</span>').join('\n') +
                (c.removed.length && c.added.length ? '\n' : '') +
                c.added.map(l=>'<span class="add">+ ' + escapeHtml(l) + '</span>').join('\n') +
                (c.truncated ? '\n<span class="muted">… و ' + c.truncated + ' خط تغییرکردهٔ دیگر</span>' : '') +
                '</pre>').join('');
            }catch(e){ showError(e); }
          }
          function escapeHtml(s){ return s.replace(/[&<>"]/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c])); }
          async function applyPatch(){
            if (!previewHash) { alert('اول «پیش‌نمایش تغییرات» را بزن و Diff را ببین، بعد اعمال کن.'); return; }
            if (!confirm('تغییرات پیش‌نمایش‌شده اعمال شود؟ از فایل‌های قبلی پشتیبان گرفته می‌شود.')) return;
            try{
              const j = await api('/api/apply', {path:$('path').value, response:$('reply').value,
                confirm:true, previewHash, task:$('task').value, mode:$('mode').value, dossierId, build:$('build').checked, test:$('test').checked, forceWarnings:$('forceWarnings').checked});
              $('log').textContent = j.log;
              errorPack = j.errorPack || '';
              $('copyError').style.display = errorPack ? '' : 'none';
              renderRecent(j.recent);
            }catch(e){ showError(e); }
          }
          async function copyErrorPack(){
            await navigator.clipboard.writeText(errorPack);
            $('log').textContent += '\nبستهٔ خطا کپی شد؛ در چت‌بات پیست کن.';
          }
          async function restore(){
            if (!confirm('آخرین پشتیبان برگردانده شود؟')) return;
            try{ const j = await api('/api/restore', {path:$('path').value}); $('log').textContent = j.message; }
            catch(e){ showError(e); }
          }
          async function addDecision(){
            try{
              const j = await api('/api/decision', {path:$('path').value, text:$('decision').value});
              $('decision').value = '';
              $('decisionInfo').textContent = j.message;
            }catch(e){ showError(e); }
          }
          async function continuePack(){
            try{
              const j = await api('/api/continue', {path:$('path').value});
              $('continueText').value = j.pack;
              $('continueInfo').textContent = 'حدود ' + j.tokens.toLocaleString() + ' توکن. کپی کن و در چت‌بات جدید پیست کن تا از همان‌جا ادامه بدهد.';
              renderRecent(j.recent);
            }catch(e){ showError(e); }
          }
          async function copyContinueMessage(){
            await navigator.clipboard.writeText(continueMessage);
            $('status').textContent = 'پیام ادامه کپی شد؛ در همان چت پیست کن تا پاسخ کامل شود.';
          }
          async function loadErrors(){
            try{
              const j = await api('/api/errors', {path:$('path').value});
              $('errorsText').textContent = j.errors || 'هنوز خطا یا اشتباهی ثبت نشده است.';
            }catch(e){ showError(e); }
          }
          async function refreshGit(){
            try{
              const j = await api('/api/git', {path:$('path').value});
              $('gitInfo').textContent = j.message;
              $('gitChanged').innerHTML = (j.changed || []).map(x => escapeHtml(x)).join('<br>');
              $('gitStat').textContent = j.stat || '';
            }catch(e){ showError(e); }
          }
          async function copyContinue(){
            await navigator.clipboard.writeText($('continueText').value);
            $('continueInfo').textContent = 'کپی شد. حالا در چت‌بات جدید پیست کن.';
          }
          // Desktop shell (WebView2) bridge; harmless in a plain browser.
          const desktop = window.chrome && window.chrome.webview;
          if (desktop) $('pickFolder').style.display = '';
          function postDesktop(type){ if (desktop) window.chrome.webview.postMessage(JSON.stringify({type})); }
          function pickFolderDesktop(){ postDesktop('pickFolder'); }
          function useClipboardReply(){
            $('desktopBanner').style.display = 'none';
            postDesktop('useClipboard');
          }
          window.chatbridgeSetProject = function(path){
            $('path').value = path;
            showTab('project');
            scan();
          };
          window.chatbridgeSetReply = function(text){
            $('reply').value = text;
            previewHash = '';
            $('diff').innerHTML = '';
            showTab('review');
            $('status').textContent = 'پاسخ چت‌بات وارد شد؛ «پیش‌نمایش تغییرات» را بزن و Diff را ببین.';
          };
          applyLang();
          window.chatbridgeClipboardFound = function(){
            $('desktopBanner').style.display = '';
          };
        </script>
        </body>
        </html>
        """;
}

/// <summary>Handle for an in-process UI server started by <see cref="Ui.Start"/>.</summary>
public sealed class UiServer : IDisposable
{
    private readonly HttpListener _listener;

    internal UiServer(HttpListener listener, int port, string token)
    {
        _listener = listener;
        Port = port;
        Url = $"http://127.0.0.1:{port}/?token={token}";
    }

    public int Port { get; }

    /// <summary>Local URL including the one-run token. Do not share it.</summary>
    public string Url { get; }

    public void Dispose()
    {
        try { _listener.Close(); } catch { /* already closed */ }
    }
}
