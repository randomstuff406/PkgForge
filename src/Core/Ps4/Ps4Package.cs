using System.IO.MemoryMappedFiles;
using LibOrbisPkg.PFS;
using LibOrbisPkg.PKG;
using LibOrbisPkg.Util;
using PkgForge.Core.Keys;
using PkgForge.Core.Model;

namespace PkgForge.Core.Ps4;

/// <summary>Result of working out whether a package's file system can be decrypted.</summary>
public sealed record KeyResolution(KeyState State, byte[]? Ekpfs, string? Passcode, string? Source = null)
{
    public bool HasKey => Ekpfs != null;
}

/// <summary>
/// An open PS4 package: parsed header and entry table plus read-only, shareable access to the file.
/// </summary>
public sealed class Ps4Package : IDisposable
{
    public const string ZeroPasscode = "00000000000000000000000000000000";

    private readonly FileStream _fs;
    private MemoryMappedFile? _mmf;
    private readonly object _lock = new();

    public string Path { get; }
    public long FileLength { get; }
    public Pkg Pkg { get; }
    public Header Header => Pkg.Header;

    private Ps4Package(string path, FileStream fs, Pkg pkg)
    {
        Path = path;
        _fs = fs;
        FileLength = fs.Length;
        Pkg = pkg;
    }

    /// <summary>Opens and parses a PS4 package. Throws <see cref="PackageFormatException"/> on bad input.</summary>
    public static Ps4Package Open(string path)
    {
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);
        try
        {
            if (fs.Length < 0x2000)
                throw new PackageFormatException("The file is too small to be a PKG.");
            Pkg pkg;
            try
            {
                pkg = new PkgReader(fs).ReadPkg();
            }
            catch (PackageFormatException) { throw; }
            catch (Exception e)
            {
                throw new PackageFormatException("The PKG header or entry table is damaged: " + e.Message, e);
            }
            if (pkg.Metas == null || pkg.Metas.Metas.Count == 0)
                throw new PackageFormatException("The PKG has no entry table.");
            return new Ps4Package(path, fs, pkg);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    /// <summary>Opens an independent read-only stream over the package file.</summary>
    public FileStream OpenStream() =>
        new(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);

    public bool HasImage => Header.content_type != ContentType.AL && Header.pfs_image_size > 0;

    /// <summary>True when the file ends before the data the header describes.</summary>
    public bool IsTruncated
    {
        get
        {
            long need = Math.Max((long)Header.package_size, HasImage ? (long)(Header.pfs_image_offset + Header.pfs_image_size) : 0);
            return FileLength < need;
        }
    }

    /// <summary>
    /// Works out the PFS key. Tries, in order: an explicit EKPFS, the given passcode, the all-zero
    /// passcode used by most fake packages, and finally the fake-signing key.
    /// </summary>
    public KeyResolution ResolveKey(string? passcode = null, byte[]? ekpfs = null)
    {
        if (!HasImage)
        {
            // No file system to unlock, but a confirmed passcode still decrypts the licence entries
            string? known = null;
            if (Pkg.EntryKeys != null && Header.content_id?.Length == 36)
                known = new[] { passcode, ZeroPasscode }.FirstOrDefault(c => c is { Length: 32 } && SafeCheck(() => Pkg.CheckPasscode(c)));
            return new KeyResolution(KeyState.NoImage, null, known);
        }
        if (Pkg.EntryKeys == null) return new KeyResolution(KeyState.Locked, null, null);

        if (ekpfs is { Length: 32 } && SafeCheck(() => Pkg.CheckEkpfs(ekpfs)))
            return new KeyResolution(KeyState.SuppliedKey, ekpfs, null);

        bool idOk = Header.content_id?.Length == 36;
        if (idOk)
        {
            foreach (string? candidate in new[] { passcode, ZeroPasscode })
            {
                if (candidate is not { Length: 32 }) continue;
                if (SafeCheck(() => Pkg.CheckPasscode(candidate)))
                    return new KeyResolution(KeyState.Passcode, Crypto.ComputeKeys(Header.content_id, candidate, 1), candidate);
            }
        }

        byte[]? fake = null;
        try { fake = Pkg.GetEkpfs(); } catch { /* not a fake package */ }
        if (fake is { Length: 32 } && SafeCheck(() => Pkg.CheckEkpfs(fake)))
            return new KeyResolution(KeyState.FakeKey, fake, null);

        // The community key database: a passcode or EKPFS recorded for this content ID.
        if (idOk && KeyRing.Find(Header.content_id!) is KeyEntry entry)
        {
            if (entry.Passcode is { Length: 32 } && SafeCheck(() => Pkg.CheckPasscode(entry.Passcode)))
                return new KeyResolution(KeyState.Passcode, Crypto.ComputeKeys(Header.content_id!, entry.Passcode, 1), entry.Passcode, "community key database");
            if (entry.Ekpfs is { Length: 32 } && SafeCheck(() => Pkg.CheckEkpfs(entry.Ekpfs)))
                return new KeyResolution(KeyState.SuppliedKey, entry.Ekpfs, null, "community key database");
        }

        // The leaked Sony private keys: unwrap the stored passcode, then the image key.
        foreach (var bundled in KeyRing.BundledKeys)
        {
            string? ringPasscode = KeyRing.TryDecryptPasscode(Pkg, bundled.Keyset);
            if (ringPasscode != null && idOk && SafeCheck(() => Pkg.CheckPasscode(ringPasscode)))
                return new KeyResolution(KeyState.Passcode, Crypto.ComputeKeys(Header.content_id!, ringPasscode, 1), ringPasscode, "leaked key: " + bundled.Name);
        }
        foreach (var bundled in KeyRing.BundledKeys)
        {
            byte[]? ek = KeyRing.TryDecryptEkpfs(Pkg, bundled.Keyset);
            if (ek is { Length: 32 } && SafeCheck(() => Pkg.CheckEkpfs(ek)))
                return new KeyResolution(KeyState.SuppliedKey, ek, null, "leaked key: " + bundled.Name);
        }

        return new KeyResolution(KeyState.Locked, null, null);
    }

    private static bool SafeCheck(Func<bool> check)
    {
        try { return check(); } catch { return false; }
    }

    /// <summary>Human readable name of an entry: the PKG's own name table first, then the well-known ID table.</summary>
    public string? EntryName(MetaEntry meta)
    {
        if (EntryNames.IdToName.TryGetValue(meta.id, out var known)) return known;
        try
        {
            if (meta.NameTableOffset != 0 && Pkg.EntryNames != null)
                return Pkg.EntryNames.GetName(meta.NameTableOffset);
        }
        catch { /* damaged name table */ }
        return null;
    }

    public MetaEntry? FindEntry(EntryId id) => Pkg.Metas.Metas.FirstOrDefault(m => m.id == id);

    /// <summary>Reads the stored bytes of an entry (still encrypted if the entry is encrypted).</summary>
    public byte[] ReadEntryRaw(MetaEntry meta)
    {
        long size = meta.Encrypted ? (meta.DataSize + 15L) & ~15L : meta.DataSize;
        if (meta.DataOffset + size > FileLength)
            throw new PackageFormatException($"Entry 0x{(uint)meta.id:X} lies beyond the end of the file.");
        var buf = new byte[size];
        lock (_lock)
        {
            _fs.Position = meta.DataOffset;
            _fs.ReadExactly(buf);
        }
        return buf;
    }

    /// <summary>
    /// Reads an entry, decrypting it when possible. Returns false (with the raw bytes) when the entry is
    /// encrypted with a key that is not available.
    /// </summary>
    public bool TryReadEntry(MetaEntry meta, string? passcode, out byte[] data)
    {
        byte[] raw = ReadEntryRaw(meta);
        if (!meta.Encrypted)
        {
            data = raw;
            return true;
        }
        try
        {
            byte[]? plain = null;
            if (meta.KeyIndex == 3)
                plain = Entry.Decrypt(raw, Pkg, meta);
            else if (passcode is { Length: 32 } && Header.content_id?.Length == 36)
                plain = Entry.Decrypt(raw, Header.content_id, passcode, meta);
            if (plain != null)
            {
                data = plain.Length == meta.DataSize ? plain : plain.AsSpan(0, (int)meta.DataSize).ToArray();
                return true;
            }
        }
        catch { /* fall through: return raw */ }
        data = raw;
        return false;
    }

    /// <summary>Opens the nested file system (outer encrypted PFS → pfs_image.dat → inner PFS).</summary>
    public Ps4FileSystem OpenFileSystem(byte[] ekpfs)
    {
        if (!HasImage) throw new PackageFormatException("This package has no file system image.");
        if (IsTruncated)
            throw new PackageFormatException("The file is incomplete (smaller than its header says), so its contents cannot be read. If it is one part of a split download, join the parts first.");
        lock (_lock)
        {
            _mmf ??= MemoryMappedFile.CreateFromFile(_fs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        }
        var view = _mmf.CreateViewAccessor((long)Header.pfs_image_offset, (long)Header.pfs_image_size, MemoryMappedFileAccess.Read);
        try
        {
            return new Ps4FileSystem(view, Header.pfs_flags, ekpfs);
        }
        catch
        {
            view.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _mmf?.Dispose();
        _fs.Dispose();
    }
}

/// <summary>The decrypted file tree of a PS4 package.</summary>
public sealed class Ps4FileSystem : IDisposable
{
    private readonly MemoryMappedViewAccessor _view;
    public PfsReader Outer { get; }
    public PfsReader Inner { get; }
    /// <summary>True when pfs_image.dat is stored as a PFSC (block-compressed) image.</summary>
    public bool InnerIsCompressed { get; }
    public long InnerImageSize { get; }

    internal Ps4FileSystem(MemoryMappedViewAccessor view, ulong pfsFlags, byte[] ekpfs)
    {
        _view = view;
        try
        {
            Outer = new PfsReader(view, pfsFlags, ekpfs);
        }
        catch (Exception e)
        {
            throw new PackageFormatException("Could not open the outer file system (wrong key or damaged image): " + e.Message, e);
        }
        var image = Outer.GetFile("pfs_image.dat")
            ?? throw new PackageFormatException("The package image does not contain pfs_image.dat.");
        var imageView = image.GetView();
        var magic = new byte[4];
        imageView.Read(0, magic, 0, 4);
        InnerIsCompressed = magic[0] == (byte)'P' && magic[1] == (byte)'F' && magic[2] == (byte)'S' && magic[3] == (byte)'C';
        InnerImageSize = image.size;
        try
        {
            Inner = InnerIsCompressed ? new PfsReader(new PFSCReader(imageView)) : new PfsReader(imageView);
        }
        catch (Exception e)
        {
            throw new PackageFormatException("Could not open the inner file system: " + e.Message, e);
        }
    }

    public PfsReader.Dir Root => Inner.GetURoot();

    /// <summary>Creation time recorded in the image, if plausible.</summary>
    public DateTime? Timestamp
    {
        get
        {
            try
            {
                long secs = Inner.Header.InodeBlockSig.Time1_sec;
                if (secs <= 0 || secs > 4102444800) return null;
                return DateTime.UnixEpoch.AddSeconds(secs);
            }
            catch { return null; }
        }
    }

    public void Dispose() => _view.Dispose();
}

public sealed class PackageFormatException : Exception
{
    public PackageFormatException(string message, Exception? inner = null) : base(message, inner) { }
}
