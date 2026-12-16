using System.Security.Cryptography;
using LibOrbisPkg.PKG;
using PkgForge.Core.Model;
using PkgForge.Core.Ps4;
using PkgForge.Core.Util;

namespace PkgForge.Core;

public enum ValidationOutcome
{
    Ok,
    Failed,
    /// <summary>Signed with a key that is not public (normal for retail packages).</summary>
    NotVerifiable,
}

public sealed record ValidationItem(string Kind, string Name, string Description, long Location, ValidationOutcome Outcome, string? Detail = null);

public sealed class ValidationReport
{
    public string Path { get; init; } = "";
    public List<ValidationItem> Items { get; } = new();
    public string? Error { get; set; }
    public bool Cancelled { get; set; }
    public int FailedCount => Items.Count(i => i.Outcome == ValidationOutcome.Failed);
    public int UnverifiableCount => Items.Count(i => i.Outcome == ValidationOutcome.NotVerifiable);
    public bool Passed => Error == null && !Cancelled && Items.Count > 0 && FailedCount == 0;

    public string Summary =>
        Error != null ? Error
        : Cancelled ? "Cancelled"
        : FailedCount > 0 ? $"{FailedCount} of {Items.Count} checks failed"
        : UnverifiableCount > 0 ? $"All {Items.Count - UnverifiableCount} verifiable checks passed ({UnverifiableCount} cannot be checked without Sony's keys or the base game)"
        : $"All {Items.Count} checks passed";
}

/// <summary>Checks the digests and signatures inside a package.</summary>
public static class PackageValidator
{
    public static ValidationReport Validate(string path, IProgress<JobProgress>? progress = null, CancellationToken ct = default)
    {
        var report = new ValidationReport { Path = path };
        try
        {
            var format = PackageInspector.Identify(path);
            if (format == PackageFormat.Ps5)
            {
                ValidatePs5(path, report);
                return report;
            }
            if (format != PackageFormat.Ps4)
            {
                report.Error = "Not a PlayStation package.";
                return report;
            }

            using var pkg = Ps4Package.Open(path);
            if (pkg.IsTruncated)
            {
                long need = Math.Max((long)pkg.Header.package_size, (long)(pkg.Header.pfs_image_offset + pkg.Header.pfs_image_size));
                report.Items.Add(new ValidationItem("Limit", "File size", "The file must be as long as its header declares", 0x430,
                    ValidationOutcome.Failed, $"{Format.Size(pkg.FileLength)} on disk, {Format.Size(need)} declared"));
            }
            if (pkg.Pkg.Digests == null || pkg.Pkg.GeneralDigests == null)
            {
                report.Error = "The package has no digest tables to check.";
                return report;
            }

            using var stream = pkg.OpenStream();
            var validator = new PkgValidator(pkg.Pkg);
            var validations = validator.Validations(stream);
            long digestsOffset = pkg.Pkg.Digests.meta.DataOffset;
            // The five "general" digests have a known formula only for standalone fake-signed packages.
            // In retail packages, and in updates (whose values refer to the base game), a mismatch
            // means "cannot be checked here", not "damaged".
            bool fakeSigned = false;
            try
            {
                var sig = validations.FirstOrDefault(v => v.Type == PkgValidator.ValidationType.Signature && v.Location == 0x1000);
                fakeSigned = sig != null && sig.Validate() == PkgValidator.ValidationResult.Ok;
            }
            catch { /* treated as not fake-signed */ }
            bool standaloneFormula = fakeSigned && pkg.Pkg.GeneralDigests.type == 0x100;
            int n = 0;
            foreach (var v in validations)
            {
                if (ct.IsCancellationRequested) { report.Cancelled = true; break; }
                progress?.Report(new JobProgress("Checking", v.Name, n, validations.Count, n, validations.Count));
                n++;
                // Image-wide checks cannot succeed on a truncated file and would read past the end
                if (pkg.IsTruncated && v.Name is "PFS Image Digest" or "PFS Signed Digest" && (long)pkg.Header.pfs_image_offset + 0x10000 > pkg.FileLength)
                {
                    report.Items.Add(new ValidationItem(v.Type.ToString(), v.Name, v.Description, v.Location, ValidationOutcome.Failed, "The image is not fully present"));
                    continue;
                }
                ValidationOutcome outcome;
                string? detail = null;
                try
                {
                    outcome = v.Validate() switch
                    {
                        PkgValidator.ValidationResult.Ok => ValidationOutcome.Ok,
                        PkgValidator.ValidationResult.NoKey => ValidationOutcome.NotVerifiable,
                        _ => ValidationOutcome.Failed,
                    };
                    if (outcome == ValidationOutcome.Failed && v.Type == PkgValidator.ValidationType.Hash && v.Name.EndsWith(" digest", StringComparison.Ordinal))
                    {
                        // Encrypted entries are stored padded to 16 bytes; some packages hash the padded data
                        long index = (v.Location - digestsOffset) / 32;
                        if (index > 0 && index < pkg.Pkg.Metas.Metas.Count && pkg.Pkg.Metas.Metas[(int)index] is { Encrypted: true } meta)
                        {
                            byte[] padded = pkg.ReadEntryRaw(meta);
                            if (SHA256.HashData(padded).AsSpan().SequenceEqual(pkg.Pkg.Digests.FileData.AsSpan((int)index * 32, 32)))
                                outcome = ValidationOutcome.Ok;
                        }
                    }
                }
                catch (Exception e)
                {
                    outcome = ValidationOutcome.Failed;
                    detail = e.Message;
                }
                if (outcome == ValidationOutcome.Failed && !standaloneFormula && detail == null
                    && v.Name is "Content Digest" or "Game Digest" or "Header Digest" or "Major Param Digest" or "Param Digest" or "System Digest")
                {
                    outcome = ValidationOutcome.NotVerifiable;
                    detail = "Defined by rules only known for standalone fake-signed packages (in an update it refers to the base game)";
                }
                report.Items.Add(new ValidationItem(v.Type.ToString(), v.Name, v.Description, v.Location, outcome, detail));
            }
        }
        catch (Exception e)
        {
            report.Error = e.Message;
        }
        return report;
    }

    /// <summary>PS5 packages: structural checks only (signature, declared sizes, metadata container).</summary>
    private static void ValidatePs5(string path, ValidationReport report)
    {
        var info = PackageInspector.Inspect(path);
        if (info.Error != null) { report.Error = info.Error; return; }
        report.Items.Add(new ValidationItem("Structure", "Container signature", "The file starts with a PS5 package signature", 0, ValidationOutcome.Ok, info.PkgFlags));
        report.Items.Add(new ValidationItem("Limit", "File size", "The file must be as long as its header declares", 0x18,
            info.IsTruncated ? ValidationOutcome.Failed : ValidationOutcome.Ok,
            $"{Format.Size(info.FileSize)} on disk, {Format.Size(info.DeclaredSize)} declared"));
        report.Items.Add(new ValidationItem("Structure", "Metadata container", "The embedded CNT with param.json and artwork is readable", 0x58,
            info.Entries.Count > 0 ? ValidationOutcome.Ok : ValidationOutcome.Failed, $"{info.Entries.Count} entries"));
        report.Items.Add(new ValidationItem("Signature", "Content digests", "PS5 image digests and signatures", 0x30,
            ValidationOutcome.NotVerifiable, "Checking these needs keys that are not public"));
    }
}
