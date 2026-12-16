using System.Diagnostics;
using System.Globalization;
using LibOrbisPkg.GP4;
using LibOrbisPkg.PFS;
using LibOrbisPkg.PKG;
using LibOrbisPkg.SFO;
using LibOrbisPkg.Util;
using PkgForge.Core.Extract;
using PkgForge.Core.Keys;
using PkgForge.Core.Util;

namespace PkgForge.Core.Build;

public sealed class BuildResult
{
    public string? OutputPath { get; set; }
    public long Size { get; set; }
    public string ContentId { get; set; } = "";
    public List<string> Warnings { get; } = new();
    public string? Error { get; set; }
    public TimeSpan Elapsed { get; set; }
    public bool Succeeded => Error == null && OutputPath != null;
}

/// <summary>Builds fake-signed PS4 packages from GP4 projects.</summary>
public static class PackageBuilder
{
    /// <summary>
    /// The flat path table of the engine holds at most 12 blocks of 8-byte records, i.e. 98,304 files
    /// and folders per image. Larger trees would be written incorrectly, so they are refused.
    /// </summary>
    public const int MaxNodes = 98_304;

    /// <summary>Checks a project and returns (fatal errors, warnings) without building.</summary>
    public static (List<string> Errors, List<string> Warnings) Validate(Gp4Project project, string projectDir)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        VolumeType type;
        try { type = project.volume.Type; }
        catch (Exception e) { errors.Add(e.Message); return (errors, warnings); }

        if (type is VolumeType.pkg_ps4_patch or VolumeType.pkg_ps4_remaster)
        {
            errors.Add("This is an update (patch) project. A standalone update package must be tied to its base game in a way no open-source engine can produce yet, and one built without that fails to install. Use \"Merge update into base\" to make a single, already-updated game package instead.");
            return (errors, warnings);
        }
        if (type is not (VolumeType.pkg_ps4_app or VolumeType.pkg_ps4_ac_data or VolumeType.pkg_ps4_ac_nodata))
        {
            errors.Add($"Projects of type {type} cannot be built. Supported: pkg_ps4_app, pkg_ps4_ac_data, pkg_ps4_ac_nodata.");
            return (errors, warnings);
        }

        List<ValidateResult> results;
        try { results = Gp4Validator.ValidateProject(project, projectDir); }
        catch (Exception e) { errors.Add("The project could not be checked: " + e.Message); return (errors, warnings); }
        foreach (var r in results)
            (r.Type == ValidateResult.ResultType.Fatal ? errors : warnings).Add(r.Message);

        int nodes = project.files.Items.Count + CountDirs(project.RootDir);
        if (nodes > MaxNodes)
            errors.Add($"The project has {nodes:N0} files and folders; the package engine supports at most {MaxNodes:N0}.");

        foreach (var f in project.files.Items)
        {
            if (f.TargetPath.Contains('\\') || f.TargetPath.StartsWith('/') || f.TargetPath.Split('/').Any(c => c is "" or "." or ".."))
            {
                errors.Add($"Invalid target path in project: \"{f.TargetPath}\".");
                break;
            }
        }
        if (type == VolumeType.pkg_ps4_ac_nodata && project.files.Items.Any(f => !f.TargetPath.StartsWith("sce_sys/", StringComparison.Ordinal)))
            warnings.Add("This is a licence-only DLC project (ac_nodata); files outside sce_sys will not be stored.");
        return (errors, warnings);
    }

    private static int CountDirs(List<Dir>? dirs) => dirs == null ? 0 : dirs.Sum(d => 1 + CountDirs(d.Children));

    /// <summary>
    /// Builds the project at <paramref name="gp4Path"/>. <paramref name="output"/> may be a .pkg file
    /// path or a folder, in which case the standard "{ContentId}-A0100-V0100.pkg" name is used.
    /// The package is written under a temporary name and only renamed once it is complete and re-reads correctly.
    /// </summary>
    public static BuildResult Build(string gp4Path, string output, Action<string>? log = null,
        IProgress<JobProgress>? progress = null, CancellationToken ct = default, SigningMode signing = SigningMode.Fake)
    {
        var sw = Stopwatch.StartNew();
        var result = new BuildResult();
        string? temp = null;
        try
        {
            gp4Path = Path.GetFullPath(gp4Path);
            string projectDir = Path.GetDirectoryName(gp4Path)!;
            progress?.Report(JobProgress.Message("Checking project"));
            Gp4Project project = Gp4Writer.Load(gp4Path);
            result.ContentId = project.volume.Package.ContentId ?? "";

            var (errors, warnings) = Validate(project, projectDir);
            result.Warnings.AddRange(warnings);
            foreach (var w in warnings) log?.Invoke("Warning: " + w);
            if (errors.Count > 0)
            {
                result.Error = string.Join(" ", errors);
                return result;
            }
            ct.ThrowIfCancellationRequested();

            string finalPath = ResolveOutputPath(output, project, projectDir);
            Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);

            long payload = 0;
            foreach (var f in project.files.Items)
                payload += new FileInfo(Path.Combine(projectDir, f.OrigPath)).Length;
            long estimate = payload + payload / 50 + (8L << 20);
            if (Extractor.FreeSpace(finalPath) is long free && free < estimate)
            {
                result.Error = $"Not enough free space in {Path.GetPathRoot(finalPath)}: about {Format.Size(estimate)} needed, {Format.Size(free)} available.";
                return result;
            }

            var props = new PkgProperties
            {
                ContentId = project.volume.Package.ContentId,
                VolumeType = project.volume.Type,
                Passcode = project.volume.Package.Passcode,
                TimeStamp = ParseUtc(project.volume.volume_ts) ?? DateTime.UtcNow,
                EntitlementKey = project.volume.Package.EntitlementKey,
                RootDir = PfsProperties.BuildFSTree(project, projectDir),
            };
            string cdate = project.volume.Package.CreationDate ?? "";
            if (cdate == "actual_datetime") props.UseCreationTime = true;
            else if (cdate.Length > 0 && ParseUtc(cdate) is DateTime created)
            {
                props.CreationDate = created;
                props.UseCreationTime = cdate.Trim().Contains(' ');
            }

            temp = finalPath + ".partial";
            if (File.Exists(temp)) File.Delete(temp);
            progress?.Report(JobProgress.Message("Building package"));
            log?.Invoke($"Building {Path.GetFileName(finalPath)} ({project.files.Items.Count:N0} files, {Format.Size(payload)})");
            // The engine cannot be interrupted once it starts writing; cancellation is honoured before and after.
            var builder = new PkgBuilder(props);
            if (signing == SigningMode.Retail)
                builder.SignKeyset = KeyRing.RetailKeyset ?? RSAKeyset.FakeKeyset;
            builder.Write(temp, line =>
            {
                log?.Invoke(line.Trim());
                progress?.Report(JobProgress.Message(line.Trim()));
            });
            ct.ThrowIfCancellationRequested();

            progress?.Report(JobProgress.Message("Verifying result"));
            var check = PackageInspector.Inspect(temp);
            if (check.Error != null)
                throw new InvalidDataException("The built package does not read back correctly: " + check.Error);
            if (check.ContentId != props.ContentId)
                throw new InvalidDataException("The built package has an unexpected content ID.");

            File.Move(temp, finalPath, overwrite: true);
            temp = null;
            result.OutputPath = finalPath;
            result.Size = new FileInfo(finalPath).Length;
            log?.Invoke($"Done: {finalPath} ({Format.Size(result.Size)})");
        }
        catch (OperationCanceledException)
        {
            result.Error = "Cancelled.";
        }
        catch (Exception e)
        {
            result.Error = e is AggregateException ae ? ae.Flatten().InnerExceptions[0].Message : e.Message;
        }
        finally
        {
            if (temp != null)
            {
                try { File.Delete(temp); } catch { /* best effort */ }
            }
            result.Elapsed = sw.Elapsed;
        }
        return result;
    }

    /// <summary>Standard output file name: "{ContentId}-A{APP_VER}-V{VERSION}.pkg".</summary>
    public static string StandardFileName(string contentId, string? appVer, string? version)
    {
        static string Digits(string? v, string fallback)
        {
            string d = new((v ?? "").Where(char.IsAsciiDigit).ToArray());
            return d.Length == 4 ? d : fallback;
        }
        return $"{contentId}-A{Digits(appVer, "0000")}-V{Digits(version, "0100")}.pkg";
    }

    private static string ResolveOutputPath(string output, Gp4Project project, string projectDir)
    {
        output = Path.GetFullPath(output);
        bool isFile = output.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) && !Directory.Exists(output);
        if (isFile) return output;

        string? appVer = null, version = null;
        var sfoFile = project.files.Items.FirstOrDefault(f => f.TargetPath == "sce_sys/param.sfo");
        if (sfoFile != null)
        {
            try
            {
                using var s = File.OpenRead(Path.Combine(projectDir, sfoFile.OrigPath));
                var sfo = ParamSfo.FromStream(s);
                appVer = PackageInspector.Str(sfo, "APP_VER");
                version = PackageInspector.Str(sfo, "VERSION");
            }
            catch { /* fall back to defaults */ }
        }
        return Path.Combine(output, StandardFileName(project.volume.Package.ContentId, appVer, version));
    }

    /// <summary>Parses "yyyy-MM-dd[ HH:mm:ss]" as UTC regardless of the machine's time zone and culture.</summary>
    internal static DateTime? ParseUtc(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return DateTime.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt) ? dt : null;
    }
}
