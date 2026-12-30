using System.Diagnostics;

namespace Powerwatch;

internal static class ExtendedSensors
{
    private static long nextSweep;
    private static Task<object>? sweep;

    public static object Read()
    {
        object? latest = null;
        if (sweep is { IsCompleted: true })
        {
            try { latest = sweep.GetAwaiter().GetResult(); }
            catch (Exception ex) { latest = new { error = ex.Message }; }
            sweep = null;
        }
        if (sweep == null && Stopwatch.GetTimestamp() >= nextSweep)
        {
            nextSweep = Stopwatch.GetTimestamp() + 10 * Stopwatch.Frequency;
            sweep = Task.Run(() =>
            {
                string started = DateTimeOffset.UtcNow.ToString("O");
                double startedUptime = Sensors.Uptime();
                object hwmon = Tree("/sys/class/hwmon");
                object supplies = Tree("/sys/class/power_supply");
                object regulators = Tree("/sys/class/regulator");
                object clock = Clock();
                object firmware = Firmware();
                object remoteproc = Remoteproc();
                object pstore = Pstore();
                return (object)new
                {
                    observed_start_utc = started, observed_start_uptime_seconds = startedUptime,
                    observed_end_utc = DateTimeOffset.UtcNow.ToString("O"),
                    observed_end_uptime_seconds = Sensors.Uptime(),
                    hwmon, power_supply = supplies, regulators, clock, firmware, remoteproc, pstore
                };
            });
        }
        return new { interval_seconds = 10, in_progress = sweep != null, latest };
    }

    public static object[] Tree(string root)
    {
        return Sensors.Directories(root, "*").Select(directory =>
        {
            var attributes = new SortedDictionary<string, string?>(StringComparer.Ordinal);
            var links = new SortedDictionary<string, string?>(StringComparer.Ordinal);
            Walk(directory, directory, attributes, links);
            return (object)new { path = directory, attributes, links };
        }).ToArray();
    }

    private static void Walk(string root, string directory, IDictionary<string, string?> attributes,
                             IDictionary<string, string?> links)
    {
        try
        {
            foreach (string path in Directory.GetFileSystemEntries(directory).Order(StringComparer.Ordinal))
            {
                string name = Path.GetRelativePath(root, path);
                try
                {
                    FileAttributes flags = File.GetAttributes(path);
                    if ((flags & FileAttributes.ReparsePoint) != 0)
                        links[name] = new FileInfo(path).LinkTarget;
                    else if ((flags & FileAttributes.Directory) != 0)
                        Walk(root, path, attributes, links);
                    else attributes[name] = ReadAttribute(path);
                }
                catch (IOException) { attributes[name] = null; }
                catch (UnauthorizedAccessException) { attributes[name] = null; }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string? ReadAttribute(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            char[] chars = new char[16384];
            int count = reader.ReadBlock(chars, 0, chars.Length);
            return new string(chars, 0, count).Trim();
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static object Clock()
    {
        return new
        {
            kernel_ntp = Native.NtpState(),
            timesync_marker_present = File.Exists("/run/systemd/timesync/synchronized"),
            timezone = Sensors.ReadText("/etc/timezone"),
            rtc_seconds = Sensors.ReadText("/sys/class/rtc/rtc0/since_epoch")
        };
    }

    public static object Firmware()
    {
        var cells = new SortedDictionary<string, int?>(StringComparer.Ordinal);
        foreach (string device in Sensors.Directories("/sys/bus/nvmem/devices", "*"))
        {
            string directory = Path.Combine(device, "cells");
            try
            {
                foreach (string cell in Directory.GetFiles(directory, "reboot-reason*"))
                {
                    try
                    {
                        byte[] value = File.ReadAllBytes(cell);
                        cells[cell] = value.Length == 1 ? value[0] : null;
                    }
                    catch (IOException) { cells[cell] = null; }
                    catch (UnauthorizedAccessException) { cells[cell] = null; }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new { reboot_reason_cells = cells };
    }

    public static object Remoteproc() => new
    {
        processors = Tree("/sys/class/remoteproc"),
        mcu_serial_present = File.Exists("/dev/ttyACM0"),
        router_socket_present = File.Exists("/run/arduino-router.sock")
    };

    public static object Pstore()
    {
        string? status = Sensors.ReadText("/run/ventunoq-powerwatch/pstore/status.json");
        return new
        {
            startup_capture = status,
            pstore_parameters = Attributes("/sys/module/pstore/parameters"),
            ramoops_parameters = Attributes("/sys/module/ramoops/parameters"),
            ramoops_loaded = Directory.Exists("/sys/module/ramoops")
        };
    }

    private static object? Attributes(string directory)
    {
        if (!Directory.Exists(directory)) return null;
        try { return Directory.GetFiles(directory).ToDictionary(path => Path.GetFileName(path), ReadAttribute); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
