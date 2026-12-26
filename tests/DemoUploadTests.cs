using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Sc.Game.Telemetry.V1;
using Xunit;
using ZstdSharp;
using Wire = Relay.Ingest.V1;

namespace Relay.Tests;

public class DemoUploadTests
{
    private static readonly ServerDevice Device = new()
    {
        Id = Guid.NewGuid(), Origin = "https://relay.home.arpa:8443",
        Name = "Relay Test", Token = "rld_" + new string('a', 64)
    };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
            => handle(request, stop);
    }

    private sealed class Callback(Action<PairCode> callback) : IProgress<PairCode>
    {
        public void Report(PairCode value) => callback(value);
    }

    private static Task NoWait(TimeSpan delay, CancellationToken token) => Task.CompletedTask;

    [Theory]
    [InlineData("http://192.168.0.50", false)]
    [InlineData("https://user@192.168.0.50", false)]
    [InlineData("https://192.168.0.50/?token=1", false)]
    [InlineData("https://192.168.0.50/path", false)]
    [InlineData("http://relay.example.com", false)]
    [InlineData("https://relay.example.com:0", false)]
    [InlineData("https://relay.example.com/#devices", false)]
    [InlineData("https://user:pass@relay.example.com", false)]
    [InlineData("https://relay.example.com:10443/", true)]
    [InlineData("https://8.8.8.8", true)]
    [InlineData("https://[::ffff:8.8.8.8]", true)]
    [InlineData("https://[2001:db8::42]:8443", true)]
    [InlineData("https://192.168.1.12:8443", true)]
    [InlineData("https://[fd00::1]", true)]
    [InlineData("https://localhost", true)]
    [InlineData("https://relay.home.arpa/", true)]
    public void RequiresHttpsOrigin(string url, bool valid) =>
        Assert.Equal(valid, RelayServer.TryOrigin(url, out _));

    [Fact]
    public void TransportUsesSystemDnsAndTlsWithoutRedirects()
    {
        using var handler = RelayServer.CreateHandler();
        Assert.Null(handler.ConnectCallback);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseProxy);
    }

    [Theory]
    [InlineData(HttpRequestError.NameResolutionError, "DNS")]
    [InlineData(HttpRequestError.SecureConnectionError, "TLS")]
    [InlineData(HttpRequestError.ConnectionError, "порт")]
    public void FailureHintsDoNotExposeExceptionDetails(HttpRequestError cause, string hint)
    {
        var error = new HttpRequestException(cause, Device.Token);
        var message = RelayServer.DescribeFailure(error);
        Assert.Contains(hint, message);
        Assert.DoesNotContain(Device.Token, message);
    }

    [Theory]
    [InlineData(302, false)]
    [InlineData(403, false)]
    [InlineData(502, true)]
    public async Task PairingReportsUnexpectedHttpStatusWithoutResponseBody(int status, bool duringPoll)
    {
        int calls = 0;
        using var server = new RelayServer("https://relay.example.com", new Handler((_, _) =>
        {
            if (++calls == 1 && duringPoll)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = JsonContent.Create(new { code = "ABCDE-23456", pollToken = "rlp_" + new string('b', 64),
                        expiresIn = 300, interval = 5 })
                });
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(Device.Token)
            });
        }), NoWait);
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            server.PairAsync(Device.Name, new Callback(_ => { }), default));
        Assert.Equal(duringPoll ? 2 : 1, calls);
        var message = RelayServer.DescribeFailure(failure);
        Assert.Contains($"HTTP {status}", message);
        Assert.DoesNotContain(Device.Token, message);
    }

    [Theory]
    [InlineData("https://relay.home.arpa:8443")]
    [InlineData("https://relay.example.com")]
    [InlineData("https://203.0.113.42:10443")]
    [InlineData("https://[2001:db8::42]")]
    public async Task PairingUsesOnlyPollSecretAndRequiresWriteScope(string origin)
    {
        var secret = "rlp_" + new string('b', 64);
        int calls = 0;
        var codes = new List<PairCode>();
        var scope = "telemetry:write";
        async Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken stop)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(origin, request.RequestUri!.GetLeftPart(UriPartial.Authority));
            if (++calls == 1)
            {
                Assert.Equal("/v1/pairings", request.RequestUri.AbsolutePath);
                Assert.Null(request.Headers.Authorization);
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(stop);
                Assert.Equal(Device.Name, body.GetProperty("name").GetString());
                return new(HttpStatusCode.Created) { Content = JsonContent.Create(new {
                    code = "ABCDE-23456", pollToken = secret, expiresIn = 300, interval = 5
                }) };
            }
            Assert.Equal("/v1/pairings/poll", request.RequestUri.AbsolutePath);
            Assert.Equal("Bearer " + secret, request.Headers.Authorization?.ToString());
            if (calls == 2) return new(HttpStatusCode.Accepted);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new {
                Device.Id, Device.Token, scope
            }) };
        }
        using var server = new RelayServer(origin, new Handler(Respond), NoWait);
        var result = await server.PairAsync(Device.Name, new Callback(codes.Add), CancellationToken.None);
        Assert.Equal(new PairCode("ABCDE-23456", 300), Assert.Single(codes));
        Assert.True(result.Valid);
        Assert.Equal(Device.Id, result.Id);
        Assert.Equal(Device.Token, result.Token);
        Assert.Equal(origin, result.Origin);
        calls = 0;
        scope = "other";
        await Assert.ThrowsAsync<JsonException>(() => server.PairAsync(Device.Name, new Callback(codes.Add), default));
    }

    [Fact]
    public async Task PairingCancellationStopsBeforeAnyPoll()
    {
        using var cancel = new CancellationTokenSource();
        int requests = 0;
        using var server = new RelayServer(Device.Origin, new Handler((_, _) =>
        {
            requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = JsonContent.Create(new { code = "ABCDE-23456", pollToken = "rlp_" + new string('b', 64),
                    expiresIn = 300, interval = 5 })
            });
        }), Task.Delay);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            server.PairAsync(Device.Name, new Callback(_ => cancel.Cancel()), cancel.Token));
        Assert.Equal(1, requests);
    }

    private static Wire.Batch Decode(byte[] body)
    {
        using var decoder = new Decompressor();
        return Wire.Batch.Parser.ParseFrom(decoder.Unwrap(body).ToArray());
    }

    private static HttpResponseMessage Ack(byte[] bytes, HttpStatusCode status = HttpStatusCode.Created,
        string? wrong = null)
    {
        var batch = Decode(bytes);
        return new(status) { Content = JsonContent.Create(new
        {
            stream_id = wrong == "stream" ? Guid.NewGuid().ToString() : batch.StreamId,
            batch_no = wrong == "number" ? "1" : batch.BatchNo.ToString(),
            sha256 = wrong == "hash" ? "invalid" : Convert.ToHexStringLower(SHA256.HashData(bytes))
        }) };
    }

    [Fact]
    public async Task ReplaysTheExactHeadAfterResponseLossAndSendsFreshDemoEvenWhenPaused()
    {
        var sent = new List<byte[]>();
        var delays = new List<TimeSpan>();
        using var sender = new DemoUpload(Device, new Handler(async (request, ct) =>
        {
            var bytes = await request.Content!.ReadAsByteArrayAsync(ct);
            var batch = Decode(bytes);
            Assert.Equal("Bearer " + Device.Token, request.Headers.Authorization?.ToString());
            Assert.Equal("application/vnd.relay.batch.v1+zstd", request.Content.Headers.ContentType?.MediaType);
            Assert.Equal($"/v1/streams/{batch.StreamId}/batches/{batch.BatchNo}", request.RequestUri?.AbsolutePath);
            sent.Add(bytes);
            if (sent.Count == 1) throw new HttpRequestException();
            if (sent.Count == 2) return new(HttpStatusCode.TooManyRequests) {
                Headers = { RetryAfter = new(TimeSpan.FromSeconds(17)) }
            };
            if (sent.Count == 3) return new(HttpStatusCode.InsufficientStorage);
            return Ack(bytes, sent.Count == 4 ? HttpStatusCode.OK : HttpStatusCode.Created);
        }), 10, (delay, _) => { delays.Add(delay); return Task.CompletedTask; });

        var demo = new Demo();
        var timeline = new Timeline();
        var now = DateTimeOffset.UtcNow;
        demo.Seed(timeline, now);
        timeline.Seek(0);
        sender.Capture(demo.Tick(timeline, now.AddSeconds(1)));
        sender.Capture(demo.Tick(timeline, now.AddSeconds(2)));
        sender.Finish();
        sender.Finish();
        sender.Capture(demo.Tick(timeline, now.AddSeconds(3)));
        await sender.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(sender.Status.Failed);
        Assert.Equal(3, sender.Status.Confirmed);
        Assert.Equal(0, sender.Status.Pending);
        Assert.Equal(6, sent.Count);
        Assert.All(sent.Take(4), bytes => Assert.Equal(sent[0], bytes));
        Assert.True(delays[1] >= TimeSpan.FromSeconds(17));
        var first = Decode(sent[0]);
        Assert.True(first.HasBatchNo);
        Assert.Equal(0, first.BatchNo);
        Assert.Equal("SYNTHETIC", first.GameBuild);
        Assert.Equal("ab92e6493377bb205d7189958edb0ccff2feff5d42de4e7008f0e6544e5c32f1",
            Convert.ToHexStringLower(first.SchemaSha256.Span));
        Assert.Equal(2, first.Samples.Count);
        Assert.Equal(now.AddSeconds(1).ToUnixTimeMilliseconds(), first.Samples[0].CapturedUnixMs);
        var frame = TelemetryStreamResponse.Parser.ParseFrom(first.Samples[0].GameFrame);
        Assert.Equal(GameState.InGame, frame.Game.State);
        Assert.Equal(601UL, frame.Header.Sequence);
        Assert.Equal((float)timeline[600].Game.Fps!.Value, frame.Game.Debug.Fps);
        Assert.Equal((float)timeline[600].Sensors.GpuLoad!.Value, first.Samples[1].Hardware.GpuPercent);
        Assert.Equal(timeline[600].Game.Location, Signal.From(frame).Game.Location);
        Assert.Equal(1, Decode(sent[4]).BatchNo);
        var final = Decode(sent[5]);
        Assert.True(final.FinalBatch);
        Assert.Empty(final.Samples);
        Assert.Equal(2, final.BatchNo);
        Assert.Equal(first.StreamId, final.StreamId);
    }

    [Fact]
    public async Task FullQueuePreservesInflightAndReportsGapInFinalPacket()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var packets = new List<Wire.Batch>();
        using var sender = new DemoUpload(Device, new Handler(async (request, ct) =>
        {
            await gate.Task.WaitAsync(ct);
            var bytes = await request.Content!.ReadAsByteArrayAsync(ct);
            packets.Add(Decode(bytes));
            return Ack(bytes);
        }), 2, NoWait);
        var demo = new Demo();
        var now = DateTimeOffset.UtcNow;
        for (int i = 0; i < 6; i++) sender.Capture(demo.Tick(new(), now.AddSeconds(i)));
        Assert.Equal(2, sender.Status.Pending);
        Assert.Equal(4, sender.Status.SkippedTicks);
        sender.Finish();
        gate.SetResult();
        await sender.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new long[] { 0, 1, 2 }, packets.Select(x => x.BatchNo));
        Assert.True(packets[2].FinalBatch);
        var gap = Assert.Single(packets[2].Samples);
        Assert.Equal(Wire.Gap.Types.Reason.BufferFull, gap.Gap.Reason);
        Assert.Equal(8, gap.Gap.LostSamples);
        Assert.Equal(now.AddSeconds(2).ToUnixTimeMilliseconds(), gap.CapturedUnixMs);
        Assert.Equal(now.AddSeconds(5).ToUnixTimeMilliseconds(), gap.Gap.EndUnixMs);
    }

    [Theory]
    [InlineData(401, null)]
    [InlineData(409, null)]
    [InlineData(307, null)]
    [InlineData(200, "hash")]
    [InlineData(201, "stream")]
    [InlineData(201, "number")]
    public async Task NeverSkipsAnUnconfirmedPacket(int code, string? wrong)
    {
        int count = 0;
        using var sender = new DemoUpload(Device, new Handler(async (request, ct) =>
        {
            count++;
            return wrong == null ? new((HttpStatusCode)code) :
                Ack(await request.Content!.ReadAsByteArrayAsync(ct), (HttpStatusCode)code, wrong);
        }), 3, NoWait);
        sender.Capture(new Demo().Tick(new(), DateTimeOffset.UtcNow));
        await sender.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sender.Status.Failed);
        Assert.False(sender.Status.Recording);
        Assert.Equal(1, sender.Status.Pending);
        Assert.Equal(0, sender.Status.Confirmed);
        Assert.Equal(1, count);
    }
}
