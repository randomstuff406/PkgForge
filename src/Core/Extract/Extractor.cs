using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using LibOrbisPkg.PFS;
using LibOrbisPkg.PKG;
using PkgForge.Core.Build;
using PkgForge.Core.Model;
using PkgForge.Core.Ps4;
using PkgForge.Core.Ps5;
using PkgForge.Core.Util;

namespace PkgForge.Core.Extract;

public sealed class ExtractOptions
{
    /// <summary>Extract the game files from the package's file system image.</summary>
    public bool Files { get; set; } = true;
    /// <summary>Extract the sce_sys entries stored in the package body (param.sfo, icons, trophies…).</summary>
    public bool SystemEntries { get; set; } = true;
    /// <summary>Also write a Project.gp4 so the folder can be rebuilt into a package.</summary>
    public bool WriteGp4 { get; set; }
    /// <summary>Also dump every raw entry, including generated ones, into "_pkg_entries".</summary>
    public bool RawEntries { get; set; }
    /// <summary>32-character passcode to try before the defaults.</summary>
    public string? Passcode { get; set; }
    /// <summary>32-byte EKPFS to try before the defaults.</summary>
    public byte[]? Ekpfs { get; set; }
    public ExistingPolicy Existing { get; set; } = ExistingPolicy.Overwrite;
    /// <summary>
    /// Restrict extraction to these paths inside the package ('/' separated, e.g. "eboot.bin" or
    /// "sce_sys"). A folder path includes everything below it. Null extracts everything.
    /// </summary>
    public IReadOnlyCollection<string>? Only { get; set; }
    /// <summary>Worker threads; 0 picks a sensible number for this machine.</summary>
    public int Threads { get; set; }
    public bool CheckFreeSpace { get; set; } = true;
}

public enum ExtractStatus
{
    Completed,
    CompletedWithWarnings,
    /// <summary>Only metadata could be written because the file system is locked or unsupported.</summary>
    MetadataOnly,
    Cancelled,
    Failed,
}

/// <summary>One extracted file: its path inside the package and where it went on disk (both '/' separated, relative).</summary>
public sealed record ExtractedFile(string TargetPath, string DiskPath);

public sealed class ExtractResult
{
    public string PackagePath { get; init; } = "";
    public string OutputDirectory { get; init; } = "";
    public ExtractStatus Status { get; set; }
    public int FilesWritten { get; set; }
    public int FilesSkipped { get; set; }
    public long BytesWritten { get; set; }
    public List<string> Warnings { get; } = new();
    public string? Error { get; set; }
    public TimeSpan Elapsed { get; set; }
    public string? Gp4Path { get; set; }
    /// <summary>Every file that belongs to the package tree, including ones skipped because they already existed.</summary>
    public List<ExtractedFile> Files { get; } = new();
    /// <summary>Every directory of the package tree as (package path, disk path).</summary>
    public List<ExtractedFile> Directories { get; } = new();
    public bool Succeeded => Status is ExtractStatus.Completed or ExtractStatus.CompletedWithWarnings;
}

/// <summary>Extracts packages to folders.</summary>
public static class Extractor
{
    private sealed class Item
    {
        public required string Target;
        public required long Size;
        public PfsReader.File? Node;
        public Ps5Entry? Ps5;
        public byte[]? Data;
        public string Disk = "";
    }

    public static ExtractResult Extract(string packagePath, string outputDirectory, ExtractOptions options,
        IProgress<JobProgress>? progress = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var result = new ExtractResult { PackagePath = packagePath, OutputDirectory = Path.GetFullPath(outputDirectory) };
        try
        {
            switch (PackageInspector.Identify(packagePath))
            {
                case PackageFormat.Ps4:
                    ExtractPs4(result, options, progress, ct);
                    break;
                case PackageFormat.Ps5:
                    ExtractPs5(result, options, progress, ct);
                    break;
                default:
                    result.Status = ExtractStatus.Failed;
                    result.Error = File.Exists(packagePath) ? "Not a PlayStation package." : "File not found.";
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            result.Status = ExtractStatus.Cancelled;
            result.Error = "Cancelled.";
        }
        catch (Exception e)
        {
            result.Status = ExtractStatus.Failed;
            result.Error = e is AggregateException ae ? ae.Flatten().InnerExceptions[0].Message : e.Message;
        }
        result.Elapsed = sw.Elapsed;
        return result;
    }

    // ------------------------------------------------------------------ PS4

    private static void ExtractPs4(ExtractResult result, ExtractOptions o, IProgress<JobProgress>? progress, CancellationToken ct)
    {
        progress?.Report(JobProgress.Message("Opening package"));
        using var pkg = Ps4Package.Open(result.PackagePath);
        var key = pkg.ResolveKey(o.Passcode, o.Ekpfs);

        var plan = new Dictionary<string, Item>(StringComparer.Ordinal);
        var dirTargets = new HashSet<string>(StringComparer.Ordinal);
        bool filtered = o.Only is { Count: > 0 };
        var included = MakeFilter(o);
        bool Included(string target) => included(target);

        Ps4FileSystem? fs = null;
        string? lockedReason = null;
        try
        {
            if (o.Files && pkg.HasImage)
            {
                if (pkg.IsTruncated)
                    lockedReason = "The file is incomplete (smaller than its header says), so the game files cannot be read. If it is part of a split download, join the parts first.";
                else if (!key.HasKey)
                    lockedReason = "The game files are retail-encrypted and no valid passcode or EKPFS key was supplied.";
                else
                {
                    progress?.Report(JobProgress.Message("Reading file system"));
                    fs = pkg.OpenFileSystem(key.Ekpfs!);
                    Walk(fs.Root, "");
                }
            }

            void Walk(PfsReader.Dir dir, string prefix)
            {
                foreach (var child in dir.children)
                {
                    ct.ThrowIfCancellationRequested();
                    if (child.name is "." or ".." || child.name.Length == 0) continue;
                    string target = prefix.Length == 0 ? child.name : prefix + "/" + child.name;
                    if (child is PfsReader.Dir d)
                    {
                        if (!filtered) dirTargets.Add(target);
                        Walk(d, target);
                    }
                    else if (child is PfsReader.File f && Included(target))
                    {
                        plan[target] = new Item { Target = target, Size = f.size, Node = f };
                    }
                }
            }

            if (o.SystemEntries)
            {
                foreach (var meta in pkg.Pkg.Metas.Metas)
                {
                    string? name = pkg.EntryName(meta);
                    if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;
                    string target = "sce_sys/" + name;
                    if (!Included(target)) continue;
                    if (!pkg.TryReadEntry(meta, key.Passcode, out var data))
                    {
                        // Entries the builder regenerates anyway are not worth a warning
                        if (!PkgBuilder.GeneratedEntryNames.Contains(name))
                            result.Warnings.Add($"{target} is encrypted with a key that is not available and was skipped.");
                        continue;
                    }
                    // The package body is authoritative for sce_sys entries, so it replaces a same-named file from the image
                    plan[target] = new Item { Target = target, Size = data.Length, Data = data };
                }
            }

            if (o.RawEntries)
            {
                int i = 0;
                foreach (var meta in pkg.Pkg.Metas.Metas)
                {
                    string label = (pkg.EntryName(meta) ?? "unnamed").Replace('/', '_');
                    string target = $"_pkg_entries/{i++:D3}_{(uint)meta.id:X4}_{label}{(meta.Encrypted ? ".enc" : "")}";
                    byte[] raw = pkg.ReadEntryRaw(meta);
                    plan[target] = new Item { Target = target, Size = raw.Length, Data = raw };
                }
            }

            if (plan.Count == 0)
            {
                result.Status = ExtractStatus.Failed;
                result.Error = lockedReason ?? (filtered ? "Nothing in the package matches the selection." : "Nothing to extract with the chosen options.");
                return;
            }

            // Parent folders of every planned file, plus every folder of the image (keeps empty folders)
            foreach (var item in plan.Values)
            {
                string t = item.Target;
                for (int slash = t.LastIndexOf('/'); slash > 0; slash = t.LastIndexOf('/', slash - 1))
                    dirTargets.Add(t[..slash]);
            }

            // Map package names to names Windows can hold. Done up front, single-threaded and in a stable order.
            var namer = new DiskNamer(result.Warnings);
            foreach (string d in dirTargets.OrderBy(x => x, StringComparer.Ordinal))
                result.Directories.Add(new ExtractedFile(d, namer.Map(d)));
            var items = plan.Values.OrderBy(x => x.Target, StringComparer.Ordinal).ToList();
            foreach (var item in items)
            {
                item.Disk = namer.Map(item.Target);
                if (!item.Target.StartsWith("_pkg_entries/", StringComparison.Ordinal))
                    result.Files.Add(new ExtractedFile(item.Target, item.Disk));
            }

            WriteItems(result, items, o, progress, ct);

            if (o.WriteGp4 && !filtered && result.Status != ExtractStatus.Failed)
            {
                if (lockedReason != null)
                    result.Warnings.Add("No Project.gp4 was written because the game files could not be extracted.");
                else
                {
                    try
                    {
                        result.Gp4Path = Gp4Writer.WriteForExtraction(pkg, fs, key, result);
                    }
                    catch (Exception e)
                    {
                        result.Warnings.Add("Project.gp4 could not be written: " + e.Message);
                    }
                }
            }

            if (result.Status == ExtractStatus.Failed) return;
            if (lockedReason != null)
            {
                result.Warnings.Insert(0, lockedReason);
                result.Status = ExtractStatus.MetadataOnly;
            }
            else
            {
                result.Status = result.Warnings.Count > 0 ? ExtractStatus.CompletedWithWarnings : ExtractStatus.Completed;
            }
        }
        finally
        {
            fs?.Dispose();
        }
    }

    /// <summary>Builds the "only these paths" test from the options; everything passes when none are set.</summary>
    private static Func<string, bool> MakeFilter(ExtractOptions o)
    {
        if (o.Only is not { Count: > 0 }) return _ => true;
        var filters = o.Only.Select(raw => raw.Replace('\\', '/').Trim('/')).ToList();
        return target => filters.Any(f => f.Length == 0 || target == f || target.StartsWith(f + "/", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ PS5

    private static void ExtractPs5(ExtractResult result, ExtractOptions o, IProgress<JobProgress>? progress, CancellationToken ct)
    {
        progress?.Report(JobProgress.Message("Opening package"));
        var info = PackageInspector.Inspect(result.PackagePath, o.Passcode);
        if (info.Error != null)
        {
            result.Status = ExtractStatus.Failed;
            result.Error = info.Error;
            return;
        }
        bool filtered = o.Only is { Count: > 0 };
        var included = MakeFilter(o);
        var plan = new Dictionary<string, Item>(StringComparer.Ordinal);
        var dirTargets = new HashSet<string>(StringComparer.Ordinal);
        string? lockedReason = null;
        string? passcode = info.Passcode ?? o.Passcode;

        if (o.Files)
        {
            if (!info.CanExtractFiles)
            {
                lockedReason = info.LockReason ?? "The file system of this package cannot be opened.";
            }
            else
            {
                progress?.Report(JobProgress.Message("Reading file system"));
                using var pkg = Ps5FakePackage.TryOpen(result.PackagePath, passcode, out string? error);
                if (pkg == null)
                {
                    lockedReason = "The file system could not be opened: " + error;
                }
                else
                {
                    passcode = pkg.Passcode;
                    foreach (var e in pkg.Entries)
                    {
                        if (e.IsDirectory) { if (!filtered) dirTargets.Add(e.Path); continue; }
                        if (included(e.Path)) plan[e.Path] = new Item { Target = e.Path, Size = e.Size, Ps5 = e };
                    }
                }
            }
        }

        if (o.SystemEntries || o.RawEntries)
        {
            string source = info.MetadataSource ?? info.Path;
            using var s = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            foreach (var e in info.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (e.Size <= 0 || e.Size > (256L << 20) || e.Offset + e.Size > s.Length) continue;
                if (o.RawEntries)
                {
                    var raw = new byte[e.Size];
                    s.Position = e.Offset;
                    s.ReadExactly(raw);
                    string label = (e.Name ?? "unnamed").Replace('/', '_');
                    string target = $"_pkg_entries/{e.Index:D3}_{e.Id:X4}_{label}{(e.Encrypted ? ".enc" : "")}";
                    plan[target] = new Item { Target = target, Size = raw.Length, Data = raw };
                }
                if (!o.SystemEntries || e.Encrypted || string.IsNullOrEmpty(e.Name) || e.Name.StartsWith('.') || e.Name.StartsWith("entry_", StringComparison.Ordinal)) continue;
                string sys = "sce_sys/" + e.Name;
                if (!included(sys)) continue;
                var data = new byte[e.Size];
                s.Position = e.Offset;
                s.ReadExactly(data);
                // The metadata container is authoritative for sce_sys files, as on PS4
                plan[sys] = new Item { Target = sys, Size = data.Length, Data = data };
            }
        }

        if (plan.Count == 0)
        {
            result.Status = ExtractStatus.Failed;
            result.Error = lockedReason ?? (filtered ? "Nothing in the package matches the selection." : info.LockReason ?? "Nothing can be extracted from this PS5 package.");
            return;
        }
        foreach (var item in plan.Values)
            for (int slash = item.Target.LastIndexOf('/'); slash > 0; slash = item.Target.LastIndexOf('/', slash - 1))
                dirTargets.Add(item.Target[..slash]);
        var namer = new DiskNamer(result.Warnings);
        foreach (string d in dirTargets.OrderBy(x => x, StringComparer.Ordinal))
            result.Directories.Add(new ExtractedFile(d, namer.Map(d)));
        var items = plan.Values.OrderBy(x => x.Target, StringComparer.Ordinal).ToList();
        foreach (var item in items)
        {
            item.Disk = namer.Map(item.Target);
            if (!item.Target.StartsWith("_pkg_entries/", StringComparison.Ordinal))
                result.Files.Add(new ExtractedFile(item.Target, item.Disk));
        }

        if (items.Any(i => i.Ps5 != null)) WritePs5Items(result, items, o, passcode, progress, ct);
        else WriteItems(result, items, o, progress, ct);
        if (result.Status == ExtractStatus.Failed) return;

        if (o.WriteGp4 && !filtered)
            result.Warnings.Add("Project files (.gp4) describe PS4 packages; none was written for this PS5 package.");
        if (lockedReason != null)
        {
            result.Warnings.Insert(0, lockedReason);
            result.Status = ExtractStatus.MetadataOnly;
        }
        else
        {
            result.Status = result.Warnings.Count > 0 ? ExtractStatus.CompletedWithWarnings : ExtractStatus.Completed;
        }
    }

    /// <summary>
    /// Writes PS5 package files. Each worker opens its own handle on the package (one handle is
    /// not safe for concurrent reads) and files are cut into chunks, so a single very large file is
    /// still decoded by several threads at once.
    /// </summary>
    private static void WritePs5Items(ExtractResult result, List<Item> items, ExtractOptions o, string? passcode,
        IProgress<JobProgress>? progress, CancellationToken ct)
    {
        const long Chunk = 32L << 20;
        string root = result.OutputDirectory;
        long totalBytes = items.Sum(i => i.Size);
        if (o.CheckFreeSpace && FreeSpace(root) is long free && free < totalBytes + (16L << 20))
            throw new IOException($"Not enough free space in {Path.GetPathRoot(root)}: {Format.Size(totalBytes)} needed, {Format.Size(free)} available.");

        Directory.CreateDirectory(root);
        foreach (var d in result.Directories)
            Directory.CreateDirectory(Path.Combine(root, d.DiskPath.Replace('/', Path.DirectorySeparatorChar)));

        long done = 0;
        int filesDone = 0, skipped = 0;
        var failures = new ConcurrentQueue<string>();
        var throttle = new ThrottledProgress(progress);
        var targets = new List<(Item Item, string Path)>();

        // Decide every destination up front, single-threaded, and write the small in-memory files
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            string path = Path.Combine(root, item.Disk.Replace('/', Path.DirectorySeparatorChar));
            if (!PathSafety.IsInside(root, path)) { failures.Enqueue($"{item.Target}: refused, the path would leave the output folder"); continue; }
            if (File.Exists(path))
            {
                if (o.Existing == ExistingPolicy.Skip) { skipped++; done += item.Size; continue; }
                if (o.Existing == ExistingPolicy.KeepBoth) path = PathSafety.MakeUnique(path, File.Exists);
            }
            try
            {
                if (item.Data != null)
                {
                    File.WriteAllBytes(path, item.Data);
                    done += item.Size;
                    filesDone++;
                    continue;
                }
                if (item.Size == 0) { File.WriteAllBytes(path, Array.Empty<byte>()); filesDone++; continue; }
                string temp = path + PartialSuffix;
                using (var f = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                    f.SetLength(item.Size);
                targets.Add((item, path));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failures.Enqueue($"{item.Target}: {e.Message}");
            }
        }

        var remaining = targets.Select(t => t.Item.Size).ToArray();
        var units = new ConcurrentQueue<(int Target, long Start, long Length)>();
        for (int i = 0; i < targets.Count; i++)
            for (long start = 0; start < targets[i].Item.Size; start += Chunk)
                units.Enqueue((i, start, Math.Min(Chunk, targets[i].Item.Size - start)));

        int workers = Math.Max(1, Math.Min(o.Threads > 0 ? o.Threads : Math.Clamp(Environment.ProcessorCount, 1, 6), units.Count));
        string? fatal = null;
        var tasks = new List<Task>();
        for (int w = 0; w < workers && !units.IsEmpty; w++)
        {
            tasks.Add(Task.Run(() =>
            {
                using var pkg = Ps5FakePackage.TryOpen(result.PackagePath, passcode, out string? error);
                if (pkg == null) { fatal ??= "The file system could not be opened: " + error; return; }
                using var mount = pkg.OpenMount();
                var buffer = new byte[1 << 20];
                while (fatal == null && !ct.IsCancellationRequested && units.TryDequeue(out var u))
                {
                    var (item, path) = targets[u.Target];
                    try
                    {
                        using var handle = File.OpenHandle(path + PartialSuffix, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                        long fileOffset = u.Start;
                        Ps5FakePackage.CopyRange(mount, item.Ps5!, u.Start, u.Length, (buf, n) =>
                        {
                            RandomAccess.Write(handle, buf.AsSpan(0, n), fileOffset);
                            fileOffset += n;
                            long d = Interlocked.Add(ref done, n);
                            throttle.Report(() => new JobProgress("Extracting", item.Target, d, totalBytes, Volatile.Read(ref filesDone), items.Count));
                        }, buffer, ct);
                        handle.Dispose();
                        if (Interlocked.Add(ref remaining[u.Target], -u.Length) == 0)
                        {
                            File.Move(path + PartialSuffix, path, overwrite: true);
                            Interlocked.Increment(ref filesDone);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception e)
                    {
                        // Poison the file so it is removed below, and keep going with the others
                        Interlocked.Add(ref remaining[u.Target], long.MinValue / 4);
                        failures.Enqueue($"{item.Target}: {e.Message}");
                    }
                }
            }, CancellationToken.None));
        }
        Task.WaitAll(tasks.ToArray());

        // Never leave a partly written file behind
        for (int i = 0; i < targets.Count; i++)
        {
            if (remaining[i] == 0) continue;
            TryDelete(targets[i].Path + PartialSuffix);
        }
        ct.ThrowIfCancellationRequested();

        result.FilesWritten = filesDone;
        result.FilesSkipped = skipped;
        result.BytesWritten = Interlocked.Read(ref done);
        throttle.Report(() => new JobProgress("Extracting", null, totalBytes, totalBytes, filesDone, items.Count), force: true);
        if (fatal != null) failures.Enqueue(fatal);
        if (!failures.IsEmpty)
        {
            var list = failures.ToList();
            result.Status = ExtractStatus.Failed;
            result.Error = $"{list.Count} file{(list.Count == 1 ? "" : "s")} could not be written. First: {list[0]}";
            foreach (var f in list.Take(50)) result.Warnings.Add("Failed: " + f);
        }
    }

    // ------------------------------------------------------------------ writing

    private static void WriteItems(ExtractResult result, List<Item> items, ExtractOptions o, IProgress<JobProgress>? progress, CancellationToken ct)
    {
        string root = result.OutputDirectory;
        long totalBytes = items.Sum(i => i.Size);

        if (o.CheckFreeSpace)
        {
            long? free = FreeSpace(root);
            // Leave a little headroom for file system overhead
            if (free is long f && f < totalBytes + (16L << 20))
                throw new IOException($"Not enough free space in {Path.GetPathRoot(root)}: {Format.Size(totalBytes)} needed, {Format.Size(f)} available.");
        }

        Directory.CreateDirectory(root);
        foreach (var d in result.Directories)
            Directory.CreateDirectory(Path.Combine(root, d.DiskPath.Replace('/', Path.DirectorySeparatorChar)));

        long done = 0;
        int filesDone = 0, skipped = 0;
        var failures = new ConcurrentQueue<string>();
        var throttle = new ThrottledProgress(progress);
        var uniqueLock = new object();
        int threads = o.Threads > 0 ? o.Threads : Math.Clamp(Environment.ProcessorCount, 1, 8);

        var po = new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = ct };
        // NoBuffering hands out one file at a time, which balances a mix of tiny and huge files
        var source = Partitioner.Create(items, EnumerablePartitionerOptions.NoBuffering);
        Parallel.ForEach(source, po, item =>
        {
            string path = Path.Combine(root, item.Disk.Replace('/', Path.DirectorySeparatorChar));
            if (!PathSafety.IsInside(root, path))
            {
                failures.Enqueue($"{item.Target}: refused, the path would leave the output folder");
                return;
            }
            // Only a name this run reserved may be removed on failure; an existing file is never deleted
            bool reserved = false;
            try
            {
                if (File.Exists(path))
                {
                    if (o.Existing == ExistingPolicy.Skip)
                    {
                        Interlocked.Increment(ref skipped);
                        Interlocked.Add(ref done, item.Size);
                        return;
                    }
                    if (o.Existing == ExistingPolicy.KeepBoth)
                    {
                        lock (uniqueLock)
                        {
                            path = PathSafety.MakeUnique(path, File.Exists);
                            // Reserve the name before another thread can pick it
                            using (File.Create(path)) { }
                            reserved = true;
                        }
                    }
                }
                WriteOne(item, path, ct, n =>
                {
                    long d = Interlocked.Add(ref done, n);
                    throttle.Report(() => new JobProgress("Extracting", item.Target, d, totalBytes, Volatile.Read(ref filesDone), items.Count));
                });
                Interlocked.Increment(ref filesDone);
            }
            catch (OperationCanceledException)
            {
                if (reserved) TryDelete(path);
                throw;
            }
            catch (Exception e)
            {
                if (reserved) TryDelete(path);
                failures.Enqueue($"{item.Target}: {e.Message}");
            }
        });

        result.FilesWritten = filesDone;
        result.FilesSkipped = skipped;
        result.BytesWritten = Interlocked.Read(ref done);
        throttle.Report(() => new JobProgress("Extracting", null, totalBytes, totalBytes, filesDone, items.Count), force: true);

        if (!failures.IsEmpty)
        {
            var list = failures.ToList();
            result.Status = ExtractStatus.Failed;
            result.Error = $"{list.Count} file{(list.Count == 1 ? "" : "s")} could not be written. First: {list[0]}";
            foreach (var f in list.Take(50)) result.Warnings.Add("Failed: " + f);
        }
    }

    /// <summary>Name a file is written under until it is complete, so a crash never leaves a full-size but partly empty file.</summary>
    public const string PartialSuffix = ".pkgforge-partial";

    private static void WriteOne(Item item, string path, CancellationToken ct, Action<int> wrote)
    {
        string temp = path + PartialSuffix;
        try
        {
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.None))
                WriteContent(item, output, ct, wrote);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static void WriteContent(Item item, FileStream output, CancellationToken ct, Action<int> wrote)
    {
        if (item.Data != null)
        {
            output.Write(item.Data);
            wrote(item.Data.Length);
            return;
        }
        long size = item.Size;
        if (size == 0) return;
        output.SetLength(size);
        var view = item.Node!.GetView();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            long pos = 0;
            while (pos < size)
            {
                ct.ThrowIfCancellationRequested();
                int n = (int)Math.Min(1 << 20, size - pos);
                view.Read(pos, buffer, 0, n);
                output.Write(buffer, 0, n);
                pos += n;
                wrote(n);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }

    internal static long? FreeSpace(string directory)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch { return null; }
    }

    /// <summary>
    /// Maps '/'-separated package paths to relative disk paths whose every component is valid on
    /// Windows and unique without regard to case inside its folder.
    /// </summary>
    private sealed class DiskNamer
    {
        private readonly List<string> _warnings;
        private readonly Dictionary<string, string> _disk = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, string>> _used = new(StringComparer.Ordinal);

        public DiskNamer(List<string> warnings) => _warnings = warnings;

        public string Map(string target)
        {
            if (_disk.TryGetValue(target, out var known)) return known;
            int slash = target.LastIndexOf('/');
            string parent = slash < 0 ? "" : target[..slash];
            string name = target[(slash + 1)..];
            string parentDisk = parent.Length == 0 ? "" : Map(parent);
            if (!_used.TryGetValue(parent, out var used))
                _used[parent] = used = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string safe = PathSafety.SafeComponent(name);
            string candidate = safe;
            for (int n = 2; used.TryGetValue(candidate, out var owner) && owner != name; n++)
            {
                string ext = Path.GetExtension(safe);
                candidate = safe[..(safe.Length - ext.Length)] + "~" + n + ext;
            }
            used[candidate] = name;
            if (candidate != name)
                _warnings.Add($"\"{target}\" was written as \"{candidate}\" because its name is not usable on Windows or differs only by case from another item. Project.gp4 keeps the original name.");
            string disk = parentDisk.Length == 0 ? candidate : parentDisk + "/" + candidate;
            _disk[target] = disk;
            return disk;
        }
    }
}
