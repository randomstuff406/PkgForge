using System.Globalization;
using System.Text;
using System.Text.Json;
using LibOrbisPkg.PFS;
using PkgForge.Core.Model;
using PkgForge.Core.Ps4;
using PkgForge.Core.Util;

namespace PkgForge.Core;

/// <summary>Finds and inspects many packages at once.</summary>
public static class PackageScanner
{
    /// <summary>The package extensions the scanner recognises (PS4/PS5 packages and the PS5 container images).</summary>
    public static readonly string[] PackageExtensions =
    [
        "*.pkg", "*.exfat", "*.ffpkg", "*.ffpfsc",
    ];

    /// <summary>Expands files and folders into the list of package files they contain.</summary>
    public static List<string> Expand(IEnumerable<string> paths, bool recursive)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (string raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string p;
            try { p = Path.GetFullPath(raw.Trim().Trim('"')); } catch { continue; }
            if (Directory.Exists(p))
            {
                var opt = new EnumerationOptions { RecurseSubdirectories = recursive, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
                try
                {
                    foreach (string ext in PackageExtensions)
                        foreach (string f in Directory.EnumerateFiles(p, ext, opt).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                            if (seen.Add(f)) list.Add(f);
                }
                catch { /* unreadable folder */ }
            }
            else if (File.Exists(p) && seen.Add(p))
            {
                list.Add(p);
            }
        }
        return list;
    }

    /// <summary>Inspects files in parallel, keeping the input order.</summary>
    public static List<PackageInfo> InspectAll(IReadOnlyList<string> files, string? passcode = null,
        IProgress<JobProgress>? progress = null, CancellationToken ct = default)
    {
        var results = new PackageInfo[files.Count];
        int done = 0;
        Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 6), CancellationToken = ct }, i =>
        {
            results[i] = PackageInspector.Inspect(files[i], passcode);
            int d = Interlocked.Increment(ref done);
            progress?.Report(new JobProgress("Reading", Path.GetFileName(files[i]), d, files.Count, d, files.Count));
        });
        return results.ToList();
    }
}

/// <summary>One file or folder inside a package.</summary>
public sealed class PackageNode
{
    public string Name { get; init; } = "";
    /// <summary>'/'-separated path inside the package, without a leading slash.</summary>
    public string Path { get; init; } = "";
    public bool IsDirectory { get; init; }
    public long Size { get; set; }
    public List<PackageNode> Children { get; } = new();
    public int FileCount { get; set; }
}

/// <summary>Lists the files inside a package without extracting them.</summary>
public static class PackageBrowser
{
    /// <summary>Returns the root of the package's file tree. Throws when the contents cannot be read.</summary>
    public static PackageNode List(string path, string? passcode = null, byte[]? ekpfs = null)
    {
        var format = PackageInspector.Identify(path);
        if (format == PackageFormat.Ps5) return ListPs5(path, passcode);
        if (format != PackageFormat.Ps4)
            throw new PackageFormatException("This file is not a package that can be browsed.");
        using var pkg = Ps4Package.Open(path);
        var key = pkg.ResolveKey(passcode, ekpfs);
        if (!pkg.HasImage) throw new PackageFormatException("This package has no file system image.");
        if (!key.HasKey) throw new PackageFormatException("The game files are retail-encrypted and no valid passcode or EKPFS key was supplied.");
        using var fs = pkg.OpenFileSystem(key.Ekpfs!);
        var root = new PackageNode { Name = "", Path = "", IsDirectory = true };
        Fill(root, fs.Root);
        return root;
    }

    private static PackageNode ListPs5(string path, string? passcode)
    {
        if (!Ps5.Ps5FakePackage.IsCandidate(path))
            throw new PackageFormatException(PackageInspector.Inspect(path).LockReason ?? "This PS5 package cannot be browsed.");
        using var pkg = Ps5.Ps5FakePackage.TryOpen(path, passcode, out string? error)
            ?? throw new PackageFormatException("The file system could not be opened: " + error);
        var root = new PackageNode { Name = "", Path = "", IsDirectory = true };
        var dirs = new Dictionary<string, PackageNode>(StringComparer.Ordinal) { [""] = root };
        PackageNode Dir(string p)
        {
            if (dirs.TryGetValue(p, out var d)) return d;
            int slash = p.LastIndexOf('/');
            var parent = Dir(slash < 0 ? "" : p[..slash]);
            d = new PackageNode { Name = p[(slash + 1)..], Path = p, IsDirectory = true };
            parent.Children.Add(d);
            dirs[p] = d;
            return d;
        }
        foreach (var e in pkg.Entries)
        {
            if (e.IsDirectory) { Dir(e.Path); continue; }
            int slash = e.Path.LastIndexOf('/');
            Dir(slash < 0 ? "" : e.Path[..slash]).Children.Add(new PackageNode { Name = e.Path[(slash + 1)..], Path = e.Path, Size = e.Size, FileCount = 1 });
        }
        Total(root);
        return root;

        static void Total(PackageNode n)
        {
            if (!n.IsDirectory) return;
            n.Size = 0; n.FileCount = 0;
            foreach (var c in n.Children) { Total(c); n.Size += c.Size; n.FileCount += c.FileCount; }
            n.Children.Sort((a, b) => a.IsDirectory != b.IsDirectory ? (a.IsDirectory ? -1 : 1) : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static void Fill(PackageNode node, PfsReader.Dir dir)
    {
        foreach (var child in dir.children.OrderBy(c => c is PfsReader.Dir ? 0 : 1).ThenBy(c => c.name, StringComparer.OrdinalIgnoreCase))
        {
            string p = node.Path.Length == 0 ? child.name : node.Path + "/" + child.name;
            if (child is PfsReader.Dir d)
            {
                var sub = new PackageNode { Name = child.name, Path = p, IsDirectory = true };
                Fill(sub, d);
                node.Children.Add(sub);
                node.Size += sub.Size;
                node.FileCount += sub.FileCount;
            }
            else if (child is PfsReader.File f)
            {
                node.Children.Add(new PackageNode { Name = child.name, Path = p, Size = f.size, FileCount = 1 });
                node.Size += f.size;
                node.FileCount++;
            }
        }
    }

    public static IEnumerable<PackageNode> Flatten(PackageNode root)
    {
        foreach (var c in root.Children)
        {
            yield return c;
            if (c.IsDirectory)
                foreach (var x in Flatten(c)) yield return x;
        }
    }
}

/// <summary>Exports package lists.</summary>
public static class PackageExport
{
    private static readonly (string Header, Func<PackageInfo, string> Get)[] Columns =
    {
        ("File", p => p.FileName),
        ("Title", p => p.Title),
        ("TitleId", p => p.TitleId),
        ("ContentId", p => p.ContentId),
        ("Platform", p => p.PlatformName),
        ("Type", p => p.KindName),
        ("Category", p => p.Category),
        ("Region", p => p.Region),
        ("AppVersion", p => p.AppVersion),
        ("Version", p => p.Version),
        ("Firmware", p => p.SystemVersion),
        ("Signing", p => p.Signing),
        ("Extractable", p => p.CanExtractFiles ? "yes" : "no"),
        ("SizeBytes", p => p.FileSize.ToString(CultureInfo.InvariantCulture)),
        ("Size", p => Format.Size(p.FileSize)),
        ("Created", p => p.CreationDate),
        ("Path", p => p.Path),
        ("Problem", p => p.Error ?? string.Join(" | ", p.Warnings)),
    };

    public static string ToCsv(IEnumerable<PackageInfo> packages)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", Columns.Select(c => c.Header)));
        foreach (var p in packages)
            sb.AppendLine(string.Join(",", Columns.Select(c => Csv(c.Get(p)))));
        return sb.ToString();
    }

    private static string Csv(string v)
    {
        // Neutralise spreadsheet formulas as well as quoting
        if (v.Length > 0 && v[0] is '=' or '+' or '-' or '@') v = "'" + v;
        return v.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    public static string ToJson(IEnumerable<PackageInfo> packages, bool includeDetails = false)
    {
        var items = packages.Select(p => new Dictionary<string, object?>
        {
            ["file"] = p.FileName,
            ["path"] = p.Path,
            ["sizeBytes"] = p.FileSize,
            ["platform"] = p.PlatformName,
            ["title"] = p.Title,
            ["titleId"] = p.TitleId,
            ["contentId"] = p.ContentId,
            ["type"] = p.KindName,
            ["category"] = p.Category,
            ["region"] = p.Region,
            ["appVersion"] = p.AppVersion,
            ["version"] = p.Version,
            ["firmware"] = p.SystemVersion,
            ["sdk"] = p.SdkVersion,
            ["created"] = p.CreationDate,
            ["signing"] = p.Signing,
            ["extractable"] = p.CanExtractFiles,
            ["keyState"] = p.KeyState.ToString(),
            ["truncated"] = p.IsTruncated,
            ["error"] = p.Error,
            ["warnings"] = p.Warnings,
            ["params"] = includeDetails ? p.Sfo.ToDictionary(f => f.Name, f => f.Value) : null,
            ["entries"] = includeDetails ? p.Entries.Select(e => new { e.Index, id = $"0x{e.Id:X4}", name = e.DisplayName, e.Offset, e.Size, e.Encrypted }).ToList() : null,
        });
        return JsonSerializer.Serialize(items, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }
}

/// <summary>One planned rename.</summary>
public sealed record RenamePlan(PackageInfo Package, string NewPath, bool Unchanged, string? Problem);

/// <summary>Renames package files from a naming template.</summary>
public static class PackageRenamer
{
    public static List<RenamePlan> Plan(IEnumerable<PackageInfo> packages, string template)
    {
        var plans = new List<RenamePlan>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = packages.ToList();
        var sources = new HashSet<string>(list.Select(p => Path.GetFullPath(p.Path)), StringComparer.OrdinalIgnoreCase);
        foreach (var p in list)
        {
            string current = Path.GetFullPath(p.Path);
            if (p.Error != null)
            {
                plans.Add(new RenamePlan(p, current, true, "Unreadable package; left as is"));
                continue;
            }
            string name = NameTemplate.Expand(template, p) + ".pkg";
            string wanted = Path.Combine(Path.GetDirectoryName(current) ?? "", name);
            if (string.Equals(wanted, current, StringComparison.Ordinal))
            {
                taken.Add(current);
                plans.Add(new RenamePlan(p, current, true, null));
                continue;
            }
            // A target is taken if another plan uses it or an unrelated file already sits there
            bool Taken(string c) => taken.Contains(c)
                || (File.Exists(c) && !string.Equals(c, current, StringComparison.OrdinalIgnoreCase) && !sources.Contains(c))
                || (sources.Contains(c) && !string.Equals(c, current, StringComparison.OrdinalIgnoreCase));
            string target = PathSafety.MakeUnique(wanted, Taken);
            taken.Add(target);
            plans.Add(new RenamePlan(p, target, false, target != wanted ? "Numbered to avoid a clash" : null));
        }
        return plans;
    }

    /// <summary>Applies a plan. Returns (renamed, errors).</summary>
    public static (int Renamed, List<string> Errors) Apply(IEnumerable<RenamePlan> plans)
    {
        int renamed = 0;
        var errors = new List<string>();
        foreach (var plan in plans)
        {
            if (plan.Unchanged) continue;
            try
            {
                File.Move(plan.Package.Path, plan.NewPath, overwrite: false);
                renamed++;
            }
            catch (Exception e)
            {
                errors.Add($"{plan.Package.FileName}: {e.Message}");
            }
        }
        return (renamed, errors);
    }
}

/// <summary>Joins the numbered parts of a split download ("name_0.pkg", "name_1.pkg"…) into one file.</summary>
public static class PartJoiner
{
    /// <summary>
    /// For "name_3.pkg" returns all existing "name_N.pkg" parts in order (the _sc metadata part of a
    /// PS5 set is not included). Returns an empty list when the file is not part of a numbered set.
    /// </summary>
    public static List<string> FindParts(string anyPart)
    {
        string full = Path.GetFullPath(anyPart);
        string dir = Path.GetDirectoryName(full) ?? "";
        string stem = Path.GetFileNameWithoutExtension(full);
        int us = stem.LastIndexOf('_');
        if (us <= 0 || us == stem.Length - 1 || !stem[(us + 1)..].All(char.IsAsciiDigit)) return new List<string>();
        string prefix = stem[..us];
        var parts = new List<string>();
        for (int i = 0; ; i++)
        {
            string p = Path.Combine(dir, $"{prefix}_{i}.pkg");
            if (!File.Exists(p)) break;
            parts.Add(p);
        }
        return parts.Count >= 2 ? parts : new List<string>();
    }

    public static string DefaultOutput(IReadOnlyList<string> parts)
    {
        string stem = Path.GetFileNameWithoutExtension(parts[0]);
        return Path.Combine(Path.GetDirectoryName(parts[0]) ?? "", stem[..stem.LastIndexOf('_')] + ".pkg");
    }

    /// <summary>Concatenates the parts. The result is checked against the size declared in its header.</summary>
    public static (bool Ok, string Message) Join(IReadOnlyList<string> parts, string output,
        IProgress<JobProgress>? progress = null, CancellationToken ct = default)
    {
        if (parts.Count < 2) return (false, "At least two parts are needed.");
        if (parts.Any(p => string.Equals(Path.GetFullPath(p), Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase)))
            return (false, "The output file cannot be one of the parts.");
        long total = parts.Sum(p => new FileInfo(p).Length);
        string temp = output + ".partial";
        try
        {
            if (Extract.Extractor.FreeSpace(output) is long free && free < total)
                return (false, $"Not enough free space: {Format.Size(total)} needed, {Format.Size(free)} available.");
            long done = 0;
            var buffer = new byte[4 << 20];
            using (var o = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1))
            {
                o.SetLength(total);
                for (int i = 0; i < parts.Count; i++)
                {
                    using var s = new FileStream(parts[i], FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
                    int n;
                    while ((n = s.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        o.Write(buffer, 0, n);
                        done += n;
                        progress?.Report(new JobProgress("Joining", Path.GetFileName(parts[i]), done, total, i, parts.Count));
                    }
                }
            }
            File.Move(temp, output, overwrite: true);
            var info = PackageInspector.Inspect(output);
            if (info.Error != null) return (true, $"Joined {parts.Count} parts ({Format.Size(total)}), but the result does not read as a package: {info.Error}");
            if (info.IsTruncated) return (true, $"Joined {parts.Count} parts ({Format.Size(total)}), but the result is still smaller than its header declares ({Format.Size(info.DeclaredSize)}); a part is missing.");
            return (true, $"Joined {parts.Count} parts into {Path.GetFileName(output)} ({Format.Size(total)}).");
        }
        catch (OperationCanceledException)
        {
            try { File.Delete(temp); } catch { }
            return (false, "Cancelled.");
        }
        catch (Exception e)
        {
            try { File.Delete(temp); } catch { }
            return (false, e.Message);
        }
    }
}
