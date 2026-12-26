using System.Text.Json;
using ZstdSharp;
using Wire = Relay.Ingest.V1;

namespace Relay;

public readonly record struct UploadStatus(int Pending, long Confirmed, long SkippedTicks,
    bool Recording, bool Failed, string Message);

// One stream belongs to one immutable binding. Only the worker uses the compressor and HTTP.
// The FIFO includes the in-flight item. At most one extra slot is reserved for final_batch.
public sealed class DemoUpload : IDisposable
{
    public const int Capacity = 600;
    private readonly record struct Item(Demo.Reading? Reading, Wire.Sample? Gap);
    private readonly Queue<Item> queue = new();
    private readonly SemaphoreSlim ready = new(0);
    private readonly CancellationTokenSource stop = new();
    private readonly string stream = Guid.NewGuid().ToString("D");
    private readonly int capacity;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private bool recording = true, failed, disposed;
    private long confirmed, skipped;
    private Wire.Sample? gap;
    private string message = "Ожидание первого замера.";
    public Task Completion { get; }

    public DemoUpload(ServerDevice device) : this(device, null, Capacity, Task.Delay) { }

    internal DemoUpload(ServerDevice device, HttpMessageHandler? handler, int capacity,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        if (!device.Valid || capacity < 1) throw new ArgumentException("Некорректная привязка.");
        this.capacity = capacity;
        this.delay = delay;
        Completion = Task.Run(() => RunAsync(device, handler, stop.Token));
    }

    public UploadStatus Status
    {
        get { lock (queue) return new(queue.Count, confirmed, skipped, recording, failed, message); }
    }

    public void Capture(Demo.Reading reading)
    {
        ArgumentNullException.ThrowIfNull(reading);
        lock (queue)
        {
            if (!recording) return;
            if (queue.Count >= capacity)
            {
                // Preserve every pending packet. Remember just the bounds and size of the loss.
                skipped++;
                gap ??= new Wire.Sample { CapturedUnixMs = reading.Time,
                    Gap = new Wire.Gap { Reason = Wire.Gap.Types.Reason.BufferFull } };
                gap.Gap.EndUnixMs = Math.Max(gap.CapturedUnixMs, reading.Time);
                gap.Gap.LostSamples += 2; // one game frame and one hardware reading
                return;
            }
            Enqueue(reading);
        }
    }

    public void Finish()
    {
        lock (queue)
        {
            if (!recording) return;
            recording = false;
            Enqueue(null);
        }
    }

    private void Enqueue(Demo.Reading? reading)
    {
        queue.Enqueue(new(reading, gap));
        gap = null;
        ready.Release();
    }

    private void Fail(string detail)
    {
        lock (queue)
        {
            recording = false;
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
                Item item;
                lock (queue)
                {
                    if (disposed) return;
                    item = queue.Peek();
                }
                var packet = new DemoPacket(stream, confirmed, item.Reading, item.Gap, compressor);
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
                    lock (queue) message = $"{result.Message} Повтор в {DateTime.Now.Add(wait):HH:mm:ss}.";
                    await delay(wait, cancel);
                    backoff = Math.Min(60, backoff * 2);
                }
                lock (queue)
                {
                    if (disposed) return;
                    queue.Dequeue();
                    confirmed++;
                    message = item.Reading == null ? "Поток завершён." : "Сервер подтверждает пакеты.";
                }
                if (item.Reading == null) return;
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
        lock (queue)
        {
            if (disposed) return;
            disposed = true;
            recording = false;
            queue.Clear();
            gap = null;
        }
        stop.Cancel();
        _ = Completion.ContinueWith(_ => { ready.Dispose(); stop.Dispose(); }, TaskScheduler.Default);
    }
}
