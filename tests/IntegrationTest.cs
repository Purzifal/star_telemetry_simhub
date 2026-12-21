using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Documents;
using Newtonsoft.Json.Linq;
using SimHub.Plugins.ExternalSims.Parser;
using SimHub.Plugins.ExternalSims.Runtime;
using StarTelemetrySimHub;

/// <summary>
/// Runs the bridge against fake_game.py and decodes its packets with SimHub's own parser.
/// Arguments: fake_game.py, StarCitizen.exe, output folder. Uses its own folders, so the real SimHub is not touched.
/// </summary>
public static class IntegrationTest
{
    private const int TelemetryPort = 29421;
    private const string Passphrase = "Test Pass-phrase 123!";
    private static int _failed;

    [STAThread]
    public static int Main(string[] args)
    {
        var simhub = Environment.GetEnvironmentVariable("SIMHUB_INSTALL_PATH") ?? @"C:\Program Files (x86)\SimHub\";
        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            var path = Path.Combine(simhub, new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        };
        Run(args[0], args[1], args[2]);
        Console.WriteLine(_failed == 0 ? "ALL PASSED" : _failed + " FAILED");
        return _failed;
    }

    private static void Check(string what, bool ok, object got = null)
    {
        if (!ok) _failed++;
        Console.WriteLine((ok ? "pass  " : "FAIL  ") + what + (ok || got == null ? "" : "  got: " + got));
    }

    private static bool Wait(Func<bool> until, int seconds)
    {
        var w = Stopwatch.StartNew();
        while (w.Elapsed.TotalSeconds < seconds) { if (until()) return true; Thread.Sleep(20); }
        return until();
    }

    private static string Describe(ProtoMessage frame) => string.Join("\n", Walk(frame, new HashSet<string>()).OrderBy(x => x));

    private static IEnumerable<string> Walk(ProtoMessage m, HashSet<string> seen)
    {
        if (!seen.Add(m.FullName)) yield break;
        foreach (var f in m.Fields)
        {
            var type = f.Message?.FullName ?? f.Enum?.FullName ?? f.TypeName;
            yield return $"{m.FullName}.{f.Name}={f.Number} {type} r{f.Repeated} o{f.Optional}" + (f.Enum != null ? " " + string.Join(",", f.Enum.Names.OrderBy(k => k.Key).Select(k => k.Key + k.Value)) : "");
            if (f.Message != null) foreach (var x in Walk(f.Message, seen)) yield return x;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(string script, string exe, string output)
    {
        var data = Path.Combine(output, "data");
        var registrations = Path.Combine(output, "registrations");
        if (Directory.Exists(data)) Directory.Delete(data, true);
        if (Directory.Exists(registrations)) Directory.Delete(registrations, true);
        Environment.SetEnvironmentVariable("STAR_TELEMETRY_DATA", data);
        Environment.SetEnvironmentVariable("STAR_TELEMETRY_REGISTRATIONS", registrations);

        // 1. The schema inside the game must match the proto file made from the same game.
        var timer = Stopwatch.StartNew();
        var (fromGame, version) = GameSchema.Load(exe, Path.Combine(data, "cache"));
        var first = timer.Elapsed;
        timer.Restart();
        var (cached, cachedVersion) = GameSchema.Load(exe, Path.Combine(data, "cache"));
        var again = timer.Elapsed;
        Check($"game version read: {version}", version.StartsWith("5."), version);
        // Optional: SC_TELEMETRY_PROTO is a folder with sc_telemetry_<version>.proto made from the same game.
        var proto = Path.Combine(Environment.GetEnvironmentVariable("SC_TELEMETRY_PROTO") ?? "", "sc_telemetry_" + version + ".proto");
        if (File.Exists(proto)) Check("schema from the game matches the proto file", Describe(fromGame.Frame) == Describe(ProtoText.Frame(File.ReadAllText(proto))));
        else Console.WriteLine("skip  schema against a proto file (set SC_TELEMETRY_PROTO to check it)");
        Check($"schema saved and reused ({first.TotalSeconds:0.0}s, then {again.TotalMilliseconds:0}ms)", Describe(cached.Frame) == Describe(fromGame.Frame) && cachedVersion == version && again < first);

        TooBig(fromGame, Path.Combine(output, "big"));

        // 2. The bridge, end to end.
        int simhubPort;
        using (var probe = new UdpClient(0)) simhubPort = ((IPEndPoint)probe.Client.LocalEndPoint).Port;
        var settings = new BridgeSettings { TelemetryPort = TelemetryPort };
        settings.SetPassphrase(Passphrase);
        Check("typed passphrase is not saved as plain text", !settings.PassphraseEncrypted.Contains("Test") && settings.GetPassphrase() == Passphrase);
        settings.SetPassphrase("");
        settings.Save();

        // The player pastes a passphrase into the window: saved, and the running bridge told about it.
        void Paste(Bridge b, string pass)
        {
            var s = new BridgeSettings { TelemetryPort = TelemetryPort };
            s.SetPassphrase(pass);
            s.Save();
            b.SettingsChanged();
        }

        var game = Process.Start(new ProcessStartInfo("python", $"\"{script}\" {TelemetryPort} \"{exe}\"") { UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8 });
        JObject expected = null;
        game.OutputDataReceived += (s, e) =>
        {
            if (e.Data == null) return;
            if (e.Data.StartsWith("EXPECTED ")) expected = JObject.Parse(e.Data.Substring(9));
            else Console.WriteLine("      game: " + e.Data);
        };
        game.BeginOutputReadLine();
        Wait(() => expected != null, 30);

        var packets = new List<(DateTime At, byte[] Bytes)>();
        var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, simhubPort));
        var listening = new Thread(() =>
        {
            var from = new IPEndPoint(IPAddress.Any, 0);
            try { while (true) { var p = listener.Receive(ref from); lock (packets) packets.Add((DateTime.UtcNow, p)); } }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }) { IsBackground = true };
        listening.Start();

        // A new user: SimHub has no Star Citizen, so the bridge adds one, once.
        var fresh = Path.Combine(output, "registrations_new");
        if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
        Environment.SetEnvironmentVariable("STAR_TELEMETRY_REGISTRATIONS", fresh);
        using (var newUser = new Bridge(@"C:\Bridge\StarTelemetry.exe", exe))
        {
            newUser.Start();
            Check("new user: Star Citizen added to SimHub", Wait(() => Directory.Exists(fresh) && Directory.GetFiles(fresh).Length > 0, 10), newUser.Status);
            Wait(() => newUser.Status.StartsWith("No telemetry passphrase"), 10);
            var links = Directory.GetFiles(fresh);
            var made = links.Length == 1 ? File.ReadAllText(links[0]) : "";
            var j = File.Exists(made) ? JObject.Parse(File.ReadAllText(made)) : new JObject();
            Check("new user: one registration, pointing at the bridge's definition", links.Length == 1 && made == Path.Combine(data, "StarCitizen.simdef"), made);
            Check("new user: named Star Citizen, bridge as extractor, StarCitizen detected",
                (string)j["Name"] == "Star Citizen" && (bool?)j["UseExtractorProcess"] == true && (string)j["ExtractorProcessCommand"] == @"C:\Bridge\StarTelemetry.exe"
                && (string)j["DetectionProcesses"]?[0]?["ProcessName"] == "StarCitizen", j.ToString().Length > 400 ? j.ToString().Substring(0, 400) : j.ToString());
            Check("new user: links file name is the definition's ID", links.Length == 1 && Path.GetFileNameWithoutExtension(links[0]) == (string)j["UniqueId"]);
            Thread.Sleep(3500); // Another try of the loop: it must find its own and not add a second.
            Check("new user: not added twice", Directory.GetFiles(fresh).Length == 1);
        }
        Environment.SetEnvironmentVariable("STAR_TELEMETRY_REGISTRATIONS", registrations);
        if (File.Exists(Path.Combine(data, "StarCitizen.simdef"))) File.Delete(Path.Combine(data, "StarCitizen.simdef"));

        var bridge = new Bridge(@"C:\Bridge\StarTelemetry.exe", exe);
        bridge.Log += m => Console.WriteLine("      bridge: " + m);
        try
        {
            // The user already has one, made in SimHub's editor.
            var mine = Path.Combine(output, "user", "StarCitizenTelemetry.simdef");
            var userId = MakeUserDefinition(mine, simhubPort);
            File.WriteAllText(Path.Combine(output, "icon.jpg"), "x"); // The user's own icon.
            Directory.CreateDirectory(registrations);
            File.WriteAllText(Path.Combine(registrations, userId + ".simlink"), mine);
            bridge.Start();

            Check("no passphrase yet: asks for it", Wait(() => bridge.Status.StartsWith("No telemetry passphrase"), 10), bridge.Status);
            Paste(bridge, Passphrase);
            Check("sends to SimHub", Wait(() => bridge.Status == "Sending to SimHub." && packets.Count > 5, 30), bridge.Status);

            // The user's definition, filled in.
            var simdef = mine;
            var json = JObject.Parse(File.ReadAllText(simdef));
            Check("user's settings kept", (string)json["Name"] == "Star Citizen" && (string)json["UniqueId"] == userId.ToString()
                && (string)json["IconPath"] == @"..\icon.jpg" && (int)json["DefaultUDPPort"] == simhubPort && (bool)json["UseExtractorProcess"]
                && (string)json["ExtractorProcessCommand"] == @"C:\Bridge\StarTelemetry.exe" && ((JArray)json["DetectionProcesses"]).Count == 0, json.ToString().Substring(0, 400));
            var here = Path.GetDirectoryName(mine);
            Check("icon: the user's own is kept", SimHubDefinition.Icon(mine, @"..\icon.jpg") == @"..\icon.jpg");
            var fallback = SimHubDefinition.Icon(mine, @"..\missing.jpg");
            Check("icon: a missing one is replaced by the bridge's icon.jpg", File.Exists(Path.Combine(here, fallback)) && fallback.EndsWith("icon.jpg") && !fallback.Contains(":"), fallback);
            Check("icon: none set gets the bridge's icon.jpg", SimHubDefinition.Icon(mine, null) == fallback);
            Check("names start with StarTelemetry.", ((JArray)json["TelemetryDefinition"]["Fields"]).All(f => ((string)f["Name"]).StartsWith("StarTelemetry.")));
            Check("user's original kept as .bak", File.Exists(simdef + ".bak") && !File.ReadAllText(simdef + ".bak").Contains("vehicle.present"));
            Check("nothing else registered", Directory.GetFiles(registrations).Length == 1);
            Check($"{bridge.ReadingCount} readings, {bridge.Definition.PacketLength} byte packets", ((JArray)json["TelemetryDefinition"]["Fields"]).Count == bridge.ReadingCount && bridge.Definition.PacketLength < 60000);
            var stamp = File.GetLastWriteTimeUtc(simdef);

            // Decode a packet from the first, full frame with SimHub's own code.
            var definition = new SimHubDefinition();
            var manifest = definition.Build(simdef, bridge.Client.Readings.Kinds, new LayoutSizes(output)); // No learned sizes yet.
            manifest.SaveToFile(Path.Combine(output, "check.simdef"));
            var parser = new ExternalSimTelemetryParser(new RuntimeExternalSimManifest(manifest));
            Check("SimHub expects the same packet length", parser.ExpectedPacketLength == bridge.Definition.PacketLength, parser.ExpectedPacketLength);
            byte[] last;
            lock (packets) last = packets.Last().Bytes;
            var result = parser.Parse(last);
            Check("SimHub accepts the packets", result.ParseStatus == ParseStatus.Valid, result.ParseStatus);
            if (result.ParseStatus == ParseStatus.Valid)
            {
                var fields = result.Telemetry.CustomFields;
                object Get(string n) => fields.TryGetValue(SimHubDefinition.Prefix + n, out var f) ? ((IField)f).Value : null;
                var wrong = new List<string>();
                var compared = 0;
                foreach (var p in expected.Properties().Where(p => p.Name != "header.sequence" && fields.ContainsKey(SimHubDefinition.Prefix + p.Name)))
                {
                    compared++;
                    var got = Get(p.Name);
                    bool ok;
                    if (p.Value.Type == JTokenType.String) ok = (string)p.Value == got as string;
                    else if (p.Value.Type == JTokenType.Boolean) ok = Convert.ToInt32(got) == ((bool)p.Value ? 1 : 0);
                    else ok = Math.Abs(Convert.ToDouble(got) - (double)p.Value) <= Math.Abs((double)p.Value) * 1e-7;
                    if (!ok) wrong.Add($"{p.Name}: {got} not {p.Value}");
                }
                Check($"SimHub reads all {compared} values correctly", compared > 150 && wrong.Count == 0, string.Join("; ", wrong.Take(8)));
                Check("choice arrives as text", new[] { "SPACESHIP", "GROUND", "GRAVLEV", "BOAT" }.Contains(Get("vehicle.state.type") as string), Get("vehicle.state.type"));
                Check("header: in game, user in control", result.Header.IsSessionRunning == 1 && result.Header.IsUserInControl == 1 && result.Header.EmitterInstanceId != 0);
            }

            // Rate and order.
            Thread.Sleep(1000);
            List<(DateTime At, byte[] Bytes)> second;
            lock (packets) second = packets.Where(p => p.At > DateTime.UtcNow.AddSeconds(-1)).ToList();
            Check($"about 60 packets a second ({second.Count})", second.Count >= 50 && second.Count <= 70, second.Count);
            var counters = second.Select(p => BitConverter.ToUInt64(p.Bytes, 21)).ToList();
            Check("packet counter goes up by one", counters.Zip(counters.Skip(1), (a, b) => b - a).All(d => d == 1));

            // On foot: the definition does not change, a missing vehicle reads as not present.
            Wait(() => Equals(bridge.Client.Get("vehicle.present"), false), 8);
            Thread.Sleep(200);
            lock (packets) last = packets.Last().Bytes;
            var foot = parser.Parse(last).Telemetry.CustomFields;
            Check("on foot: vehicle.present is 0, actor.present is 1", Convert.ToInt32(((IField)foot[SimHubDefinition.Prefix + "vehicle.present"]).Value) == 0 && Convert.ToInt32(((IField)foot[SimHubDefinition.Prefix + "actor.present"]).Value) == 1);
            Check("more weapons than slots are cut, not broken", (string)((IField)foot[SimHubDefinition.Prefix + "weapons.weapons.12.name"]).Value == "gun12" && !foot.ContainsKey(SimHubDefinition.Prefix + "weapons.weapons.17.name"));
            Check("definition not rewritten while running", File.GetLastWriteTimeUtc(simdef) == stamp);

            // Frozen game telemetry: nothing is sent, so SimHub sees the game as not running.
            Check("frozen telemetry: stops sending", Wait(() => bridge.Client.State == LinkState.NoData, 15));
            int before;
            lock (packets) before = packets.Count;
            Thread.Sleep(500);
            lock (packets) Check("no packets while frozen", packets.Count == before, packets.Count - before);
            Check("sends again when it moves", Wait(() => bridge.Status == "Sending to SimHub.", 10), bridge.Status);

            // A passphrase the game does not accept (an old one after Regenerate), then the right one pasted again.
            Paste(bridge, "regenerated-wrong");
            Check("wrong passphrase reported", Wait(() => bridge.Client?.State == LinkState.WrongPassphrase, 15), bridge.Client?.State);
            Paste(bridge, Passphrase);
            Check("new passphrase used once saved", Wait(() => bridge.Status == "Sending to SimHub." && bridge.Client?.State == LinkState.Connected, 15), bridge.Status);

            // More was sent than fits (20 weapons, a long title): there is room for it in the next pass.
            object Fields() => JObject.Parse(File.ReadAllText(simdef))["TelemetryDefinition"]["Fields"];
            bool Has(string n) => ((JArray)Fields()).Any(f => (string)f["Name"] == SimHubDefinition.Prefix + n);
            Check("more room: the list grew from 16 to 24", Has("weapons.weapons.24.name") && !Has("weapons.weapons.25.name"));
            Check("more room: the 20th weapon arrives", Wait(() => bridge.Client?.Get("weapons.weapons.20.name") as string == "gun20", 10));
            Check("more room: the long title fits", bridge.Definition.Slots.Single(s => s.Name == "actor.state.tracked_contract.details.title").Size == 256);
            Check("more room: remembered in sizes.txt", File.ReadAllLines(Path.Combine(data, "sizes.txt")).Contains("list weapons.weapons=24"));

            Screenshot(bridge, output);

            // The game closes, is updated and comes back. A small file with the same layout stands in for its exe.
            var small = Path.Combine(output, "StandInGame.exe");
            var layout = GameSchema.Extract(exe).Files.SelectMany(f => f.Concat(new byte[] { 0xFF })).ToArray();
            File.WriteAllBytes(small, layout);
            var log = new List<string>();
            var stampBefore = File.GetLastWriteTimeUtc(simdef);
            using (var updated = new Bridge(@"C:\Bridge\StarTelemetry.exe", small))
            {
                updated.Log += m => { lock (log) log.Add(m); Console.WriteLine("      restart: " + m); };
                updated.Start();
                Check("restart: sends", Wait(() => updated.Status == "Sending to SimHub.", 15), updated.Status);
                Check("restart: same readings, other game version: definition left alone", File.GetLastWriteTimeUtc(simdef) == stampBefore);
                File.Delete(small);
                Check("restart: waits after the game closes", Wait(() => updated.Status == "Waiting for Star Citizen.", 10), updated.Status);
                // The same layout with one reading renamed: one gone, one new.
                var text = System.Text.Encoding.GetEncoding(28591).GetString(layout).Replace("uec_balance", "new_balance");
                File.WriteAllBytes(small, System.Text.Encoding.GetEncoding(28591).GetBytes(text));
                Check("restart: sends again", Wait(() => updated.Status == "Sending to SimHub.", 15), updated.Status);
                Check("restart: new reading added, old one gone", Has("actor.state.new_balance") && !Has("actor.state.uec_balance"));
                Check("restart: the new reading has a value", Wait(() => updated.Client?.Get("actor.state.new_balance") != null, 5));
                lock (log) Check("restart: the log names what changed", log.Any(m => m.Contains("New: ") && m.Contains("Gone: ") && m.Contains("actor.state.new_balance")));
                Check("restart: learned sizes kept", Has("weapons.weapons.24.name"));
            }
        }
        finally
        {
            if (!game.HasExited) game.Kill();
            var stop = Stopwatch.StartNew();
            bridge.Dispose();
            Check("stops quickly", stop.Elapsed.TotalSeconds < 5, stop.Elapsed);
            listener.Close();
        }
    }

    // Every list and text remembered at its largest is far more than one packet holds: it must be made to fit.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TooBig(ProtoSchema schema, string folder)
    {
        Directory.CreateDirectory(folder);
        var names = new Readings(schema.Frame, _ => 1).Kinds.Select(k => k.Key.Replace(".01", "")).ToList();
        File.WriteAllLines(Path.Combine(folder, "sizes.txt"), names.Where(n => n.EndsWith(".count")).Select(n => "list " + n.Substring(0, n.Length - 6) + "=9999")
            .Concat(names.Select(n => "text " + n + "=9999")).Concat(new[] { "damaged", "list x=abc" }));
        var simdef = Path.Combine(folder, "big.simdef");
        MakeUserDefinition(simdef, 30000);
        var sizes = new LayoutSizes(folder);
        Check("sizes: never above the most allowed", sizes.ListSlots("weapons.weapons") == 64 && sizes.TextLength("weapons.weapons.01.name") == 1024);
        var d = new SimHubDefinition();
        var (readings, _) = d.Update(simdef, schema.Frame, sizes);
        Check($"sizes: too much for one packet is made to fit ({readings.Kinds.Count} readings, {d.PacketLength} bytes)", d.PacketLength <= 60000 && sizes.ListSlots("weapons.weapons") < 64);
    }

    // What SimHub's editor saves for a new definition with no fields, as in the user's own.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Guid MakeUserDefinition(string path, int port)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var m = SimHub.Plugins.ExternalSims.ExternalSimManifest.CreateNew();
        m.Name = "Star Citizen";
        m.DefaultUDPPort = port;
        m.UseExtractorProcess = true;
        m.ExtractorProcessCommand = @"C:\Bridge\StarTelemetry.exe";
        m.IconPath = @"..\icon.jpg";
        m.TelemetryBehaviour.HasRumbleStripsContactSurface = false;
        m.SaveToFile(path);
        return m.UniqueId;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Screenshot(Bridge bridge, string output)
    {
        var window = new MainWindow(null, null);
        var content = (FrameworkElement)window.Content;
        var host = new Border { Background = window.Background, Child = null };
        window.Content = null;
        host.Child = content;
        TextElement.SetForeground(host, window.Foreground);
        TextElement.SetFontFamily(host, window.FontFamily);
        TextElement.SetFontSize(host, window.FontSize);
        host.Measure(new Size(620, double.PositiveInfinity));
        host.Arrange(new Rect(0, 0, 620, host.DesiredSize.Height));
        host.UpdateLayout();
        var image = new RenderTargetBitmap(620, (int)host.DesiredSize.Height, 96, 96, PixelFormats.Pbgra32);
        image.Render(host);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using (var f = File.Create(Path.Combine(output, "bridge.png"))) png.Save(f);
        window.Close();
    }
}
