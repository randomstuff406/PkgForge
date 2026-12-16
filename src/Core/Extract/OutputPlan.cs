using PkgForge.Core.Model;
using PkgForge.Core.Util;

namespace PkgForge.Core.Extract;

/// <summary>Where the output of a batch operation goes.</summary>
public enum DestinationMode
{
    /// <summary>Beside each source package, in that package's own folder.</summary>
    NextToSource,
    /// <summary>Inside one folder chosen by the user.</summary>
    ChosenFolder,
}

/// <summary>How the output of several packages is arranged inside the destination.</summary>
public enum FolderLayout
{
    /// <summary>Every package gets its own subfolder, named from a template.</summary>
    SubfolderPerPackage,
    /// <summary>Everything is written directly into the destination; later packages overlay earlier ones.</summary>
    Shared,
}

/// <summary>What to do when a file to be written already exists.</summary>
public enum ExistingPolicy
{
    Overwrite,
    Skip,
    /// <summary>Keep the existing file and write the new one as "name (2).ext".</summary>
    KeepBoth,
}

/// <summary>User choices that decide the output folder of each package in a batch.</summary>
public sealed class OutputPlan
{
    public DestinationMode Destination { get; set; } = DestinationMode.NextToSource;
    /// <summary>Required when <see cref="Destination"/> is <see cref="DestinationMode.ChosenFolder"/>.</summary>
    public string? ChosenFolder { get; set; }
    public FolderLayout Layout { get; set; } = FolderLayout.SubfolderPerPackage;
    /// <summary>Name template for per-package subfolders, see <see cref="NameTemplate"/>.</summary>
    public string FolderTemplate { get; set; } = NameTemplate.DefaultFolder;
    /// <summary>
    /// When a per-package subfolder already exists and is not empty, write to "name (2)" instead of
    /// into the existing folder.
    /// </summary>
    public bool NewFolderIfExists { get; set; }
}

/// <summary>The resolved output folder for one package.</summary>
public sealed record PlannedOutput(PackageInfo Package, string OutputDirectory, string? Note);

public static class OutputPlanner
{
    /// <summary>
    /// Resolves the output folder for every package, in the order they should be processed.
    /// Folder names never collide inside one batch. For the shared layout packages are ordered
    /// game → update (ascending version) → DLC so that overlaying gives a correctly patched tree.
    /// </summary>
    public static List<PlannedOutput> Resolve(IEnumerable<PackageInfo> packages, OutputPlan plan)
    {
        var list = packages.ToList();
        if (plan.Destination == DestinationMode.ChosenFolder && string.IsNullOrWhiteSpace(plan.ChosenFolder))
            throw new ArgumentException("Choose a destination folder first.");

        string RootFor(PackageInfo p) => plan.Destination == DestinationMode.ChosenFolder
            ? Path.GetFullPath(plan.ChosenFolder!)
            : Path.GetDirectoryName(Path.GetFullPath(p.Path)) ?? Directory.GetCurrentDirectory();

        var result = new List<PlannedOutput>(list.Count);
        if (plan.Layout == FolderLayout.Shared)
        {
            var ordered = list
                .OrderBy(p => RootFor(p), StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.TitleId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => KindOrder(p.Kind))
                .ThenBy(p => p.AppVersion, StringComparer.Ordinal)
                .ThenBy(p => p.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var perRoot = ordered.GroupBy(RootFor, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            foreach (var p in ordered)
            {
                string root = RootFor(p);
                int sharing = perRoot[root];
                result.Add(new PlannedOutput(p, root, sharing > 1 ? $"Shared with {sharing - 1} other package{(sharing > 2 ? "s" : "")}; later ones overlay earlier ones" : null));
            }
            return result;
        }

        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in list)
        {
            string name = NameTemplate.Expand(plan.FolderTemplate, p);
            string wanted = Path.Combine(RootFor(p), name);
            // A folder may not have the same path as the package file it sits beside
            bool Taken(string candidate) =>
                taken.Contains(candidate)
                || File.Exists(candidate)
                || (plan.NewFolderIfExists && Directory.Exists(candidate) && Directory.EnumerateFileSystemEntries(candidate).Any());
            string dir = PathSafety.MakeUnique(wanted, Taken);
            taken.Add(dir);
            string? note = null;
            if (!string.Equals(dir, wanted, StringComparison.OrdinalIgnoreCase))
                note = "Renamed to avoid a clash";
            else if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any())
                note = "Folder exists; contents will be merged";
            result.Add(new PlannedOutput(p, dir, note));
        }
        return result;
    }

    private static int KindOrder(PackageKind k) => k switch
    {
        PackageKind.Game or PackageKind.App => 0,
        PackageKind.Patch => 1,
        PackageKind.Dlc => 2,
        PackageKind.DlcKey => 3,
        _ => 4,
    };
}
