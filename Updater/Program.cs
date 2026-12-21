// StarTelemetryUpdater.exe: replaces Star Telemetry's files with a new version. Started by Star Telemetry.
using System;
using System.IO;
using System.Threading;
using System.Windows;

namespace StarTelemetryUpdater
{
    /// <summary>
    /// Command line: --install (folder of Star Telemetry) --version (x.y.z) --simhub (folder of SimHub). The download is
    /// expected next to this program. Opened by hand, without these, it explains itself and changes nothing.
    /// </summary>
    public static class Program
    {
        [STAThread] // WPF windows need a single-threaded apartment.
        public static void Main(string[] args)
        {
            using (var single = new Mutex(false, @"Local\StarTelemetryUpdater"))
            {
                try { if (!single.WaitOne(0, false)) return; } // One updater at a time: the first is still open.
                catch (AbandonedMutexException) { }            // The last one was ended by force: carry on.
                string Arg(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
                var target = Arg("--install");
                var installer = target != null && Version.TryParse(Arg("--version"), out var version)
                    ? new Installer(AppDomain.CurrentDomain.BaseDirectory, target, version) : null;
                new Application().Run(new UpdaterWindow(installer, installer == null ? null : Version.Parse(Arg("--version")), target, Path.Combine(Arg("--simhub") ?? "", "SimHubWPF.exe")));
                single.ReleaseMutex();
            }
        }
    }
}
