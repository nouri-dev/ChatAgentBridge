using System.Text.RegularExpressions;

namespace ChatAgentBridge;

public sealed record Patch(string RelativePath, string? Search, string Replace, bool IsCreate);

public sealed record PlannedChange(
    string RelativePath, string FullPath, string? OriginalContent, string NewContent, bool IsCreate);

/// <summary>Parses chatbot patch blocks, validates the whole plan before
/// writing anything, backs up originals, then applies atomically per file.</summary>
public static class Patcher
{
    private static readonly Regex BlockRegex = new(
        @"<<<(FILE|CREATE)\s+([^>\r\n]+)>>>\s*\n(.*?)\n<<<END>>>",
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
            if (patch.IsCreate)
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
            plan.Add(new PlannedChange(
                patch.RelativePath, full,
                File.Exists(full) ? Util.NormalizeNewlines(File.ReadAllText(full)) : null,
                next, patch.IsCreate));
        }
        return plan;
    }

    public static void PrintPreview(List<PlannedChange> plan)
    {
        foreach (var change in plan)
        {
            Console.WriteLine(change.IsCreate
                ? $"CREATE {change.RelativePath}"
                : $"MODIFY {change.RelativePath}");
            var oldLines = (change.OriginalContent ?? "").Split('\n');
            var newLines = change.NewContent.Split('\n');
            var oldSet = new HashSet<string>(oldLines);
            var newSet = new HashSet<string>(newLines);
            foreach (var line in oldLines.Where(l => !newSet.Contains(l)).Take(40))
                Console.WriteLine($"  - {line}");
            foreach (var line in newLines.Where(l => !oldSet.Contains(l)).Take(40))
                Console.WriteLine($"  + {line}");
            Console.WriteLine();
        }
    }

    /// <summary>Back up originals, then write each file via temp + move.</summary>
    public static string Apply(string root, List<PlannedChange> plan)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var backupDir = Path.Combine(root, ".chatbridge", "backups", stamp);
        Directory.CreateDirectory(backupDir);

        var manifest = new List<string>();
        foreach (var change in plan)
        {
            if (change.OriginalContent is not null)
            {
                var backupFile = Path.Combine(backupDir, change.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(backupFile)!);
                File.WriteAllText(backupFile, change.OriginalContent);
                manifest.Add($"{change.RelativePath}\texisted");
            }
            else
            {
                manifest.Add($"{change.RelativePath}\tcreated");
            }
        }
        File.WriteAllLines(Path.Combine(backupDir, "manifest.txt"), manifest);

        foreach (var change in plan)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(change.FullPath)!);
            var temp = change.FullPath + ".chatbridge.tmp";
            File.WriteAllText(temp, change.NewContent);
            File.Move(temp, change.FullPath, overwrite: true);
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
