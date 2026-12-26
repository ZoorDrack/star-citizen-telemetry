using Google.Protobuf;
using Wire = Relay.Ingest.V1;

namespace Relay;

// Each local connection owns a separate switch. A late callback from a
// cancelled listener cannot reach the next connection or a demo upload.
public sealed class GameCapture
{
    public volatile GameUpload? Target;
}

// The only producer of game samples is the local TelemetryStream reader.
public sealed class GameUpload : UploadQueue
{
    public const int BufferMiB = 64;
    internal const int MaxDecoded = 8 * 1024 * 1024;
    // Leave room for the envelope and worst-case Zstd expansion. Larger
    // individual frames are tried alone and checked after compression.
    private const int TargetBytes = RelayPacket.MaxBody - 64 * 1024;
    private readonly int budget;

    public GameUpload(ServerDevice device) : this(device, null, Capacity, Task.Delay) { }

    internal GameUpload(ServerDevice device, HttpMessageHandler? handler, int capacity,
        Func<TimeSpan, CancellationToken, Task> delay, int budget = BufferMiB * 1024 * 1024)
        : base(device, handler, capacity, delay, demo: false) => this.budget = budget;

    // Takes ownership of the fresh gRPC payload. No UI conversion, deduplication
    // or re-encoding of the SDK message is permitted on the archive path.
    internal void Capture(byte[] payload, long time)
    {
        lock (Sync)
        {
            if (!Recording) return;
            int size = payload.Length + 64;
            if (PendingSamples > 0 && !Full && PendingBytes + size > TargetBytes) Flush();
            if (Full || QueuedBytes + PendingBytes + size > budget)
            {
                if (PendingBytes > 0) Flush();
                Skip(time, 1);
                return;
            }
            var batch = Current();
            batch.Samples.Add(new Wire.Sample
            {
                CapturedUnixMs = time,
                GameFrame = UnsafeByteOperations.UnsafeWrap(payload)
            });
            PendingBytes += size;
            if (batch.Samples.Count >= 512 || PendingBytes >= TargetBytes) Flush();
        }
    }
}
