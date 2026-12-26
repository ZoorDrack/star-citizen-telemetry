using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Sc.Game.Telemetry.V1;

namespace Relay;

public enum Link { Waiting, Online, DebugOff, BadPassphrase, Unsupported, Demo }

public sealed record Game(
    double? Fps = null, double? Frame = null, double? Main = null,
    double? Render = null, double? Gpu = null, double? UsedGiB = null,
    double? BudgetGiB = null, double? ServerFps = null, double? ServerMin = null,
    double? ServerMax = null, uint? Hitches = null, double? Ping = null,
    double? Loss = null, double? InMbps = null, double? OutMbps = null,
    string? Shard = null, string? Location = null)
{
    public static readonly Game Empty = new();

    public string? Limit
    {
        get
        {
            if (Frame is not > 0 || Main is null || Render is null || Gpu is null) return null;
            var max = Math.Max(Gpu.Value, Math.Max(Main.Value, Render.Value));
            if (max < 0.85 * Frame) return null;
            return max == Gpu ? "GPU" : max == Main ? "CPU · Main" : "CPU · Render";
        }
    }
}

public sealed record Signal(Link Link, Game Game, GameState State = GameState.Unspecified, ulong? Sequence = null)
{
    public Signal(Link link) : this(link, Game.Empty) { }

    public bool InGame => State == GameState.InGame && Link is Link.Online or Link.DebugOff;

    public static Signal From(TelemetryStreamResponse frame)
    {
        static double? Number(float? x) => x is >= 0 and <= float.MaxValue ? x : null;
        static string? Name(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        var location = frame.Actor?.State?.Location?.Hierarchy.Select(x => Name(x.DisplayName))
            .LastOrDefault(x => x != null);
        var state = frame.Game?.State ?? GameState.Unspecified;
        var sequence = frame.Header?.Sequence;
        var d = frame.Game?.Debug;
        if (d == null) return new(Link.DebugOff, new Game(Location: location), state, sequence);

        return new(Link.Online, new Game(
            Fps: Number(d.Fps), Frame: Number(d.FrameTimeMs),
            Main: Number(d.MainThreadMs), Render: Number(d.RenderThreadMs),
            Gpu: d.HasGpuMs ? Number(d.GpuMs) : null,
            UsedGiB: d.Vram?.UsedMb / 1024d, BudgetGiB: d.Vram?.BudgetMb / 1024d,
            ServerFps: Number(d.Server?.Fps), ServerMin: Number(d.Server?.MinFrameTimeMs),
            ServerMax: Number(d.Server?.MaxFrameTimeMs), Hitches: d.Server?.HitchCount,
            Ping: Number(d.Network?.PingMs), Loss: Number(d.Network?.PacketLossPercent),
            InMbps: d.Network?.BitsPerSecondIn / 1e6, OutMbps: d.Network?.BitsPerSecondOut / 1e6,
            Shard: Name(d.ShardName) ?? Name(d.ShardId), Location: location), state, sequence);
    }
}

// One server stream. The UI samples its latest snapshot once per second,
// the refresh rate of GameFrame.debug (independent of the stream frame rate).
public static class Telemetry
{
    public const int DefaultPort = 2942;
    public static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(6);

    public static bool ValidKey(string key) => key.Length is > 0 and <= 128 &&
        key.Trim() == key && key.All(c => c is >= ' ' and <= '~');

    // The generated response marshaller decodes first. Capture the original
    // Protobuf bytes here, without the gRPC headers, credentials or framing.
    private static readonly Method<TelemetryStreamRequest, byte[]> Stream = new(
        MethodType.ServerStreaming, GameTelemetryService.Descriptor.FullName, "TelemetryStream",
        Marshallers.Create<TelemetryStreamRequest>(r => r.ToByteArray(), data => TelemetryStreamRequest.Parser.ParseFrom(data)),
        Marshallers.Create<byte[]>((payload, context) => context.Complete(payload), context => context.PayloadAsNewBuffer()));

    public static async Task ListenAsync(string key, int port, Action<Signal> update, CancellationToken stop,
        GameCapture? capture = null)
    {
        if (!ValidKey(key) || port is < 1024 or > 65535) throw new ArgumentException("Invalid connection settings");
        using var channel = GrpcChannel.ForAddress($"http://127.0.0.1:{port}", new GrpcChannelOptions
        {
            MaxReceiveMessageSize = GameUpload.MaxDecoded,
            HttpHandler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }
        });
        var client = channel.CreateCallInvoker();
        var headers = new Metadata { { "authorization", "Bearer " + key } };
        while (!stop.IsCancellationRequested)
        {
            using var stalled = CancellationTokenSource.CreateLinkedTokenSource(stop);
            stalled.CancelAfter(FrameTimeout);
            try
            {
                using var call = client.AsyncServerStreamingCall(Stream, null,
                    new CallOptions(headers, cancellationToken: stalled.Token), new TelemetryStreamRequest());
                ulong? previous = null;
                await foreach (var payload in call.ResponseStream.ReadAllAsync(stalled.Token))
                {
                    capture?.Target?.Capture(payload, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    TelemetryStreamResponse frame;
                    try { frame = TelemetryStreamResponse.Parser.ParseFrom(payload); }
                    catch (InvalidProtocolBufferException) { continue; }
                    if (frame.Header != null && previous == frame.Header.Sequence) continue;
                    previous = frame.Header?.Sequence;
                    stalled.CancelAfter(FrameTimeout);
                    update(Signal.From(frame));
                }
            }
            catch (RpcException ex) when (ex.StatusCode is StatusCode.Unauthenticated or StatusCode.PermissionDenied)
            {
                update(new(Link.BadPassphrase));
                return; // A regenerated passphrase needs user input. Do not retry the old one.
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.Unimplemented)
            {
                update(new(Link.Unsupported));
                return;
            }
            catch (RpcException) { } // Game stopped, throttled or restarting.
            catch (OperationCanceledException) when (stalled.IsCancellationRequested) { }
            finally { capture?.Target?.EndStream(); }
            if (stop.IsCancellationRequested) return;
            update(new(Link.Waiting));
            try { await Task.Delay(TimeSpan.FromSeconds(3), stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        }
    }
}
