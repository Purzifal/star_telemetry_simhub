// Turns each decoded game frame into a fixed, flat list of readings for SimHub.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace StarTelemetrySimHub
{
    /// <summary>What a reading holds, so it can be sent in a fixed binary layout.</summary>
    public enum ReadingKind
    {
        Float, Double, Int32, UInt32, Int64, UInt64, Bool, Text,
        Choice,       // An enum, as text without its prefix (GROUND).
        ChoiceNumber, // The same enum, as its number.
        Count         // How many entries the game sent in a list.
    }

    /// <summary>
    /// Turns the schema into a fixed, flat list of readings, and each frame into an array of values in that order.
    /// The names are worked out once; reading a frame makes no names. null means the game did not send it;
    /// 0, false and "" mean the game sent it as zero, off or empty.
    /// </summary>
    /// <remarks>
    /// Names follow the schema: nested fields are joined with dots (actor.vitals.health.current), list entries are
    /// numbered from 01 (weapons.weapons.01.name), and enums also get a "_number" reading. The same walk over the
    /// schema produces the names (once, at start) and the values (every frame), so they always line up by position.
    /// </remarks>
    public sealed class Readings
    {
        private const int MaxDepth = 12; // Stops a message that contains itself from going on for ever.
        private static readonly object True = true, False = false; // Shared boxed values, so they make no garbage.
        private readonly ProtoMessage _root;
        private readonly ProtoEnum _eventType; // events.events[].type, or null if this game version has no events.
        private readonly List<KeyValuePair<string, ReadingKind>> _kinds = new List<KeyValuePair<string, ReadingKind>>(); // Names in packet order.
        private readonly Dictionary<string, int> _index = new Dictionary<string, int>(); // Name to position.
        private readonly List<int> _listSlots = new List<int>(); // Entries per list, in the order they are met.
        private readonly List<string> _listPaths = new List<string>(); // The same lists' names.
        private readonly int[] _listNeeded; // The most entries sent for each list that did not fit, otherwise 0.

        // While reading a frame. Null while the names are being worked out.
        private object[] _o;
        private int _at, _list; // Next value position, next list in _listSlots.

        // Carried over between frames.
        private uint _contractRevision;
        private Node _contractDetails;
        private long _eventCount;
        private string _lastEvent = "";

        /// <param name="slots">How many entries each list always has; longer lists are cut.</param>
        public Readings(ProtoMessage root, Func<string, int> slots)
        {
            _root = root;
            _eventType = root.Find("events")?.Message?.Find("events")?.Message?.Find("type")?.Enum;
            Walk(null, slots); // _o is null: this pass records the names.
            _listNeeded = new int[_listSlots.Count];
        }

        /// <summary>Every reading and its kind, in packet order.</summary>
        public IReadOnlyList<KeyValuePair<string, ReadingKind>> Kinds => _kinds;

        /// <summary>The position of a reading in the value array, or -1.</summary>
        public int IndexOf(string name) => _index.TryGetValue(name, out var i) ? i : -1;

        /// <summary>Lists the game sent with more entries than fit, and the most it sent. Safe to call from any thread.</summary>
        public IEnumerable<(string Path, int Count)> Overflows()
        {
            for (var i = 0; i < _listNeeded.Length; i++)
                if (_listNeeded[i] > 0) yield return (_listPaths[i], _listNeeded[i]);
        }

        /// <summary>Nothing received.</summary>
        public object[] Empty() => new object[_kinds.Count];

        /// <summary>The values of one frame. The array is new and never changed afterwards, so it can be shared.</summary>
        /// <remarks>Only call from one thread at a time (the network thread).</remarks>
        public object[] Read(Node frame)
        {
            KeepContract(frame);
            _o = new object[_kinds.Count];
            _at = _list = 0;
            Walk(frame, null);
            var o = _o;
            _o = null; // Back to "no frame being read".
            return o;
        }

        /// <summary>Forgets what was carried over between frames. Call when the connection drops.</summary>
        public void Reset()
        {
            _contractDetails = null;
            _eventCount = 0;
            _lastEvent = "";
        }

        // True during the first walk, which records names instead of values.
        private bool Naming => _o == null;

        // The one place readings come out: records the name while naming, stores the value while reading a frame.
        private void Put(string name, ReadingKind kind, object value)
        {
            if (Naming) { _index[name] = _kinds.Count; _kinds.Add(new KeyValuePair<string, ReadingKind>(name, kind)); }
            else _o[_at++] = value;
        }

        // Names (only while naming) and values always come out in the same order.
        private void Walk(Node frame, Func<string, int> slots)
        {
            // "<part>.present" for each top-level part (vehicle, actor ...), so a dashboard can tell "not in a vehicle" from zeros.
            foreach (var f in _root.Fields.Where(f => f.Message != null && !f.Repeated))
                Put(Naming ? f.Name + ".present" : null, ReadingKind.Bool, frame != null && frame.ContainsKey(f.Name) ? True : False);
            Flatten(_root, frame, "", 0, slots);
            if (_eventType == null) return;
            // Events are counted and the last one kept, since each one is only in a single frame.
            if (frame?.Child("events")?.Value<List<object>>("events", null) is List<object> sent)
                foreach (var e in sent.OfType<Node>())
                {
                    _eventCount++;
                    _lastEvent = _eventType.Text(e.Value("type", 0));
                }
            Put("events.last", ReadingKind.Text, _lastEvent);
            Put("events.total", ReadingKind.Int64, _eventCount);
        }

        // Every field of a message, in schema order. Names are only built while naming (path is null otherwise).
        private void Flatten(ProtoMessage type, Node node, string prefix, int depth, Func<string, int> slots)
        {
            if (depth > MaxDepth) return;
            foreach (var f in type.Fields)
            {
                var path = Naming ? prefix + f.Name : null;
                object value = null;
                var sent = node != null && node.TryGetValue(f.Name, out value);
                if (!f.Repeated)
                {
                    // Says whether an optional reading was sent, since a fixed layout cannot hold "nothing".
                    if (f.Optional) Put(Naming ? path + ".present" : null, ReadingKind.Bool, node == null ? null : sent ? True : False);
                    // Zero, off and empty are never sent, so a plain value that is missing is one of those.
                    if (node != null && !sent && !f.Optional && f.Message == null) value = ProtoWire.Default(f);
                    One(f, value, path, depth, slots);
                    continue;
                }

                // A list: its count, then a fixed number of entries. Missing entries stay null; extra ones are cut.
                var list = value as List<object>;
                Put(Naming ? path + ".count" : null, ReadingKind.Count, node == null ? null : (object)(list?.Count ?? 0));
                int count;
                if (Naming) { _listSlots.Add(count = slots(path)); _listPaths.Add(path); } // Asked once, by name, then remembered by position.
                else
                {
                    count = _listSlots[_list];
                    if (list?.Count > Math.Max(count, _listNeeded[_list])) _listNeeded[_list] = list.Count; // Too long: more room next time.
                    _list++;
                }
                for (var i = 0; i < count; i++)
                    One(f, list != null && i < list.Count ? list[i] : null, Naming ? path + "." + (i + 1).ToString("00", CultureInfo.InvariantCulture) : null, depth, slots);
            }
        }

        // One value: a nested message (walked into), an enum (text and number) or a plain value.
        private void One(ProtoField f, object value, string path, int depth, Func<string, int> slots)
        {
            if (f.Message != null) Flatten(f.Message, value as Node, Naming ? path + "." : null, depth + 1, slots);
            else if (f.Enum != null)
            {
                Put(path, ReadingKind.Choice, value == null ? null : f.Enum.Text((int)value));
                Put(Naming ? path + "_number" : null, ReadingKind.ChoiceNumber, value);
            }
            else Put(path, KindOf(f), value);
        }

        // The reading kind for a plain protobuf type. sint and sfixed types decode to the same .NET types as int.
        private static ReadingKind KindOf(ProtoField f)
        {
            switch (f.TypeName)
            {
                case "float": return ReadingKind.Float;
                case "double": return ReadingKind.Double;
                case "int32": case "sint32": case "sfixed32": return ReadingKind.Int32;
                case "uint32": case "fixed32": return ReadingKind.UInt32;
                case "int64": case "sint64": case "sfixed64": return ReadingKind.Int64;
                case "uint64": case "fixed64": return ReadingKind.UInt64;
                case "bool": return ReadingKind.Bool;
                default: return ReadingKind.Text; // string, bytes
            }
        }

        // The game sends contract details once per revision, so keep them until the revision changes.
        // Puts the kept details back into frames that lack them, before the frame is read.
        private void KeepContract(Node frame)
        {
            var contract = frame.Child("actor")?.Child("state")?.Child("tracked_contract");
            if (contract == null) return;
            var revision = contract.Value("revision", 0u);
            if (contract.Child("details") is Node details) { _contractRevision = revision; _contractDetails = details; }
            else if (_contractDetails != null && revision == _contractRevision) contract["details"] = _contractDetails;
        }
    }
}
