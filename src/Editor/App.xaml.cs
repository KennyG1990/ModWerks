using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;

namespace VsLive.Editor
{
    public partial class App : Application
    {
        static Mutex single;

        /// <summary>
        /// One editor per API port. A second editor could not take the editor API port and said nothing, so agents
        /// talked to the editor without the game while the game ran in the other. The second one now
        /// brings the open editor forward and exits.
        /// </summary>
        protected override void OnStartup(StartupEventArgs e)
        {
            int port = int.TryParse(Environment.GetEnvironmentVariable("VSLIVE_API_PORT"), out var envPort) && envPort is > 0 and <= 65534 ? envPort : 47800;
            var args = e.Args;
            for (int i = 0; i + 1 < args.Length; i++)
                if (args[i] == "--api-port" && int.TryParse(args[i + 1], out var p) && p is > 0 and <= 65534) port = p;
            single = new Mutex(true, $"Local\\vs-live-editor-{port}", out bool first);
            if (!first)
            {
                var me = Environment.ProcessId;
                var myPath = Environment.ProcessPath;
                var candidates = Process.GetProcessesByName("VsLive.Editor");
                try
                {
                    var other = candidates.FirstOrDefault(x =>
                    {
                        if (x.Id == me || x.MainWindowHandle == IntPtr.Zero) return false;
                        try
                        {
                            return !string.IsNullOrEmpty(myPath) &&
                                   string.Equals(x.MainModule?.FileName, myPath, StringComparison.OrdinalIgnoreCase);
                        }
                        catch { return false; }
                    }) ?? candidates.FirstOrDefault(x => x.Id != me && x.MainWindowHandle != IntPtr.Zero);
                    if (other != null && !args.Contains("--play") && !args.Contains("--headless") &&
                        Environment.GetEnvironmentVariable("VSLIVE_HEADLESS") != "1")
                    {
                        ShowWindow(other.MainWindowHandle, 9 /* SW_RESTORE */);
                        SetForegroundWindow(other.MainWindowHandle);
                    }
                    Console.Error.WriteLine($"ModWerks is already open for API port {port} (process {other?.Id.ToString() ?? "?"}); use that editor.");
                }
                finally
                {
                    foreach (var p in candidates) p.Dispose();
                }
                Environment.Exit(3);
            }
            base.OnStartup(e);
        }

        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    }
}
