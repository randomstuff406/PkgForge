using System.Runtime.CompilerServices;

namespace ProsperoPkgTool.Containers;

/// <summary>
/// Container backend for an unpacked PS5 application folder. The folder is walked as-is: every
/// file below the root becomes an entry, directories are reported but not listed as entries. This
/// is the "source folder" shape the engine's <c>img_create</c> accepts, exposed for inspect /
/// list / extract so a prepared tree can be browsed without packing it first.
/// </summary>
public sealed class ProsperoFolderBackend : IProsperoContainerBackend
{
    public ContainerBackendDescriptor Descriptor { get; } = new(
        "folder", "Unpacked application folder", ContainerBackendStatus.Experimental,
        ContainerCapabilities.Inspect | ContainerCapabilities.List | ContainerCapabilities.Extract);

    public ValueTask<bool> DetectAsync(Stream stream, CancellationToken cancellationToken = default) =>
        // A folder is detected by the caller (Directory.Exists), not by a stream signature.
        ValueTask.FromResult(false);

    public Task<ContainerInfo> ReadInfoAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException($"Folder not found: {path}");
        var di = new DirectoryInfo(path);
        long total = 0;
        int files = 0;
        foreach (FileInfo f in di.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            total += f.Length;
            files++;
        }
        var properties = new Dictionary<string, string>
        {
            ["format"] = "folder",
            ["file_count"] = files.ToString(),
            ["total_length"] = total.ToString(),
        };
        return Task.FromResult(new ContainerInfo("folder", path, total, properties));
    }

    public async IAsyncEnumerable<ContainerEntry> ListAsync(string path, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException($"Folder not found: {path}");
        string root = Path.GetFullPath(path);
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            FileInfo fi = new(file);
            yield return new ContainerEntry(rel, fi.Length, false);
        }
    }

    public Task ExtractAsync(string path, string outputDirectory, CancellationToken cancellationToken = default)
    {
        // The folder already is the extracted tree; copy it into the output directory.
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException($"Folder not found: {path}");
        Directory.CreateDirectory(outputDirectory);
        CopyDirectory(Path.GetFullPath(path), Path.GetFullPath(outputDirectory), cancellationToken);
        return Task.CompletedTask;
    }

    public Task<VerificationResult> VerifyAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(path))
            return Task.FromResult(new VerificationResult(false,
                new[] { new VerificationIssue("FOLDER_MISSING", $"Folder not found: {path}", true) }));
        var issues = new List<VerificationIssue> { new("FOLDER_OK", "Folder is readable.", false) };
        return Task.FromResult(new VerificationResult(true, issues));
    }

    private static void CopyDirectory(string source, string destination, CancellationToken cancellationToken)
    {
        foreach (string dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(source, destination));
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string target = file.Replace(source, destination);
            File.Copy(file, target, overwrite: true);
        }
    }
}