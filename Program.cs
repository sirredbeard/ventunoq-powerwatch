using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

[assembly: SupportedOSPlatform("linux")]

namespace Powerwatch;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            string path = args.Length switch
            {
                0 => "/var/lib/ventunoq-powerwatch/powerwatch.jsonl",
                2 when args[0] == "--log" => Path.GetFullPath(args[1]),
                _ => throw new ArgumentException("Usage: ventunoq-powerwatch [--log PATH]")
            };
            string bootId = File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();
            if (!Guid.TryParse(bootId, out _))
                throw new InvalidDataException("Invalid boot ID");

            using var cancel = new CancellationTokenSource();
            using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
            {
                ctx.Cancel = true;
                cancel.Cancel();
            });
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
            {
                ctx.Cancel = true;
                cancel.Cancel();
            });
            using var log = new DurableLog(path);
            Recovery recovery = log.Recover();
            var sensors = new Sensors();
            log.Append(Record("start", bootId, new { previous = recovery }));
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                do
                {
                    log.Append(Record("sample", bootId, sensors.Read()));
                } while (await timer.WaitForNextTickAsync(cancel.Token));
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
            }
            log.Append(Record("stop", bootId, new { reason = "signal" }));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static object Record(string kind, string bootId, object data) => new
    {
        kind,
        boot_id = bootId,
        wall_time = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        uptime_seconds = Sensors.Uptime(),
        data
    };
}

internal sealed record Recovery(bool? Clean, string? LastWallTime, string? LastBootId,
                                string? LastKind, long TruncatedBytes);

internal sealed class DurableLog : IDisposable
{
    private readonly FileStream stream;
    private bool locked;

    public DurableLog(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read,
                                4096, FileOptions.None);
        try
        {
            stream.Lock(0, 1);
            locked = true;
            Native.SyncDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public Recovery Recover()
    {
        long length = stream.Length;
        if (length == 0) return new(null, null, null, null, 0);

        long end = FindNewline(length);
        long validLength = end + 1;
        if (validLength != length)
        {
            stream.SetLength(validLength);
            stream.Flush(true);
        }
        if (end < 0) return new(false, null, null, null, length);

        long previous = FindNewline(end);
        long size = end - previous - 1;
        if (size <= 0 || size > 1024 * 1024)
            throw new InvalidDataException("Invalid final complete record; log left unchanged");
        byte[] line = new byte[(int)size];
        stream.Position = previous + 1;
        stream.ReadExactly(line);
        using JsonDocument document = JsonDocument.Parse(line);
        JsonElement record = document.RootElement;
        string? kind = record.GetProperty("kind").GetString();
        return new(kind == "stop" && length == validLength, record.GetProperty("wall_time").GetString(),
                   record.GetProperty("boot_id").GetString(), kind, length - validLength);
    }

    private long FindNewline(long before)
    {
        byte[] buffer = new byte[4096];
        while (before > 0)
        {
            int count = (int)Math.Min(before, buffer.Length);
            before -= count;
            stream.Position = before;
            stream.ReadExactly(buffer.AsSpan(0, count));
            for (int i = count - 1; i >= 0; --i)
                if (buffer[i] == (byte)'\n') return before + i;
        }
        return -1;
    }

    public void Append(object record)
    {
        byte[] line = JsonSerializer.SerializeToUtf8Bytes(record, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never
        });
        stream.Position = stream.Length;
        stream.Write(line);
        stream.WriteByte((byte)'\n');
        stream.Flush(true);
    }

    public void Dispose()
    {
        if (locked) stream.Unlock(0, 1);
        stream.Dispose();
    }
}

internal static partial class Native
{
    [LibraryImport("libc", EntryPoint = "open", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf8)]
    private static partial SafeFileHandle Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Fsync(SafeFileHandle fd);

    public static void SyncDirectory(string path)
    {
        using SafeFileHandle fd = Open(path, 0x80000);
        if (fd.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError(), "open log directory");
        if (Fsync(fd) != 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "fsync log directory");
    }
}

internal sealed class Sensors
{
    private ulong? lastTotal;
    private ulong? lastIdle;

    private static string? ReadText(string path)
    {
        try { return File.ReadAllText(path).Trim(); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static long? ReadLong(string path) =>
        long.TryParse(ReadText(path), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : null;

    private static string[] Directories(string path, string pattern)
    {
        try { return Directory.GetDirectories(path, pattern).Order(StringComparer.Ordinal).ToArray(); }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    public static double Uptime()
    {
        string first = File.ReadAllText("/proc/uptime").Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        return double.Parse(first, CultureInfo.InvariantCulture);
    }

    public object Read()
    {
        var hwmon = Directories("/sys/class/hwmon", "hwmon*");
        var ina = hwmon.Where(d => ReadText(Path.Combine(d, "name")) == "ina232")
            .Select(d => new
            {
                path = d,
                bus_voltage_mv = ReadLong(Path.Combine(d, "in1_input")),
                shunt_voltage_mv = ReadLong(Path.Combine(d, "in0_input")),
                current_ma = ReadLong(Path.Combine(d, "curr1_input")),
                power_uw = ReadLong(Path.Combine(d, "power1_input"))
            }).ToArray();
        var ucsi = Directories("/sys/class/power_supply", "*")
            .Where(d => Path.GetFileName(d).StartsWith("ucsi-source-psy", StringComparison.Ordinal))
            .Select(d => new
            {
                name = Path.GetFileName(d),
                type = ReadText(Path.Combine(d, "type")),
                scope = ReadText(Path.Combine(d, "scope")),
                online = ReadLong(Path.Combine(d, "online")),
                usb_type = ReadText(Path.Combine(d, "usb_type")),
                voltage_now_uv = ReadLong(Path.Combine(d, "voltage_now")),
                voltage_min_uv = ReadLong(Path.Combine(d, "voltage_min")),
                voltage_max_uv = ReadLong(Path.Combine(d, "voltage_max")),
                current_now_ua = ReadLong(Path.Combine(d, "current_now")),
                current_max_ua = ReadLong(Path.Combine(d, "current_max")),
                power_now_uw = ReadLong(Path.Combine(d, "power_now"))
            }).ToArray();
        var cpufreq = Directories("/sys/devices/system/cpu/cpufreq", "policy*").Select(d => new
        {
            policy = Path.GetFileName(d),
            cpus = ReadText(Path.Combine(d, "affected_cpus")),
            current_khz = ReadLong(Path.Combine(d, "scaling_cur_freq")),
            minimum_khz = ReadLong(Path.Combine(d, "scaling_min_freq")),
            maximum_khz = ReadLong(Path.Combine(d, "scaling_max_freq")),
            governor = ReadText(Path.Combine(d, "scaling_governor"))
        }).ToArray();
        var thermal = Directories("/sys/class/thermal", "thermal_zone*").Select(d => new
        {
            zone = Path.GetFileName(d),
            type = ReadText(Path.Combine(d, "type")),
            temperature_millicelsius = ReadLong(Path.Combine(d, "temp"))
        }).ToArray();
        var memory = new Dictionary<string, long?>();
        string? meminfo = ReadText("/proc/meminfo");
        if (meminfo != null)
            foreach (string line in meminfo.Split('\n'))
            {
                string[] parts = line.Split([':', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && long.TryParse(parts[1], out long value))
                    memory[parts[0]] = value;
            }
        return new
        {
            ina232 = ina,
            ucsi,
            cpu = new { loadavg = ReadText("/proc/loadavg"), utilization_percent = CpuUtilization() },
            cpufreq,
            thermal,
            meminfo = memory
        };
    }

    private double? CpuUtilization()
    {
        string? line = ReadText("/proc/stat")?.Split('\n').FirstOrDefault();
        if (line == null) return null;
        string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 5 || fields[0] != "cpu") return null;
        var values = new List<ulong>();
        foreach (string field in fields.Skip(1).Take(8))
        {
            if (!ulong.TryParse(field, out ulong value)) return null;
            values.Add(value);
        }
        ulong total = values.Aggregate(0UL, (sum, n) => sum + n);
        ulong idle = values[3] + (values.Count > 4 ? values[4] : 0);
        double? result = null;
        if (lastTotal is ulong t && lastIdle is ulong i && total > t && idle >= i && idle - i <= total - t)
            result = 100.0 * (1.0 - (double)(idle - i) / (total - t));
        lastTotal = total;
        lastIdle = idle;
        return result;
    }
}
