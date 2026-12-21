// The telemetry schema (what the game's messages contain) and a decoder for the game's binary messages.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace StarTelemetrySimHub
{
    /// <summary>One field of a message, as the schema describes it.</summary>
    public sealed class ProtoField
    {
        public string Name;      // For example "speed".
        public string TypeName;  // "float", "string" and so on, or the name of a message or enum type.
        public int Number;       // The field's number on the wire.
        public bool Repeated;    // A list.
        public bool Optional;    // The game can leave it out, and that means "not sent" rather than zero.
        public ProtoMessage Message; // Set when the type is a message.
        public ProtoEnum Enum;       // Set when the type is an enum.
    }

    /// <summary>A message type: a named set of fields.</summary>
    public sealed class ProtoMessage
    {
        public string FullName; // With its package, for example sc.game.telemetry.v1.TelemetryFrame.
        public readonly List<ProtoField> Fields = new List<ProtoField>();                         // In the schema's order.
        public readonly Dictionary<int, ProtoField> ByNumber = new Dictionary<int, ProtoField>(); // For decoding.

        /// <summary>The field with this name, or null.</summary>
        public ProtoField Find(string name) => Fields.FirstOrDefault(f => f.Name == name);

        /// <summary>Adds a field to both lists.</summary>
        public void Add(ProtoField f)
        {
            Fields.Add(f);
            ByNumber[f.Number] = f;
        }
    }

    /// <summary>An enum type: numbers with names.</summary>
    public sealed class ProtoEnum
    {
        public string FullName;
        public readonly Dictionary<int, string> Names = new Dictionary<int, string>();
        private readonly Dictionary<int, string> _texts = new Dictionary<int, string>(); // Text() results, worked out once each.

        /// <summary>Value name without the shared prefix: VEHICLE_TYPE_GROUND becomes GROUND. Worked out once per value.</summary>
        /// <remarks>Protobuf style puts the enum's name in front of every value; it adds nothing on a dashboard.
        /// A number the schema does not know (a newer game) comes back as the number itself.
        /// Only call from one thread at a time (the network thread).</remarks>
        public string Text(int number)
        {
            if (_texts.TryGetValue(number, out var text)) return text;
            if (!Names.TryGetValue(number, out var name)) text = number.ToString(CultureInfo.InvariantCulture);
            else
            {
                // VehicleType -> VEHICLE_TYPE_ : split at each lower-to-upper change, upper case, add "_".
                var simple = FullName.Substring(FullName.LastIndexOf('.') + 1);
                var prefix = Regex.Replace(simple, "(?<=[a-z0-9])(?=[A-Z])", "_").ToUpperInvariant() + "_";
                text = name.StartsWith(prefix, StringComparison.Ordinal) && name.Length > prefix.Length ? name.Substring(prefix.Length) : name;
            }
            return _texts[number] = text;
        }
    }

    /// <summary>
    /// The telemetry schema, read from the compiled descriptors stored inside StarCitizen.exe.
    /// Only the TelemetryStream part is kept: the bridge sends nothing to the game.
    /// </summary>
    /// <remarks>
    /// The stored descriptors are themselves protobuf messages (Google's descriptor.proto), so they are decoded with the
    /// same decoder as the game's frames, using a small hand-built description of descriptor.proto.
    /// </remarks>
    public sealed class ProtoSchema
    {
        private const string ServiceName = "GameTelemetryService";
        // descriptor.proto's type numbers (FieldDescriptorProto.Type) to type names. 10 group, 11 message, 14 enum are named types.
        private static readonly string[] TypeNames = { "", "double", "float", "int64", "uint64", "int32", "fixed64", "fixed32", "bool",
            "string", "group", "message", "bytes", "uint32", "enum", "sfixed32", "sfixed64", "sint32", "sint64" };
        private static readonly ProtoMessage FileDescriptor = DescriptorLayout(); // Built once for the whole program.

        private readonly Dictionary<string, ProtoMessage> _messages = new Dictionary<string, ProtoMessage>(); // By full name.
        private readonly Dictionary<string, ProtoEnum> _enums = new Dictionary<string, ProtoEnum>();          // By full name.
        private readonly List<(ProtoMessage Owner, ProtoField Field)> _unresolved = new List<(ProtoMessage, ProtoField)>(); // Named types to look up at the end.

        /// <summary>The full name of the telemetry service, for example sc.game.telemetry.v1.GameTelemetryService.</summary>
        public string Service { get; private set; }
        /// <summary>One telemetry frame.</summary>
        public ProtoMessage Frame { get; private set; }

        // The parts of Google's descriptor.proto needed to read a stored schema. Field numbers are descriptor.proto's own.
        private static ProtoMessage DescriptorLayout()
        {
            ProtoMessage M(string name) => new ProtoMessage { FullName = "google.protobuf." + name };
            // A field; with a message type it is a list, which is all descriptor.proto needs here.
            void F(ProtoMessage m, int number, string name, string type, ProtoMessage message = null) =>
                m.Add(new ProtoField { Number = number, Name = name, TypeName = type ?? message.FullName, Message = message, Repeated = message != null });
            ProtoMessage file = M("FileDescriptorProto"), msg = M("DescriptorProto"), field = M("FieldDescriptorProto"), en = M("EnumDescriptorProto"),
                value = M("EnumValueDescriptorProto"), service = M("ServiceDescriptorProto"), method = M("MethodDescriptorProto");
            F(file, 1, "name", "string"); F(file, 2, "package", "string"); F(file, 4, "message_type", null, msg);
            F(file, 5, "enum_type", null, en); F(file, 6, "service", null, service);
            F(msg, 1, "name", "string"); F(msg, 2, "field", null, field); F(msg, 3, "nested_type", null, msg); F(msg, 4, "enum_type", null, en);
            F(field, 1, "name", "string"); F(field, 3, "number", "int32"); F(field, 4, "label", "int32"); F(field, 5, "type", "int32");
            F(field, 6, "type_name", "string"); F(field, 9, "oneof_index", "int32"); F(field, 17, "proto3_optional", "bool");
            F(en, 1, "name", "string"); F(en, 2, "value", null, value);
            F(value, 1, "name", "string"); F(value, 2, "number", "int32");
            F(service, 1, "name", "string"); F(service, 2, "method", null, method);
            F(method, 1, "name", "string"); F(method, 2, "input_type", "string"); F(method, 3, "output_type", "string");
            return file;
        }

        /// <summary>Reads the schema from compiled descriptors (FileDescriptorProto bytes).</summary>
        /// <exception cref="FormatException">The descriptors are not a Star Citizen telemetry schema, or a type is missing.</exception>
        public static ProtoSchema FromDescriptors(IEnumerable<byte[]> files)
        {
            var schema = new ProtoSchema();
            string stream = null, output = null; // The service's full name and the stream's frame type.
            foreach (var bytes in files)
            {
                var f = ProtoWire.Decode(bytes, FileDescriptor);
                var package = f.Value("package", "");
                foreach (var m in Items(f, "message_type")) schema.AddMessage(package, m);
                foreach (var e in Items(f, "enum_type")) schema.AddEnum(package, e);
                foreach (var s in Items(f, "service").Where(s => s.Value("name", "") == ServiceName))
                    foreach (var r in Items(s, "method").Where(r => r.Value("name", "") == "TelemetryStream"))
                        (stream, output) = (Scoped(package, ServiceName), r.Value("output_type", ""));
            }
            if (stream == null) throw new FormatException($"This is not a Star Citizen telemetry schema: it has no {ServiceName} with a TelemetryStream.");
            // Now that every type is known, link each field to its message or enum type.
            foreach (var (owner, f) in schema._unresolved)
            {
                f.Message = Lookup(schema._messages, owner.FullName, f.TypeName);
                if (f.Message == null) f.Enum = Lookup(schema._enums, owner.FullName, f.TypeName);
                if (f.Message == null && f.Enum == null) throw new FormatException($"The type '{f.TypeName}' used by {owner.FullName}.{f.Name} is not defined.");
            }
            schema._unresolved.Clear(); // Not needed any more.
            schema.Service = stream;
            schema.Frame = Lookup(schema._messages, stream, output) ?? throw new FormatException("The telemetry frame is not defined.");
            return schema;
        }

        /// <summary>True if the bytes are a descriptor that defines something.</summary>
        /// <exception cref="InvalidDataException">The bytes are not protobuf at all.</exception>
        public static bool IsDescriptor(byte[] bytes)
        {
            var f = ProtoWire.Decode(bytes, FileDescriptor);
            return f.ContainsKey("message_type") || f.ContainsKey("enum_type") || f.ContainsKey("service");
        }

        // The messages in a list field, or none.
        private static IEnumerable<Node> Items(Node n, string name) => n.Value(name, (List<object>)null)?.OfType<Node>() ?? Enumerable.Empty<Node>();
        // "package" + "." + "name", or just "name" with no package.
        private static string Scoped(string scope, string name) => scope.Length == 0 ? name : scope + "." + name;

        // Adds a message type, and the types nested inside it, from a DescriptorProto.
        private void AddMessage(string scope, Node d)
        {
            var m = new ProtoMessage { FullName = Scoped(scope, d.Value("name", "")) };
            _messages[m.FullName] = m;
            foreach (var x in Items(d, "field"))
            {
                var type = x.Value("type", 0);
                var f = new ProtoField
                {
                    Name = x.Value("name", ""),
                    Number = x.Value("number", 0),
                    Repeated = x.Value("label", 0) == 3, // LABEL_REPEATED
                    // Marked optional in proto3, or part of a oneof: either way "missing" means "not sent".
                    Optional = x.Value("proto3_optional", false) || x.ContainsKey("oneof_index"),
                    TypeName = type == 11 || type == 14 || type == 10 ? x.Value("type_name", "") : type > 0 && type < TypeNames.Length ? TypeNames[type] : "?"
                };
                m.Add(f);
                if (type == 11 || type == 14 || type == 10) _unresolved.Add((m, f)); // A named type: look it up later.
            }
            foreach (var n in Items(d, "nested_type")) AddMessage(m.FullName, n);
            foreach (var e in Items(d, "enum_type")) AddEnum(m.FullName, e);
        }

        // Adds an enum type from an EnumDescriptorProto. If two names share a number (an alias), the first one is kept.
        private void AddEnum(string scope, Node d)
        {
            var e = new ProtoEnum { FullName = Scoped(scope, d.Value("name", "")) };
            _enums[e.FullName] = e;
            foreach (var v in Items(d, "value"))
                if (!e.Names.ContainsKey(v.Value("number", 0))) e.Names[v.Value("number", 0)] = v.Value("name", "");
        }

        // Protobuf scoping: look in the innermost scope first, then outwards. A leading "." means a full name.
        private static T Lookup<T>(Dictionary<string, T> all, string scope, string name) where T : class
        {
            if (name.StartsWith(".", StringComparison.Ordinal)) return all.TryGetValue(name.Substring(1), out var exact) ? exact : null;
            while (true)
            {
                if (all.TryGetValue(Scoped(scope, name), out var hit)) return hit;
                if (scope.Length == 0) return null;
                var dot = scope.LastIndexOf('.');
                scope = dot < 0 ? "" : scope.Substring(0, dot);
            }
        }
    }

    /// <summary>A decoded message: field name to value. Nested messages are Nodes, repeated fields are List&lt;object&gt;.</summary>
    /// <remarks>A field that was not sent is simply not in the dictionary.</remarks>
    public sealed class Node : Dictionary<string, object>
    {
        /// <summary>A nested message, or null if it was not sent.</summary>
        public Node Child(string name) => TryGetValue(name, out var v) ? v as Node : null;
        /// <summary>A value of the given type, or "missing" if it was not sent or has another type.</summary>
        public T Value<T>(string name, T missing) => TryGetValue(name, out var v) && v is T t ? t : missing;
    }

    /// <summary>Same bits, other type: numbers to and from their raw bytes without making byte arrays.</summary>
    [StructLayout(LayoutKind.Explicit)]
    internal struct Bits
    {
        [FieldOffset(0)] public float F;
        [FieldOffset(0)] public uint U32;
        [FieldOffset(0)] public double D;
        [FieldOffset(0)] public ulong U64;
    }

    /// <summary>Reads protobuf's wire format using a schema loaded at run time.</summary>
    /// <remarks>
    /// Protobuf's binary format is a list of fields, each a tag (field number and wire type) followed by its value:
    /// wire type 0 a variable-length number, 1 eight bytes, 5 four bytes, 2 a length and that many bytes (text, a
    /// nested message or a packed list). Fields the schema does not know are skipped, so a newer game still works.
    /// </remarks>
    public static class ProtoWire
    {
        private static readonly object True = true, False = false;

        /// <summary>Yes or no as a shared object, so these values make no garbage.</summary>
        public static object Box(bool value) => value ? True : False;

        /// <param name="unknown">Collects "Message #number" for fields the schema does not have.</param>
        /// <exception cref="InvalidDataException">The bytes are damaged or not protobuf.</exception>
        public static Node Decode(byte[] data, ProtoMessage type, ISet<string> unknown = null)
        {
            var node = new Node();
            Merge(node, data, 0, data.Length, type, unknown, 0);
            return node;
        }

        // The type's name without its package, for messages about unknown fields.
        private static string Simple(ProtoMessage type) => type.FullName.Substring(type.FullName.LastIndexOf('.') + 1);

        // Decodes d[i..end) into node. Only called with ranges checked to fit, so it never reads outside the data.
        private static void Merge(Node node, byte[] d, int i, int end, ProtoMessage type, ISet<string> unknown, int depth)
        {
            if (depth > 50) throw new InvalidDataException("Message nested too deeply."); // Protects against damaged data.
            while (i < end)
            {
                // Read the tag and the raw value, whatever the field turns out to be.
                var tag = Varint(d, ref i, end);
                int wire = (int)(tag & 7), number = (int)(tag >> 3), start = i, size = 0;
                ulong raw = 0;
                switch (wire)
                {
                    case 0: raw = Varint(d, ref i, end); break;
                    case 1: raw = Fixed(d, ref i, end, 8); break;
                    case 5: raw = Fixed(d, ref i, end, 4); break;
                    case 2:
                        var length = Varint(d, ref i, end);
                        if (length > (ulong)(end - i)) throw new InvalidDataException("Truncated message.");
                        start = i;
                        size = (int)length;
                        i += size;
                        break;
                    default: throw new InvalidDataException("Unsupported wire type " + wire + "."); // 3 and 4 (groups) are long gone.
                }
                // A field this schema does not know: skip it, but note it so the window can mention it.
                if (!type.ByNumber.TryGetValue(number, out var f)) { unknown?.Add(Simple(type) + " #" + number); continue; }

                // A field whose wire type does not fit the schema (the game changed its type): skip it too.
                var lengthPrefixed = f.Message != null || f.TypeName == "string" || f.TypeName == "bytes";
                var expected = lengthPrefixed ? 2 : ScalarWire(f);
                var packed = f.Repeated && !lengthPrefixed && wire == 2; // A list of numbers in one length-prefixed block.
                if (wire != expected && !packed) { unknown?.Add(Simple(type) + "." + f.Name + " (changed type)"); continue; }

                // Lists collect their entries over every occurrence of the field.
                List<object> list = null;
                if (f.Repeated)
                {
                    if (!node.TryGetValue(f.Name, out var existing)) node[f.Name] = existing = new List<object>();
                    list = (List<object>)existing;
                }
                if (packed)
                {
                    for (var p = start; p < start + size;)
                        list.Add(Scalar(expected == 0 ? Varint(d, ref p, start + size) : Fixed(d, ref p, start + size, expected == 1 ? 8 : 4), f));
                    continue;
                }

                object value;
                if (f.Message != null)
                {
                    // Protobuf merges a non-repeated message that appears twice.
                    var child = (f.Repeated ? null : node.Child(f.Name)) ?? new Node();
                    Merge(child, d, start, start + size, f.Message, unknown, depth + 1);
                    value = child;
                }
                else if (f.TypeName == "string") value = Encoding.UTF8.GetString(d, start, size);
                else if (f.TypeName == "bytes") value = BitConverter.ToString(d, start, size); // As hex text: dashboards cannot show raw bytes.
                else value = Scalar(raw, f);

                if (list != null) list.Add(value); else node[f.Name] = value; // A repeated plain field: the last one wins.
            }
        }

        // The wire type a plain (non-list) field of this type uses.
        private static int ScalarWire(ProtoField f)
        {
            if (f.Enum != null) return 0;
            switch (f.TypeName)
            {
                case "double": case "fixed64": case "sfixed64": return 1;
                case "float": case "fixed32": case "sfixed32": return 5;
                default: return 0;
            }
        }

        // Turns the raw bits into the field's .NET type.
        private static object Scalar(ulong raw, ProtoField f)
        {
            if (f.Enum != null) return (int)raw;
            switch (f.TypeName)
            {
                case "double": return new Bits { U64 = raw }.D;
                // Rounded so 0.3 does not show as 0.300000011920929.
                case "float": return Math.Round(new Bits { U32 = (uint)raw }.F, 6);
                case "int32": case "sfixed32": return (int)raw;
                case "int64": case "sfixed64": return (long)raw;
                case "uint32": case "fixed32": return (uint)raw;
                case "uint64": case "fixed64": return raw;
                // "ZigZag" encoding: 0, -1, 1, -2, 2 ... stored as 0, 1, 2, 3, 4 ... so small negatives stay short.
                case "sint32": return (int)((uint)raw >> 1) ^ -(int)(raw & 1);
                case "sint64": return (long)(raw >> 1) ^ -(long)(raw & 1);
                case "bool": return Box(raw != 0);
                default: throw new InvalidDataException("Unknown type " + f.TypeName + ".");
            }
        }

        /// <summary>What an unset, non-optional field means in proto3.</summary>
        // proto3 does not send zero, false or "", so a plain field that is missing has that value.
        public static object Default(ProtoField f) => f.TypeName == "string" || f.TypeName == "bytes" ? "" : Scalar(0, f);

        // A 4- or 8-byte little-endian number.
        private static ulong Fixed(byte[] d, ref int i, int end, int size)
        {
            if (size > end - i) throw new InvalidDataException("Truncated message.");
            var v = size == 8 ? BitConverter.ToUInt64(d, i) : BitConverter.ToUInt32(d, i);
            i += size;
            return v;
        }

        /// <summary>A variable-length number: 7 bits per byte, low bits first, top bit set on all but the last byte. At most 10 bytes.</summary>
        /// <exception cref="InvalidDataException">It runs past the end, or is too long.</exception>
        internal static ulong Varint(byte[] d, ref int i, int end)
        {
            ulong value = 0;
            for (var shift = 0; shift < 70; shift += 7)
            {
                if (i >= end) throw new InvalidDataException("Truncated message.");
                var b = d[i++];
                value |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80) return value;
            }
            throw new InvalidDataException("Bad number.");
        }
    }
}
