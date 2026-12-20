// The connection to the game's telemetry: one gRPC stream on this PC, read-only.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;

namespace StarTelemetrySimHub
{
    /// <summary>Where the connection to the game stands.</summary>
    public enum LinkState
    {
        WaitingForGame,  // Not connected yet, or reconnecting.
        Connected,       // Live frames are arriving.
        NoData,          // Connected, but no new frames for 5 seconds (in a menu, loading, or frozen).
        WrongPassphrase, // The game refused the passphrase. Not retried.
        Error            // Something else went wrong; retried.
    }

    /// <summary>
    /// Keeps one telemetry stream open to the game and reconnects by itself. Reads only: nothing is sent to the game.
    /// </summary>
    /// <remarks>
    /// The game serves gRPC (HTTP/2 without TLS) on 127.0.0.1, port 2942 by default, and wants the passphrase as
    /// "authorization: Bearer ..." on every call. TelemetryStream sends a frame about 20 times a second.
    /// The messages are handled as raw bytes and decoded with the schema read from the game, so nothing about the
    /// layout is compiled into this program.
    /// </remarks>
    public sealed class TelemetryClient : IDisposable
    {
        private const string Host = "127.0.0.1"; // The connection is not encrypted, so it never leaves this PC.
        private const string Waiting = "Waiting for Star Citizen with Game Telemetry turned on.";
        private static readonly TimeSpan Retry = TimeSpan.FromSeconds(3);   // Between connection attempts.
        private static readonly TimeSpan Silence = TimeSpan.FromSeconds(5); // No new frame for this long: NoData.
        private const int MaxUnknown = 50;
        private static readonly Marshaller<byte[]> Raw = Marshallers.Create(b => b, b => b); // Bytes in, bytes out.

        private readonly Method<byte[], byte[]> _stream; // The TelemetryStream call.
        private readonly ProtoMessage _frame;            // How to decode a frame.
        private readonly Readings _readings;
        private readonly string _passphrase;
        private readonly int _port;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource(); // Cancelled by Dispose.
        private readonly SortedSet<string> _unknown = new SortedSet<string>(); // Fields the game sent that the schema lacks. Locked.
        private volatile object[] _values; // Replaced whole for each frame, never changed.
        private Task _loop = Task.CompletedTask;

        /// <summary>Where the connection stands. Written by the network thread only.</summary>
        public LinkState State { get; private set; } = LinkState.WaitingForGame;
        /// <summary>The same, in words for the user.</summary>
        public string Detail { get; private set; } = Waiting;
        /// <summary>Fields the game sent that its own schema does not list, for the window.</summary>
        public string UnknownFields { get { lock (_unknown) return string.Join(", ", _unknown); } }
        /// <summary>State changes, for the log. Never carries the passphrase.</summary>
        public event Action<string> Log;

        /// <param name="slots">How many entries each list has in the fixed layout.</param>
        public TelemetryClient(ProtoSchema schema, string passphrase, int port, Func<string, int> slots)
        {
            _stream = new Method<byte[], byte[]>(MethodType.ServerStreaming, schema.Service, "TelemetryStream", Raw, Raw);
            _frame = schema.Frame;
            _passphrase = passphrase;
            _port = port;
            _readings = new Readings(schema.Frame, slots);
            _values = _readings.Empty();
        }

        /// <summary>The readings: names, kinds and positions.</summary>
        public Readings Readings => _readings;
        /// <summary>Every reading and its kind, in packet order.</summary>
        public IReadOnlyList<KeyValuePair<string, ReadingKind>> Kinds => _readings.Kinds;

        /// <summary>All current values, in the order of Kinds. The array is never changed after it is handed out.</summary>
        public object[] Values => _values;

        /// <summary>One current value by name, or null. For tests and checks; the bridge uses positions.</summary>
        public object Get(string name)
        {
            var i = _readings.IndexOf(name);
            return i < 0 ? null : _values[i];
        }

        /// <summary>The game allows up to 128 printable ASCII characters.</summary>
        public static bool IsUsablePassphrase(string p) => !string.IsNullOrEmpty(p) && p.Length <= 128 && p.All(c => c >= 0x20 && c < 0x7F);

        /// <summary>Starts connecting in the background. Returns at once.</summary>
        public void Start() => _loop = Task.Run(Loop);

        // Changes the state, and logs it only when it is new.
        private void Set(LinkState state, string detail)
        {
            if (State == state && Detail == detail) return;
            State = state;
            Detail = detail;
            Log?.Invoke($"{state}: {detail}");
        }

        // Connects, reads until the stream ends, and tries again, until Dispose or a wrong passphrase.
        private async Task Loop()
        {
            while (!_stop.IsCancellationRequested)
            {
                // A new channel for each attempt, so nothing from a broken connection is reused.
                // The proxy option keeps a system proxy from intercepting a connection to this PC.
                var channel = new Channel(Host, _port, ChannelCredentials.Insecure, new[] { new ChannelOption("grpc.enable_http_proxy", 0) });
                try
                {
                    await channel.ConnectAsync(DateTime.UtcNow + Retry).ConfigureAwait(false);
                    await ReadStream(channel).ConfigureAwait(false);
                }
                catch (Exception) when (_stop.IsCancellationRequested) { } // Stopping: whatever failed does not matter.
                catch (OperationCanceledException) { Set(LinkState.WaitingForGame, Waiting); } // Could not connect in time.
                catch (RpcException e) when (e.StatusCode == StatusCode.Unauthenticated)
                {
                    // Trying again cannot help, and wrong attempts make the game refuse everyone for a while.
                    Set(LinkState.WrongPassphrase, "The game did not accept the passphrase. Copy it from the game again and save it.");
                    return;
                }
                catch (RpcException e) when (e.StatusCode == StatusCode.Unavailable) { Set(LinkState.WaitingForGame, Waiting); }
                catch (RpcException e) when (e.StatusCode == StatusCode.Unknown || e.StatusCode == StatusCode.Internal || e.StatusCode == StatusCode.Cancelled)
                {
                    Set(LinkState.WaitingForGame, "Lost the connection to the game. Reconnecting..."); // The game closed or crashed.
                }
                catch (RpcException e) { Set(LinkState.Error, string.IsNullOrEmpty(e.Status.Detail) ? e.StatusCode.ToString() : $"{e.StatusCode}, {e.Status.Detail}"); }
                catch (Exception e) { Set(LinkState.Error, e.Message); }
                finally
                {
                    // Nothing old may look live after a drop.
                    _readings.Reset();
                    _values = _readings.Empty();
                    try { await channel.ShutdownAsync().ConfigureAwait(false); } catch (Exception) { /* Already closed. */ }
                }
                try { await Task.Delay(Retry, _stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
        }

        // Reads frames until the stream ends or fails. Returns normally when the game ends the stream.
        private async Task ReadStream(Channel channel)
        {
            var options = new CallOptions(new Metadata { { "authorization", "Bearer " + _passphrase } }, null, _stop.Token);
            using (var call = channel.CreateCallInvoker().AsyncServerStreamingCall(_stream, null, options, new byte[0])) // Empty request.
            {
                ulong lastSequence = 0;
                var advanced = DateTime.UtcNow; // When the last new frame arrived.
                var unknown = new HashSet<string>(); // Reused for every frame.
                var next = call.ResponseStream.MoveNext(CancellationToken.None); // The next frame; cancelled through the call's options.
                Task tick = Task.CompletedTask;
                while (true)
                {
                    // Wakes at least twice a second to notice when the game stops sending. Only one timer runs at a time.
                    if (tick.IsCompleted) tick = Task.Delay(500, _stop.Token);
                    if (await Task.WhenAny(next, tick).ConfigureAwait(false) == next)
                    {
                        if (!await next.ConfigureAwait(false)) { Set(LinkState.WaitingForGame, "The game closed the connection."); return; }
                        var frame = ProtoWire.Decode(call.ResponseStream.Current, _frame, unknown);
                        if (unknown.Count > 0)
                        {
                            lock (_unknown) foreach (var u in unknown) if (_unknown.Count < MaxUnknown) _unknown.Add(u); // Capped: it is only for show.
                            unknown.Clear();
                        }
                        next = call.ResponseStream.MoveNext(CancellationToken.None);

                        // The same sequence number again means the game's telemetry is frozen.
                        var sequence = frame.Child("header")?.Value("sequence", 0ul) ?? 0;
                        if (sequence == 0 || sequence != lastSequence)
                        {
                            lastSequence = sequence;
                            advanced = DateTime.UtcNow;
                            _values = _readings.Read(frame); // Swapped in whole: readers never see half a frame.
                            Set(LinkState.Connected, "Receiving telemetry.");
                        }
                    }
                    _stop.Token.ThrowIfCancellationRequested();
                    if (DateTime.UtcNow - advanced > Silence && State != LinkState.NoData)
                    {
                        _values = _readings.Empty(); // Better to show nothing than old values as if they were live.
                        Set(LinkState.NoData, "Connected, but the game is not sending telemetry right now.");
                    }
                }
            }
        }

        /// <summary>Stops reading and closes the connection. Waits up to 3 seconds.</summary>
        public void Dispose()
        {
            _stop.Cancel();
            try { _loop.Wait(TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
            if (_loop.IsCompleted) _stop.Dispose(); // Otherwise it is still in use; the collector takes it later.
        }
    }
}
