using System.Text.RegularExpressions;

namespace ChatAgentBridge;

public sealed record Patch(string RelativePath, string? Search, string Replace, bool IsCreate, bool IsFullFile = false);

public sealed record PlannedChange(
    string RelativePath, string FullPath, string? OriginalContent, string NewContent, bool IsCreate,
    string? OriginalRawContent = null, string Newline = "\n");

/// <summary>Parses chatbot patch blocks, validates the whole plan before
/// writing anything, backs up originals, then applies atomically per file.</summary>
public static class Patcher
{
    private static readonly Regex BlockRegex = new(
        @"<<<(FILE|CREATE|FULLFILE)\s+([^>\r\n]+)>>>\s*\n(.*?)\n<<<END>>>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    public static List<Patch> Parse(string response)
    {
        var text = Util.NormalizeNewlines(response);
        var patches = new List<Patch>();
        foreach (Match m in BlockRegex.Matches(text))
        {
            var kind = m.Groups[1].Value;
            var path = m.Groups[2].Value.Trim().Replace('\\', '/').Trim('`', '"', '\'');
            var body = m.Groups[3].Value;

            if (kind == "CREATE")
            {
                patches.Add(new Patch(path, null, body + "\n", IsCreate: true));
                continue;
            }
            if (kind == "FULLFILE")
            {
                // Whole-file replacement: the fallback when patch blocks
                // keep failing. Same safety checks as any other block.
                patches.Add(new Patch(path, null, body + "\n",
                    IsCreate: false, IsFullFile: true));
                continue;
            }

            var searchMarker = "<<<SEARCH>>>";
            var replaceMarker = "<<<REPLACE>>>";
            var s = body.IndexOf(searchMarker, StringComparison.Ordinal);
            var r = body.IndexOf(replaceMarker, StringComparison.Ordinal);
            if (s < 0 || r < 0 || r < s)
                throw new BridgeException(
                    $"Patch for {path} is missing <<<SEARCH>>> / <<<REPLACE>>> markers.");

            var search = body[(s + searchMarker.Length)..r].Trim('\n');
            var replace = body[(r + replaceMarker.Length)..].Trim('\n');
            if (search.Length == 0)
                throw new BridgeException($"Patch for {path} has an empty SEARCH block.");
            patches.Add(new Patch(path, search, replace, IsCreate: false));
        }
        return patches;
    }

    /// <summary>Validate every patch against current disk state. Throws on the
    /// first problem; in that case nothing has been written.</summary>
    public static List<PlannedChange> Plan(string root, List<Patch> patches)
    {
        var plan = new List<PlannedChange>();
        var working = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var patch in patches)
        {
            if (Scanner.IsSecretPath(patch.RelativePath))
                throw new BridgeException($"Refusing to patch a secret-looking file: {patch.RelativePath}");
            if (Scanner.ContainsSecret(patch.Replace))
                throw new BridgeException(
                    $"Patch for {patch.RelativePath} contains a secret-looking value. Refusing.");

            var full = Util.ResolveInside(root, patch.RelativePath);
            if (!working.TryGetValue(patch.RelativePath, out var current))
            {
                current = File.Exists(full)
                    ? Util.NormalizeNewlines(File.ReadAllText(full))
                    : null;
            }

            string next;
            if (patch.IsFullFile)
            {
                next = patch.Replace;
            }
            else if (patch.IsCreate)
            {
                if (current is not null)
                    throw new BridgeException($"CREATE target already exists: {patch.RelativePath}");
                next = patch.Replace;
            }
            else
            {
                if (current is null)
                    throw new BridgeException($"File to patch does not exist: {patch.RelativePath}");
                var occurrences = CountOccurrences(current, patch.Search!);
                if (occurrences == 0)
                    throw new BridgeException(
                        $"SEARCH text not found in {patch.RelativePath}. " +
                        "The file may have changed since the pack was made; re-pack and ask again.");
                if (occurrences > 1)
                    throw new BridgeException(
                        $"SEARCH text appears {occurrences} times in {patch.RelativePath}; " +
                        "ask the chatbot for more surrounding lines so it is unique.");
                next = current.Replace(patch.Search!, patch.Replace);
            }

            working[patch.RelativePath] = next;
            plan.RemoveAll(p => string.Equals(p.RelativePath, patch.RelativePath,
                StringComparison.OrdinalIgnoreCase));
            var raw = File.Exists(full) ? File.ReadAllText(full) : null;
            plan.Add(new PlannedChange(
                patch.RelativePath, full,
                raw is null ? null : Util.NormalizeNewlines(raw),
                next, patch.IsCreate || (patch.IsFullFile && raw is null), raw,
                raw is not null && raw.Contains("\r\n") ? "\r\n" : "\n"));
        }
        return plan;
    }

    /// <summary>Exact line diff (common prefix/suffix trimmed, then LCS on the
    /// changed middle). Duplicate lines are preserved, unlike a set diff.</summary>
    public static List<(char Kind, string Line)> DiffLines(string? oldText, string newText)
    {
        var oldLines = (oldText ?? "").Split('\n');
        var newLines = newText.Split('\n');
        var start = 0;
        while (start < oldLines.Length && start < newLines.Length
               && oldLines[start] == newLines[start]) start++;
        var oldEnd = oldLines.Length - 1;
        var newEnd = newLines.Length - 1;
        while (oldEnd >= start && newEnd >= start && oldLines[oldEnd] == newLines[newEnd])
        {
            oldEnd--; newEnd--;
        }
        var a = oldLines[start..(oldEnd + 1)];
        var b = newLines[start..(newEnd + 1)];
        var result = new List<(char, string)>();
        if ((long)a.Length * b.Length > 2_000_000)
        {
            // Very large changed block: exact block replace, duplicates kept.
            result.AddRange(a.Select(l => ('-', l)));
            result.AddRange(b.Select(l => ('+', l)));
            return result;
        }
        var dp = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
            for (var j = b.Length - 1; j >= 0; j--)
                dp[i, j] = a[i] == b[j]
                    ? dp[i + 1, j + 1] + 1
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);
        int x = 0, y = 0;
        while (x < a.Length && y < b.Length)
        {
            if (a[x] == b[y]) { x++; y++; }
            else if (dp[x + 1, y] >= dp[x, y + 1]) result.Add(('-', a[x++]));
            else result.Add(('+', b[y++]));
        }
        while (x < a.Length) result.Add(('-', a[x++]));
        while (y < b.Length) result.Add(('+', b[y++]));
        return result;
    }

    public static void PrintPreview(List<PlannedChange> plan)
    {
        foreach (var change in plan)
        {
            Console.WriteLine(change.IsCreate
                ? $"CREATE {change.RelativePath}"
                : $"MODIFY {change.RelativePath}");
            var diff = DiffLines(change.OriginalContent, change.NewContent);
            foreach (var (kind, line) in diff.Take(200))
                Console.WriteLine($"  {kind} {line}");
            if (diff.Count > 200)
                Console.WriteLine($"  ... and {diff.Count - 200} more changed lines");
            Console.WriteLine();
        }
    }

    /// <summary>Back up originals, then write each file via temp + move.
    /// If any write fails, already-written files are rolled back.</summary>
    public static string Apply(string root, List<PlannedChange> plan)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        var backupDir = Path.Combine(root, ".chatbridge", "backups", stamp);
        for (var n = 2; Directory.Exists(backupDir); n++)
            backupDir = Path.Combine(root, ".chatbridge", "backups", $"{stamp}-{n}");
        Directory.CreateDirectory(backupDir);

        var manifest = new List<string>();
        foreach (var change in plan)
        {
            if (change.OriginalContent is not null)
            {
                var backupFile = Path.Combine(backupDir, change.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(backupFile)!);
                File.WriteAllText(backupFile, change.OriginalRawContent ?? change.OriginalContent);
                manifest.Add($"{change.RelativePath}\texisted");
            }
            else
            {
                manifest.Add($"{change.RelativePath}\tcreated");
            }
        }
        File.WriteAllLines(Path.Combine(backupDir, "manifest.txt"), manifest);

        var written = new List<PlannedChange>();
        try
        {
            foreach (var change in plan)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(change.FullPath)!);
                var temp = change.FullPath + ".chatbridge.tmp";
                var content = change.Newline == "\r\n"
                    ? change.NewContent.Replace("\n", "\r\n")
                    : change.NewContent;
                File.WriteAllText(temp, content);
                File.Move(temp, change.FullPath, overwrite: true);
                written.Add(change);
            }
        }
        catch (Exception ex)
        {
            foreach (var change in written)
            {
                try
                {
                    if (change.OriginalRawContent is null && change.OriginalContent is null)
                        File.Delete(change.FullPath);
                    else
                        File.WriteAllText(change.FullPath,
                            change.OriginalRawContent ?? change.OriginalContent);
                }
                catch { /* best effort; backup remains for manual restore */ }
            }
            foreach (var change in plan)
            {
                try { File.Delete(change.FullPath + ".chatbridge.tmp"); } catch { }
            }
            throw new BridgeException(
                $"Apply failed ({ex.Message}). {written.Count} written file(s) were rolled back; " +
                $"backup kept at {backupDir}.");
        }
        return backupDir;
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
}
