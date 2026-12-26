using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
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

    private static GameUpload Sender(Sink sink, int capacity = 10, int budget = 64 * 1024 * 1024)
        => new(Device, sink, capacity, (_, _) => Task.CompletedTask, budget);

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
        using var sender = Sender(sink);
        var updates = new List<ulong?>();
        await Telemetry.ListenAsync("local secret", new Uri(app.Urls.Single()).Port, signal =>
        {
            updates.Add(signal.Sequence);
            if (signal.Sequence == 2) cts.Cancel();
        }, cts.Token, new GameCapture { Target = sender });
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
