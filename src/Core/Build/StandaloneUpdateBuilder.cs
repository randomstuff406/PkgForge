using System.Diagnostics;
using LibOrbisPkg.GP4;
using LibOrbisPkg.SFO;
using PkgForge.Core.Extract;
using PkgForge.Core.Keys;
using PkgForge.Core.Sdk;

namespace PkgForge.Core.Build;

public sealed class StandaloneUpdateOptions
{
    /// <summary>The base game package the update is tied to. Required.</summary>
    public string BasePackage { get; set; } = "";
    /// <summary>A GP4 project of type pkg_ps4_patch, or a folder to describe as one.</summary>
    public string UpdateProject { get; set; } = "";
    /// <summary>Where to write the update package. A folder uses the standard name.</summary>
    public string? Output { get; set; }
    /// <summary>Passcode for the update package. Defaults to the base package's.</summary>
    public string? Passcode { get; set; }
    /// <summary>param.sfo changes: key → new value, or null to delete the key.</summary>
    public Dictionary<string, string?> SfoChanges { get; } = new(StringComparer.Ordinal);
    /// <summary>How the update package is signed. Defaults to fake-signed.</summary>
    public SigningMode Signing { get; set; } = SigningMode.Fake;
}

public sealed class StandaloneUpdateResult
{
    public string? OutputPath { get; set; }
    public long Size { get; set; }
    public string? ContentId { get; set; }
    public List<string> Warnings { get; } = new();
    public string? Error { get; set; }
    public TimeSpan Elapsed { get; set; }
    public bool Succeeded => Error == null && OutputPath != null;
}

/// <summary>
/// Builds a standalone PS4 update (patch) package with the leaked Sony publishing tool
/// orbis-pub-cmd. The built-in engine cannot tie an update to its base game on its own, so this
/// drives the SDK tool: it creates a patch GP4 that references the base package, adds the update's
/// files, and runs img_create. This is what makes a standalone PS4 update buildable.
/// </summary>
public static class StandaloneUpdateBuilder
{
    /// <summary>sce_sys files orbis-pub-cmd regenerates itself; they are skipped when re-adding a base.</summary>
    private static readonly HashSet<string> GeneratedSceSysFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "playgo-chunk.dat", "playgo-chunk.sha", "playgo-manifest.xml", "keystone",
        "license.dat", "license.info", "psreserved.dat",
        // preBuildPfs creates sce_sys/about/right.sprx and sce_discmap.plt itself; a file of the same
        // name in the project makes it fail to create the system directory.
        "right.sprx", "sce_discmap.plt",
    };

    /// <summary>True when the orbis-pub-cmd tool is available.</summary>
    public static bool IsAvailable => SdkTools.FindOrbis() != null;

    public static StandaloneUpdateResult Build(StandaloneUpdateOptions options,
        IProgress<JobProgress>? progress = null, Action<string>? log = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var result = new StandaloneUpdateResult();
        try
        {
            var tool = SdkTools.FindOrbis();
            if (tool == null)
            {
                result.Error = "The orbis-pub-cmd publishing tool was not found. Standalone updates need it; check the tools folder in Settings.";
                return result;
            }
            if (!File.Exists(options.BasePackage))
            {
                result.Error = "The base game package was not found: " + options.BasePackage;
                return result;
            }

            string work = Path.Combine(Path.GetTempPath(), "pkgforge-standalone-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(work);
            try
            {
                // 0. The base package must carry a storage type orbis-pub-cmd can read. Packages the
                // built-in engine writes have none, so rebuild the base with orbis-pub-cmd first when
                // its param.sfo PUBTOOLINFO lacks st_type.
                string basePackage = EnsureBaseHasStorageType(tool, options.BasePackage, work, log);

                // 1. Resolve the update project: a .gp4 file, or a folder to describe as one.
                string gp4 = ResolveProject(options.UpdateProject, work, options, log);

                // 2. Point the project at the base package and give it a patch storage type.
                gp4 = PointAtBase(gp4, basePackage, work, options.UpdateProject, log);

                // 3. Build with orbis-pub-cmd.
                string outDir = ResolveOutputDir(options.Output, gp4);
                Directory.CreateDirectory(outDir);
                progress?.Report(JobProgress.Message("Building standalone update"));
                log?.Invoke("Building standalone update with orbis-pub-cmd");
                var run = SdkTools.Run(tool, new[] { "img_create", "--oformat", "pkg", "--no_progress_bar", gp4, outDir }, log, ct);
                if (!run.Ok)
                {
                    result.Error = FirstError(run.Output) ?? "orbis-pub-cmd failed (exit code " + run.ExitCode + ").";
                    return result;
                }

                string produced = Directory.GetFiles(outDir, "*.pkg").OrderByDescending(f => new FileInfo(f).LastWriteTime).FirstOrDefault()
                    ?? throw new InvalidOperationException("orbis-pub-cmd reported success but produced no .pkg file.");
                result.OutputPath = produced;
                result.Size = new FileInfo(produced).Length;
                result.ContentId = PackageInspector.Inspect(produced).ContentId;
                foreach (var w in run.Output.Split('\n').Select(w => w.Trim()).Where(w => w.StartsWith("[Warn]")))
                    result.Warnings.Add(w["[Warn]".Length..].Trim());
            }
            finally
            {
                if (Environment.GetEnvironmentVariable("PKGFORGE_KEEP_WORK") == "1") log?.Invoke("Work folder kept: " + work);
                else { try { Directory.Delete(work, true); } catch { /* best effort */ } }
            }
        }
        catch (OperationCanceledException) { result.Error = "Cancelled."; }
        catch (Exception e) { result.Error = e.Message; }
        result.Elapsed = sw.Elapsed;
        return result;
    }

    /// <summary>
    /// Returns a base package whose param.sfo PUBTOOLINFO carries an st_type, which orbis-pub-cmd needs
    /// to know the base's storage type. When the given base has none, it is extracted, st_type is added
    /// and the base is rebuilt with orbis-pub-cmd; the rebuilt package is returned.
    /// </summary>
    private static string EnsureBaseHasStorageType(SdkTool tool, string basePackage, string work, Action<string>? log)
    {
        string baseDir = Path.Combine(work, "base");
        Directory.CreateDirectory(baseDir);
        var ex = Extractor.Extract(basePackage, baseDir, new ExtractOptions { Files = true, SystemEntries = true });
        if (!ex.Succeeded) return basePackage;

        string? sfoPath = Directory.GetFiles(baseDir, "param.sfo", SearchOption.AllDirectories).FirstOrDefault();
        if (sfoPath == null) return basePackage;

        string sfxPath = Path.Combine(work, "base-param.sfx");
        var exp = SdkTools.Run(tool, new[] { "sfo_export", sfoPath, sfxPath }, null);
        if (!exp.Ok || !File.Exists(sfxPath)) return basePackage;

        string sfx = File.ReadAllText(sfxPath);
        var m = System.Text.RegularExpressions.Regex.Match(sfx, @"<param key=""PUBTOOLINFO""[^>]*>([^<]*)</param>");
        if (m.Success && m.Groups[1].Value.Contains("st_type=")) return basePackage;

        log?.Invoke("The base package has no storage type; rebuilding it with orbis-pub-cmd");
        string patched = m.Success
            ? sfx.Replace(m.Groups[1].Value, m.Groups[1].Value.TrimEnd(',') + ",st_type=digital50")
            : sfx.Replace("</paramsfo>", @" <param key=""PUBTOOLINFO"">st_type=digital50</param></paramsfo>");
        File.WriteAllText(sfxPath, patched);
        string newSfo = Path.Combine(work, "base-param-new.sfo");
        SdkTools.Run(tool, new[] { "sfo_create", sfxPath, newSfo }, null);
        if (File.Exists(newSfo)) File.Copy(newSfo, sfoPath, overwrite: true);

        string baseGp4 = Path.Combine(work, "base.gp4");
        var info = PackageInspector.Inspect(basePackage);
        // Build the project the same way an extraction does: a file list plus a root directory tree,
        // with the sce_sys files orbis-pub-cmd regenerates itself left out. preBuildPfs creates
        // sce_sys/about/right.sprx, sce_sys/keystone, the licence and PlayGo files and the discmap on
        // its own, so a project that also lists them makes it fail to create the system directory.
        var files = new List<ExtractedFile>();
        var dirs = new List<string>();
        foreach (var file in Directory.GetFiles(baseDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(baseDir, file).Replace('\\', '/');
            string leaf = Path.GetFileName(rel);
            if (GeneratedSceSysFiles.Contains(leaf)) continue;
            if (rel.StartsWith("sce_sys/about/", StringComparison.OrdinalIgnoreCase)) continue;
            // The orbis-pub-cmd resolves a project's orig_path against its own working directory, so
            // give it absolute paths.
            string disk = file;
            if (leaf.Equals("icon0.png", StringComparison.OrdinalIgnoreCase) && file.Length < 512)
            {
                string icon = Path.Combine(work, "icon0.png");
                if (!File.Exists(icon)) WritePlaceholderIcon(icon);
                disk = icon;
            }
            files.Add(new ExtractedFile(rel, disk));
        }
        foreach (var dir in Directory.GetDirectories(baseDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(baseDir, dir).Replace('\\', '/');
            if (rel.StartsWith("sce_sys/about", StringComparison.OrdinalIgnoreCase)) continue;
            dirs.Add(rel);
        }
        var project = Gp4Writer.Compose(new Gp4Settings
        {
            Type = VolumeType.pkg_ps4_app,
            ContentId = info.ContentId,
            Passcode = Ps4.Ps4Package.ZeroPasscode,
            CreationDate = "actual_datetime",
            VolumeTimestampUtc = DateTime.UtcNow,
        }, files, dirs);
        Gp4Writer.Save(project, baseGp4);
        string baseOut = Path.Combine(work, "base-out");
        Directory.CreateDirectory(baseOut);
        var rebuild = SdkTools.Run(tool, new[] { "img_create", "--oformat", "pkg", "--no_progress_bar", baseGp4, baseOut }, log);
        string? rebuilt = rebuild.Ok
            ? Directory.GetFiles(baseOut, "*.pkg").OrderByDescending(f => new FileInfo(f).LastWriteTime).FirstOrDefault()
            : null;
        if (rebuilt == null) log?.Invoke("The base rebuild did not succeed: " + FirstError(rebuild.Output));
        return rebuilt ?? basePackage;
    }

    /// <summary>Writes a small valid 512x512 PNG to stand in for a placeholder icon0.png.</summary>
    private static void WritePlaceholderIcon(string path)
    {
        try
        {
            using var bmp = new System.Drawing.Bitmap(512, 512, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
                g.Clear(System.Drawing.Color.FromArgb(255, 40, 90, 160));
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
        catch
        {
            File.WriteAllBytes(path, Array.Empty<byte>());
        }
    }

    private static string ResolveProject(string updateProject, string work, StandaloneUpdateOptions options, Action<string>? log)
    {
        if (Directory.Exists(updateProject))
        {
            log?.Invoke("Describing the update folder as a GP4 project");
            return Gp4Writer.CreateFromFolder(updateProject, new Gp4FromFolderOptions
            {
                OutputPath = Path.Combine(work, "Project.gp4"),
                Passcode = options.Passcode,
                Type = VolumeType.pkg_ps4_patch,
            });
        }
        if (File.Exists(updateProject)) return updateProject;
        throw new FileNotFoundException("The update project was not found: " + updateProject);
    }

    private static string PointAtBase(string gp4, string basePackage, string work, string updateProject, Action<string>? log)
    {
        // Rewrite the GP4 so the package element carries app_path (the base game) and a patch
        // storage type orbis-pub-cmd accepts. The built-in engine writes storage_type="digital50"
        // for apps; a patch must use digital25 and reference its base.
        string xml = File.ReadAllText(gp4);
        xml = System.Text.RegularExpressions.Regex.Replace(xml, @"\s+storage_type=""[^""]*""", "");
        xml = System.Text.RegularExpressions.Regex.Replace(xml, @"\s+app_path=""[^""]*""", "");
        xml = System.Text.RegularExpressions.Regex.Replace(xml, "<package ", m =>
            "<package storage_type=\"digital25\" app_path=\"" + basePackage.Replace("&", "&amp;").Replace("\"", "&quot;") + "\" ");

        // A placeholder icon0.png (too small to be a real PNG) is rejected by orbis-pub-cmd; swap in
        // a valid one and point the project at it. The icon lives in the update project's source.
        string iconSource = Directory.Exists(updateProject) ? updateProject : Path.GetDirectoryName(updateProject)!;
        foreach (var file in Directory.GetFiles(iconSource, "icon0.png", SearchOption.AllDirectories))
        {
            if (new FileInfo(file).Length >= 512) continue;
            string icon = Path.Combine(work, "icon0.png");
            if (!File.Exists(icon)) WritePlaceholderIcon(icon);
            string rel = Path.GetRelativePath(iconSource, file).Replace('\\', '/');
            string iconAttr = " orig_path=\"" + icon.Replace("&", "&amp;").Replace("\"", "&quot;") + "\"";
            xml = System.Text.RegularExpressions.Regex.Replace(xml,
                "<file targ_path=\"" + System.Text.RegularExpressions.Regex.Escape(rel) + "\"[^>]*/>",
                "<file targ_path=\"" + rel + "\"" + iconAttr + " />");
        }
        File.WriteAllText(gp4, xml);
        return gp4;
    }

    private static string ResolveOutputDir(string? output, string gp4)
    {
        if (output == null) return Path.GetDirectoryName(gp4)!;
        output = Path.GetFullPath(output);
        return output.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(output)! : output;
    }

    private static string? FirstError(string output)
    {
        foreach (var line in output.Split('\n'))
        {
            string t = line.Trim();
            if (t.StartsWith("[Error]")) return t["[Error]".Length..].Trim();
        }
        return null;
    }
}
