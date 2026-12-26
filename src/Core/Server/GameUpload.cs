using Google.Protobuf;
using Wire = Relay.Ingest.V1;

namespace Relay;

// Each local connection owns a separate switch. A late callback from a
// cancelled listener cannot reach the next connection or a demo upload.
public sealed class GameCapture
{
    public volatile GameUpload? Target;

    public void ReportHardware(Hardware reading, DateTimeOffset at) =>
        Target?.CaptureHardware(reading, at.ToUnixTimeMilliseconds());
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

    private bool includeHardware;
    public bool IncludeHardware
    {
        get { lock (Sync) return includeHardware; }
        set { lock (Sync) includeHardware = value; }
    }

    public GameUpload(ServerDevice device, bool includeHardware = false)
        : this(device, null, Capacity, Task.Delay, includeHardware: includeHardware) { }

    internal GameUpload(ServerDevice device, HttpMessageHandler? handler, int capacity,
        Func<TimeSpan, CancellationToken, Task> delay, int budget = BufferMiB * 1024 * 1024,
        bool includeHardware = false)
        : base(device, handler, capacity, delay, demo: false)
    {
        this.budget = budget;
        this.includeHardware = includeHardware;
    }

    // Keep draining the same FIFO when the user stops this RPC. A new
    // connection or an explicit resume can then start a fresh RAW stream.
    public void PauseUntilReconnect()
    {
        lock (Sync)
        {
            if (!Recording || !StreamOpen) return;
            Paused = true;
            CloseStream();
        }
    }

    public void Resume()
    {
        lock (Sync) Paused = false;
    }

    internal void EndStream()
    {
        lock (Sync)
        {
            CloseStream();
            Paused = false;
        }
    }

    // Takes ownership of the fresh gRPC payload. No UI conversion, deduplication
    // or re-encoding of the SDK message is permitted on the archive path.
    internal void Capture(byte[] payload, long time)
    {
        lock (Sync)
        {
            if (!Recording || Paused) return;
            Append(new Wire.Sample
            {
                CapturedUnixMs = time,
                GameFrame = UnsafeByteOperations.UnsafeWrap(payload)
            }, payload.Length);
        }
    }

    // One sample per completed poll, never a copy per frame. A reading cannot
    // open a stream or extend one after the gRPC reader closes it.
    internal void CaptureHardware(Hardware reading, long time)
    {
        if (time <= 0) return;
        lock (Sync)
        {
            if (!includeHardware || !Recording || !StreamOpen) return;
            var hw = new Wire.Hardware();
            if (reading.CpuLoad is >= 0 and <= 100) hw.CpuPercent = (float)reading.CpuLoad.Value;
            if (reading.GpuLoad is >= 0 and <= 100) hw.GpuPercent = (float)reading.GpuLoad.Value;
            if (reading.CpuTemp is > 0 and < 150) hw.CpuCelsius = (float)reading.CpuTemp.Value;
            if (reading.GpuTemp is > 0 and < 150) hw.GpuCelsius = (float)reading.GpuTemp.Value;
            int size = hw.CalculateSize();
            if (size == 0) return;
            Append(new Wire.Sample { CapturedUnixMs = time, Hardware = hw }, size);
        }
    }

    // Both producers use the same lock, sequence, byte budget and loss accounting.
    private void Append(Wire.Sample sample, int bytes)
    {
        int size = bytes + 64;
        if (PendingSamples > 0 && !Full && PendingBytes + size > TargetBytes) Flush();
        if (Full || QueuedBytes + PendingBytes + size > budget)
        {
            if (PendingBytes > 0) Flush();
            Skip(sample.CapturedUnixMs, 1);
            return;
        }
        var batch = Current();
        batch.Samples.Add(sample);
        PendingBytes += size;
        if (batch.Samples.Count >= 512 || PendingBytes >= TargetBytes) Flush();
    }
}
