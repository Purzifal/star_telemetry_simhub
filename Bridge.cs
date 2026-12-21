// The heart of the program: waits for Star Citizen, prepares SimHub's definition, and sends the readings to SimHub.
using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace StarTelemetrySimHub
{
    /// <summary>
    /// Saved settings, kept in settings.txt as simple "key=value" lines.
    /// The passphrase is encrypted with Windows DPAPI for this Windows user, so the file is useless on another PC or account.
    /// </summary>
    public sealed class BridgeSettings
    {
        /// <summary>Where the bridge keeps its files: settings, log, cached layout and any definition it made.</summary>
        // STAR_TELEMETRY_DATA moves this folder, for tests. It is read every time (not cached) so a test can set it first.
        public static string Folder => Environment.GetEnvironmentVariable("STAR_TELEMETRY_DATA")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarTelemetry");

        /// <summary>The settings file itself.</summary>
        public static string FilePath => Path.Combine(Folder, "settings.txt");

        /// <summary>The telemetry passphrase the player pasted, encrypted and Base64 encoded. Empty when none was saved.</summary>
        public string PassphraseEncrypted = "";

        /// <summary>The game's telemetry port. 2942 is the game's default.</summary>
        public int TelemetryPort = 2942;

        /// <summary>Reads the settings file. A missing or unreadable file gives the defaults.</summary>
        public static BridgeSettings Load()
        {
            var s = new BridgeSettings();
            try
            {
                foreach (var line in File.ReadAllLines(FilePath))
                {
                    var eq = line.IndexOf('=');
                    if (eq < 0) continue; // Not a "key=value" line: ignore it.
                    var (key, value) = (line.Substring(0, eq).Trim(), line.Substring(eq + 1).Trim());
                    if (key == "passphrase") s.PassphraseEncrypted = value;
                    else if (key == "telemetry_port" && int.TryParse(value, out var t)) s.TelemetryPort = t;
                }
            }
            catch (IOException) { }                 // No file yet, or it is being written: use the defaults.
            catch (UnauthorizedAccessException) { } // Not allowed to read it: use the defaults.
            return s;
        }

        /// <summary>Writes the settings file. A running bridge notices the change through its file watcher.</summary>
        public void Save()
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, $"passphrase={PassphraseEncrypted}\ntelemetry_port={TelemetryPort}\n");
        }

        /// <summary>The passphrase as plain text, or "" if there is none or it cannot be decrypted.</summary>
        public string GetPassphrase()
        {
            if (string.IsNullOrEmpty(PassphraseEncrypted)) return "";
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(PassphraseEncrypted), null, DataProtectionScope.CurrentUser)); }
            catch (Exception e) when (e is CryptographicException || e is FormatException) { return ""; } // From another PC or user, or damaged.
        }

        /// <summary>Encrypts and stores the passphrase. An empty value removes it.</summary>
        public void SetPassphrase(string value) => PassphraseEncrypted = string.IsNullOrEmpty(value) ? ""
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
    }

    /// <summary>
    /// Waits for the game, reads its schema, keeps SimHub's definition up to date and sends every reading to SimHub.
    /// Readings only: no commands are sent to the game.
    /// </summary>
    /// <remarks>
    /// Everything runs on one background task (Loop). Each pass of the loop (RunOnce) goes through the steps from the
    /// start: definition, game, passphrase, layout, connection, sending. When anything changes (the game closes, the
    /// passphrase changes, the settings change) the pass ends, everything it opened is closed, and the next pass starts
    /// again from the top three seconds later. That keeps the program simple: there is no state to patch up.
    /// The passphrase is only ever the one the player pasted into the window: the game's own settings files are not
    /// read, so the game's passphrase check stays in the player's hands, as RSI intends.
    /// </remarks>
    public sealed class Bridge : IDisposable
    {
        private const int SendHz = 60; // SimHub expects at least 60 packets a second; the latest frame is repeated between game frames.
        private readonly CancellationTokenSource _stop = new CancellationTokenSource(); // Cancelled by Dispose to end everything.
        private readonly string _testGame; // For tests: use this exe instead of looking for the running game.
        private readonly string _bridgeExe; // This program's own path, to find or make the definition that starts it.
        private volatile bool _settingsChanged; // Set from the file watcher's thread, read by the loop.
        private Task _loop = Task.CompletedTask;
        private TelemetryClient _client; // The current connection to the game, or null.
        private string _definitionPath; // The definition found last time, so it is not searched for on every pass.
        private long _packets; // Packets sent since start, for the window. Changed with Interlocked.

        /// <summary>One line for the user about what the bridge is doing.</summary>
        public string Status { get; private set; } = "Starting...";
        /// <summary>The game version read from StarCitizen.exe, or "" before the game was found.</summary>
        public string GameVersion { get; private set; } = "";
        /// <summary>How many readings the current layout has.</summary>
        public int ReadingCount { get; private set; }
        /// <summary>Packets sent to SimHub so far.</summary>
        public long Packets => Interlocked.Read(ref _packets);
        /// <summary>The current connection to the game, or null. For the window and the tests.</summary>
        public TelemetryClient Client => _client;
        /// <summary>The definition in use, with its packet layout. For the tests.</summary>
        public SimHubDefinition Definition { get; private set; }
        /// <summary>Raised for every line worth writing to the log. Never carries the passphrase.</summary>
        public event Action<string> Log;

        /// <param name="bridgeExe">This program's own path.</param>
        /// <param name="testGame">For tests: the exe to use instead of the running game.</param>
        public Bridge(string bridgeExe, string testGame = null)
        {
            _bridgeExe = bridgeExe;
            _testGame = testGame;
        }

        /// <summary>Starts the background loop. Returns at once.</summary>
        public void Start() => _loop = Task.Run(Loop);

        /// <summary>Call after the settings file changes, for example a new passphrase. The current pass ends and starts again.</summary>
        public void SettingsChanged() => _settingsChanged = true;

        // Changes the status, and logs it only when it is new, so a repeated status does not fill the log.
        private void Say(string status)
        {
            if (Status == status) return;
            Status = status;
            Log?.Invoke(status);
        }

        // Runs passes until Dispose. A failed pass is logged and tried again; it never ends the program.
        private async Task Loop()
        {
            while (!_stop.IsCancellationRequested)
            {
                try { await RunOnce().ConfigureAwait(false); }
                catch (OperationCanceledException) { } // Stopping.
                catch (Exception e) { Say("Problem: " + e.Message); Log?.Invoke(e.ToString()); }
                finally { _client?.Dispose(); _client = null; } // Always close the connection a pass opened.
                try { await Task.Delay(3000, _stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
        }

        // One pass: from finding the definition to sending, until something changes.
        private async Task RunOnce()
        {
            var settings = BridgeSettings.Load();
            _settingsChanged = false; // Anything saved from now on ends this pass.

            // 1. SimHub's Star Citizen definition: the user's own if there is one, otherwise one made here, once.
            // Searching means reading every definition SimHub has, so only search again if the file has gone.
            var userDefinition = _definitionPath != null && File.Exists(_definitionPath) ? _definitionPath : SimHubDefinition.FindUserDefinition(_bridgeExe);
            if (userDefinition == null)
            {
                // SimHub has no Star Citizen yet (a new user): make one, once.
                userDefinition = SimHubDefinition.MakeDefinition(_bridgeExe, BridgeSettings.Folder);
                Log?.Invoke("Star Citizen added to SimHub: " + userDefinition);
            }
            _definitionPath = userDefinition;

            // 2. The running game. The handle is kept for the whole pass to check cheaply that the game is still running.
            using (var game = _testGame == null ? GameSchema.FindRunningGame() : null)
            {
                // A test's stand-in game counts as running for as long as its file exists.
                var exe = _testGame == null ? game?.Path : File.Exists(_testGame) ? _testGame : null;
                bool GameRunning() => _testGame == null ? game.Running : File.Exists(_testGame);
                if (exe == null) { Say("Waiting for Star Citizen."); return; }

                // 3. The passphrase the player pasted into the window. Without it, wait until one is saved or the game closes.
                var passphrase = settings.GetPassphrase();
                if (!TelemetryClient.IsUsablePassphrase(passphrase))
                {
                    Say("No telemetry passphrase yet. Open StarTelemetry.exe and paste the Game Telemetry Passphrase from Star Citizen (Options > Comms, FOIP, VR & Head Tracking).");
                    while (!_settingsChanged && GameRunning())
                        await Task.Delay(1000, _stop.Token).ConfigureAwait(false);
                    return;
                }

                // 4. The telemetry layout, read from the exe (or the saved copy after the first time).
                Say("Reading the game's telemetry layout...");
                var (schema, version) = GameSchema.Load(exe, Path.Combine(BridgeSettings.Folder, "cache"));
                GameVersion = version;

                // 5. Put every reading into the definition, with the room learned from earlier games. The file is only
                // written when the readings changed.
                var sizes = new LayoutSizes(BridgeSettings.Folder);
                var definition = new SimHubDefinition();
                var (readings, changed) = definition.Update(userDefinition, schema.Frame, sizes);
                if (changed)
                    Log?.Invoke($"Readings for game {version} written to {userDefinition}: {readings.Kinds.Count} readings, {definition.PacketLength} bytes.{definition.Changes}");
                Definition = definition;
                ReadingCount = readings.Kinds.Count;

                // 6. Connect to the game and send to SimHub until something changes.
                var client = new TelemetryClient(schema, readings, passphrase, settings.TelemetryPort);
                client.Log += m => Log?.Invoke("Telemetry: " + m);
                _client = client;
                client.Start();
                await Send(client, definition, sizes, GameRunning).ConfigureAwait(false);
            }
        }

        // Sends the latest values to SimHub until the game closes or the settings change (for example a new passphrase
        // pasted after Regenerate, which the game answers by refusing the old one).
        private async Task Send(TelemetryClient client, SimHubDefinition definition, LayoutSizes sizes, Func<bool> gameRunning)
        {
            // Positions of the few readings the packet header needs, looked up once. -1 if this game version lacks one.
            var readings = client.Readings;
            int state = readings.IndexOf("game.state"), menu = readings.IndexOf("game.menu_open"),
                actor = readings.IndexOf("actor.present"), events = readings.IndexOf("events.total");
            object At(object[] v, int i) => i < 0 ? null : v[i];

            var packet = new byte[definition.PacketLength]; // Reused for every packet.
            using (var udp = new UdpClient())
            {
                udp.Connect("127.0.0.1", definition.UdpPort); // SimHub listens on this PC only.
                var header = new PacketHeader { EmitterId = Random64() }; // Lets SimHub tell this run of the bridge from an earlier one.
                var clock = Stopwatch.StartNew();
                var session = TimeSpan.Zero; // When the current game session started, on the clock above.
                var wasInGame = false;
                long lastEvents = 0;
                var next = clock.Elapsed; // When the next packet is due.
                while (!_settingsChanged && gameRunning())
                {
                    // Only send while live values arrive. When the game's telemetry stops or freezes, SimHub sees no
                    // packets and shows the game as not running, instead of old values that look live.
                    var connected = client.State == LinkState.Connected;
                    Say(connected ? "Sending to SimHub." : client.Detail);
                    if (connected)
                    {
                        var values = client.Values; // One frame's values; never changed after it is handed out.
                        var inGame = At(values, state) as string == "IN_GAME";
                        if (inGame && !wasInGame) { header.SessionId = Random64(); session = clock.Elapsed; } // A new session.
                        wasInGame = inGame;
                        // Spawning, dying or changing seat breaks continuity, which matters to motion and haptics.
                        var count = At(values, events) is long n ? n : 0;
                        if (count != lastEvents) { header.Discontinuities++; lastEvents = count; }
                        header.Running = inGame;
                        header.Paused = At(values, menu) is bool open && open;
                        header.UserInControl = At(values, actor) is bool here && here;
                        header.SessionSeconds = (clock.Elapsed - session).TotalSeconds;
                        header.Counter++; // SimHub uses this to spot lost or repeated packets.
                        PacketWriter.Write(definition, header, values, packet);
                        udp.Send(packet, packet.Length);
                        Interlocked.Increment(ref _packets);

                        // Once a second: did a list or text not fit? Remember it for the next game start. Changing the
                        // definition now would interrupt SimHub in the middle of a game.
                        if (header.Counter % SendHz == 0 && sizes.Learn(readings, definition) is string grown)
                            Log?.Invoke("More room from the next game start: " + grown);
                    }

                    // Keep a steady 60 a second: aim at a fixed schedule rather than "wait 1/60 s", so small delays
                    // do not add up. If it fell behind (the PC was busy), start the schedule again from now.
                    next += TimeSpan.FromSeconds(1.0 / SendHz);
                    var wait = next - clock.Elapsed;
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, _stop.Token).ConfigureAwait(false);
                    else next = clock.Elapsed;
                }
            }
            Say(_settingsChanged ? "Settings changed, reconnecting..." : "Star Citizen closed.");
        }

        // A random, non-zero 64-bit number for the emitter and session IDs.
        private static ulong Random64() => BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0) | 1;

        /// <summary>Stops the loop and closes the connection. Waits up to 4 seconds.</summary>
        public void Dispose()
        {
            _stop.Cancel();
            try { _loop.Wait(TimeSpan.FromSeconds(4)); } catch (AggregateException) { }
            if (_loop.IsCompleted) _stop.Dispose(); // Otherwise it is still in use; the collector takes it later.
        }
    }
}
