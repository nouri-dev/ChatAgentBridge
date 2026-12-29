using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace ChatAgentBridge.Desktop;

public sealed class MainForm : Form
{
    private const string WebView2DownloadUrl =
        "https://developer.microsoft.com/microsoft-edge/webview2/";

    private readonly WebView2 _webView = new() { Dock = DockStyle.Fill };
    private readonly NotifyIcon _tray = new();
    private readonly System.Windows.Forms.Timer _clipboardTimer = new() { Interval = 1000 };
    private readonly DesktopSettings _settings = DesktopSettings.Load();
    private UiServer? _server;
    private Icon? _appIcon;
    private string? _pendingClipboardReply;
    private string _lastClipboardHash = "";
    private bool _reallyExit;

    public MainForm(string? projectArg)
    {
        Text = "ChatAgentBridge";
        Width = 1180;
        Height = 860;
        MinimumSize = new Size(820, 600);
        StartPosition = FormStartPosition.CenterScreen;
        _appIcon = MakeIcon();
        Icon = _appIcon;
        RestoreBounds();

        var toolbar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden };
        toolbar.Items.Add(MakeButton("انتخاب پوشهٔ پروژه", (_, _) => PickFolder()));
        toolbar.Items.Add(MakeButton("بازکردن در Explorer", async (_, _) => await OpenInExplorer()));
        toolbar.Items.Add(MakeButton("بازکردن در Visual Studio", async (_, _) => await OpenInVisualStudio()));
        toolbar.Items.Add(MakeButton("بارگذاری مجدد", (_, _) =>
        {
            if (_webView.CoreWebView2 is not null) _webView.Reload();
        }));

        // WinForms drag-and-drop instead of dropping into the page.
        _webView.AllowExternalDrop = false;
        AllowDrop = true;
        DragEnter += OnDragEnter;
        DragDrop += OnDragDrop;
        _webView.DragEnter += OnDragEnter;
        _webView.DragDrop += OnDragDrop;

        Controls.Add(_webView);
        Controls.Add(toolbar);

        SetupTray();
        StartShowPipe();

        _clipboardTimer.Tick += (_, _) => CheckClipboard();
        if (_settings.ClipboardWatch) _clipboardTimer.Start();

        Resize += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized && _settings.MinimizeToTray)
                HideToTray();
        };
        FormClosing += OnFormClosing;

        var project = projectArg ?? _settings.LastProject ?? DefaultProject();
        Load += async (_, _) => await InitAsync(project);
    }

    private static string DefaultProject() =>
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    private async Task InitAsync(string project)
    {
        _server = Ui.Start(project);
        _settings.LastProject = project;

        string? runtimeVersion = null;
        try { runtimeVersion = CoreWebView2Environment.GetAvailableBrowserVersionString(); }
        catch { /* treated as missing below */ }
        if (runtimeVersion is null)
        {
            ShowRuntimeMissing();
            return;
        }

        try
        {
            var userData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ChatAgentBridge", "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userData);
            await _webView.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex) when (ex is WebView2RuntimeNotFoundException
            or InvalidOperationException or FileNotFoundException)
        {
            ShowRuntimeMissing();
            return;
        }

        _webView.CoreWebView2.WebMessageReceived += OnWebMessage;
        // External links (chatbot sites) open in the system browser,
        // never inside the app window.
        _webView.CoreWebView2.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri)
                && uri.Scheme is "http" or "https")
            {
                try
                {
                    Process.Start(new ProcessStartInfo(uri.ToString())
                        { UseShellExecute = true });
                }
                catch { /* no default browser: nothing to do */ }
            }
        };
        _webView.CoreWebView2.Navigate(_server.Url);
    }

    private void ShowRuntimeMissing()
    {
        _webView.Visible = false;
        var panel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(32) };
        var label = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Font = new Font(Font.FontFamily, 12),
            Text = "موتور WebView2 روی این ویندوز نصب نیست.\r\n" +
                   "یک بار نصبش کن (رایگان، از مایکروسافت) و برنامه را دوباره باز کن.\r\n" +
                   "تا آن موقع می‌توانی از نسخهٔ مرورگری استفاده کنی: ChatAgentBridge.bat",
        };
        var link = new LinkLabel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Text = "دانلود WebView2 Runtime از مایکروسافت",
        };
        link.Click += (_, _) => Process.Start(
            new ProcessStartInfo(WebView2DownloadUrl) { UseShellExecute = true });
        panel.Controls.Add(link);
        panel.Controls.Add(label);
        Controls.Add(panel);
        panel.BringToFront();
    }

    // ---- JS bridge -------------------------------------------------------

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.TryGetWebMessageAsString() ?? "{}");
            var type = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
            switch (type)
            {
                case "pickFolder":
                    PickFolder();
                    break;
                case "useClipboard":
                    if (_pendingClipboardReply is not null)
                        _ = SetReply(_pendingClipboardReply);
                    _pendingClipboardReply = null;
                    break;
            }
        }
        catch { /* ignore malformed messages from the page */ }
    }

    private async Task RunJs(string script)
    {
        if (_webView.CoreWebView2 is not null)
            await _webView.CoreWebView2.ExecuteScriptAsync(script);
    }

    private Task SetReply(string text) =>
        RunJs($"window.chatbridgeSetReply && window.chatbridgeSetReply({JsonSerializer.Serialize(text)})");

    private async Task<string?> CurrentProject()
    {
        if (_webView.CoreWebView2 is null) return _settings.LastProject;
        var raw = await _webView.CoreWebView2.ExecuteScriptAsync(
            "document.getElementById('path') ? document.getElementById('path').value : ''");
        try { return JsonSerializer.Deserialize<string>(raw) ?? _settings.LastProject; }
        catch { return _settings.LastProject; }
    }

    // ---- Native actions --------------------------------------------------

    private void PickFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "پوشهٔ پروژه را انتخاب کن",
            UseDescriptionForTitle = true,
            SelectedPath = _settings.LastProject ?? "",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        _settings.LastProject = dialog.SelectedPath;
        _settings.Save();
        _ = RunJs(
            $"window.chatbridgeSetProject && window.chatbridgeSetProject({JsonSerializer.Serialize(dialog.SelectedPath)})");
    }

    private async Task OpenInExplorer()
    {
        var project = await CurrentProject();
        if (project is not null && Directory.Exists(project))
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{project}\"")
                { UseShellExecute = true });
    }

    private async Task OpenInVisualStudio()
    {
        try
        {
            var project = await CurrentProject();
            if (project is null || !Directory.Exists(project)) return;
            var solution = FindSolution(project);
            var devenv = FindDevenv();
            if (devenv is not null)
                Process.Start(new ProcessStartInfo(devenv,
                    solution is null ? $"\"{project}\"" : $"\"{solution}\"")
                    { UseShellExecute = true });
            else if (solution is not null)
                Process.Start(new ProcessStartInfo(solution) { UseShellExecute = true });
            else
                MessageBox.Show(this,
                    "Visual Studio پیدا نشد و فایل Solution هم در پروژه نیست.",
                    "ChatAgentBridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                "بازکردن Visual Studio ناموفق بود: " + ex.Message,
                "ChatAgentBridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>Bounded, failure-tolerant solution search: depth 3,
    /// inaccessible folders and junctions (e.g. Documents\My Music)
    /// are skipped instead of crashing the app.</summary>
    private static string? FindSolution(string project)
    {
        foreach (var pattern in new[] { "*.sln", "*.csproj" })
        {
            var queue = new Queue<(string Dir, int Depth)>();
            queue.Enqueue((project, 0));
            while (queue.Count > 0)
            {
                var (dir, depth) = queue.Dequeue();
                try
                {
                    var hit = Directory.EnumerateFiles(dir, pattern).FirstOrDefault();
                    if (hit is not null) return hit;
                }
                catch { continue; }
                if (depth >= 3) continue;
                try
                {
                    foreach (var sub in Directory.EnumerateDirectories(dir))
                    {
                        var name = Path.GetFileName(sub);
                        if (name is "bin" or "obj" or "node_modules" or ".git") continue;
                        try
                        {
                            if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                                continue;
                        }
                        catch { continue; }
                        queue.Enqueue((sub, depth + 1));
                    }
                }
                catch { /* unreadable folder: skip it */ }
            }
        }
        return null;
    }

    private static string? _devenvCache;
    private static bool _devenvSearched;

    /// <summary>Known Visual Studio install paths first, cached after the
    /// first look. Never walks the whole VS tree on the UI thread.</summary>
    private static string? FindDevenv()
    {
        if (_devenvSearched) return _devenvCache;
        _devenvSearched = true;
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                 })
        {
            if (string.IsNullOrEmpty(root)) continue;
            var vsRoot = Path.Combine(root, "Microsoft Visual Studio");
            foreach (var year in new[] { "2022", "2019", "2017" })
            foreach (var edition in new[]
                     { "Enterprise", "Professional", "Community", "BuildTools" })
            {
                var candidate = Path.Combine(vsRoot, year, edition,
                    "Common7", "IDE", "devenv.exe");
                if (File.Exists(candidate)) return _devenvCache = candidate;
            }
            // Bounded fallback for unexpected layouts: year/edition folders
            // only, two levels, no recursive tree scan.
            try
            {
                if (!Directory.Exists(vsRoot)) continue;
                foreach (var yearDir in Directory.GetDirectories(vsRoot))
                foreach (var editionDir in Directory.GetDirectories(yearDir))
                {
                    var candidate = Path.Combine(editionDir,
                        "Common7", "IDE", "devenv.exe");
                    if (File.Exists(candidate)) return _devenvCache = candidate;
                }
            }
            catch { /* unreadable folder: VS button just falls back */ }
        }
        return _devenvCache = null;
    }

    // ---- Clipboard patch detection ----------------------------------------

    // A real reply has a concrete path; the pack's own template says
    // <<<FILE relative/path/to/File.cs>>> and must not trigger this.
    private static readonly Regex PatchBlock = new(
        @"<<<(FILE|CREATE|FULLFILE)\s+(?!relative/path)[^>\s]+>>>",
        RegexOptions.Compiled);

    private void CheckClipboard()
    {
        string text;
        try
        {
            if (!Clipboard.ContainsText()) return;
            text = Clipboard.GetText();
        }
        catch { return; } // clipboard busy; try again next tick
        if (text.Length == 0 || text.Length > 2 * 1024 * 1024) return;

        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        if (hash == _lastClipboardHash) return;
        _lastClipboardHash = hash;

        if (!PatchBlock.IsMatch(text) || !text.Contains("<<<END>>>")) return;
        _pendingClipboardReply = text;
        _ = RunJs("window.chatbridgeClipboardFound && window.chatbridgeClipboardFound()");
        _tray.ShowBalloonTip(6000, "ChatAgentBridge",
            "پاسخ چت‌بات در کلیپ‌بورد پیدا شد؛ داخل برنامه تأییدش کن.",
            ToolTipIcon.Info);
    }

    // ---- Drag and drop -----------------------------------------------------

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private void OnDragDrop(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetData(DataFormats.FileDrop) is not string[] files) return;
        var file = files.FirstOrDefault(f =>
            f.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            || f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));
        if (file is null) return;
        try { _ = SetReply(File.ReadAllText(file)); }
        catch { /* unreadable file; ignore */ }
    }

    // ---- Tray, single instance, settings -----------------------------------

    private void SetupTray()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("نمایش برنامه", null, (_, _) => ShowWindow());
        var watch = new ToolStripMenuItem("تشخیص پاسخ در کلیپ‌بورد")
        {
            Checked = _settings.ClipboardWatch,
            CheckOnClick = true,
        };
        watch.CheckedChanged += (_, _) =>
        {
            _settings.ClipboardWatch = watch.Checked;
            _settings.Save();
            if (watch.Checked) _clipboardTimer.Start();
            else _clipboardTimer.Stop();
        };
        menu.Items.Add(watch);
        var minimize = new ToolStripMenuItem("کوچک‌شدن به سینی سیستم")
        {
            Checked = _settings.MinimizeToTray,
            CheckOnClick = true,
        };
        minimize.CheckedChanged += (_, _) =>
        {
            _settings.MinimizeToTray = minimize.Checked;
            _settings.Save();
        };
        menu.Items.Add(minimize);
        menu.Items.Add("خروج", null, (_, _) =>
        {
            _reallyExit = true;
            Close();
        });

        _tray.Icon = _appIcon;
        _tray.Text = "ChatAgentBridge";
        _tray.ContextMenuStrip = menu;
        _tray.Visible = true;
        _tray.DoubleClick += (_, _) => ShowWindow();
    }

    private void ShowWindow()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void HideToTray()
    {
        Hide();
        _tray.ShowBalloonTip(3000, "ChatAgentBridge",
            "برنامه کنار ساعت ویندوز ماند؛ برای بازکردن دوبار رویش کلیک کن.",
            ToolTipIcon.Info);
    }

    private void StartShowPipe()
    {
        _ = Task.Run(() =>
        {
            while (true)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(
                        Program.PipeName, PipeDirection.In);
                    pipe.WaitForConnection();
                    using var reader = new StreamReader(pipe);
                    if (reader.ReadLine() == "show" && IsHandleCreated)
                        BeginInvoke(ShowWindow);
                }
                catch { return; } // shutting down
            }
        });
    }

    private void RestoreBounds()
    {
        if (_settings.Width > 400 && _settings.Height > 300)
        {
            Width = _settings.Width;
            Height = _settings.Height;
        }
        if (_settings.X is not null && _settings.Y is not null)
        {
            var bounds = new Rectangle(_settings.X.Value, _settings.Y.Value, Width, Height);
            if (Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(bounds)))
            {
                StartPosition = FormStartPosition.Manual;
                Location = bounds.Location;
            }
        }
    }

    private async void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (!_reallyExit && _settings.MinimizeToTray
            && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        if (WindowState == FormWindowState.Normal)
        {
            _settings.X = Location.X;
            _settings.Y = Location.Y;
            _settings.Width = Width;
            _settings.Height = Height;
        }
        _clipboardTimer.Stop();
        _tray.Visible = false;
        _server?.Dispose();
        try { _settings.LastProject = await CurrentProject() ?? _settings.LastProject; }
        catch { /* page already gone */ }
        _settings.Save();
    }

    private static ToolStripButton MakeButton(string text, EventHandler onClick)
    {
        var button = new ToolStripButton(text);
        button.Click += onClick;
        return button;
    }

    /// <summary>Simple drawn icon: dark navy rounded square, lime bridge mark.</summary>
    private static Icon MakeIcon()
    {
        using var bitmap = new Bitmap(64, 64);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var bg = new SolidBrush(Color.FromArgb(7, 20, 38));
            using var path = new GraphicsPath();
            path.AddRoundedRectangle(new RectangleF(2, 2, 60, 60), new SizeF(14, 14));
            g.FillPath(bg, path);
            using var lime = new Pen(Color.FromArgb(183, 255, 0), 7);
            g.DrawArc(lime, 12, 18, 40, 40, 180, 180);
            using var blue = new SolidBrush(Color.FromArgb(12, 143, 230));
            g.FillEllipse(blue, 10, 36, 10, 10);
            g.FillEllipse(blue, 44, 36, 10, 10);
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }
}

/// <summary>Desktop preferences in %APPDATA%/ChatAgentBridge/desktop.json.</summary>
public sealed class DesktopSettings
{
    public int? X { get; set; }
    public int? Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string? LastProject { get; set; }
    public bool ClipboardWatch { get; set; } = true;
    public bool MinimizeToTray { get; set; }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ChatAgentBridge", "desktop.json");

    public static DesktopSettings Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<DesktopSettings>(File.ReadAllText(FilePath))
                    ?? new DesktopSettings()
                : new DesktopSettings();
        }
        catch { return new DesktopSettings(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* settings are best-effort */ }
    }
}
