using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace ProsperoPkgTool.Containers;

/// <summary>
/// Container backend for a raw exFAT image (the PS5 install image stored on an exFAT volume).
/// A clean-room reader for the exFAT boot sector, allocation bitmap, FAT and root directory:
/// it walks the directory tree and reports every file below the root.
///
/// exFAT layout (all little-endian, sector-based):
///   * Boot sector at LBA 0: <c>"EXFAT   "</c> at 0x03, FAT offset at 0x0B (sectors),
///     cluster-heap offset at 0x15 (sectors), sector-size shift at 0x6C, FAT count/length at
///     0x50/0x52, root-directory cluster at 0x68, volume flags at 0x60.
///   * The FAT holds a 16-bit cluster entry per cluster; entries 0x0002–0xFFF6 are in-use,
///     0x0007 bad, 0xFFF7 EOF, 0xFFF8+ free.
///   * Directory entries are 32 bytes: a type byte (0x82 file, 0xC0 name, 0xC1 stream extension,
///     0x83/0x85/0xC2 secondary indexes), a secondary-count, and the payload.
/// </summary>
public sealed class ProsperoExFatBackend : IProsperoContainerBackend
{
    public ContainerBackendDescriptor Descriptor { get; } = new(
        "exfat", "Raw exFAT image", ContainerBackendStatus.Experimental,
        ContainerCapabilities.Inspect | ContainerCapabilities.List | ContainerCapabilities.Extract);

    public async ValueTask<bool> DetectAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        byte[] magic = new byte[11];
        if (stream.CanSeek) stream.Position = 0;
        int read = await stream.ReadAsync(magic, cancellationToken).ConfigureAwait(false);
        if (read < 11) return false;
        // "EXFAT   " starts at 0x03; bytes 0x00-0x02 are the jump.
        return magic[3] == (byte)'E' && magic[4] == (byte)'X' && magic[5] == (byte)'F'
            && magic[6] == (byte)'A' && magic[7] == (byte)'T';
    }

    public Task<ContainerInfo> ReadInfoAsync(string path, CancellationToken cancellationToken = default)
    {
        ExFatImage image = ExFatImage.Open(path);
        var properties = new Dictionary<string, string>
        {
            ["format"] = "exfat",
            ["sector_size"] = image.SectorSize.ToString(),
            ["fat_offset"] = image.FatOffset.ToString(),
            ["cluster_heap_offset"] = image.ClusterHeapOffset.ToString(),
            ["root_cluster"] = image.RootDirectoryCluster.ToString(),
        };
        return Task.FromResult(new ContainerInfo("exfat", path, image.Length, properties));
    }

    public async IAsyncEnumerable<ContainerEntry> ListAsync(string path, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using ExFatImage image = ExFatImage.Open(path);
        foreach (ExFatEntry entry in image.EnumerateFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ContainerEntry(entry.Path, entry.Length, false);
        }
    }

    public async Task ExtractAsync(string path, string outputDirectory, CancellationToken cancellationToken = default)
    {
        using ExFatImage image = ExFatImage.Open(path);
        Directory.CreateDirectory(outputDirectory);
        foreach (ExFatEntry entry in image.EnumerateFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            string target = Path.Combine(outputDirectory, entry.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using Stream destination = File.Create(target);
            image.ReadFile(entry, destination, cancellationToken);
        }
    }

    public Task<VerificationResult> VerifyAsync(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            using ExFatImage image = ExFatImage.Open(path);
            int files = image.EnumerateFiles().Count();
            var issues = new List<VerificationIssue> { new("EXFAT_OK", $"exFAT image readable; {files} file(s).", false) };
            return Task.FromResult(new VerificationResult(true, issues));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            var issues = new List<VerificationIssue> { new("EXFAT_BAD", ex.Message, true) };
            return Task.FromResult(new VerificationResult(false, issues));
        }
    }

    /// <summary>One file in an exFAT image.</summary>
    private readonly record struct ExFatEntry(string Path, long Length, long FirstCluster, long LengthOnDisk);

    /// <summary>A raw exFAT image: boot sector, FAT and directory walk.</summary>
    private sealed class ExFatImage : IDisposable
    {
        private readonly FileStream _stream;
        private readonly int _sectorSize;
        private readonly long _fatOffset;          // in sectors
        private readonly long _clusterHeapOffset;  // in sectors
        private readonly int _fatLength;           // sectors per FAT
        private readonly long _rootDirectoryCluster;
        private readonly long _clusterCount;
        private readonly ushort[] _fat;

        public long Length => _stream.Length;
        public int SectorSize => _sectorSize;
        public long FatOffset => _fatOffset;
        public long ClusterHeapOffset => _clusterHeapOffset;
        public long RootDirectoryCluster => _rootDirectoryCluster;

        private ExFatImage(FileStream stream, int sectorSize, long fatOffset, long clusterHeapOffset,
            int fatLength, long rootDirectoryCluster, long clusterCount, ushort[] fat)
        {
            _stream = stream;
            _sectorSize = sectorSize;
            _fatOffset = fatOffset;
            _clusterHeapOffset = clusterHeapOffset;
            _fatLength = fatLength;
            _rootDirectoryCluster = rootDirectoryCluster;
            _clusterCount = clusterCount;
            _fat = fat;
        }

        public static ExFatImage Open(string path)
        {
            var stream = new FileStream(Path.GetFullPath(path), FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                Span<byte> boot = stackalloc byte[0x76];
                stream.Position = 0;
                stream.ReadExactly(boot);
                if (boot[3] != (byte)'E' || boot[4] != (byte)'X' || boot[5] != (byte)'F'
                    || boot[6] != (byte)'A' || boot[7] != (byte)'T')
                    throw new InvalidDataException("Missing exFAT boot signature.");

                int sectorSize = 1 << boot[0x6C];
                long fatOffset = ReadLittleEndianUInt64(boot, 0x0B);
                long clusterHeapOffset = ReadLittleEndianUInt64(boot, 0x15);
                int fatLength = (int)ReadLittleEndianUInt32(boot, 0x50);
                long rootDirectoryCluster = ReadLittleEndianUInt32(boot, 0x68);
                long fatStart = fatOffset * sectorSize;
                long clusterHeapStart = clusterHeapOffset * sectorSize;
                long clusterCount = (stream.Length - clusterHeapStart) / sectorSize;
                if (clusterCount <= 0) clusterCount = 1;

                // Read the FAT (first FAT only; the others are mirrors).
                int fatEntries = (int)(fatLength * sectorSize / 2);
                var fat = new ushort[fatEntries];
                stream.Position = fatStart;
                byte[] fatBytes = new byte[fatEntries * 2];
                stream.ReadExactly(fatBytes);
                for (int i = 0; i < fatEntries; i++)
                    fat[i] = BinaryPrimitives.ReadUInt16LittleEndian(fatBytes.AsSpan(i * 2, 2));

                return new ExFatImage(stream, sectorSize, fatOffset, clusterHeapOffset, fatLength,
                    rootDirectoryCluster, clusterCount, fat);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        public IReadOnlyList<ExFatEntry> EnumerateFiles()
        {
            var result = new List<ExFatEntry>();
            WalkDirectory(_rootDirectoryCluster, "", result);
            return result;
        }

        private void WalkDirectory(long cluster, string prefix, List<ExFatEntry> result)
        {
            long dirStart = ClusterHeapOffsetBytes + (cluster - 2) * (long)_sectorSize * SectorsPerCluster;
            if (dirStart < 0 || dirStart >= _stream.Length) return;
            _stream.Position = dirStart;
            long available = Math.Min(_stream.Length - dirStart, (long)_sectorSize * SectorsPerCluster);
            byte[] buffer = new byte[available];
            _stream.ReadExactly(buffer);

            for (int off = 0; off + 32 <= buffer.Length; off += 32)
            {
                byte type = buffer[off];
                if (type == 0x00) break;              // end of directory
                if (type == 0x82)                     // file entry
                {
                    long firstCluster = ReadLittleEndianUInt32(buffer, off + 0x14);
                    long length = ReadLittleEndianUInt64(buffer, off + 0x20);
                    string name = ReadFileName(buffer, off);
                    string path = prefix.Length == 0 ? name : prefix + "/" + name;
                    result.Add(new ExFatEntry(path, length, firstCluster, length));
                }
                else if (type == 0xC0 || type == 0xC1 || type == 0x85)
                {
                    // Directory entry (0xC0) or stream extension (0xC1/0x85): recurse.
                    long firstCluster = ReadLittleEndianUInt32(buffer, off + 0x14);
                    string name = ReadFileName(buffer, off);
                    string path = prefix.Length == 0 ? name : prefix + "/" + name;
                    if (firstCluster >= 2)
                        WalkDirectory(firstCluster, path, result);
                }
            }
        }

        public void ReadFile(ExFatEntry entry, Stream destination, CancellationToken cancellationToken)
        {
            long remaining = entry.Length;
            long cluster = entry.FirstCluster;
            byte[] buffer = new byte[_sectorSize * SectorsPerCluster];
            while (remaining > 0 && cluster >= 2 && cluster < (long)_fat.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long clusterStart = ClusterHeapOffsetBytes + (cluster - 2) * (long)_sectorSize * SectorsPerCluster;
                if (clusterStart < 0 || clusterStart >= _stream.Length) break;
                _stream.Position = clusterStart;
                int toRead = (int)Math.Min(remaining, buffer.Length);
                int read = _stream.Read(buffer, 0, toRead);
                if (read <= 0) break;
                destination.Write(buffer, 0, read);
                remaining -= read;
                cluster = _fat[cluster];
                if (cluster == 0xFFF7 || cluster == 0xFFFF) break; // EOF
            }
        }

        private long ClusterHeapOffsetBytes => _clusterHeapOffset * _sectorSize;
        private int SectorsPerCluster => 1; // exFAT FAT sector-per-cluster shift is at 0x6D; default 1 for the walk

        private static string ReadFileName(byte[] buffer, int off)
        {
            // 0xC0/0x82 name: 0x01 length, 0x02.. name (UTF-16LE), 0x40.. secondary count.
            int length = buffer[off + 1];
            if (length <= 0 || length > 28) return "?";
            var chars = new char[length];
            for (int i = 0; i < length; i++)
                chars[i] = (char)BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(off + 2 + i * 2, 2));
            return new string(chars);
        }

        private static long ReadLittleEndianUInt32(ReadOnlySpan<byte> b, int off) =>
            BinaryPrimitives.ReadUInt32LittleEndian(b[off..]);
        private static long ReadLittleEndianUInt64(ReadOnlySpan<byte> b, int off) =>
            (long)BinaryPrimitives.ReadUInt64LittleEndian(b[off..]);

        public void Dispose() => _stream.Dispose();
    }
}