using System.Diagnostics;
using LibOrbisPkg.GP4;
using LibOrbisPkg.SFO;
using PkgForge.Core.Extract;
using PkgForge.Core.Keys;
using PkgForge.Core.Model;
using PackageInfo = PkgForge.Core.Model.PackageInfo;
using PkgForge.Core.Ps4;

namespace PkgForge.Core.Build;

public sealed class RebuildOptions
{
    /// <summary>Passcode of the source package, if it is not the default.</summary>
    public string? SourcePasscode { get; set; }
    public byte[]? SourceEkpfs { get; set; }
    /// <summary>Folder used for the intermediate files. Defaults to a hidden folder beside the output.</summary>
    public string? WorkDirectory { get; set; }
    public bool KeepWorkDirectory { get; set; }
    /// <summary>New content ID; TITLE_ID in param.sfo follows it unless set explicitly.</summary>
    public string? NewContentId { get; set; }
    /// <summary>Passcode for the new package (32 characters). Defaults to the source's, or zeros.</summary>
    public string? NewPasscode { get; set; }
    /// <summary>param.sfo changes: key → new value, or null to delete the key.</summary>
    public Dictionary<string, string?> SfoChanges { get; } = new(StringComparer.Ordinal);
    /// <summary>A folder whose files are copied over the extracted tree (replace or add) before building.</summary>
    public string? OverlayFolder { get; set; }
    /// <summary>A PNG that replaces sce_sys/icon0.png.</summary>
    public string? IconFile { get; set; }
    public int Threads { get; set; }
    /// <summary>How the rebuilt package is signed. Defaults to fake-signed.</summary>
    public SigningMode Signing { get; set; } = SigningMode.Fake;
}

public sealed class RebuildResult
{
    public string? OutputPath { get; set; }
    public long Size { get; set; }
    public string? WorkDirectory { get; set; }
    public List<string> Warnings { get; } = new();
    public string? Error { get; set; }
    public TimeSpan Elapsed { get; set; }
    public bool Succeeded => Error == null && OutputPath != null;
}

/// <summary>One-step pipelines: rebuild a package with changes, and merge a game with its updates.</summary>
public static class Rebuilder
{
    /// <summary>Extracts a package, applies the requested changes and builds a new fake-signed package.</summary>
    public static RebuildResult Rebuild(string packagePath, string output, RebuildOptions options,
        IProgress<JobProgress>? progress = null, Action<string>? log = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var result = new RebuildResult();
        string? work = null;
        bool ownsWork = false;
        try
        {
            var info = PackageInspector.Inspect(packagePath, options.SourcePasscode, options.SourceEkpfs);
            if (Refuse(info) is string refusal) { result.Error = refusal; return result; }
            if (info.Kind == PackageKind.Patch)
            {
                result.Error = "This is an update package. Updates cannot be rebuilt on their own; use \"Merge update into base\" with the base game to get a single updated package.";
                return result;
            }
            if (options.NewContentId is string cid && !SfoEditor.IsValidContentId(cid))
            {
                result.Error = "The new content ID must look like UP0000-CUSA00000_00-ABCDEFGHIJKLMNOP (36 characters).";
                return result;
            }
            if (options.NewPasscode is { Length: not 32 })
            {
                result.Error = "The new passcode must be exactly 32 characters.";
                return result;
            }

            (work, ownsWork) = PrepareWork(options.WorkDirectory, output);
            result.WorkDirectory = work;

            log?.Invoke($"Extracting {info.FileName}");
            var ex = Extractor.Extract(packagePath, work, new ExtractOptions
            {
                Files = true, SystemEntries = true, WriteGp4 = true,
                Passcode = options.SourcePasscode, Ekpfs = options.SourceEkpfs, Threads = options.Threads,
            }, progress, ct);
            if (ex.Status == ExtractStatus.Cancelled) { result.Error = "Cancelled."; return result; }
            if (!ex.Succeeded || ex.Gp4Path == null)
            {
                result.Error = ex.Error ?? ex.Warnings.FirstOrDefault() ?? "The package could not be extracted.";
                return result;
            }
            result.Warnings.AddRange(ex.Warnings);

            var project = Gp4Writer.Load(ex.Gp4Path);
            ApplyOverlay(project, work, options.OverlayFolder, log);
            if (options.IconFile != null) ReplaceIcon(project, work, options.IconFile, result.Warnings);
            ApplySfo(project, work, options, result.Warnings);
            if (options.NewContentId != null) project.volume.Package.ContentId = options.NewContentId;
            if (options.NewPasscode != null) project.volume.Package.Passcode = options.NewPasscode;
            Gp4Writer.Save(project, ex.Gp4Path);
            ct.ThrowIfCancellationRequested();

            var build = PackageBuilder.Build(ex.Gp4Path, output, log, progress, ct, options.Signing);
            result.Warnings.AddRange(build.Warnings);
            if (!build.Succeeded) { result.Error = build.Error; return result; }
            result.OutputPath = build.OutputPath;
            result.Size = build.Size;
        }
        catch (OperationCanceledException) { result.Error = "Cancelled."; }
        catch (Exception e) { result.Error = e.Message; }
        finally
        {
            Cleanup(work, ownsWork, options.KeepWorkDirectory, result);
            result.Elapsed = sw.Elapsed;
        }
        return result;
    }

    /// <summary>
    /// Produces one game package that already contains the given updates: the base game is extracted,
    /// each update is laid over it in version order, and the result is built as a game package whose
    /// version is the newest update's.
    /// </summary>
    public static RebuildResult Merge(string basePackage, IReadOnlyList<string> updatePackages, string output, RebuildOptions options,
        IProgress<JobProgress>? progress = null, Action<string>? log = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var result = new RebuildResult();
        string? work = null;
        bool ownsWork = false;
        try
        {
            if (updatePackages.Count == 0) { result.Error = "Choose at least one update package."; return result; }
            var baseInfo = PackageInspector.Inspect(basePackage, options.SourcePasscode, options.SourceEkpfs);
            if (Refuse(baseInfo) is string refusal) { result.Error = "Base game: " + refusal; return result; }
            if (baseInfo.Kind is not (PackageKind.Game or PackageKind.App))
            {
                result.Error = $"The base package is a {baseInfo.KindName.ToLowerInvariant()}, not a game. Pick the game package as the base.";
                return result;
            }
            var updates = new List<PackageInfo>();
            foreach (string u in updatePackages)
            {
                var ui = PackageInspector.Inspect(u, options.SourcePasscode, options.SourceEkpfs);
                if (Refuse(ui) is string r) { result.Error = $"{ui.FileName}: {r}"; return result; }
                if (!string.Equals(ui.TitleId, baseInfo.TitleId, StringComparison.OrdinalIgnoreCase))
                {
                    result.Error = $"{ui.FileName} belongs to {ui.TitleId}, but the base game is {baseInfo.TitleId}.";
                    return result;
                }
                if (ui.Kind != PackageKind.Patch)
                    result.Warnings.Add($"{ui.FileName} is not marked as an update ({ui.KindName}); it is overlaid anyway.");
                updates.Add(ui);
            }
            updates = updates.OrderBy(u => u.AppVersion, StringComparer.Ordinal).ToList();

            (work, ownsWork) = PrepareWork(options.WorkDirectory, output);
            result.WorkDirectory = work;

            var files = new Dictionary<string, ExtractedFile>(StringComparer.Ordinal);
            var dirs = new HashSet<string>(StringComparer.Ordinal);
            ParamSfo? baseSfo = null;
            DateTime? timestamp = null;
            int step = 0;
            foreach (var p in new[] { baseInfo }.Concat(updates))
            {
                step++;
                log?.Invoke($"Extracting {p.FileName} ({step}/{updates.Count + 1})");
                var ex = Extractor.Extract(p.Path, work, new ExtractOptions
                {
                    Files = true, SystemEntries = true, WriteGp4 = false, Existing = ExistingPolicy.Overwrite,
                    Passcode = options.SourcePasscode, Ekpfs = options.SourceEkpfs, Threads = options.Threads,
                }, progress, ct);
                if (ex.Status == ExtractStatus.Cancelled) { result.Error = "Cancelled."; return result; }
                if (!ex.Succeeded)
                {
                    result.Error = $"{p.FileName}: {ex.Error ?? ex.Warnings.FirstOrDefault() ?? "could not be extracted."}";
                    return result;
                }
                result.Warnings.AddRange(ex.Warnings);
                foreach (var f in ex.Files) files[f.TargetPath] = f;
                foreach (var d in ex.Directories) dirs.Add(d.TargetPath);
                if (step == 1)
                {
                    string sfoPath = DiskPath(work, files, "sce_sys/param.sfo");
                    if (File.Exists(sfoPath)) baseSfo = SfoEditor.Load(sfoPath);
                }
            }

            // param.sfo on disk is now the newest update's. Turn it back into a game's: restore the base
            // category and any keys the update's file does not carry.
            string mergedSfoPath = DiskPath(work, files, "sce_sys/param.sfo");
            if (!File.Exists(mergedSfoPath)) { result.Error = "The merged tree has no sce_sys/param.sfo."; return result; }
            var sfo = SfoEditor.Load(mergedSfoPath);
            if (baseSfo != null)
            {
                foreach (var v in baseSfo.Values.ToList())
                    if (sfo[v.Name] == null) sfo[v.Name] = v;
                if (baseSfo["CATEGORY"] is Utf8Value cat) SfoEditor.Set(sfo, "CATEGORY", cat.Value);
            }
            else
            {
                SfoEditor.Set(sfo, "CATEGORY", "gd");
            }
            foreach (var (k, v) in options.SfoChanges)
            {
                if (v == null) SfoEditor.Remove(sfo, k);
                else SfoEditor.Set(sfo, k, v);
            }
            string contentId = options.NewContentId ?? baseInfo.ContentId;
            SfoEditor.Set(sfo, "CONTENT_ID", contentId);
            SfoEditor.Save(sfo, mergedSfoPath);

            var settings = new Gp4Settings
            {
                Type = VolumeType.pkg_ps4_app,
                ContentId = contentId,
                Passcode = options.NewPasscode ?? baseInfo.Passcode ?? Ps4Package.ZeroPasscode,
                VolumeTimestampUtc = timestamp ?? DateTime.UtcNow,
            };
            var project = Gp4Writer.Compose(settings, files.Values, dirs);
            ApplyOverlay(project, work, options.OverlayFolder, log);
            string gp4 = Path.Combine(work, "Project.gp4");
            Gp4Writer.Save(project, gp4);
            ct.ThrowIfCancellationRequested();

            log?.Invoke($"Building merged package v{PackageInspector.Str(sfo, "APP_VER")}");
            var build = PackageBuilder.Build(gp4, output, log, progress, ct, options.Signing);
            result.Warnings.AddRange(build.Warnings);
            if (!build.Succeeded) { result.Error = build.Error; return result; }
            result.OutputPath = build.OutputPath;
            result.Size = build.Size;
        }
        catch (OperationCanceledException) { result.Error = "Cancelled."; }
        catch (Exception e) { result.Error = e.Message; }
        finally
        {
            Cleanup(work, ownsWork, options.KeepWorkDirectory, result);
            result.Elapsed = sw.Elapsed;
        }
        return result;
    }

    private static string? Refuse(PackageInfo info)
    {
        if (info.Error != null) return info.Error;
        if (info.Format != PackageFormat.Ps4) return "Only PS4-format packages can be rebuilt. " + (info.LockReason ?? "");
        if (info.KeyState == KeyState.NoImage) return null;
        if (!info.CanExtractFiles) return info.LockReason ?? "The package contents cannot be read.";
        return null;
    }

    private static (string Path, bool Owned) PrepareWork(string? requested, string output)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            string dir = Path.GetFullPath(requested);
            if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any())
                throw new IOException($"The work folder \"{dir}\" is not empty. Choose an empty or new folder.");
            Directory.CreateDirectory(dir);
            return (dir, false);
        }
        string full = Path.GetFullPath(output);
        string parent = full.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) && !Directory.Exists(full)
            ? Path.GetDirectoryName(full)! : full;
        Directory.CreateDirectory(parent);
        string work = Path.Combine(parent, ".pkgforge-work-" + Guid.NewGuid().ToString("N")[..8]);
        var di = Directory.CreateDirectory(work);
        try { di.Attributes |= FileAttributes.Hidden; } catch { /* cosmetic */ }
        return (work, true);
    }

    private static void Cleanup(string? work, bool owned, bool keep, RebuildResult result)
    {
        if (work == null || keep) return;
        // A folder the user chose is only emptied on success, so a failed run can be examined
        if (!owned && !result.Succeeded) return;
        try
        {
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            result.WorkDirectory = null;
        }
        catch (Exception e)
        {
            result.Warnings.Add($"The work folder \"{work}\" could not be removed: {e.Message}");
        }
    }

    private static string DiskPath(string work, Dictionary<string, ExtractedFile> files, string target) =>
        Path.Combine(work, (files.TryGetValue(target, out var f) ? f.DiskPath : target).Replace('/', Path.DirectorySeparatorChar));

    private static string DiskPath(string work, Gp4Project project, string target)
    {
        var f = project.files.Items.FirstOrDefault(i => i.TargetPath == target);
        return Path.Combine(work, (f?.OrigPath ?? target).Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>Copies an overlay folder into the work tree and registers files that are new to the project.</summary>
    private static void ApplyOverlay(Gp4Project project, string work, string? overlay, Action<string>? log)
    {
        if (string.IsNullOrWhiteSpace(overlay)) return;
        overlay = Path.GetFullPath(overlay);
        if (!Directory.Exists(overlay)) throw new DirectoryNotFoundException("Overlay folder not found: " + overlay);
        var byTarget = project.files.Items.ToDictionary(f => f.TargetPath, StringComparer.Ordinal);
        int replaced = 0, added = 0;
        foreach (string file in Directory.EnumerateFiles(overlay, "*", SearchOption.AllDirectories))
        {
            string target = Path.GetRelativePath(overlay, file).Replace('\\', '/');
            if (!Gp4Writer.IsRebuildable(target, project.volume.Type)) continue;
            if (byTarget.TryGetValue(target, out var existing))
            {
                File.Copy(file, Path.Combine(work, existing.OrigPath.Replace('/', Path.DirectorySeparatorChar)), overwrite: true);
                replaced++;
                continue;
            }
            string dest = Path.Combine(work, target.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
            Dir? d = null;
            string[] crumbs = target.Split('/');
            for (int i = 0; i < crumbs.Length - 1; i++) d = project.AddDir(d, crumbs[i]);
            var entry = new Gp4File { TargetPath = target, OrigPath = target };
            project.files.Items.Add(entry);
            byTarget[target] = entry;
            added++;
        }
        log?.Invoke($"Overlay applied: {replaced} file{(replaced == 1 ? "" : "s")} replaced, {added} added");
    }

    private static void ReplaceIcon(Gp4Project project, string work, string iconFile, List<string> warnings)
    {
        byte[] png = File.ReadAllBytes(iconFile);
        if (png.Length < 24 || png[0] != 0x89 || png[1] != (byte)'P' || png[2] != (byte)'N' || png[3] != (byte)'G')
            throw new InvalidDataException("The replacement icon must be a PNG file.");
        int w = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        int h = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        if (w != 512 || h != 512)
            warnings.Add($"The replacement icon is {w}×{h}; the console expects icon0.png to be 512×512.");
        string dest = DiskPath(work, project, "sce_sys/icon0.png");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.WriteAllBytes(dest, png);
        if (project.files.Items.All(f => f.TargetPath != "sce_sys/icon0.png"))
        {
            project.AddDir(null, "sce_sys");
            project.files.Items.Add(new Gp4File { TargetPath = "sce_sys/icon0.png", OrigPath = "sce_sys/icon0.png" });
        }
    }

    private static void ApplySfo(Gp4Project project, string work, RebuildOptions options, List<string> warnings)
    {
        if (options.SfoChanges.Count == 0 && options.NewContentId == null) return;
        string path = DiskPath(work, project, "sce_sys/param.sfo");
        var sfo = SfoEditor.Load(path);
        if (options.NewContentId is string cid)
        {
            SfoEditor.Set(sfo, "CONTENT_ID", cid);
            if (!options.SfoChanges.ContainsKey("TITLE_ID")) SfoEditor.Set(sfo, "TITLE_ID", cid.Substring(7, 9));
        }
        foreach (var (key, value) in options.SfoChanges)
        {
            if (value == null) SfoEditor.Remove(sfo, key);
            else SfoEditor.Set(sfo, key, value);
        }
        string sfoContent = PackageInspector.Str(sfo, "CONTENT_ID");
        string projectContent = options.NewContentId ?? project.volume.Package.ContentId;
        if (sfoContent.Length > 0 && sfoContent != projectContent)
            warnings.Add($"param.sfo CONTENT_ID ({sfoContent}) differs from the package content ID ({projectContent}).");
        SfoEditor.Save(sfo, path);
    }
}
