using System.Diagnostics;
using System.Net;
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
        var startPath = Path.GetFullPath(a.ProjectPath);
        var port = a.GetInt("port", 5317);

        using var listener = new HttpListener();
        string url;
        while (true)
        {
            url = $"http://127.0.0.1:{port}/";
            listener.Prefixes.Clear();
            listener.Prefixes.Add(url);
            try { listener.Start(); break; }
            catch (HttpListenerException) when (port < 5337) { port++; }
        }

        Console.WriteLine($"ChatAgentBridge UI: {url}");
        Console.WriteLine("Press Ctrl+C to stop. The UI is local only (127.0.0.1).");
        TryOpenBrowser(url);

        while (true)
        {
            var context = listener.GetContext();
            _ = Task.Run(() => Serve(context, startPath));
        }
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

    private static void Serve(HttpListenerContext context, string startPath)
    {
        try
        {
            var request = context.Request;
            var body = "";
            if (request.HasEntityBody)
            {
                using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
                body = reader.ReadToEnd();
            }
            var (status, contentType, payload) = Handle(
                request.HttpMethod, request.Url?.AbsolutePath ?? "/", body, startPath);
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
        string method, string path, string body, string startPath)
    {
        try
        {
            if (method == "GET" && path == "/")
                return (200, "text/html; charset=utf-8",
                    Page.Replace("__START_PATH__", JsonEncoded(startPath)));

            if (method != "POST")
                return (404, "application/json; charset=utf-8", Json(new { error = "not found" }));

            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            var root = doc.RootElement;
            var project = Path.GetFullPath(GetString(root, "path") ?? startPath);
            var config = BridgeConfig.Load(project);

            switch (path)
            {
                case "/api/init":
                {
                    Commands.Init([project]);
                    return Ok(new { ok = true, message = "Initialized .chatbridge in the project." });
                }
                case "/api/scan":
                {
                    var files = Scanner.Scan(project, config)
                        .Select(f => new
                        {
                            path = f.RelativePath,
                            tokens = Util.EstimateTokens(Scanner.ReadText(f)),
                        })
                        .OrderByDescending(f => f.tokens)
                        .ToList();
                    return Ok(new { files, totalTokens = files.Sum(f => f.tokens) });
                }
                case "/api/pack":
                {
                    var task = GetString(root, "task")
                        ?? throw new BridgeException("Task text is required.");
                    var budget = GetInt(root, "budget", config.Budget);
                    var selected = GetStringArray(root, "files");
                    var outFile = Path.Combine(project, ".chatbridge", "ui-pack.md");
                    Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
                    var packArgs = new List<string> { project, "--task", task,
                        "--budget", budget.ToString(), "--out", outFile };
                    if (selected.Count > 0)
                    {
                        packArgs.Add("--files");
                        packArgs.Add(string.Join(",", selected));
                    }
                    Commands.Pack(packArgs.ToArray());
                    var pack = File.ReadAllText(outFile);
                    return Ok(new { pack, tokens = Util.EstimateTokens(pack), budget });
                }
                case "/api/preview":
                {
                    var plan = PlanFrom(project, root);
                    return Ok(new { changes = plan.Select(Describe).ToList() });
                }
                case "/api/apply":
                {
                    if (!GetBool(root, "confirm"))
                        throw new BridgeException("Apply needs explicit confirmation.");
                    var plan = PlanFrom(project, root);
                    var backup = Patcher.Apply(project, plan);
                    var log = new StringBuilder();
                    log.AppendLine($"Applied {plan.Count} change(s). Backup: {backup}");
                    var exit = 0;
                    if (GetBool(root, "build") && config.Build is not null)
                        exit = RunCapture(config.Build, project, log);
                    if (exit == 0 && GetBool(root, "test") && config.Test is not null)
                        exit = RunCapture(config.Test, project, log);
                    log.AppendLine(exit == 0 ? "Done." : $"Command failed with exit code {exit}.");
                    return Ok(new { ok = exit == 0, exitCode = exit, log = log.ToString() });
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
        var patches = Patcher.Parse(response);
        if (patches.Count == 0)
            throw new BridgeException("No patch blocks found in the reply.");
        return Patcher.Plan(project, patches);
    }

    private static object Describe(PlannedChange change)
    {
        var oldLines = (change.OriginalContent ?? "").Split('\n');
        var newLines = change.NewContent.Split('\n');
        var oldSet = new HashSet<string>(oldLines);
        var newSet = new HashSet<string>(newLines);
        return new
        {
            path = change.RelativePath,
            kind = change.IsCreate ? "CREATE" : "MODIFY",
            removed = oldLines.Where(l => !newSet.Contains(l)).Take(60).ToList(),
            added = newLines.Where(l => !oldSet.Contains(l)).Take(60).ToList(),
        };
    }

    private static int RunCapture(string command, string workingDirectory, StringBuilder log)
    {
        log.AppendLine($"> {command}");
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (OperatingSystem.IsWindows())
        {
            psi.FileName = "cmd.exe";
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(command);
        }
        else
        {
            psi.FileName = "/bin/sh";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }
        using var process = Process.Start(psi)
            ?? throw new BridgeException($"Could not start: {command}");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        log.Append(stdout.GetAwaiter().GetResult());
        log.Append(stderr.GetAwaiter().GetResult());
        return process.ExitCode;
    }

    private static (int, string, string) Ok(object value) =>
        (200, "application/json; charset=utf-8", Json(value));

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private static string JsonEncoded(string value) =>
        JsonSerializer.Serialize(value)[1..^1];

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
          input[type=text],input[type=number],textarea{width:100%;background:#081a2e;color:var(--text);border:1px solid var(--line);border-radius:9px;padding:10px;font-family:inherit}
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
        </style>
        </head>
        <body>
        <main>
          <h1>Chat<span>Agent</span>Bridge</h1>
          <p class="muted">با چت‌بات ارزان مثل ایجنت کار کن: بستهٔ Context بساز، در چت‌بات پیست کن، پاسخ را برگردان، Diff را ببین و با تأیید خودت اعمال کن. هیچ چیزی خودکار ارسال نمی‌شود.</p>

          <section class="card">
            <h2><span class="step">۱</span>پروژه</h2>
            <label>مسیر پوشهٔ پروژه</label>
            <input type="text" id="path" value="__START_PATH__" dir="ltr">
            <button class="secondary" onclick="initProject()">آماده‌سازی پروژه</button>
            <button onclick="scan()">اسکن فایل‌ها</button>
            <p class="muted" id="scanInfo"></p>
            <label>جستجو در فایل‌ها</label>
            <input type="text" id="filter" oninput="renderFiles()">
            <div id="files"><span class="muted">اول اسکن کن.</span></div>
          </section>

          <section class="card">
            <h2><span class="step">۲</span>ساخت بسته برای چت‌بات</h2>
            <label>کاری که می‌خواهی انجام شود (کلمات لاتین اسم فایل/کلاس کمک می‌کند)</label>
            <input type="text" id="task" placeholder="Add Approved flag to Comment model and admin approve action">
            <div class="row">
              <div><label>بودجهٔ توکن</label><input type="number" id="budget" value="30000"></div>
            </div>
            <button onclick="pack()">ساخت بسته</button>
            <button class="secondary" onclick="copyPack()">کپی بسته</button>
            <p class="muted" id="packInfo"></p>
            <textarea id="packText" placeholder="بستهٔ Context اینجا می‌آید؛ کپی کن و در ChatGPT / Claude / Gemini پیست کن."></textarea>
          </section>

          <section class="card">
            <h2><span class="step">۳</span>پاسخ چت‌بات</h2>
            <label>پاسخ کامل چت‌بات را اینجا پیست کن</label>
            <textarea id="reply" placeholder="<<<FILE Models/Comment.cs>>> ..."></textarea>
            <button class="secondary" onclick="preview()">پیش‌نمایش تغییرات</button>
            <div id="diff"></div>
          </section>

          <section class="card">
            <h2><span class="step">۴</span>اعمال</h2>
            <label><input type="checkbox" id="build" checked> بعد از اعمال Build بگیر</label>
            <label><input type="checkbox" id="test" checked> تست‌ها را اجرا کن</label>
            <button onclick="applyPatch()">تأیید و اعمال تغییرات</button>
            <button class="secondary" onclick="restore()">برگرداندن آخرین پشتیبان</button>
            <pre id="log"></pre>
          </section>
        </main>
        <script>
          let allFiles = [];
          const $ = id => document.getElementById(id);
          async function api(url, data) {
            const r = await fetch(url, {method:'POST', headers:{'Content-Type':'application/json'}, body: JSON.stringify(data)});
            const j = await r.json();
            if (!r.ok) throw new Error(j.error || r.status);
            return j;
          }
          function showError(e){ $('log').textContent = 'خطا: ' + e.message; }
          async function initProject(){
            try{ const j = await api('/api/init', {path:$('path').value}); $('log').textContent = j.message; }
            catch(e){ showError(e); }
          }
          async function scan(){
            try{
              const j = await api('/api/scan', {path:$('path').value});
              allFiles = j.files;
              $('scanInfo').textContent = j.files.length + ' فایل، حدود ' + j.totalTokens.toLocaleString() + ' توکن در کل پروژه. فایل‌های حساس خودکار کنار گذاشته شده‌اند.';
              renderFiles();
            }catch(e){ showError(e); }
          }
          function renderFiles(){
            const q = $('filter').value.toLowerCase();
            const checked = new Set([...document.querySelectorAll('#files input:checked')].map(x=>x.value));
            $('files').innerHTML = allFiles
              .filter(f => f.path.toLowerCase().includes(q))
              .map(f => '<label><input type="checkbox" value="' + f.path + '"' + (checked.has(f.path)?' checked':'') + '> ' + f.path + '<span class="tok">' + f.tokens.toLocaleString() + '</span></label>')
              .join('') || '<span class="muted">فایلی نیست.</span>';
          }
          async function pack(){
            try{
              const files = [...document.querySelectorAll('#files input:checked')].map(x=>x.value);
              const j = await api('/api/pack', {path:$('path').value, task:$('task').value, budget:+$('budget').value, files});
              $('packText').value = j.pack;
              $('packInfo').textContent = 'حدود ' + j.tokens.toLocaleString() + ' توکن از بودجهٔ ' + j.budget.toLocaleString() + '. کپی کن و در چت‌بات پیست کن.';
            }catch(e){ showError(e); }
          }
          async function copyPack(){
            await navigator.clipboard.writeText($('packText').value);
            $('packInfo').textContent = 'کپی شد. حالا در چت‌بات پیست کن.';
          }
          async function preview(){
            try{
              const j = await api('/api/preview', {path:$('path').value, response:$('reply').value});
              $('diff').innerHTML = j.changes.map(c =>
                '<pre><b>' + c.kind + ' ' + c.path + '</b>\n' +
                c.removed.map(l=>'<span class="del">- ' + escapeHtml(l) + '</span>').join('\n') +
                (c.removed.length && c.added.length ? '\n' : '') +
                c.added.map(l=>'<span class="add">+ ' + escapeHtml(l) + '</span>').join('\n') +
                '</pre>').join('');
            }catch(e){ showError(e); }
          }
          function escapeHtml(s){ return s.replace(/[&<>"]/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c])); }
          async function applyPatch(){
            if (!confirm('تغییرات پیش‌نمایش‌شده اعمال شود؟ از فایل‌های قبلی پشتیبان گرفته می‌شود.')) return;
            try{
              const j = await api('/api/apply', {path:$('path').value, response:$('reply').value,
                confirm:true, build:$('build').checked, test:$('test').checked});
              $('log').textContent = j.log;
            }catch(e){ showError(e); }
          }
          async function restore(){
            if (!confirm('آخرین پشتیبان برگردانده شود؟')) return;
            try{ const j = await api('/api/restore', {path:$('path').value}); $('log').textContent = j.message; }
            catch(e){ showError(e); }
          }
        </script>
        </body>
        </html>
        """;
}
