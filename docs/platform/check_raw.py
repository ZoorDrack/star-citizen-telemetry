"""Synthetic format example only. Never open user files or connect to the game."""
import hashlib
import struct
import subprocess
import sys
import tempfile
from pathlib import Path

import zstandard as zstd

HERE = Path(__file__).resolve().parent
SDK = HERE.parents[1] / "third_party/sc-sdk/proto"
PROTO = Path("sc/game/telemetry/v1")
STREAM = "1bc2d078-c299-498e-ad8b-094bfe825177"
HEADER = struct.Struct(">8sHQ")
ITEM = struct.Struct(">I32s")


def sha(data):
    return hashlib.sha256(data).digest()


def require(condition):
    if not condition:
        raise ValueError("invalid fixture")


def archive(bodies):
    out = HEADER.pack(b"RELAYRAW", 1, len(bodies))
    for body in bodies:
        out += ITEM.pack(len(body), sha(body)) + body
    return out + sha(out)


def read_fixture(data, batch_type):
    # Small in-memory example. Production readers must stream and enforce all limits.
    magic, version, count = HEADER.unpack_from(data)
    require((magic, version) == (b"RELAYRAW", 1) and count > 0)
    offset = HEADER.size
    batches = []
    for i in range(count):
        length, digest = ITEM.unpack_from(data, offset)
        offset += ITEM.size
        require(0 < length <= 4194304)
        body = data[offset:offset + length]
        offset += length
        require(len(body) == length and sha(body) == digest)
        message = zstd.ZstdDecompressor().decompress(body, allow_extra_data=False)
        batch = batch_type.FromString(message)
        require(batch.format_version == 1 and batch.stream_id == STREAM)
        require(batch.HasField("batch_no") and batch.batch_no == i)
        require(batch.final_batch == (i == count - 1))
        batches.append(batch)
    require(data[offset:] == sha(data[:offset]))
    return batches


def check():
    import relay_pb2 as relay
    from sc.game.telemetry.v1.api_pb2 import TelemetryStreamResponse

    schema = sha((SDK / PROTO / "api.proto").read_bytes() +
                 (SDK / PROTO / "types.proto").read_bytes())
    require(schema.hex() == "ab92e6493377bb205d7189958edb0ccff2feff5d42de4e7008f0e6544e5c32f1")
    frame = TelemetryStreamResponse()
    frame.header.sequence = 2**64 - 1
    frame.header.game_time_unix_ms = 1800000000000
    frame.game.debug.fps = 60
    original = frame.SerializeToString() + bytes.fromhex("a00601")  # unknown field 100
    bodies = []
    for i in range(2):
        batch = relay.Batch(format_version=1, stream_id=STREAM, batch_no=i,
                            desktop_version="fixture", schema_sha256=schema, final_batch=i == 1)
        batch.samples.add(captured_unix_ms=1800000000010 + i, game_frame=original)
        batch.samples.add(captured_unix_ms=1800000000010 + i).hardware.cpu_percent = 0
        bodies.append(zstd.ZstdCompressor().compress(batch.SerializeToString()))
    data = archive(bodies)
    require(data[:18].hex() == "52454c415952415700010000000000000002")
    batches = read_fixture(data, relay.Batch)
    require(len(batches) == 2)
    for batch in batches:
        raw = batch.samples[0].game_frame
        require(raw == original and TelemetryStreamResponse.FromString(raw).header.sequence == 2**64 - 1)
        hardware = batch.samples[1].hardware
        require(hardware.HasField("cpu_percent") and not hardware.HasField("gpu_percent"))
    damaged = bytearray(data)
    damaged[HEADER.size + ITEM.size] ^= 1
    damaged[-32:] = sha(damaged[:-32])  # isolate the per-body check
    for invalid in (data[:-1], data + b"x", damaged, archive(bodies[::-1]), archive(bodies[:1])):
        try:
            read_fixture(invalid, relay.Batch)
        except ValueError:
            continue
        raise AssertionError("invalid archive accepted")
    print("RAW v1 OK")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as generated:
        subprocess.run([sys.executable, "-m", "grpc_tools.protoc", f"-I{HERE}", f"-I{SDK}",
                        f"--python_out={generated}", "relay.proto",
                        str(PROTO / "api.proto"), str(PROTO / "types.proto")], check=True)
        sys.path.insert(0, generated)
        check()
