using System.Text.Json;

namespace ChatAgentBridge;

/// <summary>
/// Append-only activity events for companion tools (LifePet): one JSON
/// object per line in &lt;project&gt;/.chatbridge/events.jsonl.
/// Format (matched by LifePet's BridgeEventReader):
/// {"type":"session-start|patch|build|test",
///  "status":"started|applied|success|failed",
///  "timestamp":"ISO-8601","project":"folder name"}
/// No secrets, no task text, no file contents — event type, status,
/// timestamp and project name only. Writing must never break the bridge
/// flow: every failure is swallowed.
/// </summary>
public static class BridgeEvents
{
    public static string EventsPath(string root) =>
        Path.Combine(root, ".chatbridge", "events.jsonl");

    public static void SessionStarted(string root) =>
        Append(root, "session-start", "started");

    public static void PatchApplied(string root) =>
        Append(root, "patch", "applied");

    public static void BuildResult(string root, bool success) =>
        Append(root, "build", success ? "success" : "failed");

    public static void TestResult(string root, bool success) =>
        Append(root, "test", success ? "success" : "failed");

    public static void Append(string root, string type, string status)
    {
        try
        {
            lock (ChatBridgeLock.Gate)
            {
                var dir = Path.Combine(root, ".chatbridge");
                Directory.CreateDirectory(dir);
                var project = Path.GetFileName(Path.GetFullPath(root).TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                var line = JsonSerializer.Serialize(new
                {
                    type,
                    status,
                    timestamp = DateTimeOffset.Now.ToString("o"),
                    project,
                });
                File.AppendAllText(EventsPath(root), line + "\n");
            }
        }
        catch
        {
            // Events are a companion signal only; never fail the real work.
        }
    }
}
