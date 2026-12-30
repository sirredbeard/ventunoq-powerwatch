using System.Text;

namespace Powerwatch;

internal sealed class RollingArchive : IDisposable
{
    private const long SegmentBytes = 64L * 1024 * 1024;
    private readonly string directory;
    private DurableLog? current;
    private long length;
    private int index;

    public RollingArchive(string directory, string source)
    {
        this.directory = directory;
        Directory.CreateDirectory(directory);
        Native.SyncDirectory(Path.GetDirectoryName(Path.GetFullPath(directory))!);
        string[] paths = Paths(directory);
        for (int i = 0; i < paths.Length; i++)
        {
            if (Path.GetFileName(paths[i]) != FileName(i))
                throw new InvalidDataException("Archive segment sequence has a gap");
            if (i < paths.Length - 1)
            {
                using var input = File.OpenRead(paths[i]);
                if (input.Length == 0) throw new InvalidDataException("Empty archive segment");
                input.Position = input.Length - 1;
                if (input.ReadByte() != '\n')
                    throw new InvalidDataException("Incomplete archive segment before the last segment");
            }
        }
        index = Math.Max(0, paths.Length - 1);
        OpenCurrent();
        try
        {
            current!.Recover();
            length = new FileInfo(Path.Combine(directory, FileName(index))).Length;
            Reconcile(source);
        }
        catch
        {
            current?.Dispose();
            throw;
        }
    }

    private static string FileName(int index) => index.ToString("D8") + ".jsonl";
    public static string[] Paths(string directory) =>
        Directory.Exists(directory) ? Directory.GetFiles(directory, "*.jsonl").Order(StringComparer.Ordinal).ToArray() : [];

    private void OpenCurrent()
    {
        string path = Path.Combine(directory, FileName(index));
        current = new DurableLog(path);
        length = new FileInfo(path).Length;
    }

    private void RotateIfNeeded()
    {
        if (length < SegmentBytes) return;
        current!.Dispose();
        index++;
        OpenCurrent();
    }

    public void Append(byte[] line)
    {
        RotateIfNeeded();
        current!.AppendBytes(line);
        length += line.Length;
    }

    private void Reconcile(string source)
    {
        using var primary = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] left = new byte[65536], right = new byte[65536];
        foreach (string path in Paths(directory))
        {
            using var segment = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long remaining = segment.Length;
            if (primary.Length - primary.Position < remaining)
                throw new InvalidDataException("Archive is longer than the source log; neither file was changed");
            while (remaining > 0)
            {
                int count = (int)Math.Min(remaining, left.Length);
                primary.ReadExactly(left.AsSpan(0, count));
                segment.ReadExactly(right.AsSpan(0, count));
                if (!left.AsSpan(0, count).SequenceEqual(right.AsSpan(0, count)))
                    throw new InvalidDataException("Archive differs from the source log; neither file was changed");
                remaining -= count;
            }
        }
        using var reader = new StreamReader(primary, new UTF8Encoding(false, true), false, 65536, true);
        using var batch = new MemoryStream();
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            byte[] data = Encoding.UTF8.GetBytes(line + "\n");
            batch.Write(data);
            if (batch.Length >= 4 * 1024 * 1024)
            {
                Append(batch.ToArray());
                batch.SetLength(0);
            }
        }
        if (batch.Length > 0) Append(batch.ToArray());
    }

    public void Dispose() => current?.Dispose();
}
