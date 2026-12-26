using System.Text.Json;
using ZstdSharp;
using Wire = Relay.Ingest.V1;

namespace Relay;

public readonly record struct UploadStatus(int Pending, long Confirmed, long SkippedTicks,
    bool Recording, bool Failed, string Message, bool StreamOpen, bool Paused);

// One immutable server binding. Only the worker compresses and sends data.
// The in-flight batch stays at the head until all three ACK fields match.
public abstract class UploadQueue : IDisposable
{
    public const int Capacity = 600;
    private readonly Queue<Wire.Batch> queue = new();
    private readonly SemaphoreSlim ready = new(0);
    private readonly CancellationTokenSource stop = new();
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly int capacity;
    private readonly bool demo;
    private readonly Timer? timer;
    private string? stream;
    private long next, confirmed, skipped;
    private bool failed, disposed;
    private Wire.Batch? pending;
    private Wire.Sample? gap;
    private string message = "Ожидание первого замера.";
    public Task Completion { get; }

    private protected object Sync => queue;
    private protected bool Recording { get; private set; } = true;
    private protected bool StreamOpen => stream != null;
    private protected bool Paused { get; set; }
    private protected bool Full => queue.Count >= capacity;
    private protected int QueuedBytes { get; private set; }
    private protected int PendingBytes { get; set; }
    private protected int PendingSamples => (pending?.Samples.Count ?? 0) + (gap == null ? 0 : 1);

    private protected UploadQueue(ServerDevice device, HttpMessageHandler? handler, int capacity,
        Func<TimeSpan, CancellationToken, Task> delay, bool demo)
    {
        if (!device.Valid || capacity < 1) throw new ArgumentException("Некорректная привязка.");
        this.capacity = capacity;
        this.delay = delay;
        this.demo = demo;
        if (!demo)
        {
            message = "Ожидание кадров игры…";
            timer = new Timer(_ =>
            {
                lock (Sync)
                {
                    if (Recording && pending != null) Flush();
                }
            });
        }
        Completion = Task.Run(() => RunAsync(device, handler, stop.Token));
    }

    public UploadStatus Status
    {
        get
        {
            lock (Sync) return new(queue.Count + (pending == null ? 0 : 1), confirmed, skipped,
                Recording, failed, message, StreamOpen, Recording && Paused);
        }
    }

    // All producer operations run under Sync. Once enqueued a batch is immutable.
    private protected Wire.Batch Current()
    {
        if (pending == null)
        {
            stream ??= Guid.NewGuid().ToString("D");
            pending = RelayPacket.Create(stream, next++, demo);
            timer?.Change(1000, Timeout.Infinite);
        }
        if (gap != null)
        {
            pending.Samples.Add(gap);
            gap = null;
        }
        return pending;
    }

    private protected void Skip(long time, int count)
    {
        skipped++;
        gap ??= new Wire.Sample { CapturedUnixMs = time,
            Gap = new Wire.Gap { Reason = Wire.Gap.Types.Reason.BufferFull } };
        gap.Gap.EndUnixMs = Math.Max(gap.Gap.EndUnixMs, time);
        gap.Gap.LostSamples += count;
    }

    private protected void Flush(bool final = false)
    {
        var batch = Current();
        timer?.Change(Timeout.Infinite, Timeout.Infinite);
        batch.FinalBatch = final;
        queue.Enqueue(batch);
        QueuedBytes += batch.CalculateSize();
        pending = null;
        PendingBytes = 0;
        if (final)
        {
            stream = null;
            next = 0;
        }
        ready.Release();
    }

    // A reconnect closes only the current RPC, not the device's delivery worker.
    // Failed connection attempts never create streams. While full, coalesce losses
    // instead of adding a new terminal packet for every unsuccessful reconnect.
    private protected void CloseStream()
    {
        if (Recording && (stream != null || (gap != null && !Full))) Flush(final: true);
    }

    public void Finish()
    {
        lock (Sync)
        {
            if (!Recording) return;
            Recording = false;
            if (demo || stream != null || gap != null) Flush(final: true);
            else if (queue.Count == 0) message = "Передача остановлена.";
            ready.Release(); // wake an idle worker even if there were no frames
        }
    }

    private void Fail(string detail)
    {
        lock (Sync)
        {
            Recording = false;
            failed = true;
            message = detail;
        }
    }

    private async Task RunAsync(ServerDevice device, HttpMessageHandler? handler, CancellationToken cancel)
    {
        try
        {
            using var client = new RelayServer(device.Origin, handler, delay);
            using var compressor = new Compressor(3);
            while (true)
            {
                await ready.WaitAsync(cancel);
                Wire.Batch batch;
                lock (Sync)
                {
                    if (disposed || queue.Count == 0) return;
                    batch = queue.Peek();
                }
                var packet = new RelayPacket(batch, compressor);
                if (packet.Oversize) lock (Sync) skipped++;
                int backoff = 1;
                while (true)
                {
                    cancel.ThrowIfCancellationRequested();
                    Delivery result;
                    try { result = await client.SendAsync(device.Token, packet, cancel); }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException)
                    {
                        cancel.ThrowIfCancellationRequested();
                        result = new(DeliveryKind.Retry, "Нет подтверждения. Проверьте сеть и сертификат.");
                    }
                    if (result.Kind == DeliveryKind.Acknowledged) break;
                    if (result.Kind == DeliveryKind.Rejected)
                    {
                        Fail(result.Message!);
                        return;
                    }
                    var seconds = Math.Max(Math.Min(60, backoff + Random.Shared.NextDouble()),
                        result.RetryAfter?.TotalSeconds ?? 0);
                    var wait = TimeSpan.FromSeconds(Math.Min(seconds, 86400));
                    lock (Sync) message = $"{result.Message} Повтор в {DateTime.Now.Add(wait):HH:mm:ss}.";
                    await delay(wait, cancel);
                    backoff = Math.Min(60, backoff * 2);
                }
                lock (Sync)
                {
                    if (disposed) return;
                    QueuedBytes -= queue.Dequeue().CalculateSize();
                    confirmed++;
                    message = batch.FinalBatch
                        ? (Recording ? "Поток завершён. Ожидание игры…" : "Поток завершён.")
                        : "Сервер подтверждает пакеты.";
                    if (!Recording && queue.Count == 0) return;
                }
                // Drain the backlog below the API limit of 600 requests/minute.
                await delay(TimeSpan.FromMilliseconds(150), cancel);
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception)
        {
            // Never log requests, tokens, exception data or packet bodies.
            Fail("Не удалось подготовить или отправить пакет. Передача остановлена.");
        }
    }

    public void Dispose()
    {
        lock (Sync)
        {
            if (disposed) return;
            disposed = true;
            Recording = false;
            timer?.Dispose();
            queue.Clear();
            pending = null;
            gap = null;
        }
        stop.Cancel();
        _ = Completion.ContinueWith(_ => { ready.Dispose(); stop.Dispose(); }, TaskScheduler.Default);
    }
}
