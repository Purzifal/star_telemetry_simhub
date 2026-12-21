// Looks for a newer Star Telemetry on GitHub and downloads it. Replacing the files is StarTelemetryUpdater.exe's job.
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace StarTelemetrySimHub
{
    /// <summary>
    /// The player's choices about updates, in updates.txt. Kept apart from settings.txt, because every change to that
    /// file makes the bridge reconnect to the game.
    /// </summary>
    public sealed class UpdateSettings
    {
        private static string FilePath => Path.Combine(BridgeSettings.Folder, "updates.txt");

        /// <summary>Check by itself when SimHub starts the bridge. Off until the player turns it on.</summary>
        public bool Automatic;
        /// <summary>The version the player chose to skip, or "".</summary>
        public string Skipped = "";
        /// <summary>When GitHub was last asked automatically (UTC).</summary>
        public DateTime LastCheck = DateTime.MinValue;

        /// <summary>True if an automatic check may be made now: turned on, and none in the last day.</summary>
        public bool Due => Automatic && (DateTime.UtcNow - LastCheck).Duration() >= TimeSpan.FromDays(1); // Duration: a clock set back does not stop checks for ever.

        /// <summary>Reads the file. A missing or unreadable file gives the defaults: no automatic checks.</summary>
        public static UpdateSettings Load()
        {
            var s = new UpdateSettings();
            try
            {
                foreach (var line in File.ReadAllLines(FilePath))
                {
                    if (line == "automatic=1") s.Automatic = true;
                    else if (line.StartsWith("skipped=", StringComparison.Ordinal)) s.Skipped = line.Substring(8);
                    else if (line.StartsWith("last_check=", StringComparison.Ordinal)
                        && DateTime.TryParse(line.Substring(11), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t)) s.LastCheck = t;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return s;
        }

        /// <summary>Changes one thing and saves, keeping whatever another window saved meanwhile.</summary>
        public static void Change(Action<UpdateSettings> change)
        {
            var s = Load();
            change(s);
            Directory.CreateDirectory(BridgeSettings.Folder);
            File.WriteAllText(FilePath, $"automatic={(s.Automatic ? 1 : 0)}\nskipped={s.Skipped}\nlast_check={s.LastCheck.ToString("o", CultureInfo.InvariantCulture)}\n");
        }
    }

    /// <summary>A published release.</summary>
    public sealed class Release
    {
        public Version Version;
        public string Notes; // As written on GitHub, without the formatting marks.
        public string Page;  // Its page on GitHub.
    }

    /// <summary>
    /// Finds, downloads and checks releases. What is sent: a plain web request to GitHub, with the program's name and
    /// nothing about the player, the PC or the game.
    /// </summary>
    public sealed class Updates
    {
        private const long MaxZip = 100 << 20, MaxSmall = 1 << 20; // Bytes. A release is about 4 MB.
        private readonly string _api, _site, _publicKey;

        // Everything downloaded goes here, and is removed once it has been installed or is out of date.
        private static string Folder => Path.Combine(BridgeSettings.Folder, "update");

        /// <summary>This program's version.</summary>
        public static Version Current => Short(Assembly.GetExecutingAssembly().GetName().Version);

        /// <summary>The parameters are for tests, which use a stand-in for GitHub and their own key.</summary>
        public Updates(string api = "https://api.github.com/repos/Purzifal/star_telemetry_simhub/", string site = "https://github.com/Purzifal/star_telemetry_simhub/", string publicKey = null)
        {
            _api = api;
            _site = site;
            _publicKey = publicKey;
        }

        private static Version Short(Version v) => new Version(v.Major, v.Minor, v.Build);

        /// <summary>The latest published release if it is newer than this program, otherwise null.</summary>
        /// <exception cref="HttpRequestException">GitHub could not be reached.</exception>
        public async Task<Release> FindNewer(CancellationToken stop = default)
        {
            using (var http = Client())
            using (var answer = await http.GetAsync(_api + "releases/latest", stop).ConfigureAwait(false)) // Never a draft or a pre-release.
            {
                if (answer.StatusCode == HttpStatusCode.NotFound) return null; // Nothing published.
                answer.EnsureSuccessStatusCode();
                var json = JObject.Parse(await answer.Content.ReadAsStringAsync().ConfigureAwait(false));
                var tag = Regex.Match((string)json["tag_name"] ?? "", @"^v(\d{1,5}\.\d{1,5}\.\d{1,5})$");
                if (!tag.Success) return null; // Not a version of the program.
                var version = Version.Parse(tag.Groups[1].Value);
                return version <= Current ? null : new Release
                {
                    Version = version,
                    Notes = Regex.Replace((string)json["body"] ?? "", @"\*\*|`|^#+ *|\r", "", RegexOptions.Multiline).Trim(),
                    Page = _site + "releases/tag/v" + version // Built here, so the link always leads to this project.
                };
            }
        }

        /// <summary>True if this release was downloaded before and is still good.</summary>
        public bool IsDownloaded(Release r)
        {
            try { using (UpdateFiles.OpenChecked(Folder, r.Version, _publicKey)) return true; }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is UnauthorizedAccessException) { return false; }
        }

        /// <summary>Downloads the release, checks it, and takes the updater out of it. Changes nothing that is installed.</summary>
        /// <exception cref="InvalidDataException">The download is damaged or not from the developer.</exception>
        public async Task Download(Release r, IProgress<double> progress, CancellationToken stop)
        {
            if (!IsDownloaded(r))
            {
                CleanUp(everything: true);
                Directory.CreateDirectory(Folder);
                using (var http = Client())
                    foreach (var name in new[] { UpdateFiles.Sums, UpdateFiles.Signature, UpdateFiles.ZipName(r.Version) })
                    {
                        var zip = name.EndsWith(".zip", StringComparison.Ordinal);
                        await Fetch(http, $"{_site}releases/download/v{r.Version}/{name}", Path.Combine(Folder, name), zip ? MaxZip : MaxSmall, zip ? progress : null, stop).ConfigureAwait(false);
                    }
            }
            using (var zip = UpdateFiles.OpenChecked(Folder, r.Version, _publicKey))
            {
                var updater = UpdateFiles.Files(zip).FirstOrDefault(e => e.Name == UpdateFiles.Updater) ?? throw new InvalidDataException("The download has no updater in it.");
                updater.ExtractToFile(Path.Combine(Folder, UpdateFiles.Updater), true);
            }
        }

        private static async Task Fetch(HttpClient http, string url, string path, long max, IProgress<double> progress, CancellationToken stop)
        {
            using (var answer = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false))
            {
                if (answer.StatusCode == HttpStatusCode.NotFound) throw new InvalidDataException("This release has no files the updater can use.");
                answer.EnsureSuccessStatusCode();
                var length = answer.Content.Headers.ContentLength ?? 0;
                using (var from = await answer.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (stop.Register(from.Dispose)) // Some network streams only stop when closed.
                using (var to = File.Create(path))
                {
                    var buffer = new byte[1 << 16];
                    long done = 0;
                    try
                    {
                        for (int n; (n = await from.ReadAsync(buffer, 0, buffer.Length, stop).ConfigureAwait(false)) > 0;)
                        {
                            if ((done += n) > max) throw new InvalidDataException("The download is far larger than expected.");
                            to.Write(buffer, 0, n);
                            if (length > 0) progress?.Report((double)done / length);
                        }
                    }
                    catch (Exception e) when (stop.IsCancellationRequested && !(e is OperationCanceledException)) { throw new OperationCanceledException(stop); }
                }
            }
        }

        /// <summary>
        /// Starts the downloaded updater, which waits for SimHub and this program to close. Windows asks for
        /// administrator permission only if the install folder needs it. Returns false if the player refused that.
        /// </summary>
        public static bool StartUpdater(Release r, string installFolder, string simHubFolder)
        {
            string Quoted(string path) => "\"" + path.TrimEnd('\\', '/') + "\"";
            var start = new ProcessStartInfo(Path.Combine(Folder, UpdateFiles.Updater),
                $"--install {Quoted(installFolder)} --version {r.Version} --simhub {Quoted(simHubFolder)}") { UseShellExecute = true };
            if (!CanWrite(installFolder)) start.Verb = "runas";
            try { using (Process.Start(start)) return true; }
            catch (Win32Exception e) when (e.NativeErrorCode == 1223) { return false; } // ERROR_CANCELLED: "No" to the permission question.
        }

        /// <summary>Tries it, with a file that removes itself: reading the folder's permissions is not reliable.</summary>
        public static bool CanWrite(string folder)
        {
            try
            {
                using (new FileStream(Path.Combine(folder, "write-test-" + Guid.NewGuid().ToString("N") + ".tmp"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) return true;
            }
            catch (Exception e) when (e is UnauthorizedAccessException || e is IOException) { return false; }
        }

        /// <summary>Removes a download that is no longer needed: one that is installed now, or everything.</summary>
        public static void CleanUp(bool everything = false)
        {
            try
            {
                if (!Directory.Exists(Folder)) return;
                var waiting = Directory.GetFiles(Folder, "StarTelemetry-*.zip").Select(f => Path.GetFileNameWithoutExtension(f).Substring(14));
                if (everything || !waiting.Any(v => Version.TryParse(v, out var version) && version > Current)) Directory.Delete(Folder, true);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { } // The updater is still open: next time.
        }

        private static HttpClient Client()
        {
            var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) }; // For the answer to start, not for a whole download.
            http.DefaultRequestHeaders.UserAgent.ParseAdd("StarTelemetry"); // GitHub refuses requests without a name.
            return http;
        }
    }
}
