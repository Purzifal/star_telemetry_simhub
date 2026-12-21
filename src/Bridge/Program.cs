// Start-up: decides between running quietly for SimHub and showing the settings window.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace StarTelemetrySimHub
{
    /// <summary>
    /// Started by SimHub (no window) or by the user (a window with the passphrase and status).
    /// Only one copy sends to SimHub; a second copy opened by the user only edits the settings.
    /// </summary>
    /// <remarks>
    /// Command line: --headless runs without a window even when not started by SimHub; --test-game PATH uses that exe
    /// instead of looking for the running game (for testing); --check-updates makes the automatic update check, if the
    /// player turned it on and it is due.
    /// </remarks>
    public static class Program
    {
        /// <summary>The log file. Holds status changes and errors, never the passphrase.</summary>
        public static string LogPath => Path.Combine(BridgeSettings.Folder, "bridge.log");

        [STAThread] // WPF windows need a single-threaded apartment.
        public static int Main(string[] args)
        {
            // SimHub's install folder, where SimHub.Plugins.dll and its other libraries are loaded from.
            var simHubFolder = FindSimHub();
            if (simHubFolder == null)
            {
                MessageBox.Show("SimHub could not be found. Install SimHub 9.11.5 or later, then start this again.", "Star Telemetry", MessageBoxButton.OK, MessageBoxImage.Warning);
                return 1;
            }
            // SimHub's own code writes the definition, so load it from SimHub's folder. Those libraries are not shipped
            // with this program, so the definition always matches the SimHub that is installed.
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                var path = Path.Combine(simHubFolder, new AssemblyName(e.Name).Name + ".dll");
                return File.Exists(path) ? Assembly.LoadFrom(path) : null;
            };

            if (args.Contains(CheckUpdates)) { ShowUpdate(simHubFolder); return 0; }
            Updates.CleanUp(); // A download that is installed by now.

            var testGame = Arg(args, "--test-game");
            using (var simhub = SimHubParent())
            // A named lock shared by every copy for this Windows user: whoever holds it is the copy that sends.
            using (var single = new Mutex(false, @"Local\StarTelemetrySimHubBridge"))
            {
                var sender = Take(single); // False if another copy has it.
                try
                {
                    if (simhub != null || args.Contains("--headless")) return sender ? RunHeadless(testGame, simhub) : 0; // Already running.
                    // Opened by the user: the window. If another copy is already sending, the window only edits settings.
                    var app = new Application();
                    return app.Run(new MainWindow(sender ? new Bridge(ExePath, testGame) : null, simHubFolder));
                }
                finally { if (sender) single.ReleaseMutex(); }
            }
        }

        // Runs without a window until SimHub ends this process, or SimHub itself closes.
        private static int RunHeadless(string testGame, Process simhub)
        {
            // The update check runs as a separate program, so the bridge itself never goes online and SimHub can
            // restart it, or close, without closing the message or the updater.
            if (simhub != null && UpdateSettings.Load().Due) Detached.Start(ExePath, CheckUpdates);
            using (var bridge = new Bridge(ExePath, testGame))
            using (var watcher = WatchSettings(bridge))
            {
                bridge.Log += WriteLog;
                bridge.Start();
                // SimHub ends this process when it no longer needs it. If SimHub closes without doing so, stop as well.
                if (simhub != null) simhub.WaitForExit();
                else Thread.Sleep(Timeout.Infinite);
            }
            return 0;
        }

        // Takes a lock without waiting. If the copy that had it was ended by force, as SimHub does, the lock is free too:
        // Windows only reports that when something else, such as an open settings window, kept the lock in existence.
        private static bool Take(Mutex mutex)
        {
            try { return mutex.WaitOne(0, false); }
            catch (AbandonedMutexException) { return true; }
        }

        private const string CheckUpdates = "--check-updates";
        private static string ExePath => Assembly.GetExecutingAssembly().Location;

        // The automatic check: asks GitHub once, and shows the message only if there is a new version that was not skipped.
        [MethodImpl(MethodImplOptions.NoInlining)] // Uses a library from SimHub's folder.
        private static void ShowUpdate(string simHubFolder)
        {
            using (var single = new Mutex(false, @"Local\StarTelemetryUpdateCheck"))
            {
                if (!Take(single)) return; // The message is still open from last time.
                try
                {
                    if (!UpdateSettings.Load().Due) return;
                    UpdateSettings.Change(s => s.LastCheck = DateTime.UtcNow); // Before asking, so a failure is not repeated all day.
                    var updates = new Updates();
                    var release = Task.Run(() => updates.FindNewer()).GetAwaiter().GetResult();
                    WriteLog("Update check: " + (release == null ? "no newer version." : $"version {release.Version} is out."));
                    if (release == null || release.Version.ToString() == UpdateSettings.Load().Skipped) return;
                    // Not activated: the message opens without taking the keyboard away from a game.
                    new Application().Run(new UpdateWindow(release, updates, Path.GetDirectoryName(ExePath), simHubFolder) { ShowActivated = false });
                }
                // No internet, or an answer that makes no sense: try again another day.
                catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException || e is Newtonsoft.Json.JsonException || e is IOException || e is UnauthorizedAccessException) { WriteLog("Update check: " + e.Message); }
                finally { single.ReleaseMutex(); }
            }
        }

        /// <summary>Tells the bridge when the settings file changes, for example from the window of a second copy.</summary>
        /// <remarks>The caller owns the returned watcher and must dispose it.</remarks>
        public static FileSystemWatcher WatchSettings(Bridge bridge)
        {
            Directory.CreateDirectory(BridgeSettings.Folder);
            var w = new FileSystemWatcher(BridgeSettings.Folder, Path.GetFileName(BridgeSettings.FilePath)) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
            w.Changed += (s, e) => bridge.SettingsChanged();
            w.Created += (s, e) => bridge.SettingsChanged();
            w.EnableRaisingEvents = true;
            return w;
        }

        private static readonly object LogLock = new object(); // Lines can come from several threads.

        /// <summary>Adds a time-stamped line to the log. Starts the log again once it passes 1 MB.</summary>
        public static void WriteLog(string line)
        {
            lock (LogLock)
                try
                {
                    Directory.CreateDirectory(BridgeSettings.Folder);
                    var info = new FileInfo(LogPath);
                    if (info.Exists && info.Length > 1 << 20) File.Delete(LogPath); // Keep it small.
                    File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { } // A log line is not worth stopping for.
        }

        // The value after a command-line option, or null.
        private static string Arg(string[] args, string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        // SIMHUB_INSTALL_PATH if set (SimHub's own installer sets it), otherwise the default install folder.
        private static string FindSimHub()
        {
            var candidates = new[] { Environment.GetEnvironmentVariable("SIMHUB_INSTALL_PATH"), @"C:\Program Files (x86)\SimHub\" };
            return candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c) && File.Exists(Path.Combine(c, "SimHub.Plugins.dll")));
        }

        /// <summary>SimHub, if it started this program; otherwise null. The caller disposes it.</summary>
        // .NET Framework has no "parent process" property, so ask Windows (WMI) for it.
        private static Process SimHubParent()
        {
            try
            {
                using (var self = Process.GetCurrentProcess())
                using (var search = new ManagementObjectSearcher($"SELECT ParentProcessId FROM Win32_Process WHERE ProcessId = {self.Id}"))
                using (var found = search.Get())
                    foreach (ManagementObject o in found)
                        using (o)
                        {
                            var parent = Process.GetProcessById(Convert.ToInt32(o["ParentProcessId"]));
                            if (parent.ProcessName.StartsWith("SimHub", StringComparison.OrdinalIgnoreCase)) return parent;
                            parent.Dispose(); // Started by something else, for example Explorer.
                        }
            }
            // WMI not available, or the parent has already closed: treat it as not started by SimHub.
            catch (Exception e) when (e is ManagementException || e is ArgumentException || e is InvalidOperationException || e is System.ComponentModel.Win32Exception) { }
            return null;
        }
    }
}
