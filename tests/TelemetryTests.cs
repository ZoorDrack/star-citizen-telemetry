using System.Net;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sc.Game.Telemetry.V1;
using Xunit;

namespace Relay.Tests;

public class TelemetryTests
{
    [Theory]
    [InlineData("")]
    [InlineData(" abc")]
    [InlineData("abc ")]
    [InlineData("abc\r\n")]
    [InlineData("фраза")]
    public void RejectsInvalidMetadata(string key) => Assert.False(Telemetry.ValidKey(key));

    [Fact]
    public void MatchesDocumentedLengthAndAsciiRules()
    {
        Assert.True(Telemetry.ValidKey("ABC 123!"));
        Assert.True(Telemetry.ValidKey(new string('x', 128)));
        Assert.False(Telemetry.ValidKey(new string('x', 129)));
    }

    [Fact]
    public void DistinguishesAbsentFromZeroAndIgnoresInvalidValues()
    {
        var frame = new TelemetryStreamResponse { Game = new() };
        Assert.Equal(Link.DebugOff, Signal.From(frame).Link);
        frame.Game.Debug = new() { ShardId = "id", MainThreadMs = float.NaN };
        var signal = Signal.From(frame);
        Assert.Equal(Link.Online, signal.Link);
        Assert.Null(signal.Game.UsedGiB);
        Assert.Null(signal.Game.Gpu);
        Assert.Null(signal.Game.Main);
        Assert.Null(signal.Game.Ping);
        Assert.Null(signal.Game.ServerFps);
        Assert.Equal("id", signal.Game.Shard);
        frame.Game.Debug.GpuMs = 0;
        frame.Game.Debug.Network = new();
        Assert.Equal(0d, Signal.From(frame).Game.Gpu);
        Assert.Equal(0d, Signal.From(frame).Game.Loss);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StreamsFromLocalGrpcServer(bool valid)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(o =>
            o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
        builder.Logging.ClearProviders();
        var service = new FakeGame();
        builder.Services.AddSingleton(service);
        builder.Services.AddGrpc();
        await using var app = builder.Build();
        app.MapGrpcService<FakeGame>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(cts.Token);
        var signals = new List<Signal>();
        await Telemetry.ListenAsync(valid ? "test phrase" : "incorrect", new Uri(app.Urls.Single()).Port,
            signal =>
            {
                signals.Add(signal);
                if (signal.Link == Link.Online) cts.Cancel();
            }, cts.Token);
        await app.StopAsync();

        if (!valid)
        {
            Assert.Equal(1, service.Calls);
            Assert.Equal(Link.BadPassphrase, Assert.Single(signals).Link);
            return;
        }

        Assert.Equal(2, service.Calls);
        Assert.Equal([Link.Waiting, Link.DebugOff, Link.Online], signals.Select(s => s.Link));
        Assert.True(signals.Last().InGame);
        Assert.Equal(2UL, signals.Last().Sequence);
        var game = signals.Last().Game;
        Assert.Equal(86, game.Fps);
        Assert.Equal(11.25, game.Gpu);
        Assert.Equal(9.5, game.UsedGiB);
        Assert.Equal(15, game.BudgetGiB);
        Assert.Equal(2.4, game.InMbps);
        Assert.Equal(.18, game.OutMbps);
        Assert.Equal(.25, game.Loss);
        Assert.Equal(13.5, game.ServerFps);
        Assert.Equal(3u, game.Hitches);
        Assert.Equal("EU-042", game.Shard);
        Assert.Equal("Everus Harbor", game.Location);
        Assert.Equal("GPU", game.Limit);
    }

    public sealed class FakeGame : GameTelemetryService.GameTelemetryServiceBase
    {
        public int Calls { get; private set; }

        public override async Task TelemetryStream(TelemetryStreamRequest request,
            IServerStreamWriter<TelemetryStreamResponse> stream, ServerCallContext context)
        {
            Calls++;
            if (context.RequestHeaders.GetValue("authorization") != "Bearer test phrase")
                throw new RpcException(new(StatusCode.Unauthenticated, ""));
            if (Calls == 1) throw new RpcException(new(StatusCode.Unavailable, ""));

            var frame = new TelemetryStreamResponse { Header = new() { Sequence = 1 }, Game = new() };
            await stream.WriteAsync(frame);
            await stream.WriteAsync(frame);
            frame.Header.Sequence++;
            frame.Game.State = GameState.InGame;
            frame.Game.Debug = new()
            {
                Fps = 86,
                FrameTimeMs = 11.6f,
                MainThreadMs = 9,
                RenderThreadMs = 6,
                GpuMs = 11.25f,
                ShardName = "EU-042",
                ShardId = "long-id",
                Vram = new() { UsedMb = 9728, BudgetMb = 15360 },
                Network = new()
                {
                    PingMs = 46,
                    PacketLossPercent = .25f,
                    BitsPerSecondIn = 2400000,
                    BitsPerSecondOut = 180000
                },
                Server = new() { Fps = 13.5f, MinFrameTimeMs = 52, MaxFrameTimeMs = 183, HitchCount = 3 }
            };
            frame.Actor = new() { State = new() { Location = new() } };
            frame.Actor.State.Location.Hierarchy.Add(new LocationName { DisplayName = "Stanton" });
            frame.Actor.State.Location.Hierarchy.Add(new LocationName { DisplayName = "Everus Harbor" });
            await stream.WriteAsync(frame);
        }
    }
}
