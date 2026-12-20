using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using StarTelemetrySimHub;

/// <summary>
/// For the test only: reads .proto text, to check the schema the bridge reads from the game against the .proto
/// file made from the same game. Returns the telemetry frame message.
/// </summary>
internal static class ProtoText
{
    private static readonly Regex Token = new Regex(
        @"\G(?:\s+|//[^\n]*|/\*.*?\*/|(?<t>""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'|[\w.+-]+|[{}()\[\]<>=;,:/]))", RegexOptions.Singleline);
    private static readonly HashSet<string> Scalars = new HashSet<string>
        { "double", "float", "int32", "int64", "uint32", "uint64", "sint32", "sint64", "fixed32", "fixed64", "sfixed32", "sfixed64", "bool", "string", "bytes" };

    public static ProtoMessage Frame(string text)
    {
        var tokens = new List<string>();
        for (var at = 0; at < text.Length;)
        {
            var m = Token.Match(text, at);
            if (!m.Success) throw new FormatException("Unreadable proto at " + at);
            if (m.Groups["t"].Success) tokens.Add(m.Groups["t"].Value);
            at += m.Length;
        }
        var i = 0;
        string Next() => tokens[i++];
        string Peek() => i < tokens.Count ? tokens[i] : "";
        string Scoped(string scope, string name) => scope.Length == 0 ? name : scope + "." + name;
        void Skip() { for (var depth = 0; ;) { var t = Next(); if (t == "{") depth++; else if (t == "}" && --depth == 0) { if (Peek() == ";") i++; return; } else if (t == ";" && depth == 0) return; } }
        void Options() { if (Peek() != "[") return; for (var depth = 0; ;) { var t = Next(); if (t == "[") depth++; else if (t == "]" && --depth == 0) return; } }

        var messages = new Dictionary<string, ProtoMessage>();
        var enums = new Dictionary<string, ProtoEnum>();
        var unresolved = new List<(ProtoMessage, ProtoField)>();
        string package = "", output = null, service = null;

        void Enum(string scope)
        {
            var e = new ProtoEnum { FullName = Scoped(scope, Next()) };
            enums[e.FullName] = e;
            Next(); // {
            for (string t; (t = Next()) != "}";)
            {
                if (t == ";") continue;
                if (t == "option" || t == "reserved") { Skip(); continue; }
                Next(); // =
                var n = int.Parse(Next(), CultureInfo.InvariantCulture);
                if (!e.Names.ContainsKey(n)) e.Names[n] = t;
                Options();
                Next(); // ;
            }
        }
        void Body(ProtoMessage m, bool oneof)
        {
            for (string t; (t = Next()) != "}";)
            {
                switch (t)
                {
                    case ";": continue;
                    case "option": case "reserved": case "extensions": Skip(); continue;
                    case "message": Message(m.FullName); continue;
                    case "enum": Enum(m.FullName); continue;
                    case "oneof": Next(); Next(); Body(m, true); continue;
                }
                var f = new ProtoField { Optional = oneof || t == "optional", Repeated = t == "repeated" };
                if (t == "optional" || t == "repeated") t = Next();
                f.TypeName = t;
                f.Name = Next();
                Next(); // =
                f.Number = int.Parse(Next(), CultureInfo.InvariantCulture);
                Options();
                Next(); // ;
                m.Add(f);
                if (!Scalars.Contains(f.TypeName)) unresolved.Add((m, f));
            }
        }
        void Message(string scope)
        {
            var m = new ProtoMessage { FullName = Scoped(scope, Next()) };
            messages[m.FullName] = m;
            Next(); // {
            Body(m, false);
        }
        string RpcType() { Next(); if (Peek() == "stream") i++; var type = Next(); Next(); return type; }

        while (i < tokens.Count)
        {
            switch (Next())
            {
                case "package": package = Next(); Next(); break;
                case "message": Message(package); break;
                case "enum": Enum(package); break;
                case "service":
                    var name = Next();
                    Next(); // {
                    for (string t; (t = Next()) != "}";)
                    {
                        if (t != "rpc") { if (t != ";") Skip(); continue; }
                        var rpc = Next();
                        RpcType();
                        Next(); // returns
                        var o = RpcType();
                        if (Peek() == "{") Skip(); else Next();
                        if (name == "GameTelemetryService" && rpc == "TelemetryStream") (service, output) = (Scoped(package, name), o);
                    }
                    break;
                case ";": break;
                default: Skip(); break;
            }
        }

        T Lookup<T>(Dictionary<string, T> all, string scope, string name) where T : class
        {
            if (name.StartsWith(".")) return all.TryGetValue(name.Substring(1), out var exact) ? exact : null;
            while (true)
            {
                if (all.TryGetValue(Scoped(scope, name), out var hit)) return hit;
                if (scope.Length == 0) return null;
                var dot = scope.LastIndexOf('.');
                scope = dot < 0 ? "" : scope.Substring(0, dot);
            }
        }
        foreach (var (owner, f) in unresolved)
        {
            f.Message = Lookup(messages, owner.FullName, f.TypeName);
            if (f.Message == null) f.Enum = Lookup(enums, owner.FullName, f.TypeName);
        }
        return Lookup(messages, service, output);
    }
}
