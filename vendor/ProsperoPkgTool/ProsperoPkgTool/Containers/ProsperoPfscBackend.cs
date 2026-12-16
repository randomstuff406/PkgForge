using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace ProsperoPkgTool.Containers;

/// <summary>
/// Container backend for the PS5 "zlib PFSC" image (<see cref="ProsperoPfscReader"/> /
/// <see cref="ProsperoPfscWriter"/>). A PFSC container wraps a prepared payload as a sequence of
/// fixed-size blocks preceded by a pointer table; each block is stored raw or zlib-compressed.
///
/// The backend decodes the container to its logical payload and then walks it as an inner PFS
/// image (the same <see cref="ProsperoInnerPfsReader"/> the ps5-pkg backend uses for the inner
/// mount), so listing and extraction see the game's file tree rather than the raw blocks.
/// </summary>
public sealed class ProsperoPfscBackend : IProsperoContainerBackend
{
    public ContainerBackendDescriptor Descriptor { get; } = new(
        "ffpfsc", "FFPFSC compressed image", ContainerBackendStatus.Experimental,
        ContainerCapabilities.Inspect | ContainerCapabilities.List | ContainerCapabilities.Extract);

    public async ValueTask<bool> DetectAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        byte[] magic = new byte[4];
        if (stream.CanSeek) stream.Position = 0;
        int read = await stream.ReadAsync(magic, cancellationToken).ConfigureAwait(false);
        return read == 4 && BinaryPrimitives.ReadUInt32LittleEndian(magic) == ProsperoPfscWriter.Magic;
    }

    public Task<ContainerInfo> ReadInfoAsync(string path, CancellationToken cancellationToken = default)
    {
        byte[] container = File.ReadAllBytes(path);
        byte[] payload = ProsperoPfscReader.Read(container);
        var properties = new Dictionary<string, string>
        {
            ["format"] = "ffpfsc",
            ["payload_length"] = payload.Length.ToString(),
            ["block_size"] = ProsperoPfscWriter.BlockSize.ToString(),
        };
        return Task.FromResult(new ContainerInfo("ffpfsc", path, container.Length, properties));
    }

    public async IAsyncEnumerable<ContainerEntry> ListAsync(string path, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        byte[] container = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        byte[] payload = ProsperoPfscReader.Read(container);
        foreach (ProsperoInnerPfsReader.Entry entry in ProsperoInnerPfsReader.Enumerate(payload))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ContainerEntry(entry.Path, entry.Size, entry.IsDirectory);
        }
    }

    public async Task ExtractAsync(string path, string outputDirectory, CancellationToken cancellationToken = default)
    {
        byte[] container = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        byte[] payload = ProsperoPfscReader.Read(container);
        Directory.CreateDirectory(outputDirectory);
        foreach (ProsperoInnerPfsReader.Entry entry in ProsperoInnerPfsReader.Enumerate(payload))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string target = Path.Combine(outputDirectory, entry.Path.TrimStart('/'));
            if (entry.IsDirectory)
            {
                Directory.CreateDirectory(target);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            byte[] data = ProsperoInnerPfsReader.ReadFile(payload, entry);
            await File.WriteAllBytesAsync(target, data, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<VerificationResult> VerifyAsync(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            byte[] container = File.ReadAllBytes(path);
            byte[] payload = ProsperoPfscReader.Read(container);
            var issues = new List<VerificationIssue>
            {
                new("PFSC_OK", $"PFSC container decoded to {payload.Length} bytes.", false),
            };
            return Task.FromResult(new VerificationResult(true, issues));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            var issues = new List<VerificationIssue> { new("PFSC_BAD", ex.Message, true) };
            return Task.FromResult(new VerificationResult(false, issues));
        }
    }
}