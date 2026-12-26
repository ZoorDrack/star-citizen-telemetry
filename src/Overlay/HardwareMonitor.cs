using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;

namespace Relay;

// Sensor polling and driver calls stay off the UI and gRPC threads.
internal sealed class HardwareMonitor : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private volatile Hardware latest = new();
    private long idle, kernel, user;

    public HardwareMonitor() => worker = Task.Run(() => MonitorAsync(stop.Token));
    public Hardware Latest => latest;
    public event Action<Hardware, DateTimeOffset>? Sampled;

    private async Task MonitorAsync(CancellationToken token)
    {
        var computer = new Computer { IsCpuEnabled = true, IsGpuEnabled = true };
        try
        {
            try { computer.Open(); }
            catch (Exception) { /* GetSystemTimes remains usable without driver access. */ }
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            do
            {
                double? cpu = ReadCpuLoad(), cpuTemp = null, gpu = null, gpuTemp = null;
                foreach (var device in computer.Hardware)
                {
                    try
                    {
                        device.Update();
                        var sensors = device.Sensors;
                        if (device.HardwareType == HardwareType.Cpu)
                        {
                            cpu ??= Read(sensors, SensorType.Load, "CPU Total");
                            cpuTemp ??= Read(sensors, SensorType.Temperature,
                                "CPU Package", "Core (Tdie)", "Core (Tctl/Tdie)", "Core Max", "CPU Cores", "Core (Tctl)");
                        }
                        else if (device.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
                        {
                            double? load = Read(sensors, SensorType.Load, "GPU Core", "D3D 3D", "GPU Render/Compute");
                            var temp = Read(sensors, SensorType.Temperature, "GPU Core");
                            // Keep readings paired, even on laptops with integrated and discrete GPUs.
                            if ((load ?? -1) > (gpu ?? -1) || (load == gpu && gpuTemp == null))
                            {
                                gpu = load;
                                gpuTemp = temp;
                            }
                        }
                    }
                    catch (Exception) { /* One inaccessible adapter must not hide the rest. */ }
                }
                var reading = new Hardware(cpu, cpuTemp, gpu, gpuTemp);
                latest = reading;
                Sampled?.Invoke(reading, DateTimeOffset.UtcNow);
            } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            try { computer.Close(); }
            catch (Exception) { /* A device may have been disconnected. */ }
        }
    }

    private static double? Read(ISensor[] sensors, SensorType type, params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
            foreach (var sensor in sensors)
                if (sensor.SensorType == type && sensor.Name == name && sensor.Value is float v &&
                    (type == SensorType.Load ? v is >= 0 and <= 100 : v is > 0 and < 150))
                    return v;
        return null;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    private double? ReadCpuLoad()
    {
        if (!GetSystemTimes(out var i, out var k, out var u)) return null;
        // The Windows kernel counter includes idle time.
        var total = (k - kernel) + (u - user);
        var busy = total - (i - idle);
        var valid = kernel != 0 && total > 0;
        (idle, kernel, user) = (i, k, u);
        return valid ? Math.Clamp(100d * busy / total, 0, 100) : null;
    }

    public void Dispose()
    {
        stop.Cancel();
        if (worker.Wait(TimeSpan.FromSeconds(2))) stop.Dispose();
    }
}
