using System.Text;
using System.Text.RegularExpressions;

namespace ChatAgentBridge;

public sealed record StitchResult(string Reply, List<string> Notes, string HolePack);

/// <summary>Mechanical hole stitching: when a chatbot returns a FULLFILE
/// with "... existing code ..." placeholders, fill each hole from the
/// current file on disk between unique anchor lines. Never invents code;
/// when anchors are ambiguous it builds a small targeted hole pack that
/// asks the chatbot for only the missing region.</summary>
public static class Stitcher
{
    private static readonly Regex Placeholder = new(
        @"^\s*(//|#|/\*|<!--)?\s*(\.\.\.|…)[^\n]*(existing|unchanged|keep|rest|بقیه)?[^\n]*(\*/|-->)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool IsPlaceholder(string line) =>
        Placeholder.IsMatch(line) &&
        (line.Contains("...") || line.Contains('…'));

    public static StitchResult Stitch(string root, string response)
    {
        var notes = new List<string>();
        var holePack = new StringBuilder();
        var patches = Patcher.Parse(response);
        var output = new StringBuilder();

        foreach (var patch in patches)
        {
            if (!patch.IsFullFile ||
                !patch.Replace.Split('\n').Any(IsPlaceholder))
            {
                output.Append(Serialize(patch));
                continue;
            }
            var full = Util.ResolveInside(root, patch.RelativePath);
            if (!File.Exists(full))
            {
                notes.Add($"{patch.RelativePath}: فایل روی دیسک نیست؛ دوخت ممکن نیست.");
                output.Append(Serialize(patch));
                continue;
            }
            var disk = Util.NormalizeNewlines(File.ReadAllText(full))
                .Split('\n');
            var body = patch.Replace.TrimEnd('\n').Split('\n').ToList();
            var stitched = new List<string>();
            var ok = true;
            for (var i = 0; i < body.Count; i++)
            {
                if (!IsPlaceholder(body[i]))
                {
                    stitched.Add(body[i]);
                    continue;
                }
                var before = stitched.LastOrDefault(l => l.Trim().Length > 3);
                var after = body.Skip(i + 1)
                    .FirstOrDefault(l => !IsPlaceholder(l) && l.Trim().Length > 3);
                var from = before is null ? -1 :
                    UniqueIndex(disk, before.Trim());
                var to = after is null ? disk.Length :
                    UniqueIndex(disk, after.Trim());
                if (from < 0 || to < 0 || to <= from + 1 && after is not null)
                {
                    ok = false;
                    notes.Add($"{patch.RelativePath}: لنگر جای خالی یکتا نیست؛ بستهٔ تکمیلی ساخته شد.");
                    holePack.AppendLine($"# فقط همین جای خالی را کامل کن: {patch.RelativePath}");
                    holePack.AppendLine("خط قبل از جای خالی:");
                    holePack.AppendLine(before ?? "(شروع فایل)");
                    holePack.AppendLine("خط بعد از جای خالی:");
                    holePack.AppendLine(after ?? "(پایان فایل)");
                    holePack.AppendLine("فقط کد بین این دو خط را با قالب Patch بفرست؛ بقیهٔ فایل را تکرار نکن.");
                    stitched.Add(body[i]);
                    continue;
                }
                var filled = disk.Skip(from + 1).Take(to - from - 1);
                stitched.AddRange(filled);
                notes.Add($"{patch.RelativePath}: جای خالی با {to - from - 1} خط از فایل فعلی دوخته شد (AUTO-FILLED).");
            }
            output.Append(Serialize(patch with
            {
                Replace = string.Join("\n", stitched) + "\n",
            }));
            if (ok)
                notes.Add($"{patch.RelativePath}: دوخت کامل شد؛ در پیش‌نمایش خط‌های AUTO-FILLED را بررسی کن.");
        }
        return new StitchResult(output.ToString(), notes, holePack.ToString());
    }

    private static int UniqueIndex(string[] lines, string trimmed)
    {
        var hits = lines.Select((l, i) => (l, i))
            .Where(x => x.l.Trim() == trimmed).Select(x => x.i).ToList();
        return hits.Count == 1 ? hits[0] : -1;
    }

    private static string Serialize(Patch p)
    {
        var sb = new StringBuilder();
        if (p.IsCreate)
            sb.AppendLine($"<<<CREATE {p.RelativePath}>>>");
        else if (p.IsFullFile)
            sb.AppendLine($"<<<FULLFILE {p.RelativePath}>>>");
        else
        {
            sb.AppendLine($"<<<FILE {p.RelativePath}>>>");
            sb.AppendLine("<<<SEARCH>>>");
            sb.AppendLine(p.Search);
            sb.AppendLine("<<<REPLACE>>>");
        }
        sb.Append(p.Replace.EndsWith('\n') ? p.Replace : p.Replace + "\n");
        sb.AppendLine("<<<END>>>");
        return sb.ToString();
    }
}
