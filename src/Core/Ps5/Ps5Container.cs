using ProsperoPkgTool.Containers;

namespace PkgForge.Core.Ps5;

/// <summary>
/// Opens a PS5 container of any supported format — a CNT/FIH fake package, an FFPKG/UFS2 image,
/// an FFPFSC compressed image, a raw exFAT image or an unpacked application folder — through the
/// ProsperoPkgTool engine's container backends, and exposes a uniform entry list plus a read path.
///
/// This is the uniform front end the inspector, library and extractor use for the non-ps5-pkg
/// formats; <see cref="Ps5FakePackage"/> remains the richer wrapper for the CNT/FIH case (it also
/// carries the passcode and the decrypting mount).
/// </summary>
public sealed class Ps5Container : IDisposable
{
    private readonly IProsperoContainerBackend _backend;
    private readonly string _path;

    /// <summary>The container format id (ps5-pkg, ffpkg, ffpfsc, exfat, folder).</summary>
    public string FormatId => _backend.Descriptor.FormatId;
    public string DisplayName => _backend.Descriptor.DisplayName;

    private Ps5Container(IProsperoContainerBackend backend, string path)
    {
        _backend = backend;
        _path = path;
    }

    /// <summary>
    /// Detects the container format of <paramref name="path"/> and opens it. Returns null with a
    /// reason when no backend recognises the file (or folder).
    /// </summary>
    public static Ps5Container? TryOpen(string path, out string? error)
    {
        error = null;
        try
        {
            if (Directory.Exists(path))
                return new Ps5Container(new ProsperoFolderBackend(), path);

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            foreach (IProsperoContainerBackend backend in Backends())
            {
                if (backend.DetectAsync(stream).GetAwaiter().GetResult())
                    return new Ps5Container(backend, path);
            }
            error = "No PS5 container backend recognises this file.";
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>The container backends, in detection order.</summary>
    public static IReadOnlyList<IProsperoContainerBackend> Backends() =>
    [
        new ProsperoPfscBackend(),
        new ProsperoExFatBackend(),
        new ProsperoFfpkgBackend(),
        new ProsperoFolderBackend(),
    ];

    /// <summary>Lists every file in the container (directories are not listed).</summary>
    public IReadOnlyList<Ps5Entry> ListEntries(CancellationToken ct = default)
    {
        var list = new List<Ps5Entry>();
        foreach (ContainerEntry entry in _backend.ListAsync(_path, ct).ToEnumerable())
            list.Add(new Ps5Entry(entry.Path, entry.IsDirectory, 0, entry.Length));
        return list;
    }

    /// <summary>Extracts the whole container into <paramref name="outputDirectory"/>.</summary>
    public void ExtractTo(string outputDirectory, CancellationToken ct = default) =>
        _backend.ExtractAsync(_path, outputDirectory, ct).GetAwaiter().GetResult();

    public void Dispose() { }
}

/// <summary>Minimal synchronous enumeration over an <see cref="IAsyncEnumerable{T}"/>.</summary>
internal static class AsyncEnumerableExtensions
{
    public static IEnumerable<T> ToEnumerable<T>(this IAsyncEnumerable<T> source)
    {
        var e = source.GetAsyncEnumerator();
        try
        {
            while (e.MoveNextAsync().GetAwaiter().GetResult())
                yield return e.Current;
        }
        finally
        {
            e.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}