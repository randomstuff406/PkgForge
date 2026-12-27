using System.Security.Cryptography;
using ProsperoPkgTool.Containers;

namespace PkgForge.Core.Ps5;

/// <summary>One file or folder inside a PS5 package's file system.</summary>
public sealed record Ps5Entry(string Path, bool IsDirectory, long Offset, long Size);

/// <summary>
/// An opened PS5 debug (fake) package, read through the ProsperoPkgTool engine. The file system is
/// decrypted with the key derived from the content ID and passcode (all zeros by default), and
/// Kraken-compressed blocks are decoded on the fly.
///
/// One instance holds one file handle and is not safe for concurrent use; open one per thread.
/// </summary>
public sealed class Ps5FakePackage : IDisposable
{
    public const string DefaultPasscode = "00000000000000000000000000000000";

    /// <summary>
    /// The console-provisioned pfs-image-key (32 bytes) a retail PS5 package is keyed with, supplied
    /// from Settings. When set it overrides the passcode-derived EKPFS so a retail package's outer PFS
    /// decrypts; null means "derive it from the passcode" (the debug/fake default).
    /// </summary>
    public static byte[]? RetailEkpfs { get; set; }

    private readonly ProsperoFileBackedPackage _package;

    /// <summary>Files and folders below the game root (no leading "/uroot/"), in the engine's order.</summary>
    public IReadOnlyList<Ps5Entry> Entries { get; }
    public string? Passcode { get; }
    public long MountLength => _package.MountLength;

    private Ps5FakePackage(ProsperoFileBackedPackage package, string? passcode)
    {
        _package = package;
        Passcode = passcode;
        bool hasUroot = package.Entries.Any(e => e.Path == "/uroot");
        var list = new List<Ps5Entry>(package.Entries.Count);
        foreach (var e in package.Entries)
        {
            string path = e.Path;
            if (hasUroot)
            {
                if (!path.StartsWith("/uroot/", StringComparison.Ordinal)) continue; // PFS metadata outside the game tree
                path = path["/uroot/".Length..];
            }
            else
            {
                path = path.TrimStart('/');
            }
            if (path.Length == 0) continue;
            list.Add(new Ps5Entry(path, e.IsDirectory, e.LogicalOffset, e.Size));
        }
        Entries = list;
    }

    /// <summary>
    /// True for a finalized image (debug or retail) that is not an update layer: the kind the engine
    /// can open without a base package. Cheap: reads headers only.
    /// </summary>
    public static bool IsCandidate(string path)
    {
        try { return ProsperoPackageReader.Read(path).Kind is ProsperoPackageKind.FinalizedDebug or ProsperoPackageKind.FinalizedRetail; }
        catch { return false; }
    }

    /// <summary>True for a finalized debug update layer, which needs its base package to be read.</summary>
    public static bool IsDebugPatch(string path)
    {
        try { return ProsperoPackageReader.Read(path).Kind == ProsperoPackageKind.FinalizedPatchDebug; }
        catch { return false; }
    }

    /// <summary>
    /// Opens the package, trying <paramref name="passcode"/> first and then the all-zero default.
    /// Returns null with a reason when it cannot be opened.
    ///
    /// <paramref name="ekpfs"/> overrides the passcode-derived EKPFS. A retail PS5 package's outer
    /// PFS is keyed by the console-provisioned pfs-image-key rather than the content-id + passcode
    /// derivation, so a caller that holds that key (Settings → PS5 retail key, or the LibUltraPkg
    /// sidecar's <c>pfs_image_key.bin</c>) passes it here and the retail payload decrypts.
    /// </summary>
    public static Ps5FakePackage? TryOpen(string path, string? passcode, out string? error, byte[]? ekpfs = null)
    {
        error = null;
        ekpfs ??= RetailEkpfs;
        var candidates = new List<string?>();
        if (passcode is { Length: 32 }) candidates.Add(passcode);
        if (passcode != DefaultPasscode) candidates.Add(DefaultPasscode);
        Exception? last = null;
        foreach (string? candidate in candidates)
        {
            try
            {
                var package = ProsperoPackageContent.ReadFileBacked(path, candidate, ekpfs: ekpfs);
                return new Ps5FakePackage(package, candidate);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or CryptographicException
                                          or NotSupportedException or ArgumentException or InvalidOperationException
                                          or IndexOutOfRangeException or OverflowException)
            {
                last = e;
            }
        }
        error = last == null ? "The package could not be opened." : last.Message;
        return null;
    }

    /// <summary>Opens a fresh decrypting, decompressing view of the file system. Dispose it after use.</summary>
    public Stream OpenMount() => _package.OpenMount();

    /// <summary>Copies <paramref name="length"/> bytes of a file, starting <paramref name="start"/> bytes into it.</summary>
    public static void CopyRange(Stream mount, Ps5Entry entry, long start, long length, Action<byte[], int> write, byte[] buffer, CancellationToken ct)
    {
        if (start < 0 || length < 0 || start + length > entry.Size)
            throw new ArgumentOutOfRangeException(nameof(length));
        if (entry.Offset < 0 || entry.Offset + entry.Size > mount.Length)
            throw new InvalidDataException($"'{entry.Path}' lies outside the package's file system.");
        mount.Position = entry.Offset + start;
        long remaining = length;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            int want = (int)Math.Min(buffer.Length, remaining);
            int got = mount.Read(buffer, 0, want);
            if (got <= 0) throw new InvalidDataException($"'{entry.Path}' ended before its declared size.");
            write(buffer, got);
            remaining -= got;
        }
    }

    public void Dispose() => _package.Dispose();
}
