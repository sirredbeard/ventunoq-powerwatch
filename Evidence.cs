using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Powerwatch;

internal sealed class Evidence : IDisposable
{
    private readonly RollingArchive mirror;

    public Evidence(string directory, string source, string bootId, Recovery recovery)
    {
        Directory.CreateDirectory(directory);
        mirror = new RollingArchive(Path.Combine(directory, "segments"), source);
        try
        {
            CopyPstore(directory, bootId);
            if (recovery.Clean == false && recovery.LastBootId != null)
                WriteIncident(directory, source, bootId, recovery);
            if (recovery.LastBootId != null && recovery.LastBootId != bootId)
                WriteVerdict(directory, bootId, recovery);
            _ = Task.Run(() =>
            {
                try
                {
                    Backfill(directory, source, recovery.ValidBytes);
                    ArchivePreviousJournal(directory);
                }
                catch (Exception ex) { Console.Error.WriteLine("Evidence archive: " + ex.Message); }
            });
        }
        catch
        {
            mirror.Dispose();
            throw;
        }
    }

    public void Append(byte[] line) => mirror.Append(line);
    public void Dispose() => mirror.Dispose();

    public static void CapturePstore(string destination)
    {
        Directory.CreateDirectory(destination);
        string capture = Path.Combine(destination, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(capture);
        var files = new List<object>();
        var sources = new Dictionary<string, string?>
        {
            ["/sys/fs/pstore"] = null,
            ["/var/lib/systemd/pstore"] = null
        };
        foreach (string source in sources.Keys.ToArray())
        {
            if (!Directory.Exists(source))
            {
                sources[source] = "not present";
                continue;
            }
            try
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (string file in Directory.GetFiles(source, "*", options).Order(StringComparer.Ordinal))
                {
                    string relative = Path.GetRelativePath(source, file);
                    string group = source == "/sys/fs/pstore" ? "kernel" : "systemd";
                    string path = Path.Combine(capture, group, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    try
                    {
                        using var input = File.OpenRead(file);
                        using var output = new FileStream(path, FileMode.Create, FileAccess.Write);
                        input.CopyTo(output);
                        output.Flush(true);
                        files.Add(new { source = file, archive_path = Path.Combine(group, relative), bytes = output.Length });
                    }
                    catch (IOException ex) { files.Add(new { source = file, error = ex.Message }); }
                    catch (UnauthorizedAccessException ex) { files.Add(new { source = file, error = ex.Message }); }
                }
            }
            catch (IOException ex) { sources[source] = ex.Message; }
            catch (UnauthorizedAccessException ex) { sources[source] = ex.Message; }
        }
        string status = JsonSerializer.Serialize(new { captured_utc = DateTimeOffset.UtcNow, sources, files });
        File.WriteAllText(Path.Combine(capture, "status.json"), status);
        File.WriteAllText(Path.Combine(destination, "status.json"), status);
        foreach (string directory in Directory.GetDirectories(destination, "*", SearchOption.AllDirectories).Prepend(destination))
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        foreach (string file in Directory.GetFiles(destination, "*", SearchOption.AllDirectories))
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.GroupRead | UnixFileMode.OtherRead);
    }

    private static void CopyPstore(string directory, string bootId)
    {
        const string source = "/run/ventunoq-powerwatch/pstore";
        if (!Directory.Exists(source)) return;
        string target = Path.Combine(directory, "pstore", bootId);
        Directory.CreateDirectory(target);
        Native.SyncDirectory(directory);
        Native.SyncDirectory(Path.Combine(directory, "pstore"));
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            string path = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path)) continue;
            using var input = File.OpenRead(file);
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            input.CopyTo(output);
            output.Flush(true);
            Native.SyncDirectory(Path.GetDirectoryName(path)!);
        }
        Native.SyncDirectory(target);
    }

    private static string? Command(params string[] args)
    {
        try
        {
            var start = new ProcessStartInfo(args[0]) { RedirectStandardOutput = true };
            foreach (string arg in args.Skip(1)) start.ArgumentList.Add(arg);
            using var process = Process.Start(start);
            if (process == null) return null;
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0 ? output : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private static void ArchivePreviousJournal(string directory)
    {
        string? last = Command("journalctl", "-b", "-1", "-n", "1", "-o", "json", "--no-pager");
        if (string.IsNullOrWhiteSpace(last)) return;
        using JsonDocument entry = JsonDocument.Parse(last);
        if (!entry.RootElement.TryGetProperty("_BOOT_ID", out JsonElement id) ||
            !Guid.TryParse(id.GetString(), out Guid parsed)) return;
        string boot = parsed.ToString();
        string targetDirectory = Path.Combine(directory, "journals");
        Directory.CreateDirectory(targetDirectory);
        Native.SyncDirectory(directory);
        string target = Path.Combine(targetDirectory, boot + ".jsonl");
        if (File.Exists(target)) return;
        string temporary = target + ".tmp";
        var start = new ProcessStartInfo("journalctl") { RedirectStandardOutput = true };
        foreach (string arg in new[] { "-b", parsed.ToString("N"), "-o", "json", "--no-pager" }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Unable to start journalctl");
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write))
        {
            process.StandardOutput.BaseStream.CopyTo(stream);
            process.WaitForExit();
            if (process.ExitCode != 0) throw new IOException("Unable to archive the previous boot journal");
            stream.Flush(true);
        }
        File.Move(temporary, target);
        Native.SyncDirectory(targetDirectory);
    }

    private sealed class Range
    {
        public double? Min { get; private set; }
        public double? Max { get; private set; }
        public void Add(double value)
        {
            Min = Min.HasValue ? Math.Min(Min.Value, value) : value;
            Max = Max.HasValue ? Math.Max(Max.Value, value) : value;
        }
    }

    private static IEnumerable<string> Slice(IEnumerable<string> paths, string boot, double end, long limit)
    {
        long offset = 0;
        foreach (string path in paths)
        foreach (string line in File.ReadLines(path))
        {
            offset += Encoding.UTF8.GetByteCount(line) + 1;
            if (offset > limit) yield break;
            using JsonDocument record = JsonDocument.Parse(line);
            JsonElement root = record.RootElement;
            if (root.GetProperty("boot_id").GetString() == boot &&
                root.TryGetProperty("uptime_seconds", out JsonElement up) &&
                up.TryGetDouble(out double seconds) && seconds >= end - 300 && seconds <= end)
                yield return line;
        }
    }

    private static void WriteIncident(string directory, string source, string observedBoot, Recovery recovery)
    {
        string id = recovery.LastBootId + "-" + recovery.ValidBytes.ToString(CultureInfo.InvariantCulture);
        string incidents = Path.Combine(directory, "incidents.jsonl");
        using var log = new DurableLog(incidents);
        log.Recover();
        if (File.Exists(incidents))
            foreach (string line in File.ReadLines(incidents))
            {
                using JsonDocument existing = JsonDocument.Parse(line);
                if (existing.RootElement.GetProperty("id").GetString() == id) return;
            }
        var voltage = new Range(); var current = new Range(); var power = new Range();
        var temperature = new Range(); var load = new Range(); var utilization = new Range();
        int samples = 0;
        if (recovery.LastUptimeSeconds is double end)
            foreach (string line in Slice([source], recovery.LastBootId!, end, recovery.ValidBytes))
            {
                using JsonDocument doc = JsonDocument.Parse(line);
                JsonElement root = doc.RootElement;
                if (root.GetProperty("kind").GetString() != "sample") continue;
                samples++;
                JsonElement data = root.GetProperty("data");
                if (data.TryGetProperty("ina232", out JsonElement rails))
                    foreach (JsonElement rail in rails.EnumerateArray())
                    {
                        Add(rail, "bus_voltage_mv", voltage);
                        Add(rail, "current_ma", current);
                        Add(rail, "power_uw", power);
                    }
                if (data.TryGetProperty("thermal", out JsonElement zones))
                    foreach (JsonElement zone in zones.EnumerateArray()) Add(zone, "temperature_millicelsius", temperature);
                if (data.TryGetProperty("cpu", out JsonElement cpu))
                {
                    Add(cpu, "utilization_percent", utilization);
                    if (cpu.TryGetProperty("loadavg", out JsonElement avg) && avg.ValueKind == JsonValueKind.String &&
                        double.TryParse(avg.GetString()?.Split(' ')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                        load.Add(value);
                }
            }
        log.AppendBytes(DurableLog.Serialize(new
        {
            id, kind = "unclean_stop", boot_id = observedBoot,
            wall_time = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            uptime_seconds = Sensors.Uptime(), previous_boot_id = recovery.LastBootId,
            observed_boot_id = observedBoot, same_boot = recovery.LastBootId == observedBoot,
            previous_last_wall_time = recovery.LastWallTime, previous_last_uptime_seconds = recovery.LastUptimeSeconds,
            previous_valid_bytes = recovery.ValidBytes,
            truncated_bytes = recovery.TruncatedBytes, window_seconds = 300, samples,
            ranges = new { voltage_mv = voltage, current_ma = current, power_uw = power,
                           temperature_millicelsius = temperature, load_1m = load, utilization_percent = utilization }
        }));
    }

    private static void WriteVerdict(string directory, string observedBoot, Recovery recovery)
    {
        string path = Path.Combine(directory, "boot-verdicts.jsonl");
        using var log = new DurableLog(path);
        log.Recover();
        foreach (string line in File.ReadLines(path))
        {
            using JsonDocument record = JsonDocument.Parse(line);
            if (record.RootElement.GetProperty("previous_boot_id").GetString() == recovery.LastBootId) return;
        }
        log.AppendBytes(DurableLog.Serialize(new
        {
            kind = "boot_verdict", boot_id = observedBoot,
            wall_time = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            uptime_seconds = Sensors.Uptime(), previous_boot_id = recovery.LastBootId,
            service_stop = recovery.Clean == true ? "clean" : "unclean",
            boot_shutdown = "unknown", previous_last_wall_time = recovery.LastWallTime,
            previous_last_uptime_seconds = recovery.LastUptimeSeconds
        }));
    }

    private static void Backfill(string directory, string source, long limit)
    {
        string? lastBoot = null, lastKind = null, lastWall = null;
        double? lastUptime = null;
        long offset = 0, lastOffset = 0;
        foreach (string line in File.ReadLines(source))
        {
            offset += Encoding.UTF8.GetByteCount(line) + 1;
            if (offset > limit) break;
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement record = doc.RootElement;
            string? boot = record.GetProperty("boot_id").GetString();
            string? kind = record.GetProperty("kind").GetString();
            if (kind == "start" && lastBoot != null &&
                record.GetProperty("data").TryGetProperty("previous", out JsonElement previous) &&
                previous.TryGetProperty("clean", out JsonElement clean) &&
                clean.ValueKind is JsonValueKind.True or JsonValueKind.False &&
                previous.TryGetProperty("last_boot_id", out JsonElement previousBoot) &&
                previousBoot.GetString() == lastBoot)
            {
                var recovery = new Recovery(clean.GetBoolean(), lastWall, lastBoot, lastKind, 0, lastUptime, lastOffset);
                if (!clean.GetBoolean()) WriteIncident(directory, source, boot!, recovery);
                if (boot != lastBoot) WriteVerdict(directory, boot!, recovery);
            }
            lastBoot = boot;
            lastKind = kind;
            lastWall = record.GetProperty("wall_time").GetString();
            lastUptime = record.TryGetProperty("uptime_seconds", out JsonElement u) && u.TryGetDouble(out double n) ? n : null;
            lastOffset = offset;
        }
    }

    private static void Add(JsonElement parent, string name, Range range)
    {
        if (parent.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out double number)) range.Add(number);
    }

    public static void Bundle(string id, string directory, string output)
    {
        string incidents = Path.Combine(directory, "incidents.jsonl");
        string? found = File.ReadLines(incidents).FirstOrDefault(line =>
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            return doc.RootElement.GetProperty("id").GetString() == id;
        });
        if (found == null) throw new ArgumentException("Incident not found");
        using JsonDocument incident = JsonDocument.Parse(found);
        JsonElement item = incident.RootElement;
        string boot = item.GetProperty("previous_boot_id").GetString()!;
        string observedBoot = item.GetProperty("observed_boot_id").GetString()!;
        if (!Guid.TryParse(boot, out _) || !Guid.TryParse(observedBoot, out _))
            throw new InvalidDataException("Invalid incident boot ID");
        double end = item.GetProperty("previous_last_uptime_seconds").GetDouble();
        using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(zip.CreateEntry("incident.json").Open())) writer.WriteLine(found);
        long limit = item.GetProperty("previous_valid_bytes").GetInt64();
        using (var writer = new StreamWriter(zip.CreateEntry("powerwatch-slice.jsonl").Open()))
            foreach (string line in Slice(RollingArchive.Paths(Path.Combine(directory, "segments")), boot, end, limit)) writer.WriteLine(line);
        string journal = Path.Combine(directory, "journals", boot + ".jsonl");
        if (File.Exists(journal)) zip.CreateEntryFromFile(journal, "previous-boot-journal.jsonl");
        string pstore = Path.Combine(directory, "pstore", observedBoot);
        if (Directory.Exists(pstore))
            foreach (string file in Directory.GetFiles(pstore, "*", SearchOption.AllDirectories))
                zip.CreateEntryFromFile(file, "pstore/" + Path.GetRelativePath(pstore, file));
    }
}
