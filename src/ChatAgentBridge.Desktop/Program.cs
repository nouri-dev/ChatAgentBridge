using System.IO.Pipes;

namespace ChatAgentBridge.Desktop;

/// <summary>
/// ChatAgentBridge desktop shell (v0.7): the same local Persian UI as the
/// CLI `ui` command, hosted in a real Windows window via WebView2, plus
/// native folder picking, clipboard patch detection, drag-and-drop,
/// single instance and a system tray icon. The core server still binds to
/// 127.0.0.1 only and nothing is sent anywhere.
/// </summary>
internal static class Program
{
    private const string MutexName = "ChatAgentBridge.Desktop.SingleInstance";
    internal const string PipeName = "ChatAgentBridge.Desktop.Show";

    [STAThread]
    private static void Main(string[] args)
    {
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out var isFirst);
        if (!isFirst)
        {
            // Another copy is running: ask it to show itself, then exit.
            try
            {
                using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                pipe.Connect(700);
                using var writer = new StreamWriter(pipe);
                writer.WriteLine("show");
            }
            catch { /* first instance may be closing; nothing else to do */ }
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(args.FirstOrDefault()));
    }
}
