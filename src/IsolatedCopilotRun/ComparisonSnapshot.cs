using System.Buffers.Binary;
using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace IsolatedCopilotRun;

internal sealed record SnapshotFile(bool Executable, byte[] Content);

internal sealed partial class ComparisonSnapshot
{
    internal const int MaxFiles = 1024;
    internal const int MaxBytes = 16 * 1024 * 1024;
    internal const int MaxTarSize = MaxBytes + MaxFiles * 4096;
    private readonly SortedDictionary<string, SnapshotFile> _files = new(StringComparer.Ordinal);
    private int _size;

    public bool Contains(string path) => _files.ContainsKey(path);

    internal IReadOnlyDictionary<string, SnapshotFile> Files => _files;

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,100}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Segment();

    public static bool SupportsPath(string path) => path.Length <= 240
        && path.Split('/').All(segment => Segment().IsMatch(segment) && segment is not ("." or "..")
            && !segment.Equals(".git", StringComparison.OrdinalIgnoreCase));

    public void Add(string path, SnapshotFile file)
    {
        if (!SupportsPath(path) || _files.Count >= MaxFiles || file.Content.Length > MaxBytes - _size
            || !_files.TryAdd(path, file))
        {
            throw new InvalidDataException("The snapshot has an unsupported path, duplicate, or exceeds the project limit.");
        }
        _size += file.Content.Length;
    }

    public string GetIdentity()
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> metadata = stackalloc byte[9];
        foreach (var (path, file) in _files)
        {
            byte[] name = Encoding.UTF8.GetBytes(path);
            BinaryPrimitives.WriteInt32BigEndian(metadata, name.Length);
            BinaryPrimitives.WriteInt32BigEndian(metadata[4..], file.Content.Length);
            metadata[8] = file.Executable ? (byte)1 : (byte)0;
            sha.AppendData(metadata);
            sha.AppendData(name);
            sha.AppendData(file.Content);
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    public byte[] ToArchive()
    {
        using var archive = new MemoryStream();
        using (var writer = new TarWriter(archive, leaveOpen: true))
        {
            foreach (var (path, file) in _files)
            {
                using var data = new MemoryStream(file.Content, writable: false);
                const UnixFileMode readable = UnixFileMode.UserRead | UnixFileMode.UserWrite
                    | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
                const UnixFileMode executable = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, path)
                {
                    DataStream = data,
                    Mode = readable | (file.Executable ? executable : 0)
                });
            }
        }
        return archive.ToArray();
    }

    public static async Task<ComparisonSnapshot> FromArchiveAsync(byte[] archive, CancellationToken token,
        ComparisonSnapshot? baseline = null)
    {
        if (archive.Length > MaxTarSize)
        {
            throw new InvalidDataException("The captured project exceeds the archive limit.");
        }
        using var reader = new TarReader(new MemoryStream(archive, writable: false));
        var snapshot = new ComparisonSnapshot();
        while (await reader.GetNextEntryAsync(cancellationToken: token) is { } entry)
        {
            string path = entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name;
            if (entry.EntryType == TarEntryType.Directory && (path is "" or "." || SupportsPath(path.TrimEnd('/'))))
            {
                continue;
            }
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                || !SupportsPath(path))
            {
                throw new InvalidDataException("The captured project contains an unsupported file.");
            }
            if (baseline is not null && !baseline.Contains(path) && path.EndsWith(".pyc", StringComparison.Ordinal)
                && path.Split('/')[..^1].Contains("__pycache__", StringComparer.Ordinal))
            {
                continue;
            }
            if (entry.Length > MaxBytes - snapshot._size)
            {
                throw new InvalidDataException("The captured project exceeds the size limit.");
            }
            byte[] content = new byte[entry.Length];
            if (content.Length != 0)
            {
                await entry.DataStream!.ReadExactlyAsync(content, token);
            }
            snapshot.Add(path, new(entry.Mode.HasFlag(UnixFileMode.UserExecute), content));
        }
        return snapshot;
    }
}
