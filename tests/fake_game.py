"""A stand-in for the game's telemetry server, for testing the bridge without Star Citizen.

It uses Google's protobuf library and the schema inside the installed game, so it
checks the bridge's own schema reader against something independent.
Needs sc_telemetry_frame.py (load_schema): set SC_TELEMETRY_DEMO to the folder that holds it.
Usage: python fake_game.py PORT PATH_TO_StarCitizen.exe
"""
import json
import os
import sys
import time
from concurrent import futures

if not os.environ.get("SC_TELEMETRY_DEMO"):
    sys.exit("Set SC_TELEMETRY_DEMO to the folder that holds sc_telemetry_frame.py.")
sys.path.insert(0, os.environ["SC_TELEMETRY_DEMO"])
import grpc
from sc_telemetry_frame import load_schema
from google.protobuf import message_factory

PASSPHRASE = "Test Pass-phrase 123!"
port, exe = int(sys.argv[1]), sys.argv[2]
# The layout inside the game's exe, read with Google's own protobuf library.
version, service = load_schema(exe, int(os.stat(exe).st_mtime))
METHODS = service.methods_by_name
# The class for one telemetry frame, built at run time from that layout.
Frame = message_factory.GetMessageClass(METHODS["TelemetryStream"].output_type)


def check(ctx):
    """Refuses a call without the right passphrase, as the game does."""
    if dict(ctx.invocation_metadata()).get("authorization") != "Bearer " + PASSPHRASE:
        ctx.abort(grpc.StatusCode.UNAUTHENTICATED, "bad passphrase")


def fill(message, seed=1):
    """Gives every field in a message a distinct, non-empty value. Returns what SimHub should show."""
    expected = {}

    def walk(m, prefix):
        nonlocal seed
        for f in m.DESCRIPTOR.fields:
            repeated = f.is_repeated if hasattr(f, "is_repeated") else f.label == 3
            path = prefix + f.name
            if repeated:
                expected[path + ".count"] = 2
            for i in range(2 if repeated else 1):
                p = f"{path}.{i + 1:02d}" if repeated else path
                if f.message_type:
                    child = getattr(m, f.name).add() if repeated else getattr(m, f.name)
                    child.SetInParent()
                    walk(child, p + ".")
                    continue
                seed += 1
                if f.enum_type:
                    v = f.enum_type.values[1 + seed % (len(f.enum_type.values) - 1)].number
                    expected[p + "_number"] = v
                else:
                    v = {"string": f"text {seed} é", "bool": True, "float": seed + 0.5}.get(
                        {9: "string", 8: "bool", 1: "float", 2: "float"}.get(f.type), seed)
                    # Large and negative whole numbers catch sign and size mistakes.
                    v = {3: -(2**40) - seed, 5: -seed, 4: 2**40 + seed}.get(f.type, v)
                    expected[p] = v
                if repeated:
                    getattr(m, f.name).append(v)
                else:
                    setattr(m, f.name, v)

    walk(message, "")
    return expected


# One frame with everything filled in. The test reads the expected values from this line of output.
full = Frame()
expected = fill(full)
print("EXPECTED " + json.dumps(expected), flush=True)


def stream(_, ctx):
    """TelemetryStream: about 20 frames a second for up to a minute, going through the phases the test checks."""
    check(ctx)
    n = 0
    start = time.time()
    while ctx.is_active() and time.time() - start < 60:
        n += 1
        t = time.time() - start
        f = Frame()
        f.header.sequence = n
        if t < 3:  # Everything filled in.
            f.CopyFrom(full)
            f.header.sequence = n
        elif t < 6:  # On foot: no vehicle; a contract whose details come once; 20 weapons; one event.
            f.actor.vitals.SetInParent()
            f.actor.state.uec_balance = 5
            f.actor.state.tracked_contract.revision = 7
            if not getattr(ctx, "sent", False):
                ctx.sent = True
                f.actor.state.tracked_contract.details.title = "Deliver " + "x" * 200  # Longer than the normal 128.
                f.events.events.add().type = 6
            for i in range(20):  # More than the normal 16.
                f.weapons.weapons.add().name = f"gun{i + 1}"
            data = f.SerializeToString()
            yield data + bytes([0xFA, 0x01, 0x01, 0x00])  # Field 31, which no proto has.
            time.sleep(0.05)
            continue
        elif t < 13:  # Frozen: the same sequence number again and again.
            f.header.sequence = 999999
        yield f.SerializeToString()
        time.sleep(0.05)


# Serve only TelemetryStream, under the game's own service name, on this PC only.
server = grpc.server(futures.ThreadPoolExecutor(8))
server.add_generic_rpc_handlers((grpc.method_handlers_generic_handler(service.full_name, {
    "TelemetryStream": grpc.unary_stream_rpc_method_handler(stream),
}),))
server.add_insecure_port(f"127.0.0.1:{port}")
server.start()
print("READY", version, flush=True)  # The test waits for this line.
time.sleep(120)  # Long enough for the whole test, then stop by itself.
server.stop(0)
