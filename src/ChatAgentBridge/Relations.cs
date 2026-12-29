using System.Text.RegularExpressions;

namespace ChatAgentBridge;

public sealed record RelatedFile(string Path, string Reason, int Score, int Tokens);

/// <summary>Guidance mode: given the files the user ticked, suggest the
/// files they depend on (and that depend on them), with a plain reason
/// for each, so context packs stop missing the other half of a feature.</summary>
public static class Relations
{
    public static List<RelatedFile> Suggest(string root, BridgeConfig config,
        IReadOnlyCollection<string> selectedPaths, int max = 12)
    {
        var files = Scanner.Scan(root, config);
        var byPath = files.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
        var selected = selectedPaths.Where(byPath.ContainsKey)
            .Select(p => byPath[p]).ToList();
        if (selected.Count == 0) return [];

        var contents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Content(ProjectFile f) =>
            contents.TryGetValue(f.RelativePath, out var c) ? c
                : contents[f.RelativePath] = Scanner.ReadText(f);

        var scores = new Dictionary<string, (int Score, List<string> Reasons)>(
            StringComparer.OrdinalIgnoreCase);
        void Add(ProjectFile f, int score, string reason)
        {
            if (selectedPaths.Contains(f.RelativePath, StringComparer.OrdinalIgnoreCase)) return;
            var cur = scores.GetValueOrDefault(f.RelativePath);
            cur.Score += score;
            cur.Reasons ??= [];
            if (!cur.Reasons.Contains(reason)) cur.Reasons.Add(reason);
            scores[f.RelativePath] = cur;
        }

        foreach (var sel in selected)
        {
            var selContent = Content(sel);
            var selTypes = Scanner.DeclaredTypes(selContent).ToHashSet();
            var selName = Path.GetFileNameWithoutExtension(sel.RelativePath);

            foreach (var f in files)
            {
                if (f.RelativePath == sel.RelativePath) continue;
                // Generated packs mention every type; never suggest them.
                var fileName = Path.GetFileName(f.RelativePath);
                if (fileName.EndsWith("-pack.md", StringComparison.OrdinalIgnoreCase) ||
                    fileName is "context-pack.md" or "CONTINUE_PROJECT.md" or
                    "checkpoint-pack.md" or "error-pack.md") continue;
                var name = Path.GetFileNameWithoutExtension(f.RelativePath);
                var content = Content(f);

                // Types declared here are used by the selected file.
                foreach (var t in Scanner.DeclaredTypes(content))
                    if (Regex.IsMatch(selContent, $@"\b{Regex.Escape(t)}\b"))
                        Add(f, 50, $"نوع {t} که فایل انتخابی استفاده می‌کند اینجاست");

                // This file uses types declared in the selected file.
                foreach (var t in selTypes)
                    if (Regex.IsMatch(content, $@"\b{Regex.Escape(t)}\b"))
                        Add(f, 40, $"از {t} فایل انتخابی استفاده می‌کند");

                // Razor view <-> controller pairing by name.
                if (sel.Extension == ".cshtml" &&
                    name.Equals(selName + "Controller", StringComparison.OrdinalIgnoreCase))
                    Add(f, 60, "کنترلر همین View است");
                if (selName.EndsWith("Controller") &&
                    f.Extension == ".cshtml" &&
                    f.RelativePath.Contains(selName[..^10], StringComparison.OrdinalIgnoreCase))
                    Add(f, 45, "Viewهای همین کنترلرند");

                // Interface <-> implementation, test <-> subject.
                if (name.Equals("I" + selName, StringComparison.OrdinalIgnoreCase) ||
                    selName.Equals("I" + name, StringComparison.OrdinalIgnoreCase))
                    Add(f, 55, "رابط/پیاده‌سازی جفت این فایل است");
                if (name.Equals(selName + "Tests", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(selName + "Test", StringComparison.OrdinalIgnoreCase))
                    Add(f, 45, "تست همین فایل است");

                // Same stem, different extension (Page.cshtml + Page.cshtml.cs,
                // component.js + component.css).
                if (name.Equals(selName, StringComparison.OrdinalIgnoreCase) &&
                    f.Extension != sel.Extension)
                    Add(f, 35, "هم‌نام فایل انتخابی است");

                // Referenced assets: css/js named inside the selected file.
                if ((f.Extension is ".css" or ".js") &&
                    selContent.Contains(Path.GetFileName(f.RelativePath),
                        StringComparison.OrdinalIgnoreCase))
                    Add(f, 30, "در فایل انتخابی صدا زده شده است");

                // DI registration / EF wiring mentioning selected types.
                if (name is "Program" or "Startup" &&
                    selTypes.Any(t => content.Contains(t)))
                    Add(f, 35, "ثبت سرویس این فایل در Program.cs است");
                if (content.Contains("DbSet<") &&
                    selTypes.Any(t => content.Contains($"DbSet<{t}>")))
                    Add(f, 50, "DbContext همین موجودیت است");
                if (content.Contains("IEntityTypeConfiguration<") &&
                    selTypes.Any(t => content.Contains($"IEntityTypeConfiguration<{t}>")))
                    Add(f, 50, "پیکربندی EF همین موجودیت است");
            }
        }

        // Code files outrank docs/packs that merely mention a type name.
        int Weight(string path) => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".cs" or ".cshtml" or ".razor" => 30,
            ".js" or ".ts" or ".css" => 15,
            ".md" or ".txt" => -100,
            _ => 0,
        };
        return scores
            .OrderByDescending(kv => kv.Value.Score + Weight(kv.Key))
            .Take(max)
            .Select(kv => new RelatedFile(kv.Key,
                string.Join("؛ ", kv.Value.Reasons.Take(2)), kv.Value.Score,
                Util.EstimateTokens(Content(byPath[kv.Key]))))
            .ToList();
    }
}
