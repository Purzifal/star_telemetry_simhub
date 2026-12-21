// How much room lists and texts get in SimHub's fixed packet, and how that room grows by itself.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace StarTelemetrySimHub
{
    /// <summary>
    /// SimHub's packet has a fixed layout, so every list needs a fixed number of entries and every text a fixed length.
    /// These start at sensible sizes. When the game sends more than fits, the larger size is remembered in sizes.txt.
    /// </summary>
    /// <remarks>
    /// A larger size is used from the next pass (normally the next time the game starts), never in the middle of a
    /// game, because it changes SimHub's definition. Sizes only grow, so a reading a dashboard uses does not vanish again.
    /// Entries of one list share their sizes: "weapons.weapons.03.name" is remembered as "weapons.weapons.name".
    /// </remarks>
    public sealed class LayoutSizes
    {
        private const int MaxList = 64, MaxText = 1024; // Never more than this, whatever the game sends.
        private static readonly Regex EntryNumber = new Regex(@"\.\d+(?=\.|$)", RegexOptions.CultureInvariant);

        private readonly string _path;
        private readonly Dictionary<string, int> _learned = new Dictionary<string, int>(); // "list <name>" or "text <name>" to size.
        private int _limit = MaxList; // Lowered by Shrink. Texts may use 16 bytes for each entry allowed here.

        /// <summary>Loads the remembered sizes. A missing or damaged file only means starting from the normal sizes.</summary>
        public LayoutSizes(string folder)
        {
            _path = Path.Combine(folder, "sizes.txt");
            try
            {
                foreach (var line in File.ReadAllLines(_path))
                {
                    var eq = line.IndexOf('=');
                    if (eq > 0 && int.TryParse(line.Substring(eq + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var size))
                        _learned[line.Substring(0, eq)] = size;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>How many entries a list gets.</summary>
        public int ListSlots(string path) => Math.Min(_limit, Wanted("list ", path));

        /// <summary>How many bytes a text gets, including the zero at its end.</summary>
        public int TextLength(string name) => Math.Min(_limit * (MaxText / MaxList), Wanted("text ", name));

        /// <summary>Halves the largest sizes allowed, for a layout too big for one packet. False if they cannot get smaller.</summary>
        public bool Shrink() => (_limit /= 2) > 0;

        /// <summary>
        /// Remembers every list and text that did not fit. Returns what grew, for the log, or null if nothing did.
        /// </summary>
        public string Learn(Readings readings, SimHubDefinition definition)
        {
            var grown = new SortedSet<string>();
            void Need(string kind, string path, int size)
            {
                if (size <= Wanted(kind, path)) return;
                var name = EntryNumber.Replace(path, "");
                _learned[kind + name] = size;
                grown.Add($"{name} ({size})");
            }
            foreach (var (path, count) in readings.Overflows()) Need("list ", path, Math.Min(MaxList, (count + 7) / 8 * 8)); // In steps of 8, so it rarely changes.
            foreach (var s in definition.Slots.Where(s => s.Needed > 0))
            {
                var size = 64;
                while (size < s.Needed && size < MaxText) size *= 2;
                Need("text ", s.Name, size);
            }
            if (grown.Count == 0) return null;
            try { File.WriteAllLines(_path, _learned.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value.ToString(CultureInfo.InvariantCulture))); }
            catch (IOException) { }                 // Not saved: it is noticed again next time.
            catch (UnauthorizedAccessException) { }
            return string.Join(", ", grown);
        }

        // The remembered size, or the normal one if that is larger, before the limit.
        private int Wanted(string kind, string path)
        {
            var name = EntryNumber.Replace(path, "");
            var normal = kind == "list " ? NormalList(name) : NormalText(name);
            return _learned.TryGetValue(kind + name, out var size) ? Math.Max(normal, Math.Min(size, kind == "list " ? MaxList : MaxText)) : normal;
        }

        // These cover what the game normally sends.
        private static int NormalList(string name)
        {
            switch (name)
            {
                case "weapons.weapons": return 16;
                case "weapons.countermeasures": case "events.events": return 4;
                default: return 8;
            }
        }

        // Objective text and titles run longer than names.
        private static int NormalText(string name) =>
            name.EndsWith(".text", StringComparison.Ordinal) ? 256 : name.EndsWith(".title", StringComparison.Ordinal) ? 128 : 64;
    }
}
