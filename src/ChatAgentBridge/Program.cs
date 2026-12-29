using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ChatAgentBridge;

/// <summary>
/// ChatAgentBridge: a local, human-in-the-loop bridge between a web chatbot
/// (cheap subscription, no API key) and a multi-file project on disk.
///
///   chatbot  --(context pack)-->  you paste it in the chat
///   chatbot  --(patch blocks)-->  you save the reply, bridge previews,
///                                 you approve, bridge applies + backs up
///                                 + optionally builds/tests.
///
/// Nothing is sent anywhere by this tool. It never talks to the network.
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return 0;
        }

        try
        {
            var rest = args.Skip(1).ToArray();
            return args[0].ToLowerInvariant() switch
            {
                "init" => Commands.Init(rest),
                "scan" => Commands.Scan(rest),
                "pack" => Commands.Pack(rest),
                "apply" => Commands.Apply(rest),
                "continue" => Commands.Continue(rest),
                "checkpoint" => Commands.CheckpointCommand(rest),
                "map" => Commands.MapCommand(rest),
                "git-status" => Commands.GitStatusCommand(rest),
                "restore" => Commands.Restore(rest),
                "ui" => Ui.Run(rest),
                "selftest" => SelfTest.Run(),
                _ => Unknown(args[0]),
            };
        }
        catch (BridgeException ex)
        {
            Console.Error.WriteLine($"ERROR: {ex.Message}");
            return 1;
        }
    }

    private static int Unknown(string cmd)
    {
        Console.Error.WriteLine($"Unknown command: {cmd}");
        PrintHelp();
        return 1;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            ChatAgentBridge 0.9 - work agent-style with a cheap web chatbot

            Usage:
              chatbridge init    [projectPath]
              chatbridge scan    [projectPath] [--top 20]
              chatbridge pack    [projectPath] --task "what to do"
                                 [--mode feature|bugfix|review|refactor|learn]
                                 [--profile generic|chatgpt|gemini|claude|deepseek]
                                 [--format patch|fullfile|explain]
                                 [--error "error text"] [--split 12000]
                                 [--files a.cs,b.cshtml] [--include "Controllers/*.cs"]
                                 [--budget 30000] [--map-tokens 4000]
                                 [--out context-pack.md]
              chatbridge apply   [projectPath] --response reply.md
                                 [--dry-run] [--yes] [--task "what this was"]
                                 [--mode feature] [--task-dir <dossier-id>]
                                 [--build "dotnet build"] [--test "dotnet test"]
                                 [--force-warnings]
              chatbridge continue [projectPath] [--out CONTINUE_PROJECT.md]
              chatbridge checkpoint [projectPath] [--out checkpoint.md]
              chatbridge map      [projectPath] [--out .chatbridge/codebase-map.md]
              chatbridge git-status [projectPath]
              chatbridge restore [projectPath] [--backup 20261229-113000]
              chatbridge ui      [projectPath] [--port 5317]
              chatbridge selftest

            Flow:
              1. init once per project, fill .chatbridge/PROJECT_CONTEXT.md
              2. pack  -> paste context-pack.md into ChatGPT/Claude/Gemini web chat
              3. save the chatbot reply to reply.md
              4. apply -> preview diff, approve, backup, apply, build/test
            """);
    }
}

public sealed class BridgeException(string message) : Exception(message);

/// <summary>Simple --key value / --flag argument reader.</summary>
public sealed class Args
{
    private readonly Dictionary<string, string?> _options = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Positional { get; } = [];

    public Args(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                var key = args[i][2..];
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    _options[key] = args[++i];
                else
                    _options[key] = null;
            }
            else
            {
                Positional.Add(args[i]);
            }
        }
    }

    public string? Get(string key) => _options.TryGetValue(key, out var v) ? v : null;
    public bool Has(string key) => _options.ContainsKey(key);
    public int GetInt(string key, int fallback) =>
        int.TryParse(Get(key), out var v) ? v : fallback;
    public string ProjectPath => Positional.Count > 0 ? Positional[0] : ".";
}

public sealed class BridgeConfig
{
    public int Budget { get; set; } = 30000;
    public int MapTokens { get; set; } = 4000;
    public string? Profile { get; set; }
    public string? Build { get; set; }
    public string? Test { get; set; }
    /// <summary>Hard limit for one build/test command (seconds). A hung
    /// command is killed instead of locking the tool forever.</summary>
    public int TimeoutSeconds { get; set; } = 600;
    public List<string> Ignore { get; set; } = [];

    public static BridgeConfig Load(string root)
    {
        var path = Path.Combine(root, ".chatbridge", "config.json");
        if (!File.Exists(path)) return new BridgeConfig();
        try
        {
            return JsonSerializer.Deserialize<BridgeConfig>(
                File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? new BridgeConfig();
        }
        catch (JsonException ex)
        {
            throw new BridgeException($".chatbridge/config.json is not valid JSON: {ex.Message}");
        }
    }

    /// <summary>Remember the last chatbot profile used for this project.
    /// Only writes when .chatbridge already exists (init ran); other
    /// settings are preserved.</summary>
    public static void SaveProfile(string root, string profileId)
    {
        lock (ChatBridgeLock.Gate)
        {
        var dir = Path.Combine(root, ".chatbridge");
        if (!Directory.Exists(dir)) return;
        try
        {
            var config = Load(root);
            if (string.Equals(config.Profile, profileId, StringComparison.OrdinalIgnoreCase))
                return;
            config.Profile = profileId;
            File.WriteAllText(Path.Combine(dir, "config.json"),
                JsonSerializer.Serialize(config, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    DefaultIgnoreCondition =
                        System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
                }) + "\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                        or BridgeException)
        {
            // Remembering the profile must never break the pack.
        }
        }
    }
}

public static class Util
{
    /// <summary>Rough token estimate: ~4 chars/token for code/English,
    /// non-ASCII (e.g. Persian) costs more, counted as ~1.5 chars/token.</summary>
    public static int EstimateTokens(string text)
    {
        var ascii = 0;
        var other = 0;
        foreach (var c in text)
        {
            if (c < 128) ascii++;
            else other++;
        }
        return (int)Math.Ceiling(ascii / 4.0 + other / 1.5);
    }

    public static string NormalizeNewlines(string text) =>
        text.Replace("\r\n", "\n").Replace("\r", "\n");

    public static string Relative(string root, string fullPath) =>
        Path.GetRelativePath(root, fullPath).Replace('\\', '/');

    /// <summary>Resolve a project-relative path and refuse anything that
    /// escapes the project root (path traversal from a chatbot reply).</summary>
    public static string ResolveInside(string root, string relativePath)
    {
        if (Path.IsPathRooted(relativePath))
            throw new BridgeException($"Absolute paths are not allowed: {relativePath}");
        var fullRoot = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
        if (!full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(full, fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new BridgeException($"Path escapes the project: {relativePath}");
        // Refuse symlinks/junctions below the root: a lexical path inside the
        // project can still point outside it through a link.
        var current = fullRoot;
        foreach (var segment in Path.GetRelativePath(fullRoot, full)
                     .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (segment is "." or "") continue;
            current = Path.Combine(current, segment);
            if ((File.Exists(current) || Directory.Exists(current))
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new BridgeException(
                    $"Path goes through a link (symlink/junction), refusing: {relativePath}");
        }
        return full;
    }

    /// <summary>Minimal glob: * = any chars except /, ** = any chars, ? = one char.</summary>
    public static bool GlobMatch(string pattern, string path)
    {
        var regex = "^" + Regex.Escape(pattern.Replace('\\', '/'))
            .Replace(@"\*\*", "§")
            .Replace(@"\*", "[^/]*")
            .Replace(@"\?", "[^/]")
            .Replace("§", ".*") + "$";
        return Regex.IsMatch(path, regex, RegexOptions.IgnoreCase);
    }

    public static int RunShell(string command, string workingDirectory) =>
        RunShellCapture(command, workingDirectory, out _);

    /// <summary>Exit code returned when a command is killed for exceeding
    /// its timeout (distinct from any normal build/test failure).</summary>
    public const int TimeoutExitCode = -124;

    /// <summary>Run a shell command, capturing output (and echoing it live
    /// unless <paramref name="echo"/> is false). The command is killed —
    /// whole process tree — after <paramref name="timeoutSeconds"/> so a
    /// hung build/test can never lock the CLI or the UI forever.</summary>
    public static int RunShellCapture(
        string command, string workingDirectory, out string output,
        int timeoutSeconds = 600, bool echo = true)
    {
        if (echo) Console.WriteLine($"> {command}");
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
        var limitMs = timeoutSeconds <= 0 ? 600_000
            : Math.Min(timeoutSeconds, 86_400) * 1000;
        var timedOut = !process.WaitForExit(limitMs);
        if (timedOut)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            process.WaitForExit(5000);
        }
        // Streams close when the (killed) process tree exits; never block
        // forever on a grandchild still holding the pipe.
        string SafeResult(Task<string> task)
        {
            try { return task.Wait(5000) ? task.Result : ""; }
            catch { return ""; }
        }
        var outText = SafeResult(stdout);
        var errText = SafeResult(stderr);
        if (echo)
        {
            Console.Write(outText);
            Console.Error.Write(errText);
        }
        output = outText + errText;
        if (timedOut)
        {
            var message =
                $"دستور بعد از {timeoutSeconds} ثانیه متوقف شد (Timeout) و کشته شد: {command}";
            if (echo) Console.Error.WriteLine(message);
            output += "\n" + message + "\n";
            return TimeoutExitCode;
        }
        return process.ExitCode;
    }
}
