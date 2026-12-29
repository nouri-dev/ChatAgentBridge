namespace ChatAgentBridge;

/// <summary>Chatbot profiles: sensible free-tier defaults (pack budget and
/// split-message size) plus format-emphasis lines appended to the pack.
/// A profile never claims to bypass a chatbot's limits; it only shapes the
/// request so the free tier is spent on code, not on re-asking.</summary>
public static class ChatbotProfiles
{
    public sealed record Profile(
        string Id, string Name, string Url, int Budget, int SplitChars,
        string Instructions);

    public static readonly List<Profile> All =
    [
        new("generic", "عمومی", "", 30000, 12000, """
            Chatbot profile: generic. Keep the reply in exactly the block
            format described below; do not add code outside the blocks.
            """),
        new("chatgpt", "ChatGPT", "https://chatgpt.com", 30000, 12000, """
            Chatbot profile: ChatGPT. Reply with the patch blocks only, then
            a summary of at most three lines. If the change is large, prefer
            several small blocks over one huge block so nothing is cut off.
            """),
        new("gemini", "Gemini", "https://gemini.google.com", 40000, 16000, """
            Chatbot profile: Gemini. The context pack may arrive in numbered
            parts; wait for the part that asks for the answer. Reply with the
            patch blocks only, then a summary of at most three lines. Do not
            repeat the pack back.
            """),
        new("claude", "Claude", "https://claude.ai", 30000, 12000, """
            Chatbot profile: Claude. This may be a multi-file change: keep
            one block per change, keep SEARCH text exact and unique, and
            check cross-file consistency (names, signatures, routes) before
            answering. Summary after the blocks: at most three lines.
            """),
        new("deepseek", "DeepSeek", "https://chat.deepseek.com", 20000, 8000, """
            Chatbot profile: DeepSeek. Stay focused on exactly this task and
            nothing else. Reply with the patch blocks only, in small steps,
            then a summary of at most three lines. No long reasoning in the
            final answer.
            """),
    ];

    public static Profile Get(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return All[0];
        return All.FirstOrDefault(p =>
                   string.Equals(p.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
               ?? throw new BridgeException(
                   $"Unknown --profile '{id}'. Use one of: {string.Join(", ", All.Select(p => p.Id))}");
    }
}

/// <summary>How the chatbot should deliver the change: small patches, whole
/// files (fallback when patches keep failing), or explanation only.</summary>
public static class OutputFormats
{
    public sealed record Format(string Id, string Persian, string Instructions);

    public static readonly List<Format> All =
    [
        new("patch", "Patch (فقط تغییرات)", """
            Output format: patch blocks (<<<FILE ...>>> / <<<SEARCH>>> /
            <<<REPLACE>>> / <<<END>>>, <<<CREATE ...>>> for new files), as
            described below. Only the changed parts, nothing else.
            """),
        new("fullfile", "فایل کامل", """
            Output format: FULL FILE. For every file you change or create,
            reply with one block containing the COMPLETE final content of
            that file, from the first line to the last:

            <<<FULLFILE relative/path/to/File.cs>>>
            complete file content, every line
            <<<END>>>

            Never write placeholders such as "...", "rest unchanged" or
            "بقیه کد بدون تغییر". If a file is long, still send it whole;
            an incomplete file will be rejected and asked for again.
            """),
        new("explain", "فقط توضیح", """
            Output format: explanation only. Do NOT send patch blocks or
            code changes. Explain what should change, in which files, and
            why, so the user can decide before any code is written.
            """),
    ];

    public static Format Get(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return All[0];
        return All.FirstOrDefault(f =>
                   string.Equals(f.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
               ?? throw new BridgeException(
                   $"Unknown --format '{id}'. Use one of: {string.Join(", ", All.Select(f => f.Id))}");
    }
}

/// <summary>Non-blocking quality check of the task text before a pack is
/// built: vague tasks waste a free-tier message on a vague answer.</summary>
public static class PromptRepair
{
    private static readonly string[] AcceptanceHints =
    [
        "باید", "نباید", "معیار", "تست", "موفق", "نتیجه", "وقتی", "اگر",
        "must", "should", "acceptance", "test", "when", "so that",
    ];

    // Unrelated work verbs: several in one task usually means the task
    // should be split into smaller requests.
    private static readonly string[] WorkVerbs =
    [
        "اضافه", "حذف", "تغییر", "اصلاح", "بازسازی", "بهینه", "طراحی",
        "add", "remove", "delete", "refactor", "redesign", "optimize", "fix",
    ];

    public static List<string> Check(string? task)
    {
        var suggestions = new List<string>();
        var text = (task ?? "").Trim();
        if (text.Length == 0)
        {
            suggestions.Add("متن کار خالی است؛ دقیق بنویس چه چیزی باید ساخته یا اصلاح شود.");
            return suggestions;
        }
        if (text.Length < 25)
            suggestions.Add(
                "کار خیلی کوتاه نوشته شده؛ بگو کجا، برای چه کسی و با چه نتیجه‌ای " +
                "(مثلاً: «در صفحهٔ مقاله‌ها، دکمهٔ تأیید نظر برای مدیر اضافه شود»).");
        var lower = text.ToLowerInvariant();
        if (!AcceptanceHints.Any(h => lower.Contains(h)))
            suggestions.Add(
                "معیار پذیرش ندارد؛ یک جمله اضافه کن که معلوم شود کار کی درست انجام شده " +
                "(مثلاً: «نظر تأییدنشده در سایت دیده نشود و تست‌ها پاس شوند»).");
        var verbs = WorkVerbs.Count(v => lower.Contains(v));
        if (verbs >= 3)
            suggestions.Add(
                "چند کار متفاوت در یک درخواست است؛ برای چت‌بات رایگان بهتر است " +
                "هر بار یک کار کوچک بخواهی تا پاسخ کامل و قابل اعمال بگیری.");
        return suggestions;
    }
}
