using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Sc.Game.Telemetry.V1;
using Xunit;
using ZstdSharp;
using Wire = Relay.Ingest.V1;

namespace Relay.Tests;

public class GameUploadTests
{
    private static readonly ServerDevice Device = new()
    {
        Id = Guid.NewGuid(), Origin = "https://relay.home.arpa",
        Name = "Relay Test", Token = "rld_" + new string('b', 64)
    };

    private sealed class Sink : HttpMessageHandler
    {
        public readonly List<Wire.Batch> Batches = new();
        public readonly TaskCompletionSource Received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Gate = Task.CompletedTask;
        public bool LoseAck;
        public readonly List<byte[]> Bodies = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            Assert.Equal("Bearer " + Device.Token, request.Headers.Authorization?.ToString());
            var body = await request.Content!.ReadAsByteArrayAsync(stop);
            Assert.InRange(body.Length, 1, RelayPacket.MaxBody);
            Bodies.Add(body);
            Received.TrySetResult();
            await Gate.WaitAsync(stop);
            if (LoseAck && Bodies.Count == 1) throw new HttpRequestException();
            using var decoder = new Decompressor();
            var batch = Wire.Batch.Parser.ParseFrom(decoder.Unwrap(body).ToArray());
            Batches.Add(batch);
            return new(HttpStatusCode.Created) { Content = JsonContent.Create(new
            {
                stream_id = batch.StreamId, batch_no = batch.BatchNo.ToString(),
                sha256 = Convert.ToHexStringLower(SHA256.HashData(body))
            }) };
        }
    }

    private static GameUpload Sender(Sink sink, int capacity = 10, int budget = 64 * 1024 * 1024,
        bool includeHardware = false)
        => new(Device, sink, capacity, (_, _) => Task.CompletedTask, budget, includeHardware);

    private static async Task Finish(GameUpload sender)
    {
        sender.Finish();
        await sender.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(sender.Status.Failed);
        Assert.Equal(0, sender.Status.Pending);
    }

    [Fact]
    public async Task OriginalGrpcPayloadPrecedesParsingAndOverlayDeduplication()
    {
        // Unknown field, non-minimal varint and explicit defaults cannot survive
        // a round trip through the generated SDK serializer byte-for-byte.
        byte[] first = [0xf8, 0x07, 0x81, 0, 0x4a, 0, 0x0a, 2, 8, 1];
        Assert.NotEqual(first, TelemetryStreamResponse.Parser.ParseFrom(first).ToByteArray());
        byte[][] payloads = [first, first, [0xff], [], [10, 2, 8, 2, 74, 0]];
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.MapPost("/sc.game.telemetry.v1.GameTelemetryService/TelemetryStream", async context =>
        {
            if (context.Request.Headers.Authorization != "Bearer local secret")
            {
                context.Response.StatusCode = 401;
                return;
            }
            await context.Request.Body.CopyToAsync(Stream.Null);
            context.Response.ContentType = "application/grpc";
            context.Response.DeclareTrailer("grpc-status");
            foreach (var bytes in payloads)
            {
                byte[] header = new byte[5];
                BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), bytes.Length);
                await context.Response.Body.WriteAsync(header);
                await context.Response.Body.WriteAsync(bytes);
            }
            context.Response.AppendTrailer("grpc-status", "0");
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await app.StartAsync(cts.Token);
        var sink = new Sink { LoseAck = true };
        using var link = new ServerLink(Device.WithOptions(true, false), _ => Assert.Fail("Unexpected save"),
            d => Sender(sink, includeHardware: d.IncludeHardware));
        var capture = link.PrepareGame();
        var sender = Assert.IsType<GameUpload>(capture.Target);
        Assert.False(sender.Status.StreamOpen);
        Assert.Empty(sink.Bodies);
        var updates = new List<ulong?>();
        await Telemetry.ListenAsync("local secret", new Uri(app.Urls.Single()).Port, signal =>
        {
            updates.Add(signal.Sequence);
            if (signal.Sequence == 2) cts.Cancel();
        }, cts.Token, capture);
        await app.StopAsync();
        await Finish(sender);
        Assert.Equal(new ulong?[] { 1, null, 2 }, updates);
        Assert.Equal(2, sink.Bodies.Count);
        Assert.Equal(sink.Bodies[0], sink.Bodies[1]);
        var batch = Assert.Single(sink.Batches);
        Assert.True(batch.FinalBatch);
        Assert.False(batch.HasGameBuild);
        Assert.StartsWith("relay-windows/", batch.DesktopVersion);
        Assert.Equal(payloads.Length, batch.Samples.Count);
        for (int i = 0; i < payloads.Length; i++)
        {
            var sample = batch.Samples[i];
            Assert.Equal(Wire.Sample.PayloadOneofCase.GameFrame, sample.PayloadCase);
            Assert.Equal(payloads[i], sample.GameFrame.ToByteArray());
            Assert.True(sample.CapturedUnixMs > 0);
        }
    }

    [Fact]
    public async Task RestoresDeviceChoicesWithoutEnablingOlderOrNewPairings()
    {
        // Preferences encrypts this entire JSON document as one DPAPI payload.
        var saved = JsonSerializer.SerializeToUtf8Bytes(new { Device.Id, Device.Origin, Device.Name, Device.Token });
        ServerDevice? Load() => JsonSerializer.Deserialize<ServerDevice>(saved);
        void Save(ServerDevice? value) => saved = JsonSerializer.SerializeToUtf8Bytes(value);
        using (var old = new ServerLink(Load(), Save))
        {
            Assert.False(old.Device!.AutoUpload);
            Assert.False(old.Device.IncludeHardware);
            Assert.Null(old.PrepareGame().Target);
            old.SetHardware(true);
            Assert.Null(old.Upload);
        }
        var sink = new Sink();
        GameUpload Create(ServerDevice d) => Sender(sink, includeHardware: d.IncludeHardware);
        using (var manual = new ServerLink(Load(), Save, Create))
        {
            var capture = manual.PrepareGame();
            Assert.Null(capture.Target);
            manual.Start(capture);
            var active = Assert.IsType<GameUpload>(manual.Upload);
            Assert.True(active.IncludeHardware);
            manual.SetAutomatic(capture, true);
            Assert.Same(active, capture.Target);
            Assert.True(await manual.EndAsync(_ => false));
            Assert.Null(capture.Target);
        }
        using (var restored = new ServerLink(Load(), Save, Create))
        {
            Assert.Equal(Device.Id, restored.Device!.Id);
            Assert.Equal(Device.Origin, restored.Device.Origin);
            Assert.Equal(Device.Token, restored.Device.Token);
            Assert.True(restored.Device.AutoUpload);
            Assert.Null(restored.Upload); // Starting Relay or opening a demo is not a game connection.
            var capture = restored.PrepareGame();
            Assert.True(capture.Target!.IncludeHardware);
            capture.ReportHardware(new Hardware(70), DateTimeOffset.UtcNow);
            capture.Target.EndStream(); // No frames, e.g. game unavailable or incorrect key.
            Assert.True(await restored.EndAsync(_ => false));
            Assert.Empty(sink.Bodies);
            restored.Bind(null);
            Assert.Null(Load());
            Assert.Null(restored.PrepareGame().Target);
            restored.Bind(Device.WithOptions(true, true));
            Assert.False(Load()!.AutoUpload);
            Assert.False(Load()!.IncludeHardware);
            Assert.Null(restored.PrepareGame().Target);
        }
    }

    [Fact]
    public async Task PauseSuppressesFramesAndHardwareUntilResumeOrAnotherRpcWithoutLosingBacklog()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new Sink { Gate = gate.Task };
        var original = Device.WithOptions(true, true);
        using var link = new ServerLink(original, _ => Assert.Fail("Pause must not change preferences"),
            d => Sender(sink, includeHardware: d.IncludeHardware));
        var capture = link.PrepareGame();
        var sender = capture.Target!;
        sender.Capture([1], 100);
        link.Stop();
        Assert.True(sender.Status.Paused);
        Assert.False(sender.Status.StreamOpen);
        sender.Capture([2], 110);
        capture.ReportHardware(new Hardware(70), DateTimeOffset.FromUnixTimeMilliseconds(115));
        sender.Resume();
        sender.Capture([3], 120);
        link.Stop();
        sender.Capture([4], 130);
        sender.EndStream();
        Assert.False(sender.Status.Paused);
        sender.Capture([5], 140);
        capture.ReportHardware(new Hardware(0), DateTimeOffset.FromUnixTimeMilliseconds(145));
        sender.Finish();
        Assert.Equal(3, sender.Status.Pending);
        gate.SetResult();
        await Finish(sender);
        Assert.Equal(3, sink.Batches.Select(b => b.StreamId).Distinct().Count());
        Assert.All(sink.Batches, b => { Assert.True(b.FinalBatch); Assert.Equal(0, b.BatchNo); });
        Assert.Equal(new long[] { 100, 120, 140, 145 },
            sink.Batches.SelectMany(b => b.Samples).Select(s => s.CapturedUnixMs));
    }

    [Fact]
    public async Task LivePreferenceChangesPreserveQueueAndDoNotRestartAfterDisable()
    {
        var sink = new Sink();
        ServerDevice? saved = Device;
        using var link = new ServerLink(saved, d => saved = d, d => Sender(sink, includeHardware: d.IncludeHardware));
        var capture = link.PrepareGame();
        link.SetAutomatic(capture, true);
        var sender = capture.Target!;
        sender.Capture([1], 1);
        void Poll(int time) => capture.ReportHardware(new Hardware(17), DateTimeOffset.FromUnixTimeMilliseconds(time));
        Poll(2);
        link.SetHardware(true);
        Assert.True(saved!.AutoUpload && saved.IncludeHardware);
        Poll(3);
        link.SetHardware(false);
        Poll(4);
        sender.Capture([2], 5);
        Assert.Same(sender, link.Upload);
        link.SetHardware(true);
        link.SetAutomatic(capture, false);
        sender.EndStream();
        sender.Capture([3], 6);
        Poll(7);
        await Finish(sender);
        Assert.False(saved!.AutoUpload);
        Assert.True(saved.IncludeHardware);
        Assert.Equal(new long[] { 1, 3, 5 }, Assert.Single(sink.Batches).Samples.Select(s => s.CapturedUnixMs));
        using var restarted = new ServerLink(saved, _ => Assert.Fail("Startup must not persist changes"));
        Assert.Null(restarted.PrepareGame().Target);
    }

    [Fact]
    public async Task DisablingAutomaticDeliveryFinishesTheQueueBeforeAnotherBindingCanStart()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new Sink { Gate = gate.Task };
        var first = Device.WithOptions(true, true);
        using var link = new ServerLink(first, _ => { }, d => Sender(sink, includeHardware: d.IncludeHardware));
        var connection = link.PrepareGame();
        var sender = connection.Target!;
        sender.Capture([42], 100);
        link.SetAutomatic(connection, false);
        link.Bind(null);
        link.SetAutomatic(connection, true);
        Assert.NotNull(link.Device);
        Assert.False(link.Device.AutoUpload);
        Assert.Same(sender, link.Upload);
        Assert.Equal(1, sender.Status.Pending);
        gate.SetResult();
        await Finish(sender);
        Assert.True(Assert.Single(sink.Batches).FinalBatch);
        link.Bind(null);
        Assert.Null(connection.Target);
        Assert.Null(link.Device);
    }

    [Fact]
    public async Task TimedFlushAndReconnectDoNotMixOrInventStreams()
    {
        var sink = new Sink();
        using var sender = Sender(sink);
        sender.EndStream();
        sender.Capture([1], 100);
        await sink.Received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        sender.Capture([2], 200);
        sender.EndStream();
        sender.EndStream();
        sender.Capture([3], 300);
        await Finish(sender);
        sender.Capture([4], 400);
        Assert.Equal(new long[] { 0, 1, 0 }, sink.Batches.Select(b => b.BatchNo));
        Assert.Equal([false, true, true], sink.Batches.Select(b => b.FinalBatch));
        Assert.Equal(sink.Batches[0].StreamId, sink.Batches[1].StreamId);
        Assert.NotEqual(sink.Batches[0].StreamId, sink.Batches[2].StreamId);
        Assert.Equal(new long[] { 100, 200, 300 }, sink.Batches.SelectMany(b => b.Samples).Select(s => s.CapturedUnixMs));
    }

    [Fact]
    public async Task HardwareRequiresOptInAndAnOpenGameStream()
    {
        var sink = new Sink();
        var capture = new GameCapture();
        var reading = new Hardware(41, 58, 76, 80);
        void Poll(long time) => capture.ReportHardware(reading, DateTimeOffset.FromUnixTimeMilliseconds(time));

        using var disabled = Sender(sink);
        capture.Target = disabled;
        disabled.Capture([1], 100);
        Poll(101);
        await Finish(disabled);
        Assert.Equal(Wire.Sample.PayloadOneofCase.GameFrame, Assert.Single(Assert.Single(sink.Batches).Samples).PayloadCase);

        using var enabled = Sender(sink, includeHardware: true);
        capture.Target = enabled;
        Poll(200);
        enabled.Capture([2], 210);
        Poll(220);
        enabled.EndStream();
        Poll(230);
        enabled.Capture([3], 240);
        Poll(250);
        await Finish(enabled);
        Poll(260);
        Assert.Equal(3, sink.Batches.Count);
        Assert.NotEqual(sink.Batches[1].StreamId, sink.Batches[2].StreamId);
        Assert.Equal(new long[] { 100, 210, 220, 240, 250 },
            sink.Batches.SelectMany(b => b.Samples).Select(s => s.CapturedUnixMs));
    }

    [Fact]
    public async Task MixedPacketPreservesOriginalBytesAndPartialPollsAcrossRetry()
    {
        var sink = new Sink { LoseAck = true };
        using var sender = Sender(sink, includeHardware: true);
        var capture = new GameCapture { Target = sender };
        byte[] raw = [0xf8, 0x07, 0x81, 0, 0x4a, 0, 0x0a, 2, 8, 1];
        var time = DateTimeOffset.FromUnixTimeMilliseconds(1500).ToOffset(TimeSpan.FromHours(5));
        sender.Capture(raw, 1400);
        capture.ReportHardware(new Hardware(0, 58.25, 100, 78), time);
        sender.Capture(raw, 1550);
        capture.ReportHardware(new Hardware(double.NaN, null, 36, double.PositiveInfinity), time.AddSeconds(1));
        capture.ReportHardware(new Hardware(101, -5, -1, 150), time.AddSeconds(2));
        capture.ReportHardware(new Hardware(), time.AddSeconds(3));
        await Finish(sender);

        Assert.Equal(2, sink.Bodies.Count);
        Assert.Equal(sink.Bodies[0], sink.Bodies[1]);
        var batch = Assert.Single(sink.Batches);
        Assert.True(batch.FinalBatch);
        Assert.False(batch.HasGameBuild);
        Assert.Equal(new long[] { 1400, 1500, 1550, 2500 }, batch.Samples.Select(s => s.CapturedUnixMs));
        Assert.Equal(raw, batch.Samples[0].GameFrame.ToByteArray());
        Assert.Equal(raw, batch.Samples[2].GameFrame.ToByteArray());
        Assert.Equal(new Wire.Hardware { CpuPercent = 0, CpuCelsius = 58.25f, GpuPercent = 100, GpuCelsius = 78 },
            batch.Samples[1].Hardware);
        Assert.Equal(new Wire.Hardware { GpuPercent = 36 }, batch.Samples[3].Hardware);
        Assert.Equal(0, sender.Status.SkippedTicks);
    }

    [Fact]
    public async Task HardwareUsesTheSameBatchAndBufferLimitsAsFrames()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new Sink { Gate = gate.Task };
        using var sender = Sender(sink, capacity: 1, includeHardware: true);
        for (int i = 1; i <= 511; ++i) sender.Capture([42], i);
        sender.CaptureHardware(new Hardware(CpuLoad: 0), 512);
        sender.CaptureHardware(new Hardware(CpuLoad: 42), 513);
        sender.Capture([43], 514);
        sender.Finish();
        gate.SetResult();
        await Finish(sender);
        Assert.Equal(512, sink.Batches[0].Samples.Count);
        Assert.True(sink.Batches[0].Samples[511].Hardware.HasCpuPercent);
        Assert.Equal(2, sender.Status.SkippedTicks);
        var gap = Assert.Single(sink.Batches[1].Samples);
        Assert.Equal(513, gap.CapturedUnixMs);
        Assert.Equal(514, gap.Gap.EndUnixMs);
        Assert.Equal(2, gap.Gap.LostSamples);
    }

    [Fact]
    public async Task SilentGameLeavesNoEmptyStream()
    {
        var sink = new Sink();
        using var sender = Sender(sink);
        sender.EndStream();
        await Finish(sender);
        Assert.Empty(sink.Batches);
    }

    [Fact]
    public async Task BufferFullIncludesInflightAndStillClosesWithExactLoss()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new Sink { Gate = gate.Task };
        using var sender = Sender(sink, capacity: 1);
        for (int i = 1; i <= 520; i++) sender.Capture([42], i);
        Assert.Equal(1, sender.Status.Pending);
        Assert.Equal(8, sender.Status.SkippedTicks);
        sender.Finish();
        gate.SetResult();
        await Finish(sender);
        Assert.Equal(512, sink.Batches[0].Samples.Count);
        Assert.True(sink.Batches[1].FinalBatch);
        var sample = Assert.Single(sink.Batches[1].Samples);
        Assert.Equal(513, sample.CapturedUnixMs);
        Assert.Equal(520, sample.Gap.EndUnixMs);
        Assert.Equal(8, sample.Gap.LostSamples);
        Assert.Equal(Wire.Gap.Types.Reason.BufferFull, sample.Gap.Reason);
    }

    [Fact]
    public async Task ByteLimitAndRepeatedReconnectsBoundMemory()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new Sink { Gate = gate.Task };
        using var sender = Sender(sink, capacity: 2, budget: 2048);
        sender.Capture(new byte[1500], 1);
        sender.Capture(new byte[1500], 2);
        sender.EndStream();
        for (int i = 3; i <= 100; i++)
        {
            sender.Capture([42], i);
            sender.EndStream();
        }
        Assert.Equal(2, sender.Status.Pending);
        sender.Finish();
        gate.SetResult();
        await Finish(sender);
        Assert.Equal(3, sink.Batches.Count);
        Assert.Equal(99, sink.Batches.SelectMany(b => b.Samples).Sum(s => s.Gap?.LostSamples ?? 0));
        Assert.Equal(1500, sink.Batches[0].Samples[0].GameFrame.Length);
    }

    [Fact]
    public async Task LargeFramesAreIsolatedAndTriedBeforeReportingOversize()
    {
        var sink = new Sink();
        using var sender = Sender(sink);
        var large = new byte[RelayPacket.MaxBody + 1];
        sender.Capture([1], 1);
        sender.Capture(large, 2);
        sender.Capture(RandomNumberGenerator.GetBytes(large.Length), 3);
        sender.Capture([4], 4);
        await Finish(sender);
        Assert.Equal(4, sink.Batches.Count);
        Assert.Equal(large, sink.Batches[1].Samples[0].GameFrame.ToByteArray());
        Assert.Equal(Wire.Gap.Types.Reason.Oversize, sink.Batches[2].Samples[0].Gap.Reason);
        Assert.Equal(1, sender.Status.SkippedTicks);
        Assert.Equal(4, sink.Batches[^1].Samples[0].CapturedUnixMs);
    }
}
