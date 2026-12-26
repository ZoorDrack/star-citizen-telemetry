using System.Security.Cryptography;
using Google.Protobuf;
using Sc.Game.Telemetry.V1;
using ZstdSharp;
using Wire = Relay.Ingest.V1;

namespace Relay;

internal sealed class DemoPacket
{
    private static readonly ByteString Schema = SchemaDigest();
    public string Stream { get; }
    public long Number { get; }
    public byte[] Bytes { get; }
    public string Sha256 { get; }

    private static ByteString SchemaDigest()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in new[] { "api.proto", "types.proto" })
        {
            using var input = typeof(DemoPacket).Assembly.GetManifestResourceStream("Relay.SDK." + file)!;
            using var data = new MemoryStream();
            input.CopyTo(data);
            hash.AppendData(data.GetBuffer(), 0, (int)data.Length);
        }
        return ByteString.CopyFrom(hash.GetHashAndReset());
    }

    public DemoPacket(string stream, long number, Demo.Reading? reading, Wire.Sample? gap, Compressor compressor)
    {
        Stream = stream;
        Number = number;
        var batch = new Wire.Batch
        {
            FormatVersion = 1,
            StreamId = stream,
            BatchNo = number,
            DesktopVersion = "relay-windows-demo/" + typeof(Demo).Assembly.GetName().Version,
            GameBuild = "SYNTHETIC",
            SchemaSha256 = Schema,
            FinalBatch = reading == null
        };
        if (gap != null) batch.Samples.Add(gap);
        if (reading != null)
        {
            batch.Samples.Add(new Wire.Sample
            {
                CapturedUnixMs = reading.Time,
                GameFrame = Frame(reading).ToByteString()
            });
            var hw = reading.Sensors;
            batch.Samples.Add(new Wire.Sample
            {
                CapturedUnixMs = reading.Time,
                Hardware = new Wire.Hardware
                {
                    CpuPercent = (float)hw.CpuLoad!.Value, CpuCelsius = (float)hw.CpuTemp!.Value,
                    GpuPercent = (float)hw.GpuLoad!.Value, GpuCelsius = (float)hw.GpuTemp!.Value
                }
            });
        }
        Bytes = compressor.Wrap(batch.ToByteArray()).ToArray();
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(Bytes));
    }

    // Demo.Tick creates these values once per second for both the overlay and Relay Server.
    private static TelemetryStreamResponse Frame(Demo.Reading reading)
    {
        var g = reading.Game;
        static float Value(double? value) => (float)value!.Value;
        static uint Units(double? value, double factor) => checked((uint)Math.Round(value!.Value * factor));
        return new()
        {
            Header = new() { Sequence = reading.Sequence, GameTimeUnixMs = reading.Time },
            Game = new()
            {
                State = GameState.InGame,
                Debug = new()
                {
                    Fps = Value(g.Fps), FrameTimeMs = Value(g.Frame), GpuMs = Value(g.Gpu),
                    MainThreadMs = Value(g.Main), RenderThreadMs = Value(g.Render), ShardName = g.Shard,
                    Vram = new() { UsedMb = Units(g.UsedGiB, 1024), BudgetMb = Units(g.BudgetGiB, 1024) },
                    Server = new() { Fps = Value(g.ServerFps), MinFrameTimeMs = Value(g.ServerMin),
                        MaxFrameTimeMs = Value(g.ServerMax), HitchCount = g.Hitches!.Value },
                    Network = new() { PingMs = Value(g.Ping), PacketLossPercent = Value(g.Loss),
                        BitsPerSecondIn = Units(g.InMbps, 1e6), BitsPerSecondOut = Units(g.OutMbps, 1e6) }
                }
            },
            Actor = new() { State = new() { Location = new() { Hierarchy = { new LocationName { DisplayName = g.Location } } } } }
        };
    }
}
