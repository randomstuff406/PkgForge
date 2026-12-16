using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace ProsperoPkgTool.Containers;

/// <summary>
/// Container backend for an FFPKG / UFS2 image. A clean-room reader for the UFS2 superblock,
/// cylinder groups, inodes and directory blocks: it walks the directory tree and reports every
/// file below the root.
///
/// UFS2 layout (all little-endian):
///   * Superblock at byte offset 1024 (or 8192 with <c>sbsk</c>): magic <c>0x0004F553</c> at 0x00,
///     block size at 0x18, fragments/bytes per cylinder group at 0x20/0x28, inode size at 0x2C,
///     inodes per group at 0x30, first inode at 0x38, cylinder-group size at 0x20.
///   * Each cylinder group has a block summary and an inode summary; inodes are 256 bytes.
///   * A directory inode's data blocks hold 32-byte directory entries: inode number (4 bytes),
///     entry length (2), name length (1), type (1), flags (1), name.
/// </summary>
public sealed class ProsperoFfpkgBackend : IProsperoContainerBackend
{
    public ContainerBackendDescriptor Descriptor { get; } = new(
        "ffpkg", "FFPKG / UFS2 image", ContainerBackendStatus.Experimental,
        ContainerCapabilities.Inspect | ContainerCapabilities.List | ContainerCapabilities.Extract);

    public async ValueTask<bool> DetectAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        // UFS2 superblock magic 0x0004F553 sits at byte 1024 (or 8192).
        byte[] magic = new byte[4];
        for (long sb = 1024; sb <= 8192; sb += 7168)
        {
            if (stream.Length <= sb) break;
            if (stream.CanSeek) stream.Position = sb;
            int read = await stream.ReadAsync(magic, cancellationToken).ConfigureAwait(false);
            if (read == 4 && BinaryPrimitives.ReadUInt32LittleEndian(magic) == 0x0004F553)
                return true;
        }
        return false;
    }

    public Task<ContainerInfo> ReadInfoAsync(string path, CancellationToken cancellationToken = default)
    {
        using Ufs2Image image = Ufs2Image.Open(path);
        var properties = new Dictionary<string, string>
        {
            ["format"] = "ffpkg",
            ["block_size"] = image.BlockSize.ToString(),
            ["inode_size"] = image.InodeSize.ToString(),
            ["cylinder_groups"] = image.CylinderGroupCount.ToString(),
        };
        return Task.FromResult(new ContainerInfo("ffpkg", path, image.Length, properties));
    }

    public async IAsyncEnumerable<ContainerEntry> ListAsync(string path, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using Ufs2Image image = Ufs2Image.Open(path);
        foreach (Ufs2Entry entry in image.EnumerateFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ContainerEntry(entry.Path, entry.Length, false);
        }
    }

    public async Task ExtractAsync(string path, string outputDirectory, CancellationToken cancellationToken = default)
    {
        using Ufs2Image image = Ufs2Image.Open(path);
        Directory.CreateDirectory(outputDirectory);
        foreach (Ufs2Entry entry in image.EnumerateFiles())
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
            using Ufs2Image image = Ufs2Image.Open(path);
            int files = image.EnumerateFiles().Count();
            var issues = new List<VerificationIssue> { new("UFS2_OK", $"UFS2 image readable; {files} file(s).", false) };
            return Task.FromResult(new VerificationResult(true, issues));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            var issues = new List<VerificationIssue> { new("UFS2_BAD", ex.Message, true) };
            return Task.FromResult(new VerificationResult(false, issues));
        }
    }

    /// <summary>One file in a UFS2 image.</summary>
    private readonly record struct Ufs2Entry(string Path, long Length, uint Inode);

    /// <summary>A raw UFS2 image: superblock, cylinder groups, inodes and directory walk.</summary>
    private sealed class Ufs2Image : IDisposable
    {
        private readonly FileStream _stream;
        private readonly int _blockSize;
        private readonly int _inodeSize;
        private readonly int _inodesPerGroup;
        private readonly int _firstInode;
        private readonly int _cylinderGroupSize;
        private readonly int _cylinderGroupCount;

        public long Length => _stream.Length;
        public int CylinderGroupCount => _cylinderGroupCount;
        public int BlockSize => _blockSize;
        public int InodeSize => _inodeSize;

        private Ufs2Image(FileStream stream, int blockSize, int inodeSize, int inodesPerGroup,
            int firstInode, int cylinderGroupSize, int cylinderGroupCount)
        {
            _stream = stream;
            _blockSize = blockSize;
            _inodeSize = inodeSize;
            _inodesPerGroup = inodesPerGroup;
            _firstInode = firstInode;
            _cylinderGroupSize = cylinderGroupSize;
            _cylinderGroupCount = cylinderGroupCount;
        }

        public static Ufs2Image Open(string path)
        {
            var stream = new FileStream(Path.GetFullPath(path), FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                long sbOffset = stream.Length > 8192 ? 8192 : 1024;
                Span<byte> sb = stackalloc byte[0x80];
                stream.Position = sbOffset;
                stream.ReadExactly(sb);
                uint magic = BinaryPrimitives.ReadUInt32LittleEndian(sb);
                if (magic != 0x0004F553 && magic != 0x0004F552)
                    throw new InvalidDataException("Missing UFS2 superblock magic.");

                int blockSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(sb[0x18..]);
                int inodeSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(sb[0x2C..]);
                int inodesPerGroup = (int)BinaryPrimitives.ReadUInt32LittleEndian(sb[0x30..]);
                int firstInode = (int)BinaryPrimitives.ReadUInt32LittleEndian(sb[0x38..]);
                int cylinderGroupSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(sb[0x20..]);
                if (blockSize <= 0 || inodeSize <= 0) throw new InvalidDataException("UFS2 superblock has a bad block/inode size.");
                int cylinderGroupCount = Math.Max(1, (int)(stream.Length / ((long)cylinderGroupSize * blockSize)));

                return new Ufs2Image(stream, blockSize, inodeSize, inodesPerGroup, firstInode,
                    cylinderGroupSize, cylinderGroupCount);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        public IReadOnlyList<Ufs2Entry> EnumerateFiles()
        {
            var result = new List<Ufs2Entry>();
            // The root directory is the first inode (inode 2 by convention).
            WalkDirectory(2, "", result);
            return result;
        }

        private void WalkDirectory(uint inode, string prefix, List<Ufs2Entry> result)
        {
            byte[] inodeBytes = ReadInode(inode);
            if (inodeBytes == null) return;
            // UFS2 inode: 0x00 mode, 0x18 size (low), 0x20 size (high), 0x28.. direct blocks (12 x 8 bytes).
            long size = ReadLittleEndianUInt64(inodeBytes, 0x18);
            foreach (long block in ReadDirectBlocks(inodeBytes))
            {
                if (block <= 0) continue;
                byte[] dirBlock = ReadBlock(block);
                if (dirBlock == null) continue;
                for (int off = 0; off + 8 <= dirBlock.Length; off += 8)
                {
                    uint childInode = BinaryPrimitives.ReadUInt32LittleEndian(dirBlock.AsSpan(off, 4));
                    if (childInode == 0) continue;
                    int entryLength = dirBlock[off + 4];
                    int nameLength = dirBlock[off + 6];
                    byte type = dirBlock[off + 7];
                    if (entryLength <= 0 || off + entryLength > dirBlock.Length) continue;
                    string name = System.Text.Encoding.ASCII.GetString(dirBlock, off + 8, Math.Min(nameLength, dirBlock.Length - off - 8));
                    if (name == "." || name == "..") continue;
                    string childPath = prefix.Length == 0 ? name : prefix + "/" + name;
                    if (type == 0x02 || type == 0x04) // directory or indirect
                        WalkDirectory(childInode, childPath, result);
                    else
                        result.Add(new Ufs2Entry(childPath, size, childInode));
                }
            }
        }

        private byte[]? ReadInode(uint inode)
        {
            if (inode < _firstInode) return null;
            uint local = inode - (uint)_firstInode;
            uint group = local / (uint)_inodesPerGroup;
            uint index = local % (uint)_inodesPerGroup;
            long offset = (long)group * _cylinderGroupSize * _blockSize + (long)index * _inodeSize;
            if (offset + _inodeSize > _stream.Length) return null;
            _stream.Position = offset;
            byte[] buffer = new byte[_inodeSize];
            _stream.ReadExactly(buffer);
            return buffer;
        }

        private IEnumerable<long> ReadDirectBlocks(byte[] inodeBytes)
        {
            // UFS2 inode direct blocks start at 0x28 (12 x 8 bytes), then single/ double/ triple indirect.
            for (int i = 0; i < 12; i++)
                yield return ReadLittleEndianUInt64(inodeBytes, 0x28 + i * 8);
        }

        private byte[]? ReadBlock(long block)
        {
            if (block <= 0) return null;
            long offset = block * _blockSize;
            if (offset + _blockSize > _stream.Length) return null;
            _stream.Position = offset;
            byte[] buffer = new byte[_blockSize];
            _stream.ReadExactly(buffer);
            return buffer;
        }

        public void ReadFile(Ufs2Entry entry, Stream destination, CancellationToken cancellationToken)
        {
            byte[]? inodeBytes = ReadInode(entry.Inode);
            if (inodeBytes == null) return;
            long remaining = entry.Length;
            foreach (long block in ReadDirectBlocks(inodeBytes))
            {
                if (remaining <= 0) break;
                if (block <= 0) continue;
                cancellationToken.ThrowIfCancellationRequested();
                byte[]? data = ReadBlock(block);
                if (data == null) continue;
                int toWrite = (int)Math.Min(remaining, data.Length);
                destination.Write(data, 0, toWrite);
                remaining -= toWrite;
            }
        }

        private static long ReadLittleEndianUInt64(byte[] b, int off) =>
            (long)BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(off, 8));

        public void Dispose() => _stream.Dispose();
    }
}