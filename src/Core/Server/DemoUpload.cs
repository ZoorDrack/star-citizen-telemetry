namespace Relay;

public sealed class DemoUpload : UploadQueue
{
    public DemoUpload(ServerDevice device) : this(device, null, Capacity, Task.Delay) { }

    internal DemoUpload(ServerDevice device, HttpMessageHandler? handler, int capacity,
        Func<TimeSpan, CancellationToken, Task> delay)
        : base(device, handler, capacity, delay, demo: true) { }

    public void Capture(Demo.Reading reading)
    {
        ArgumentNullException.ThrowIfNull(reading);
        lock (Sync)
        {
            if (!Recording) return;
            if (Full)
            {
                Skip(reading.Time, 2); // one game frame and one hardware reading
                return;
            }
            DemoPacket.Append(Current(), reading);
            Flush();
        }
    }
}
