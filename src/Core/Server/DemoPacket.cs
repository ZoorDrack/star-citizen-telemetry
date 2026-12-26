using Google.Protobuf;
using Sc.Game.Telemetry.V1;
using Wire = Relay.Ingest.V1;

namespace Relay;

internal static class DemoPacket
{
    public static void Append(Wire.Batch batch, Demo.Reading reading)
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
