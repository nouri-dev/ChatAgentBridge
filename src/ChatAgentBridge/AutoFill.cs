using System.Text;
using System.Text.RegularExpressions;

namespace ChatAgentBridge;

public sealed record AutoFillResult(string Patch, List<string> Notes);

/// <summary>Chatbots often answer in prose: "add these 4 lines here" with a
/// code block, instead of the patch protocol. This converts such replies
/// into real patches by anchoring the new lines to the existing lines the
/// chatbot quoted around them. Anything it cannot anchor is reported,
/// never guessed.</summary>
public static class AutoFill
{
    public static AutoFillResult Convert(string root, BridgeConfig config, string response)
    {
        var files = Scanner.Scan(root, config);
        var notes = new List<string>();
        var patch = new StringBuilder();
        var blocks = Regex.Matches(response,
            @"```[a-zA-Z0-9#+-]*\r?\n(.*?)```", RegexOptions.Singleline);
        if (blocks.Count == 0)
        {
            notes.Add("بلوک کدی در پاسخ پیدا نشد؛ از چت‌بات بخواه کد را داخل بلوک ``` بگذارد.");
            return new AutoFillResult("", notes);
        }

        foreach (Match block in blocks)
        {
            var code = Util.NormalizeNewlines(block.Groups[1].Value).TrimEnd('\n');
            var before = response[..block.Index];
            var context = before.Length > 600 ? before[^600..] : before;
            var target = FindTargetFile(files, context, code);
            if (target is null)
            {
                notes.Add("برای یک بلوک کد، فایل مقصد مشخص نشد؛ اسم فایل را در متن پاسخ بنویس.");
                continue;
            }
            var fileLines = Scanner.ReadText(target).Split('\n');
            var codeLines = code.Split('\n');

            if (ContainsRun(fileLines, codeLines))
            {
                notes.Add($"{target.RelativePath}: این کد از قبل در فایل هست؛ رد شد.");
                continue;
            }

            if (Scanner.IsSecretPath(target.RelativePath) ||
                Scanner.ContainsSecret(code))
            {
                notes.Add($"{target.RelativePath}: فایل یا کد حساس است؛ تبدیل خودکار انجام نشد.");
                continue;
            }
            // Safe insert: both ends of the block must be unique lines in
            // the file and every existing line between them must appear in
            // the block in order, so nothing is duplicated or lost.
            var safeSearch = SafeInsertSearch(fileLines, codeLines);
            if (safeSearch is not null)
            {
                var search = safeSearch;
                var replace = code;
                patch.AppendLine($"<<<FILE {target.RelativePath}>>>");
                patch.AppendLine("<<<SEARCH>>>");
                patch.AppendLine(search);
                patch.AppendLine("<<<REPLACE>>>");
                patch.AppendLine(replace);
                patch.AppendLine("<<<END>>>");
                notes.Add($"{target.RelativePath}: کد جدید بین دو لنگر یکتا پیدا و بدون تکرار یا حذف به Patch تبدیل شد.");
                continue;
            }

            // No quoted context: try an anchor line named in the prose
            // (quoted with backticks) that exists exactly once.
            var anchor = Regex.Matches(context, @"`([^`\n]{4,120})`")
                .Select(m => m.Groups[1].Value.Trim())
                .FirstOrDefault(a => fileLines.Count(l => l.Trim() == a) == 1);
            if (anchor is not null)
            {
                var line = fileLines.First(l => l.Trim() == anchor);
                patch.AppendLine($"<<<FILE {target.RelativePath}>>>");
                patch.AppendLine("<<<SEARCH>>>");
                patch.AppendLine(line);
                patch.AppendLine("<<<REPLACE>>>");
                patch.AppendLine(line);
                patch.AppendLine(code);
                patch.AppendLine("<<<END>>>");
                notes.Add($"{target.RelativePath}: کد جدید بعد از خط اشاره‌شده اضافه می‌شود.");
                continue;
            }

            notes.Add($"{target.RelativePath}: جای دقیق کد پیدا نشد؛ از چت‌بات بخواه چند خط قبل و بعدش را هم بیاورد یا با قالب Patch جواب بدهد.");
        }
        return new AutoFillResult(patch.ToString(), notes);
    }

    private static ProjectFile? FindTargetFile(
        List<ProjectFile> files, string context, string code)
    {
        // Explicit path/name mention in the prose wins.
        var mentioned = files
            .Where(f => context.Contains(f.RelativePath, StringComparison.OrdinalIgnoreCase)
                || context.Contains(Path.GetFileName(f.RelativePath),
                    StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.RelativePath.Length)
            .FirstOrDefault();
        if (mentioned is not null) return mentioned;
        // Otherwise: the file sharing the most lines with the block.
        var codeLines = code.Split('\n').Select(l => l.Trim())
            .Where(l => l.Length > 3).ToHashSet();
        return files
            .Select(f => (File: f, Hits: Scanner.ReadText(f).Split('\n')
                .Count(l => codeLines.Contains(l.Trim()))))
            .Where(x => x.Hits >= 2)
            .OrderByDescending(x => x.Hits)
            .Select(x => x.File)
            .FirstOrDefault();
    }

    private static bool ContainsRun(string[] file, string[] code)
    {
        for (var i = 0; i + code.Length <= file.Length; i++)
            if (file.Skip(i).Take(code.Length).SequenceEqual(code)) return true;
        return false;
    }

    private static string? SafeInsertSearch(string[] file, string[] code)
    {
        if (code.Length < 2) return null;
        var f = file.Select(l => l.Trim()).ToList();
        var c = code.Select(l => l.Trim()).ToList();
        bool Meaningful(string s) => s.Length > 3 &&
            s is not ("{" or "}" or "return;" or "break;" or "else");
        if (!Meaningful(c[0]) || !Meaningful(c[^1])) return null;
        if (f.Count(l => l == c[0]) != 1 || f.Count(l => l == c[^1]) != 1)
            return null;
        int from = f.IndexOf(c[0]), to = f.IndexOf(c[^1]);
        if (to <= from) return null;
        for (int i = from, j = 0; i <= to; i++, j++)
        {
            while (j < c.Count && c[j] != f[i]) j++;
            if (j == c.Count) return null;
        }
        return string.Join("\n", file[from..(to + 1)]);
    }

    private static (int RunStart, int RunLength, int FileStart) LongestExistingRun(
        string[] file, string[] code)
    {
        var best = (0, 0, 0);
        for (var c = 0; c < code.Length; c++)
        for (var f = 0; f < file.Length; f++)
        {
            if (file[f].Trim() != code[c].Trim() || code[c].Trim().Length == 0) continue;
            var len = 0;
            while (c + len < code.Length && f + len < file.Length &&
                   file[f + len].Trim() == code[c + len].Trim()) len++;
            if (len > best.Item2) best = (c, len, f);
        }
        return best;
    }
}
