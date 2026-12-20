// Finds the running game and reads the telemetry layout that is stored inside StarCitizen.exe.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace StarTelemetrySimHub
{
    /// <summary>
    /// Finds the running game and reads the telemetry schema stored inside StarCitizen.exe, so no .proto file is needed
    /// and a game update is picked up by itself. The same method as sc_telemetry_frame.py in sc_telemetry_demo.
    /// Only the file on disk is read; the running game is never touched.
    /// </summary>
    /// <remarks>
    /// Programs built with gRPC carry their schema as compiled "FileDescriptorProto" records. Each one starts with its
    /// file name (field 1, tag byte 0x0A, then a one-byte length), and the telemetry files are all named
    /// "sc/game/telemetry/....proto". So the exe is searched for that name, and each record is cut out from the tag
    /// byte up to the point where the bytes stop looking like a FileDescriptorProto.
    /// </remarks>
    public static class GameSchema
    {
        private static readonly byte[] Prefix = Encoding.ASCII.GetBytes("sc/game/telemetry/");          // Start of every telemetry schema file name.
        private static readonly byte[] VersionKey = Encoding.Unicode.GetBytes("VS_VERSION_INFO");       // Start of the exe's version resource.
        private static readonly byte[] VersionSignature = { 0xBD, 0x04, 0xEF, 0xFE };                   // VS_FIXEDFILEINFO signature 0xFEEF04BD.

        // FileDescriptorProto field number to allowed wire types (0 varint, 2 length-prefixed). The first other field ends it.
        // Fields: 1 name, 2 package, 3 dependency, 4 message_type, 5 enum_type, 6 service, 7 extension, 8 options,
        // 9 source_code_info, 10 public_dependency, 11 weak_dependency, 12 syntax, 14 edition.
        private static readonly Dictionary<int, int[]> WireTypes = new Dictionary<int, int[]>
        {
            [1] = new[] { 2 }, [2] = new[] { 2 }, [3] = new[] { 2 }, [4] = new[] { 2 }, [5] = new[] { 2 }, [6] = new[] { 2 },
            [7] = new[] { 2 }, [8] = new[] { 2 }, [9] = new[] { 2 }, [10] = new[] { 0, 2 }, [11] = new[] { 0, 2 }, [12] = new[] { 2 }, [14] = new[] { 0 }
        };

        /// <summary>The running game, or null. Dispose it when done.</summary>
        public static GameProcess FindRunningGame()
        {
            foreach (var p in Process.GetProcessesByName("StarCitizen"))
                using (p) // Process objects hold handles: always release them.
                {
                    var handle = OpenProcess(QueryLimited, false, p.Id); // Only permission to read its path and whether it is still running.
                    if (handle == IntPtr.Zero) continue; // Not allowed, or it just closed.
                    var path = new StringBuilder(32768); // Long enough for any Windows path.
                    var size = path.Capacity;
                    if (QueryFullProcessImageName(handle, 0, path, ref size)) return new GameProcess(path.ToString(), handle); // The handle now belongs to GameProcess.
                    CloseHandle(handle);
                }
            return null;
        }

        /// <summary>The running game: its exe path, and a cheap check that it is still running.</summary>
        /// <remarks>
        /// Holds one Windows handle with the least possible access. Checking the exit code is a single system call,
        /// much cheaper than listing every running program. Dispose closes the handle; the finalizer is a safety net.
        /// </remarks>
        public sealed class GameProcess : IDisposable
        {
            private IntPtr _handle;

            /// <summary>Full path of the running StarCitizen.exe (LIVE, PTU and so on).</summary>
            public string Path { get; }

            internal GameProcess(string path, IntPtr handle) { Path = path; _handle = handle; }

            /// <summary>True while the game is still running.</summary>
            public bool Running => _handle != IntPtr.Zero && GetExitCodeProcess(_handle, out var code) && code == StillActive;

            public void Dispose()
            {
                if (_handle != IntPtr.Zero) CloseHandle(_handle);
                _handle = IntPtr.Zero;
                GC.SuppressFinalize(this); // Already closed: the finalizer has nothing left to do.
            }

            ~GameProcess() { if (_handle != IntPtr.Zero) CloseHandle(_handle); }
        }

        /// <summary>Reads the schema, using a saved copy if this exact file was read before.</summary>
        /// <remarks>
        /// The saved copy is named after the exe's size and time, so a game update (a different file) is read again by
        /// itself. Reading the exe takes about 0.2 s; the saved copy about 10 ms.
        /// </remarks>
        public static (ProtoSchema Schema, string Version) Load(string exePath, string cacheFolder)
        {
            var info = new FileInfo(exePath);
            var cache = Path.Combine(cacheFolder, $"schema-{info.Length}-{info.LastWriteTimeUtc.Ticks}.bin");
            if (File.Exists(cache))
                try
                {
                    var (version, files) = ReadCache(cache);
                    return (ProtoSchema.FromDescriptors(files), version);
                }
                catch (Exception e) when (e is IOException || e is FormatException || e is InvalidDataException || e is EndOfStreamException) { } // Damaged: read the exe again.

            var (v, descriptors) = Extract(exePath);
            if (descriptors.Count == 0) throw new InvalidDataException("No telemetry schema was found in " + exePath);
            var schema = ProtoSchema.FromDescriptors(descriptors); // Check it reads before saving it.
            Directory.CreateDirectory(cacheFolder);
            foreach (var old in Directory.GetFiles(cacheFolder, "schema-*.bin")) File.Delete(old); // Only the latest game is kept.
            WriteCache(cache, v, descriptors);
            return (schema, v);
        }

        // Saved copy layout: version string, number of files, then each file as length + bytes.
        private static (string, List<byte[]>) ReadCache(string path)
        {
            using (var r = new BinaryReader(File.OpenRead(path)))
            {
                var version = r.ReadString();
                var files = Enumerable.Range(0, r.ReadInt32()).Select(_ => r.ReadBytes(r.ReadInt32())).ToList();
                return (version, files);
            }
        }

        private static void WriteCache(string path, string version, List<byte[]> files)
        {
            using (var w = new BinaryWriter(File.Create(path)))
            {
                w.Write(version);
                w.Write(files.Count);
                foreach (var f in files) { w.Write(f.Length); w.Write(f); }
            }
        }

        /// <summary>The file version and every embedded telemetry schema file.</summary>
        public static (string Version, List<byte[]> Files) Extract(string exePath)
        {
            var hits = new List<long>(); // File positions of "sc/game/telemetry/".
            long versionAt = -1;         // File position of the version resource.
            // Shared read access, so this works while the game (or the launcher) has the file open.
            using (var file = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
            {
                // Search in 4 MB blocks, overlapping so nothing on a boundary is missed. Small blocks keep the peak
                // memory of this 32-bit program low; the speed is the same.
                var block = new byte[4 << 20];
                const int overlap = 64; // Longer than anything searched for.
                long start = 0;         // File position of block[0].
                int kept = 0;           // Bytes carried over from the end of the previous block.
                while (true)
                {
                    var read = file.Read(block, kept, block.Length - kept);
                    var length = kept + read;
                    if (length == 0) break;
                    // The name comes 2 bytes after the record's start (tag and length), so hits before byte 2 cannot be whole.
                    foreach (var i in Find(block, length, Prefix)) if (i >= 2) hits.Add(start + i);
                    foreach (var i in Find(block, length, VersionKey)) versionAt = start + i;
                    if (read == 0) break; // End of file.
                    kept = Math.Min(overlap, length);
                    Buffer.BlockCopy(block, length - kept, block, 0, kept);
                    start += length - kept;
                }
                hits = hits.Distinct().ToList(); // The overlap can find the same place twice.

                // The version: the four 16-bit numbers of VS_FIXEDFILEINFO's FileVersion (for example 5.0.205.33738).
                var version = "unknown";
                if (versionAt >= 0)
                {
                    var tail = new byte[256];
                    var length = ReadAt(file, versionAt, tail);
                    var sig = Find(tail, length, VersionSignature).FirstOrDefault(-1);
                    if (sig >= 0 && sig + 16 <= length)
                    {
                        uint ms = BitConverter.ToUInt32(tail, sig + 8), ls = BitConverter.ToUInt32(tail, sig + 12);
                        version = $"{ms >> 16}.{ms & 0xFFFF}.{ls >> 16}.{ls & 0xFFFF}";
                    }
                }

                // Cut out each schema record. One file can be found more than once; the first good copy wins.
                var files = new Dictionary<string, byte[]>();
                block = null; // Done with it: let it go before the next buffer.
                var window = new byte[1 << 20]; // One buffer for every record: a record is far smaller than 1 MB.
                foreach (var hit in hits)
                {
                    var got = ReadAt(file, hit - 2, window);
                    if (got < 3 || window[0] != 0x0A) continue; // Must start with field 1 (name), length-prefixed.
                    var nameLength = window[1];
                    if (2 + nameLength > got) continue;
                    var name = Encoding.ASCII.GetString(window, 2, nameLength);
                    if (!name.EndsWith(".proto", StringComparison.Ordinal) || files.ContainsKey(name)) continue;
                    var end = DescriptorEnd(window, got);
                    var bytes = new byte[end];
                    Buffer.BlockCopy(window, 0, bytes, 0, end);
                    try
                    {
                        // Keep only real schemas, not other text that starts with the same name.
                        if (ProtoSchema.IsDescriptor(bytes)) files[name] = bytes;
                    }
                    catch (Exception e) when (e is InvalidDataException || e is FormatException || e is InvalidCastException) { } // Not a schema.
                }
                return (version, files.Values.ToList());
            }
        }

        // Fills the buffer from a position, as far as the file goes. Returns how many bytes were read.
        private static int ReadAt(FileStream file, long at, byte[] buffer)
        {
            file.Position = at;
            var count = (int)Math.Max(0, Math.Min(buffer.Length, file.Length - at));
            var done = 0;
            while (done < count) { var n = file.Read(buffer, done, count - done); if (n == 0) break; done += n; }
            return done;
        }

        // Every position of "what" in the first "length" bytes of data. Array.IndexOf jumps to each candidate first byte,
        // which is fast enough for a few hundred MB.
        private static IEnumerable<int> Find(byte[] data, int length, byte[] what)
        {
            for (var i = Array.IndexOf(data, what[0], 0, length); i >= 0 && i <= length - what.Length; i = Array.IndexOf(data, what[0], i + 1, length - i - 1))
            {
                var j = 1;
                while (j < what.Length && data[i + j] == what[j]) j++;
                if (j == what.Length) yield return i;
                if (i + 1 >= length) yield break;
            }
        }

        // The first item, or "missing" if there is none (LINQ's FirstOrDefault cannot choose the default).
        private static int FirstOrDefault(this IEnumerable<int> e, int missing) { foreach (var x in e) return x; return missing; }

        // Where a FileDescriptorProto ends: walks field after field while each one is a field a FileDescriptorProto can
        // have, with the right wire type and a length that fits. The first field that does not fit is past the end.
        // Only the first "length" bytes of d count.
        private static int DescriptorEnd(byte[] d, int length)
        {
            int i = 0;
            try
            {
                while (i < length)
                {
                    var j = i;
                    var tag = Varint(d, ref j, length);
                    if (!WireTypes.TryGetValue((int)(tag >> 3), out var allowed) || !allowed.Contains((int)(tag & 7))) break;
                    var value = Varint(d, ref j, length); // The number itself, or the length of a length-prefixed field.
                    if ((tag & 7) == 2) { if (value > (ulong)(length - j)) break; j += (int)value; }
                    i = j; // This field fits: the record reaches at least this far.
                }
            }
            catch (IndexOutOfRangeException) { } // Ran off the end: the descriptor ends here.
            return i;
        }

        // A protobuf variable-length number: 7 bits per byte, low bits first, top bit set on all but the last byte.
        private static ulong Varint(byte[] d, ref int i, int length)
        {
            ulong value = 0;
            for (var shift = 0; ; shift += 7)
            {
                if (i >= length) throw new IndexOutOfRangeException(); // Past the data read.
                var b = d[i++];
                value |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80 || shift > 63) return value;
            }
        }

        // Windows functions. PROCESS_QUERY_LIMITED_INFORMATION is the least access Windows has; STILL_ACTIVE is the
        // exit code of a process that has not ended.
        private const int QueryLimited = 0x1000, StillActive = 259;
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr process, out int code);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(int access, bool inherit, int id);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int size);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    }
}
