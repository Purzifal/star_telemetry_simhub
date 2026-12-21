using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using StarTelemetrySimHub;
using StarTelemetryUpdater;

/// <summary>
/// Tests the updater against a stand-in for GitHub on this PC, with its own key and folders. Goes nowhere near the
/// internet or the installed copy. Argument: output folder.
/// </summary>
public static class UpdateTest
{
    private static int _failed;
    private static readonly Dictionary<string, byte[]> Web = new Dictionary<string, byte[]>(); // What the stand-in serves.
    private static readonly List<string> Asked = new List<string>();                          // What it was asked, with every header.

    [STAThread]
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            var path = Path.Combine(Environment.GetEnvironmentVariable("SIMHUB_INSTALL_PATH") ?? @"C:\Program Files (x86)\SimHub\", new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        };
        if (args[0] == "--start") // Started by InJob: starts one program each way, then waits to be ended.
        {
            Process.Start(new ProcessStartInfo(args[1], "normal") { UseShellExecute = true });
            Detached.Start(args[1], "detached");
            Thread.Sleep(Timeout.Infinite);
        }
        if (args[0] == "normal" || args[0] == "detached") { Thread.Sleep(20000); return 0; } // Ends by itself if the test does not.
        Run(args[0]);
        Console.WriteLine(_failed == 0 ? "ALL PASSED" : _failed + " FAILED");
        return _failed;
    }

    private static void Check(string what, bool ok, object got = null)
    {
        if (!ok) _failed++;
        Console.WriteLine((ok ? "pass  " : "FAIL  ") + what + (ok || got == null ? "" : "  got: " + got));
    }

    // The exception something throws, or null.
    private static Exception Catch(Action a) { try { a(); return null; } catch (Exception e) { return e; } }

    private static byte[] Zip(params (string Name, string Text)[] files)
    {
        var m = new MemoryStream();
        using (var z = new ZipArchive(m, ZipArchiveMode.Create, true))
            foreach (var (name, text) in files) using (var w = new StreamWriter(z.CreateEntry(name).Open())) w.Write(text);
        return m.ToArray();
    }

    private static byte[] Sums(byte[] zip, string name)
    {
        using (var sha = SHA256.Create()) return Encoding.ASCII.GetBytes(BitConverter.ToString(sha.ComputeHash(zip)).Replace("-", "").ToLowerInvariant() + "  " + name + "\n");
    }

    private static byte[] Sign(RSA key, byte[] data) => Encoding.ASCII.GetBytes(Convert.ToBase64String(key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) + "\n");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(string output)
    {
        output = Path.Combine(output, "update-data");
        if (Directory.Exists(output)) Directory.Delete(output, true);
        Directory.CreateDirectory(output);
        Environment.SetEnvironmentVariable("STAR_TELEMETRY_DATA", output);
        var download = Path.Combine(output, "update");

        const string site = "http://localhost:29451/";
        var listener = new HttpListener();
        listener.Prefixes.Add(site);
        listener.Start();
        new Thread(() =>
        {
            try
            {
                while (true)
                {
                    var c = listener.GetContext();
                    lock (Asked) Asked.Add(c.Request.Url.AbsolutePath + " " + c.Request.Headers + " " + c.Request.HasEntityBody);
                    byte[] body;
                    lock (Web) if (!Web.TryGetValue(c.Request.Url.AbsolutePath, out body)) c.Response.StatusCode = 404;
                    if (body != null) c.Response.OutputStream.Write(body, 0, body.Length);
                    c.Response.Close();
                }
            }
            catch (HttpListenerException) { }
            catch (ObjectDisposedException) { }
        }) { IsBackground = true }.Start();

        using (var key = new RSACng(2048))
        using (var wrongKey = new RSACng(2048))
        {
            var pub = key.ToXmlString(false);
            var updates = new Updates(site, site, pub);
            var now = Updates.Current;
            Version Up(int n) => new Version(now.Major, now.Minor, now.Build + n);
            var next = Up(1);
            Release Find() => updates.FindNewer().GetAwaiter().GetResult();
            void Latest(string tag, string notes = "Notes") { lock (Web) Web["/releases/latest"] = Encoding.UTF8.GetBytes(new Newtonsoft.Json.Linq.JObject { ["tag_name"] = tag, ["body"] = notes, ["html_url"] = "https://evil.example/" }.ToString()); }
            void Publish(Version v, byte[] zip, RSA signer, byte[] served = null)
            {
                var name = $"StarTelemetry-{v}.zip";
                var sums = Sums(zip, name);
                lock (Web) { Web[$"/releases/download/v{v}/{name}"] = served ?? zip; Web[$"/releases/download/v{v}/SHA256SUMS"] = sums; Web[$"/releases/download/v{v}/SHA256SUMS.sig"] = Sign(signer, sums); }
            }
            Exception Get(Version v) => Catch(() => updates.Download(new Release { Version = v }, null, CancellationToken.None).GetAwaiter().GetResult());

            // The choices.
            var s = UpdateSettings.Load();
            Check("new player: automatic checks are off", !s.Automatic && !s.Due && s.Skipped == "");
            UpdateSettings.Change(u => u.Automatic = true);
            Check("turned on: due at once", UpdateSettings.Load().Due);
            UpdateSettings.Change(u => u.LastCheck = DateTime.UtcNow);
            Check("checked today: not due again", !UpdateSettings.Load().Due && UpdateSettings.Load().Automatic);
            UpdateSettings.Change(u => u.LastCheck = DateTime.UtcNow.AddHours(-25));
            Check("a day later: due", UpdateSettings.Load().Due);
            UpdateSettings.Change(u => { u.Skipped = next.ToString(); u.Automatic = false; });
            Check("turned off: never due; skipped version remembered", !UpdateSettings.Load().Due && UpdateSettings.Load().Skipped == next.ToString());

            // Finding a release.
            Check("nothing published: no update", Find() == null);
            Latest("v" + now); Check("same version: no update", Find() == null);
            Latest("v0.0.1"); Check("older version: no update", Find() == null);
            Latest("nightly-9.9.9"); Check("tag that is not a version: no update", Find() == null);
            Latest("v" + next, "### Highlights\r\n- **Bold** and `code`\r\n");
            var found = Find();
            Check("newer version found", found?.Version == next, found?.Version);
            Check("notes shown without formatting marks", found?.Notes == "Highlights\n- Bold and code", found?.Notes);
            Check("link always leads to this project", found?.Page == site + "releases/tag/v" + next, found?.Page);
            lock (Asked) Check("GitHub is told the program's name and nothing else", Asked.All(a => a.Contains("User-Agent: StarTelemetry") && a.EndsWith("False") && !a.Contains(Environment.UserName) && !a.Contains(Environment.MachineName)), Asked.Last());
            Check("no answer: an error, not a crash", Catch(() => new Updates("http://localhost:29459/", site, pub).FindNewer().GetAwaiter().GetResult()) is HttpRequestException);

            // Downloading.
            var good = Zip(("StarTelemetry/StarTelemetry.exe", "new exe"), ("StarTelemetry/StarTelemetryUpdater.exe", "new updater"), ("StarTelemetry/icon.jpg", "new icon"), ("StarTelemetry/Extra.dll", "new file"));
            Publish(next, good, key);
            Check("good release downloaded", Get(next) == null && updates.IsDownloaded(found) && File.ReadAllText(Path.Combine(download, "StarTelemetryUpdater.exe")) == "new updater");
            int requests; lock (Asked) requests = Asked.Count;
            Check("already downloaded: not downloaded again", Get(next) == null && Asked.Count == requests);
            Updates.CleanUp();
            Check("waiting download kept", Directory.Exists(download));

            var damaged = (byte[])good.Clone(); damaged[40] ^= 1;
            Publish(Up(2), good, key, damaged);
            Check("damaged zip refused", Get(Up(2))?.Message == "The download is damaged." && !updates.IsDownloaded(new Release { Version = Up(2) }), Get(Up(2)));
            Publish(Up(3), good, wrongKey);
            Check("signed by someone else: refused", Get(Up(3))?.Message.Contains("not signed") == true, Get(Up(3)));
            // An old, properly signed release offered under a new number.
            lock (Web) foreach (var f in new[] { "SHA256SUMS", "SHA256SUMS.sig" }) Web[$"/releases/download/v{Up(4)}/{f}"] = Web[$"/releases/download/v{next}/{f}"];
            lock (Web) Web[$"/releases/download/v{Up(4)}/StarTelemetry-{Up(4)}.zip"] = good;
            Check("old release under a new number: refused", Get(Up(4)) is InvalidDataException, Get(Up(4)));
            Check("release without the files (like 0.1.0): said plainly", Get(Up(5))?.Message.Contains("no files the updater can use") == true, Get(Up(5)));
            Publish(Up(6), Zip(("StarTelemetry/StarTelemetry.exe", "x"), ("StarTelemetry/../../evil.exe", "x")), key);
            Check("file outside the folder: refused", Get(Up(6)) is InvalidDataException, Get(Up(6)));

            // Installing.
            string Installed(string name)
            {
                var folder = Path.Combine(output, name);
                Directory.CreateDirectory(folder);
                foreach (var f in new[] { "StarTelemetry.exe", "StarTelemetryUpdater.exe", "icon.jpg", "mine.txt" }) File.WriteAllText(Path.Combine(folder, f), "old " + f);
                return folder;
            }
            string Content(string folder) => string.Join("|", Directory.GetFiles(folder).OrderBy(f => f, StringComparer.Ordinal).Select(f => Path.GetFileName(f) + "=" + File.ReadAllText(f)));
            Get(next);
            var target = Installed("installed");
            Installer For(string t) => new Installer(download, t, next, pub);
            Check("installs", Catch(For(target).Install) == null);
            Check("every file replaced, new one added, the player's own file kept, nothing left behind",
                Content(target) == "Extra.dll=new file|StarTelemetry.exe=new exe|StarTelemetryUpdater.exe=new updater|icon.jpg=new icon|mine.txt=old mine.txt", Content(target));

            target = Installed("locked");
            var before = Content(target);
            using (new FileStream(Path.Combine(target, "icon.jpg"), FileMode.Open, FileAccess.Read, FileShare.Read)) // In use: cannot be renamed.
                Check("a file in use: fails", Catch(For(target).Install) is IOException);
            Check("a file in use: every old file put back", Content(target) == before, Content(target));

            Check("not a Star Telemetry folder: refused", Catch(For(output).Install) is InvalidDataException);
            var zipPath = Path.Combine(download, $"StarTelemetry-{next}.zip");
            File.WriteAllBytes(zipPath, damaged);
            Check("changed after the download: refused, nothing touched", Catch(For(target).Install) is InvalidDataException && Content(target) == before, Content(target));

            // A protected folder, like Program Files: this user may read it but not write to it.
            target = Installed("protected");
            Check("normal folder: no administrator permission needed", Updates.CanWrite(target) && Directory.GetFiles(target).Length == 4);
            var info = new DirectoryInfo(target);
            var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.CreateFiles, AccessControlType.Deny);
            var rights = info.GetAccessControl(); rights.AddAccessRule(deny); info.SetAccessControl(rights);
            Check("protected folder: administrator permission needed", !Updates.CanWrite(target));
            rights.RemoveAccessRule(deny); info.SetAccessControl(rights);

            // Waiting for other programs.
            var wait = For(target);
            wait.Users = new Dictionary<string, string> { [Process.GetCurrentProcess().ProcessName] = "SimHub", ["no-such-program"] = "Star Telemetry" };
            Check("waits for SimHub while it is open", wait.StillOpen().SequenceEqual(new[] { "SimHub" }));

            InJob();

            // Pictures of the windows, to look at.
            found.Notes = "New readings are added by themselves\n- Example line";
            Picture(new UpdateWindow(found, updates, @"C:\Program Files (x86)\SimHub\StarTelemetry", ""), 560, Path.Combine(output, "message.png"));
            Picture(new MainWindow(null, ""), 620, Path.Combine(output, "main.png"));
            Picture(new UpdaterWindow(null, null, null, ""), 500, Path.Combine(output, "updater.png"));

            // Installed by now: the download is removed.
            foreach (var f in Directory.GetFiles(download, "*.zip")) File.Move(f, Path.Combine(download, $"StarTelemetry-{now}.zip"));
            Updates.CleanUp();
            Check("installed download removed", !Directory.Exists(download));
        }
        listener.Stop();
    }

    // SimHub ends everything it started when it closes. The update message and the updater must survive that.
    private static void InJob()
    {
        string me = Assembly.GetExecutingAssembly().Location, name = Path.GetFileNameWithoutExtension(me);
        List<string> Running()
        {
            using (var search = new System.Management.ManagementObjectSearcher($"SELECT CommandLine FROM Win32_Process WHERE Name = '{name}.exe'"))
            using (var all = search.Get())
                return all.Cast<System.Management.ManagementObject>().Select(o => (o["CommandLine"] as string ?? "").Split(' ').Last()).Where(a => a == "normal" || a == "detached").OrderBy(a => a).ToList();
        }
        var job = CreateJobObject(IntPtr.Zero, null);
        var limits = new byte[IntPtr.Size == 4 ? 112 : 144]; // JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        limits[17] = 0x20; // LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE (0x2000), at byte 16.
        Check("test: job made like SimHub's", SetInformationJobObject(job, 9, limits, limits.Length));
        using (var simhub = Process.Start(new ProcessStartInfo(me, $"--start \"{me}\"") { UseShellExecute = false }))
        {
            AssignProcessToJobObject(job, simhub.Handle); // Before it has had time to start the others.
            for (var i = 0; i < 40 && Running().Count < 2; i++) Thread.Sleep(200);
            Check("SimHub open: both programs run", Running().SequenceEqual(new[] { "detached", "normal" }), string.Join(",", Running()));
            CloseHandle(job); // SimHub closes.
            Thread.Sleep(1000);
            Check("SimHub closed: only the detached program goes on", Running().SequenceEqual(new[] { "detached" }), string.Join(",", Running()));
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern IntPtr CreateJobObject(IntPtr security, string name);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr job, int kind, byte[] info, int length);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    private static void Picture(Window window, double width, string file)
    {
        var content = (FrameworkElement)window.Content;
        window.Content = null;
        var host = new Border { Background = window.Background, Child = content };
        TextElement.SetForeground(host, window.Foreground); TextElement.SetFontFamily(host, window.FontFamily); TextElement.SetFontSize(host, window.FontSize);
        host.Measure(new Size(width, double.PositiveInfinity));
        host.Arrange(new Rect(0, 0, width, host.DesiredSize.Height));
        host.UpdateLayout();
        var image = new RenderTargetBitmap((int)width, (int)host.DesiredSize.Height, 96, 96, PixelFormats.Pbgra32);
        image.Render(host);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image));
        using (var f = File.Create(file)) png.Save(f);
        window.Close();
    }
}
