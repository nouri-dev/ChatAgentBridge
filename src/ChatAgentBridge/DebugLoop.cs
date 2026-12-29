using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ChatAgentBridge;

/// <summary>One structured build/test error parsed out of raw tool output.</summary>
public sealed record BuildError(string Code, string File, int Line, int Column, string Message)
{
    /// <summary>Identity for comparison across attempts. The line number
    /// is deliberately NOT part of it: an edit above the error shifts the
    /// line and must not turn one error into "fixed + new" noise. Numbers
    /// inside the message are normalized for the same reason.</summary>
    public string Key =>
        $"{Code}|{File.ToLowerInvariant()}|{NormalizeMessage(Message)}";

    private static string NormalizeMessage(string message) =>
        Regex.Replace(message.Trim().ToLowerInvariant(), @"\d+", "#")
            .Replace("  ", " ");

    public override string ToString() =>
        $"{Code}  {File}{(Line > 0 ? $":{Line}" : "")}{(Column > 0 ? $":{Column}" : "")}  {Message}";
}

/// <summary>Parses MSBuild / tsc / generic file:line / Python traceback
/// output into a deduplicated structured error list, so the chatbot gets
/// "3 errors, these files" instead of 2000 lines of log.</summary>
public static class ErrorParser
{
    // C:\path\File.cs(45,13): error CS1061: message [project.csproj]
    // src/app.ts(12,5): error TS2304: message
    private static readonly Regex MsBuild = new(
        @"^\s*(?<file>.+?)\((?<line>\d+)(?:,(?<col>\d+))?\):\s*error\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<msg>.+?)\s*$",
        RegexOptions.Compiled);

    // src/app.ts:12:5 - error TS2304: message   |   app.py:10: ValueError: x
    private static readonly Regex Generic = new(
        @"^\s*(?<file>[\w./\\-]+\.(?:cs|cshtml|ts|tsx|js|jsx|py|java|go|rs|php|css|scss|html)):(?<line>\d+)(?::(?<col>\d+))?\s*[-:]\s*(?:error\s+(?<code>[A-Za-z]+\d+)\s*:\s*)?(?<msg>.+?)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    //   File "app.py", line 10, in main
    private static readonly Regex PythonFrame = new(
        @"^\s*File\s+""(?<file>[^""]+)"",\s*line\s+(?<line>\d+)",
        RegexOptions.Compiled);

    private static readonly Regex PythonException = new(
        @"^(?<code>[A-Za-z_][\w.]*(?:Error|Exception|Warning|Interrupt|Exit))\s*:\s*(?<msg>.+)$",
        RegexOptions.Compiled);

    public static List<BuildError> Parse(string log)
    {
        var errors = new List<BuildError>();
        var seen = new HashSet<string>();
        void Add(BuildError error)
        {
            if (seen.Add(error.Key)) errors.Add(error);
        }

        string? pyFile = null;
        var pyLine = 0;
        foreach (var raw in Util.NormalizeNewlines(log ?? "").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) continue;

            var frame = PythonFrame.Match(line);
            if (frame.Success)
            {
                // Keep only the deepest frame; it is where it actually broke.
                pyFile = CleanPath(frame.Groups["file"].Value);
                pyLine = int.Parse(frame.Groups["line"].Value);
                continue;
            }
            var exception = PythonException.Match(line.Trim());
            if (exception.Success && pyFile is not null)
            {
                Add(new BuildError(exception.Groups["code"].Value, pyFile, pyLine, 0,
                    exception.Groups["msg"].Value.Trim()));
                pyFile = null;
                continue;
            }

            var ms = MsBuild.Match(line);
            if (ms.Success)
            {
                var msg = Regex.Replace(ms.Groups["msg"].Value, @"\s*\[[^\]]+\]\s*$", "");
                Add(new BuildError(ms.Groups["code"].Value,
                    CleanPath(ms.Groups["file"].Value),
                    int.Parse(ms.Groups["line"].Value),
                    ms.Groups["col"].Success ? int.Parse(ms.Groups["col"].Value) : 0,
                    msg.Trim()));
                continue;
            }

            var generic = Generic.Match(line);
            if (generic.Success
                && !generic.Groups["msg"].Value.StartsWith("warning",
                    StringComparison.OrdinalIgnoreCase))
            {
                Add(new BuildError(
                    generic.Groups["code"].Success ? generic.Groups["code"].Value : "ERROR",
                    CleanPath(generic.Groups["file"].Value),
                    int.Parse(generic.Groups["line"].Value),
                    generic.Groups["col"].Success ? int.Parse(generic.Groups["col"].Value) : 0,
                    generic.Groups["msg"].Value.Trim()));
            }
        }
        return errors;
    }

    private static string CleanPath(string path) =>
        path.Trim().Trim('"').Replace('\\', '/').TrimStart('.', '/');
}

/// <summary>What changed between the previous failure and this one.</summary>
public sealed record ErrorComparison(
    List<BuildError> New, List<BuildError> Fixed,
    List<BuildError> StillPresent, List<BuildError> Regressed)
{
    public string SummaryFa() =>
        $"خطاهای تازه: {New.Count}، رفع‌شده: {Fixed.Count}، " +
        $"هنوز باقی: {StillPresent.Count}، برگشته (قبلاً رفع شده بود): {Regressed.Count}";

    public string Detail()
    {
        var sb = new StringBuilder();
        void Section(string title, List<BuildError> list)
        {
            if (list.Count == 0) return;
            sb.AppendLine($"### {title} ({list.Count})");
            foreach (var e in list.Take(30)) sb.AppendLine($"- {e}");
        }
        Section("New errors", New);
        Section("Still present (previous fix did not remove them)", StillPresent);
        Section("Regressed (were fixed before, came back)", Regressed);
        Section("Fixed since last attempt", Fixed);
        return sb.ToString().TrimEnd();
    }
}

/// <summary>Persists the last error set in .chatbridge/last-errors.json so
/// each new failure can be compared with the previous one. Errors that
/// were fixed and later return are reported as regressed. The loop itself
/// is never automatic: every fix still needs the user's approval.</summary>
public static class ErrorTracker
{
    private sealed class State
    {
        public string Updated { get; set; } = "";
        public string Hash { get; set; } = "";
        public List<BuildError> Current { get; set; } = [];
        public List<BuildError> FixedHistory { get; set; } = [];
    }

    public static string StatePath(string root) =>
        Path.Combine(root, ".chatbridge", "last-errors.json");

    private static State Load(string root)
    {
        try
        {
            if (!File.Exists(StatePath(root))) return new State();
            return JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath(root)),
                       new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                   ?? new State();
        }
        catch (Exception ex) when (ex is IOException or JsonException
                                        or UnauthorizedAccessException)
        {
            return new State(); // a broken state file must never block apply
        }
    }

    private static void Save(string root, State state)
    {
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ".chatbridge"));
            state.Updated = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            state.Hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                string.Join("\n", state.Current.Select(e => e.Key).OrderBy(k => k)))))
                .ToLowerInvariant();
            File.WriteAllText(StatePath(root),
                JsonSerializer.Serialize(state, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder
                        .UnsafeRelaxedJsonEscaping,
                }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tracking is a convenience; never fail the real command.
        }
    }

    /// <summary>Compare a fresh failure with the stored one, then store it.</summary>
    public static ErrorComparison RecordFailure(string root, List<BuildError> current)
    {
        lock (ChatBridgeLock.Gate)
        {
        var state = Load(root);
        var comparison = Compare(state.Current, state.FixedHistory, current);
        var fixedHistory = state.FixedHistory
            .Concat(comparison.Fixed)
            .GroupBy(e => e.Key).Select(g => g.First())
            .Where(e => current.All(c => c.Key != e.Key))
            .TakeLast(200).ToList();
        Save(root, new State { Current = current, FixedHistory = fixedHistory });
        return comparison;
        }
    }

    /// <summary>Build/test passed: everything outstanding counts as fixed.</summary>
    public static void RecordSuccess(string root)
    {
        lock (ChatBridgeLock.Gate)
        {
        var state = Load(root);
        if (state.Current.Count == 0) return;
        var fixedHistory = state.FixedHistory.Concat(state.Current)
            .GroupBy(e => e.Key).Select(g => g.First()).TakeLast(200).ToList();
        Save(root, new State { Current = [], FixedHistory = fixedHistory });
        }
    }

    public static List<BuildError> LastErrors(string root) => Load(root).Current;

    public static ErrorComparison Compare(
        List<BuildError> previous, List<BuildError> fixedHistory, List<BuildError> current)
    {
        var prevKeys = previous.Select(e => e.Key).ToHashSet();
        var fixedKeys = fixedHistory.Select(e => e.Key).ToHashSet();
        var currentKeys = current.Select(e => e.Key).ToHashSet();
        return new ErrorComparison(
            New: current.Where(e => !prevKeys.Contains(e.Key)
                                    && !fixedKeys.Contains(e.Key)).ToList(),
            Fixed: previous.Where(e => !currentKeys.Contains(e.Key)).ToList(),
            StillPresent: current.Where(e => prevKeys.Contains(e.Key)).ToList(),
            Regressed: current.Where(e => !prevKeys.Contains(e.Key)
                                          && fixedKeys.Contains(e.Key)).ToList());
    }
}
