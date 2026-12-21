// SimHub's side: the Star Citizen definition file (.simdef) and the binary packets SimHub reads.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json.Linq;
using SimHub.Plugins.ExternalSims;
using SimHub.Plugins.ExternalSims.Fields;
using SimHub.Plugins.ExternalSims.Fields.CustomFields;

namespace StarTelemetrySimHub
{
    /// <summary>One reading in the packet.</summary>
    public sealed class Slot
    {
        public string Name;      // The reading's name.
        public ReadingKind Kind; // How its value is written.
        public int Offset, Size; // Where it sits in the packet, in bytes.
        public int Needed;       // The most bytes a text needed when it did not fit, otherwise 0.
    }

    /// <summary>
    /// Fills in the Star Citizen definition (.simdef) with every reading. If SimHub already has one (for example
    /// made in SimHub's editor), that one is used and only its readings change: name, ID, icon, port and the rest
    /// stay as the user set them. Only if SimHub has none does the bridge make and register one, so Star Citizen
    /// never shows up twice. SimHub's own code writes the file, so the signatures and
    /// layout always match the SimHub that is installed, and SimHub notices the change by itself.
    /// </summary>
    /// <remarks>
    /// How SimHub's External Sim Integration works: a .simdef file (JSON) describes the game and a fixed binary packet
    /// layout. SimHub finds it through a .simlink file (one line: the .simdef's path) in its Registrations folder, or in
    /// its Definitions folder. SimHub starts the "extractor" program named in it (this bridge), listens on a UDP port,
    /// and reads every packet as a 55-byte header followed by the fields in the order the definition lists them.
    /// SimHub shows each field as DataCorePlugin.GameRawData.Custom_(field name) when raw data is turned on.
    /// </remarks>
    public sealed class SimHubDefinition
    {
        public const int HeaderSize = 55; // TelemetryHeader, packed.
        private const int MaxPacket = 60000; // One UDP packet holds at most 65,507 bytes.

        /// <summary>Before every reading's name. SimHub then shows DataCorePlugin.GameRawData.Custom_StarTelemetry.(reading).</summary>
        public const string Prefix = "StarTelemetry.";

        /// <summary>Every reading's place in the packet, in the same order as the readings.</summary>
        public List<Slot> Slots { get; } = new List<Slot>();
        /// <summary>Checksums SimHub works out from the definition. Every packet carries them, so SimHub drops packets
        /// made for another version of the layout.</summary>
        public uint GameSignature { get; private set; }
        public uint TelemetrySignature { get; private set; }
        /// <summary>The layout version, copied from the definition into every packet's header.</summary>
        public ushort LayoutMajor { get; private set; } = 1;
        public ushort LayoutMinor { get; private set; }
        /// <summary>Bytes per packet: the header plus every slot.</summary>
        public int PacketLength { get; private set; }
        /// <summary>Where SimHub listens, from the definition.</summary>
        public int UdpPort { get; private set; }
        /// <summary>Which readings the last Save added and removed, for the log. Empty if none.</summary>
        public string Changes { get; private set; } = "";

        /// <summary>Where SimHub looks for registrations. STAR_TELEMETRY_REGISTRATIONS moves it, for tests.</summary>
        public static string Registrations => Environment.GetEnvironmentVariable("STAR_TELEMETRY_REGISTRATIONS")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SimHub", "ExternalSims", "Registrations");

        // SimHub's other place for definitions: files dropped straight into ExternalSims\Definitions.
        private static string DropIns => Path.Combine(Path.GetDirectoryName(Registrations.TrimEnd('\\', '/')), "Definitions");

        /// <summary>
        /// The user's Star Citizen definition: the one SimHub knows whose extractor is this bridge, otherwise one named
        /// Star Citizen. Null if there is none.
        /// </summary>
        public static string FindUserDefinition(string bridgeExe)
        {
            // Every definition SimHub knows about: registered ones and dropped-in ones.
            var found = new List<(string Path, string Name, string Extractor)>();
            var files = new List<string>();
            if (Directory.Exists(Registrations))
                foreach (var link in Directory.GetFiles(Registrations, "*.simlink"))
                    try { files.Add(File.ReadAllText(link).Trim()); } catch (IOException) { }
            if (Directory.Exists(DropIns)) files.AddRange(Directory.GetFiles(DropIns, "*.simdef", SearchOption.AllDirectories));
            foreach (var file in files.Where(File.Exists))
                try
                {
                    var json = JObject.Parse(File.ReadAllText(file));
                    found.Add((file, (string)json["Name"] ?? "", (string)json["ExtractorProcessCommand"] ?? ""));
                }
                catch (Exception e) when (e is IOException || e is Newtonsoft.Json.JsonException) { } // Unreadable: not ours.
            // Same file, however the paths are written.
            bool Same(string a, string b)
            {
                try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
                catch (Exception e) when (e is ArgumentException || e is NotSupportedException) { return false; }
            }
            // Best match first: a definition that starts this very program; then any named Star Citizen.
            return found.FirstOrDefault(d => d.Extractor.Length > 0 && Same(d.Extractor, bridgeExe)).Path
                ?? found.FirstOrDefault(d => string.Equals(d.Name.Trim(), "Star Citizen", StringComparison.OrdinalIgnoreCase)).Path;
        }

        /// <summary>
        /// Makes a Star Citizen definition with this bridge as its extractor and registers it with SimHub.
        /// Only for when FindUserDefinition finds none. Returns the definition's path.
        /// </summary>
        // NoInlining: methods that touch SimHub's types must only run after Program has told .NET where SimHub's
        // libraries are, so keep them out of their callers.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static string MakeDefinition(string bridgeExe, string folder)
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "StarCitizen.simdef");
            var m = ExternalSimManifest.CreateNew(); // SimHub's defaults, including a new unique ID and a UDP port.
            m.Name = "Star Citizen";
            m.UseExtractorProcess = true;
            m.ExtractorProcessCommand = bridgeExe;
            m.TelemetryBehaviour.GameFamily = GameReaderCommon.GameFamily.Flight;
            m.DetectionProcesses.Clear();
            m.DetectionProcesses.Add(new ExternalSimProcessDetection { ProcessName = "StarCitizen" }); // SimHub switches to Star Citizen when the game starts.
            m.IconPath = Icon(path, null);
            m.SaveToFile(path); // The readings are added later, once the game's layout is known.
            // Register it: SimHub checks this folder by itself and shows Star Citizen in its games list.
            Directory.CreateDirectory(Registrations);
            File.WriteAllText(Path.Combine(Registrations, m.UniqueId + ".simlink"), path);
            return path;
        }

        // How a reading is stored in the packet. SimHub has no 64-bit signed type, so those go as Double.
        private static BinaryDataType Binary(ReadingKind kind)
        {
            switch (kind)
            {
                case ReadingKind.Float: return BinaryDataType.Float32;
                case ReadingKind.Double: case ReadingKind.Int64: return BinaryDataType.Double; // Whole numbers stay exact up to 2^53.
                case ReadingKind.Int32: case ReadingKind.ChoiceNumber: return BinaryDataType.Int32;
                case ReadingKind.UInt32: case ReadingKind.Count: return BinaryDataType.UInt32;
                case ReadingKind.UInt64: return BinaryDataType.UInt64;
                case ReadingKind.Bool: return BinaryDataType.Byte;
                default: return BinaryDataType.UTF8String;
            }
        }

        // The comment SimHub shows next to a field in its editor.
        private static string Describe(ReadingKind kind)
        {
            switch (kind)
            {
                case ReadingKind.Bool: return "1 = yes, 0 = no";
                case ReadingKind.Choice: return "choice, as text";
                case ReadingKind.ChoiceNumber: return "choice, as a number";
                case ReadingKind.Count: return "number of entries the game sent";
                default: return kind.ToString().ToLowerInvariant();
            }
        }

        // Bytes a field takes in the packet.
        private static int SizeOf(BinaryDataType t, int length)
        {
            switch (t)
            {
                case BinaryDataType.Byte: case BinaryDataType.Int8: return 1;
                case BinaryDataType.Int16: case BinaryDataType.UInt16: return 2;
                case BinaryDataType.Int32: case BinaryDataType.UInt32: case BinaryDataType.Float32: return 4;
                case BinaryDataType.UTF8String: return length;
                default: return 8;
            }
        }

        /// <summary>
        /// The user's icon if its file exists, otherwise the icon.jpg next to the bridge. SimHub reads the path relative
        /// to the definition's folder, so it is written that way when both are on the same drive.
        /// </summary>
        public static string Icon(string definition, string current)
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(definition));
            if (!string.IsNullOrWhiteSpace(current) && File.Exists(Path.Combine(folder, current))) return current; // The user's icon still exists: keep it.
            var ours = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icon.jpg");
            if (!File.Exists(ours)) return current;
            if (!string.Equals(Path.GetPathRoot(folder), Path.GetPathRoot(ours), StringComparison.OrdinalIgnoreCase)) return ours; // Another drive: only a full path works.
            var relative = Uri.UnescapeDataString(new Uri(folder + Path.DirectorySeparatorChar).MakeRelativeUri(new Uri(ours)).ToString());
            return relative.Replace('/', Path.DirectorySeparatorChar);
        }

        /// <summary>
        /// Works out the readings for this game's layout and puts them in the user's definition. Changed is true if the
        /// file had to change. If it all does not fit in one packet, the longest lists and texts are made shorter.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public (Readings Readings, bool Changed) Update(string userDefinition, ProtoMessage frame, LayoutSizes sizes)
        {
            while (true)
            {
                var readings = new Readings(frame, sizes.ListSlots);
                var manifest = Build(userDefinition, readings.Kinds, sizes);
                if (PacketLength <= MaxPacket) return (readings, Save(manifest, userDefinition));
                if (!sizes.Shrink()) throw new InvalidOperationException("This game version has more telemetry than fits in one SimHub packet.");
            }
        }

        /// <summary>The user's definition with every reading. Call only after SimHub's folder can be found (see Program).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public ExternalSimManifest Build(string userDefinition, IEnumerable<KeyValuePair<string, ReadingKind>> kinds, LayoutSizes sizes)
        {
            // SimHub's own loader needs SimHub to be running, so copy the user's settings across one by one.
            var u = JObject.Parse(File.ReadAllText(userDefinition));
            var m = ExternalSimManifest.CreateNew();
            // A setting from the user's file, or the fallback if it is missing or null.
            T Get<T>(JToken root, string name, T fallback) => root?[name] is JToken t && t.Type != JTokenType.Null ? t.ToObject<T>() : fallback;
            m.Name = Get(u, "Name", "Star Citizen");
            m.UniqueId = Get(u, "UniqueId", m.UniqueId);
            m.DefaultUDPPort = UdpPort = Get(u, "DefaultUDPPort", m.DefaultUDPPort);
            m.IconPath = Icon(userDefinition, Get<string>(u, "IconPath", null));
            m.SimStartCommand = Get<string>(u, "SimStartCommand", null);
            m.SimStartArguments = Get<string>(u, "SimStartArguments", null);
            m.UseExtractorProcess = Get(u, "UseExtractorProcess", false);
            m.ExtractorProcessCommand = Get<string>(u, "ExtractorProcessCommand", null);
            m.ManagerVersion = (ExternalSimManagerVersion)Get(u, "ManagerVersion", (int)m.ManagerVersion);
            var behaviour = u["TelemetryBehaviour"];
            m.TelemetryBehaviour.GameFamily = (GameReaderCommon.GameFamily)Get(behaviour, "GameFamily", (int)GameReaderCommon.GameFamily.Flight);
            m.TelemetryBehaviour.DefaultMaxSpeed = Get(behaviour, "DefaultMaxSpeed", m.TelemetryBehaviour.DefaultMaxSpeed);
            m.TelemetryBehaviour.HasRumbleStripsContactSurface = Get(behaviour, "HasRumbleStripsContactSurface", false);
            m.TelemetryBehaviour.AllowGimbleLockSanitizer = Get(behaviour, "AllowGimbleLockSanitizer", false);
            var layout = u["TelemetryDefinition"];
            m.TelemetryDefinition.LayoutMajorVersion = LayoutMajor = Get(layout, "LayoutMajorVersion", (ushort)1);
            m.TelemetryDefinition.LayoutMinorVersion = LayoutMinor = Get(layout, "LayoutMinorVersion", (ushort)0);
            m.TelemetryDefinition.ProtocolVersion = Get(layout, "ProtocolVersion", m.TelemetryDefinition.ProtocolVersion);
            // Which running program means "Star Citizen is running", with any file checks the user added.
            m.DetectionProcesses.Clear();
            foreach (var d in u["DetectionProcesses"] as JArray ?? new JArray())
            {
                var detection = new ExternalSimProcessDetection { ProcessName = Get<string>(d, "ProcessName", "") };
                foreach (var check in d["FileChecks"] as JArray ?? new JArray())
                    detection.FileChecks.Add(new ExternalGameProcessDetectionFileCheck { FileRelativePath = Get<string>(check, "FileRelativePath", "") });
                m.DetectionProcesses.Add(detection);
            }
            // The readings: one field each, in order, straight after the header. Only this part ever changes. The game
            // version is left out, so a game update with the same readings leaves SimHub's definition alone.
            m.TelemetryDefinition.Fields.Clear();
            Slots.Clear();
            var offset = HeaderSize;
            foreach (var r in kinds)
            {
                var type = Binary(r.Value);
                var length = type == BinaryDataType.UTF8String ? sizes.TextLength(r.Key) : 0;
                var field = new CustomTelemetryField { Name = Prefix + r.Key, BinaryType = type, Comment = Describe(r.Value) };
                if (length > 0) field.Length = length;
                m.TelemetryDefinition.Fields.Add(field);
                var size = SizeOf(type, length);
                Slots.Add(new Slot { Name = r.Key, Kind = r.Value, Offset = offset, Size = size });
                offset += size;
            }
            PacketLength = offset;
            return m;
        }

        /// <summary>
        /// Saves the user's definition with the readings. The file is only replaced when it changes, so SimHub does not
        /// reload it for nothing, and the user's original is kept once as .simdef.bak. Returns true if it changed.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public bool Save(ExternalSimManifest m, string path)
        {
            var temp = path + ".new"; // Written beside it first, so SimHub never sees a half-written file.
            try
            {
                m.SaveToFile(temp); // SimHub's code works out the signatures.
                GameSignature = m.GameSignature;
                TelemetrySignature = m.TelemetrySignature;
                Changes = "";
                var before = File.ReadAllText(path);
                if (before == File.ReadAllText(temp)) return false; // Nothing changed: leave the file alone.
                Changes = Compare(before, m);
                if (!File.Exists(path + ".bak")) File.Copy(path, path + ".bak");   // The user's original, kept once.
                File.Copy(temp, path, true);
                return true;
            }
            finally { File.Delete(temp); } // Never leave the temporary file behind, even after an error.
        }

        // " New: a, b. Gone: c." for the readings that differ from the file as it was.
        private static string Compare(string before, ExternalSimManifest m)
        {
            string Short(string name) => name.StartsWith(Prefix, StringComparison.Ordinal) ? name.Substring(Prefix.Length) : name;
            var old = (JObject.Parse(before)["TelemetryDefinition"]?["Fields"] as JArray ?? new JArray()).Select(f => Short((string)f["Name"] ?? "")).ToList();
            var now = m.TelemetryDefinition.Fields.OfType<CustomTelemetryField>().Select(f => Short(f.Name)).ToList();
            string Part(string title, List<string> names) => names.Count == 0 ? ""
                : $" {title}: {string.Join(", ", names.Take(20))}{(names.Count > 20 ? $" and {names.Count - 20} more" : "")}.";
            return Part("New", now.Except(old).ToList()) + Part("Gone", old.Except(now).ToList());
        }
    }

    /// <summary>The header SimHub reads at the start of every packet.</summary>
    /// <remarks>
    /// The layout, 55 bytes, little-endian, no padding: GameSignature u32, TelemetrySignature u32, LayoutMajor u16,
    /// LayoutMinor u16, EmitterInstanceId u64, PacketId u8, PacketsCounter u64, IsSessionRunning u8, IsSessionPaused u8,
    /// SessionId u64, IsReplay u8, IsUserInControl u8, IsAIInControl u8, IsSpectator u8, SessionTimeSeconds double,
    /// PhysicsDiscontinuityCounter u32. Only the parts that change are kept here; the rest come from the definition or are 0.
    /// </remarks>
    public struct PacketHeader
    {
        public ulong EmitterId;      // Random per bridge run.
        public ulong Counter;        // Goes up by one per packet.
        public ulong SessionId;      // Random per game session.
        public bool Running;         // In the game (not in the main menu or loading).
        public bool Paused;          // The in-game menu is open.
        public bool UserInControl;   // The player's character exists.
        public double SessionSeconds; // Time since the session started.
        public uint Discontinuities; // Goes up on spawn, death, seat change: motion and haptics reset on it.
    }

    /// <summary>Writes packets in the definition's layout: little-endian, packed, strings as zero-ended UTF-8. Makes no garbage.</summary>
    public static class PacketWriter
    {
        /// <param name="values">In the order of the definition's slots.</param>
        /// <param name="b">Reused for every packet: PacketLength bytes.</param>
        public static void Write(SimHubDefinition d, PacketHeader h, object[] values, byte[] b)
        {
            Array.Clear(b, 0, b.Length); // Readings the game did not send stay 0 or empty.
            var i = 0;
            // The header, field by field (see PacketHeader). "i++" and "i += 2" skip fields that are always 0.
            Put(b, ref i, d.GameSignature, 4); Put(b, ref i, d.TelemetrySignature, 4); Put(b, ref i, d.LayoutMajor, 2); Put(b, ref i, d.LayoutMinor, 2);
            Put(b, ref i, h.EmitterId, 8); i++; Put(b, ref i, h.Counter, 8);
            Put(b, ref i, h.Running ? 1u : 0, 1); Put(b, ref i, h.Paused ? 1u : 0, 1); Put(b, ref i, h.SessionId, 8);
            i++; Put(b, ref i, h.UserInControl ? 1u : 0, 1); i += 2;
            Put(b, ref i, new Bits { D = h.SessionSeconds }.U64, 8);
            Put(b, ref i, h.Discontinuities, 4);
            if (i != SimHubDefinition.HeaderSize) throw new InvalidOperationException("Header size mismatch.");

            // The readings, each at its own place.
            for (var n = 0; n < d.Slots.Count; n++)
            {
                var v = values[n];
                if (v == null) continue; // Not sent: stays 0 or empty.
                var s = d.Slots[n];
                var at = s.Offset;
                switch (s.Kind)
                {
                    case ReadingKind.Float: Put(b, ref at, new Bits { F = (float)Convert.ToDouble(v) }.U32, 4); break;
                    case ReadingKind.Double: case ReadingKind.Int64: Put(b, ref at, new Bits { D = Convert.ToDouble(v) }.U64, 8); break;
                    case ReadingKind.Int32: case ReadingKind.ChoiceNumber: Put(b, ref at, (uint)Convert.ToInt32(v), 4); break;
                    case ReadingKind.UInt32: case ReadingKind.Count: Put(b, ref at, Convert.ToUInt32(v), 4); break;
                    case ReadingKind.UInt64: Put(b, ref at, Convert.ToUInt64(v), 8); break;
                    case ReadingKind.Bool: b[at] = (byte)((bool)v ? 1 : 0); break;
                    default: s.Needed = Math.Max(s.Needed, Utf8(v as string ?? v.ToString(), b, at, s.Size - 1)); break;
                }
            }
        }

        // A number as "size" little-endian bytes, moving i past it.
        private static void Put(byte[] b, ref int i, ulong v, int size)
        {
            for (var k = 0; k < size; k++, v >>= 8) b[i++] = (byte)v;
        }

        // Same bits, other type: float and double without making byte arrays.
        [StructLayout(LayoutKind.Explicit)]
        private struct Bits
        {
            [FieldOffset(0)] public float F;
            [FieldOffset(0)] public uint U32;
            [FieldOffset(0)] public double D;
            [FieldOffset(0)] public ulong U64;
        }

        // Cut to fit without splitting a character. The zero after it is already there.
        // Returns the bytes it needed, with that zero, if it had to be cut; otherwise 0.
        private static int Utf8(string text, byte[] b, int at, int max)
        {
            if (Encoding.UTF8.GetByteCount(text) <= max) { Encoding.UTF8.GetBytes(text, 0, text.Length, b, at); return 0; }
            var bytes = Encoding.UTF8.GetBytes(text); // Rare: too long.
            var n = max;
            while (n > 0 && (bytes[n] & 0xC0) == 0x80) n--;
            Buffer.BlockCopy(bytes, 0, b, at, n);
            return bytes.Length + 1;
        }
    }
}
