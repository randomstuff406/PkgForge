using LibOrbisPkg.GP4;
using LibOrbisPkg.PKG;
using LibOrbisPkg.SFO;
using PkgForge.Core.Extract;
using PkgForge.Core.Model;
using PkgForge.Core.Ps4;

namespace PkgForge.Core.Build;

/// <summary>The package-level settings of a GP4 project.</summary>
public sealed class Gp4Settings
{
    public VolumeType Type { get; set; } = VolumeType.pkg_ps4_app;
    public string ContentId { get; set; } = "";
    public string Passcode { get; set; } = Ps4Package.ZeroPasscode;
    /// <summary>32 hex characters; only used for additional content.</summary>
    public string? EntitlementKey { get; set; }
    /// <summary>"yyyy-MM-dd" or "yyyy-MM-dd HH:mm:ss"; empty lets the builder use the current date.</summary>
    public string? CreationDate { get; set; }
    public DateTime VolumeTimestampUtc { get; set; } = DateTime.UtcNow;
}

public sealed class Gp4FromFolderOptions
{
    /// <summary>Overrides CONTENT_ID from param.sfo.</summary>
    public string? ContentId { get; set; }
    public string? Passcode { get; set; }
    public VolumeType? Type { get; set; }
    public string? EntitlementKey { get; set; }
    /// <summary>Where to save the project; defaults to "Project.gp4" inside the folder.</summary>
    public string? OutputPath { get; set; }
}

/// <summary>Creates GP4 project files, from an extraction or from any prepared folder.</summary>
public static class Gp4Writer
{
    /// <summary>
    /// sce_sys files that describe one specific finished package (digests, delta info, PlayGo tables…).
    /// They are regenerated or meaningless in a rebuild, so they are never listed in a project.
    /// </summary>
    private static readonly HashSet<string> NotRebuildable = new(PkgBuilder.GeneratedEntryNames, StringComparer.OrdinalIgnoreCase)
    {
        "selfinfo.dat", "imageinfo.dat", "target-deltainfo.dat", "origin-deltainfo.dat", "pubtoolinfo.dat",
        "app/playgo-chunk.dat", "app/playgo-chunk.sha", "app/playgo-manifest.xml",
        "playgo-hash-table.dat", "playgo-ficm.dat", "playgo-crc.dat",
    };

    private static readonly HashSet<string> IgnoredRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "sce_discmap.plt", "sce_discmap_patch.plt", "thumbs.db", "desktop.ini", ".ds_store",
    };

    /// <summary>True when a file at this package path belongs in a rebuild project.</summary>
    public static bool IsRebuildable(string targetPath, VolumeType type = VolumeType.pkg_ps4_app)
    {
        string t = targetPath.Replace('\\', '/');
        if (t.StartsWith("_pkg_entries/", StringComparison.OrdinalIgnoreCase)) return false;
        if (t.StartsWith("sce_sys/", StringComparison.OrdinalIgnoreCase))
        {
            string rel = t["sce_sys/".Length..];
            if (NotRebuildable.Contains(rel)) return false;
            // An update package must not carry the base game's keystone
            if (type == VolumeType.pkg_ps4_patch && rel.Equals("keystone", StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
        if (!t.Contains('/'))
        {
            if (t.EndsWith(".gp4", StringComparison.OrdinalIgnoreCase)) return false;
            if (IgnoredRootFiles.Contains(t)) return false;
        }
        string leaf = t[(t.LastIndexOf('/') + 1)..];
        return !(leaf.Equals("thumbs.db", StringComparison.OrdinalIgnoreCase)
              || leaf.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
              || leaf.Equals(".ds_store", StringComparison.OrdinalIgnoreCase));
    }

    public static VolumeType VolumeTypeFor(PackageKind kind, bool hasImage) => kind switch
    {
        PackageKind.Patch => VolumeType.pkg_ps4_patch,
        PackageKind.Dlc => hasImage ? VolumeType.pkg_ps4_ac_data : VolumeType.pkg_ps4_ac_nodata,
        PackageKind.DlcKey => VolumeType.pkg_ps4_ac_nodata,
        PackageKind.Theme => VolumeType.pkg_ps4_theme,
        _ => VolumeType.pkg_ps4_app,
    };

    /// <summary>Builds the in-memory project from settings plus file and directory lists ('/' separated).</summary>
    public static Gp4Project Compose(Gp4Settings settings, IEnumerable<ExtractedFile> files, IEnumerable<string> directories)
    {
        var project = NewProject(settings.Type);
        var package = project.volume.Package;
        package.ContentId = settings.ContentId;
        package.Passcode = settings.Passcode;
        package.CreationDate = string.IsNullOrWhiteSpace(settings.CreationDate) ? null : settings.CreationDate;
        bool isAc = settings.Type is VolumeType.pkg_ps4_ac_data or VolumeType.pkg_ps4_ac_nodata
            or VolumeType.pkg_ps4_theme or VolumeType.pkg_ps4_sf_theme;
        package.EntitlementKey = isAc ? (settings.EntitlementKey ?? "00000000000000000000000000000000") : null;
        project.volume.volume_ts = settings.VolumeTimestampUtc.ToString("yyyy-MM-dd HH:mm:ss");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        void AddDirs(string path)
        {
            if (path.Length == 0 || !seen.Add(path)) return;
            Dir? d = null;
            foreach (string crumb in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
                d = project.AddDir(d, crumb);
        }

        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in files.OrderBy(f => f.TargetPath, StringComparer.Ordinal))
        {
            string target = f.TargetPath.Replace('\\', '/').TrimStart('/');
            if (!IsRebuildable(target, settings.Type) || !targets.Add(target)) continue;
            int slash = target.LastIndexOf('/');
            if (slash > 0) AddDirs(target[..slash]);
            project.files.Items.Add(new Gp4File { TargetPath = target, OrigPath = f.DiskPath.Replace('\\', '/') });
        }
        foreach (string d in directories.OrderBy(d => d, StringComparer.Ordinal))
        {
            string dir = d.Replace('\\', '/').Trim('/');
            if (!dir.StartsWith("_pkg_entries", StringComparison.OrdinalIgnoreCase)) AddDirs(dir);
        }
        // Every package needs sce_sys, even a licence-only one
        AddDirs("sce_sys");
        return project;
    }

    public static void Save(Gp4Project project, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var s = File.Create(path);
        Gp4Project.WriteTo(project, s);
    }

    /// <summary>Loads a project and normalises it the same way the engine does.</summary>
    public static Gp4Project Load(string path)
    {
        using var s = File.OpenRead(path);
        return Gp4Project.ReadFrom(s);
    }

    private static Gp4Project NewProject(VolumeType type)
    {
        if (type is VolumeType.pkg_ps4_app or VolumeType.pkg_ps4_ac_data or VolumeType.pkg_ps4_ac_nodata)
            return Gp4Project.Create(type);
        // The engine's factory only knows the three buildable types; other types are still worth
        // describing correctly for inspection and for use with other tools.
        bool ac = type is VolumeType.pkg_ps4_theme or VolumeType.pkg_ps4_sf_theme;
        var project = Gp4Project.Create(ac ? VolumeType.pkg_ps4_ac_data : VolumeType.pkg_ps4_app);
        project.volume.volume_type = type.ToString();
        return project;
    }

    /// <summary>Writes Project.gp4 for a package that has just been extracted.</summary>
    internal static string WriteForExtraction(Ps4Package pkg, Ps4FileSystem? fs, KeyResolution key, ExtractResult result)
    {
        var sfo = pkg.Pkg.ParamSfo?.ParamSfo;
        string category = PackageInspector.Str(sfo, "CATEGORY");
        var h = pkg.Header;
        PackageKind kind = category.StartsWith("gp", StringComparison.Ordinal) || h.content_type == ContentType.DP
            || ((uint)h.content_flags & 0x40000000) != 0 ? PackageKind.Patch
            : h.content_type == ContentType.AC ? PackageKind.Dlc
            : h.content_type == ContentType.AL ? PackageKind.DlcKey
            : PackageKind.Game;
        if (h.iro_tag != IROTag.None) kind = PackageKind.Theme;

        var settings = new Gp4Settings
        {
            Type = VolumeTypeFor(kind, pkg.HasImage),
            ContentId = h.content_id ?? "",
            Passcode = key.Passcode ?? Ps4Package.ZeroPasscode,
            EntitlementKey = EntitlementKey(pkg),
            CreationDate = CreationDate(PackageInspector.Str(sfo, "PUBTOOLINFO")),
            VolumeTimestampUtc = fs?.Timestamp ?? DateTime.UtcNow,
        };
        var project = Compose(settings, result.Files, result.Directories.Select(d => d.TargetPath));
        string path = Path.Combine(result.OutputDirectory, "Project.gp4");
        Save(project, path);
        return path;
    }

    private static string? CreationDate(string pubtool)
    {
        string d = PackageInspector.PubToolValue(pubtool, "c_date");
        if (d.Length != 8 || !d.All(char.IsAsciiDigit)) return null;
        string date = $"{d[..4]}-{d[4..6]}-{d[6..]}";
        string t = PackageInspector.PubToolValue(pubtool, "c_time");
        return t.Length == 6 && t.All(char.IsAsciiDigit) ? $"{date} {t[..2]}:{t[2..4]}:{t[4..]}" : date;
    }

    /// <summary>Recovers the entitlement key of an additional-content package from its (debug) licence.</summary>
    private static string? EntitlementKey(Ps4Package pkg)
    {
        if (pkg.Header.content_type is not (ContentType.AC or ContentType.AL)) return null;
        try
        {
            var lic = pkg.Pkg.LicenseDat;
            if (lic?.Secret == null) return null;
            lic.DecryptSecretWithDebugKey();
            try
            {
                if (lic.Secret.Length < 0x80) return null;
                return Convert.ToHexString(lic.Secret, 0x70, 16);
            }
            finally
            {
                lic.EncryptSecretWithDebugKey();
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Creates a project for a prepared folder (the equivalent of "gengp4"). The folder must contain
    /// sce_sys/param.sfo. Returns the path of the saved project.
    /// </summary>
    public static string CreateFromFolder(string folder, Gp4FromFolderOptions? options = null)
    {
        options ??= new Gp4FromFolderOptions();
        folder = Path.GetFullPath(folder);
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("Folder not found: " + folder);
        string sfoPath = Path.Combine(folder, "sce_sys", "param.sfo");
        if (!File.Exists(sfoPath))
            throw new FileNotFoundException("The folder has no sce_sys\\param.sfo, so it is not a package layout.", sfoPath);

        ParamSfo sfo;
        using (var s = File.OpenRead(sfoPath)) sfo = ParamSfo.FromStream(s);
        string category = PackageInspector.Str(sfo, "CATEGORY");
        string contentId = options.ContentId ?? PackageInspector.Str(sfo, "CONTENT_ID");

        string outputPath = Path.GetFullPath(options.OutputPath ?? Path.Combine(folder, "Project.gp4"));
        string projectDir = Path.GetDirectoryName(outputPath)!;

        var files = new List<ExtractedFile>();
        var dirs = new List<string>();
        bool anyOutsideSys = false;
        var enumOptions = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };
        foreach (string dir in Directory.EnumerateDirectories(folder, "*", enumOptions))
        {
            string rel = Path.GetRelativePath(folder, dir).Replace('\\', '/');
            if (!rel.StartsWith("_pkg_entries", StringComparison.OrdinalIgnoreCase)) dirs.Add(rel);
        }
        foreach (string file in Directory.EnumerateFiles(folder, "*", enumOptions))
        {
            string rel = Path.GetRelativePath(folder, file).Replace('\\', '/');
            if (string.Equals(Path.GetFullPath(file), outputPath, StringComparison.OrdinalIgnoreCase)) continue;
            if (!rel.StartsWith("sce_sys/", StringComparison.OrdinalIgnoreCase) && IsRebuildable(rel)) anyOutsideSys = true;
            files.Add(new ExtractedFile(rel, Path.GetRelativePath(projectDir, file).Replace('\\', '/')));
        }

        VolumeType type = options.Type ?? (
            category.StartsWith("gp", StringComparison.Ordinal) ? VolumeType.pkg_ps4_patch
            : category == "ac" ? (anyOutsideSys ? VolumeType.pkg_ps4_ac_data : VolumeType.pkg_ps4_ac_nodata)
            : VolumeType.pkg_ps4_app);

        var settings = new Gp4Settings
        {
            Type = type,
            ContentId = contentId,
            Passcode = options.Passcode ?? Ps4Package.ZeroPasscode,
            EntitlementKey = options.EntitlementKey,
            VolumeTimestampUtc = DateTime.UtcNow,
        };
        Save(Compose(settings, files, dirs), outputPath);
        return outputPath;
    }
}
