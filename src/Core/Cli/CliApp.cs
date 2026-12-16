using System.Globalization;
using System.Text;
using LibOrbisPkg.GP4;
using PkgForge.Core.Build;
using PkgForge.Core.Extract;
using PkgForge.Core.Keys;
using PkgForge.Core.Model;
using PkgForge.Core.Online;
using PkgForge.Core.Util;
using PackageInfo = PkgForge.Core.Model.PackageInfo;

namespace PkgForge.Core.Cli;

/// <summary>The command-line interface. Lives in the core so it can be hosted by any executable and tested.</summary>
public sealed class CliApp
{
    public const int Ok = 0, Failed = 1, Usage = 2;

    private readonly TextWriter _out;
    private readonly TextWriter _err;
    private readonly bool _interactive;
    private readonly string _exe;

    public static readonly string[] Commands =
    {
        "info", "entries", "list", "extract", "build", "gp4", "rebuild", "merge", "update", "validate", "rename",
        "export", "sfo", "join", "lookup", "updates", "download", "help", "version",
    };

    public CliApp(TextWriter output, TextWriter error, bool interactive, string exeName = "PkgForge")
    {
        _out = output; _err = error; _interactive = interactive; _exe = exeName;
    }

    public static bool IsCommand(string arg) =>
        Commands.Contains(arg, StringComparer.OrdinalIgnoreCase) || arg is "--help" or "-h" or "/?" or "--version";

    public int Run(string[] args, CancellationToken ct = default)
    {
        if (args.Length == 0) { PrintHelp(null); return Usage; }
        string cmd = args[0].ToLowerInvariant();
        Args a;
        // "--json" is a switch everywhere except in "export", where it names the output file
        try { a = Args.Parse(args.Skip(1).ToArray(), cmd == "export" ? new[] { "json" } : Array.Empty<string>()); }
        catch (ArgumentException e) { _err.WriteLine("Error: " + e.Message); return Usage; }
        try
        {
            int code = cmd switch
            {
                "help" or "--help" or "-h" or "/?" => Help(a),
                "version" or "--version" => Version(),
                "info" => Info(a),
                "entries" => Entries(a),
                "list" => List(a),
                "extract" => Extract(a, ct),
                "build" => Build(a, ct),
                "gp4" => Gp4(a),
                "rebuild" => Rebuild(a, ct),
                "merge" => Merge(a, ct),
                "update" => Update(a, ct),
                "validate" => Validate(a, ct),
                "rename" => Rename(a),
                "export" => Export(a),
                "sfo" => Sfo(a),
                "join" => Join(a, ct),
                "lookup" => Lookup(a, ct),
                "updates" => Updates(a, ct),
                "download" => Download(a, ct),
                _ => Unknown(cmd),
            };
            if (a.Unused().ToList() is { Count: > 0 } unused && code == Ok)
                _err.WriteLine("Note: ignored option(s): " + string.Join(", ", unused.Select(u => "--" + u)));
            return code;
        }
        catch (UsageException e)
        {
            _err.WriteLine("Error: " + e.Message);
            _err.WriteLine($"Try: {_exe} help {cmd}");
            return Usage;
        }
        catch (OperationCanceledException)
        {
            _err.WriteLine("Cancelled.");
            return Failed;
        }
        catch (Exception e)
        {
            _err.WriteLine("Error: " + e.Message);
            return Failed;
        }
    }

    private sealed class UsageException : Exception { public UsageException(string m) : base(m) { } }

    // ------------------------------------------------------------------ argument parsing

    private sealed class Args
    {
        public readonly List<string> Positional = new();
        private readonly Dictionary<string, List<string>> _options = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _used = new(StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> Flags = new(StringComparer.OrdinalIgnoreCase)
        {
            "json", "details", "recursive", "r", "new-folder", "no-files", "no-sys", "gp4", "raw-entries", "dry-run",
            "keep-work", "verbose", "v", "shared", "quiet", "q", "no-verify", "all-regions",
        };

        public static Args Parse(string[] args, string[] takesValue)
        {
            var a = new Args();
            for (int i = 0; i < args.Length; i++)
            {
                string s = args[i];
                if (s.StartsWith("--", StringComparison.Ordinal) && s.Length > 2)
                {
                    string name = s[2..];
                    string? value = null;
                    int eq = name.IndexOf('=');
                    if (eq > 0) { value = name[(eq + 1)..]; name = name[..eq]; }
                    if (!a._options.TryGetValue(name, out var list)) a._options[name] = list = new List<string>();
                    if (Flags.Contains(name) && !takesValue.Contains(name, StringComparer.OrdinalIgnoreCase)) { list.Add(value ?? "true"); continue; }
                    if (value == null)
                    {
                        if (i + 1 >= args.Length) throw new ArgumentException($"Option --{name} needs a value.");
                        value = args[++i];
                    }
                    list.Add(value);
                }
                else if (s is "-r") a._options["recursive"] = new List<string> { "true" };
                else if (s is "-v") a._options["verbose"] = new List<string> { "true" };
                else if (s is "-q") a._options["quiet"] = new List<string> { "true" };
                else if (s is "-o")
                {
                    if (i + 1 >= args.Length) throw new ArgumentException("Option -o needs a value.");
                    a._options["out"] = new List<string> { args[++i] };
                }
                else a.Positional.Add(s);
            }
            return a;
        }

        public bool Flag(string name) { _used.Add(name); return _options.ContainsKey(name); }
        public string? Get(string name) { _used.Add(name); return _options.TryGetValue(name, out var l) ? l[^1] : null; }
        public List<string> All(string name) { _used.Add(name); return _options.TryGetValue(name, out var l) ? l : new List<string>(); }
        public IEnumerable<string> Unused() => _options.Keys.Where(k => !_used.Contains(k));
    }

    private List<PackageInfo> Load(Args a, bool needOne = true)
    {
        bool recursive = a.Flag("recursive");
        string? passcode = Passcode(a, "passcode");
        byte[]? ekpfs = Ekpfs(a);
        var files = PackageScanner.Expand(a.Positional, recursive);
        if (files.Count == 0 && needOne)
            throw new UsageException(a.Positional.Count == 0 ? "No package given." : "No .pkg files found at: " + string.Join(", ", a.Positional));
        return files.Select(f => PackageInspector.Inspect(f, passcode, ekpfs)).ToList();
    }

    private static string? Passcode(Args a, string name)
    {
        string? p = a.Get(name);
        if (p != null && p.Length != 32) throw new UsageException($"--{name} must be exactly 32 characters.");
        return p;
    }

    private static byte[]? Ekpfs(Args a)
    {
        string? hex = a.Get("ekpfs");
        if (hex == null) return null;
        var bytes = Format.ParseHex(hex);
        if (bytes is not { Length: 32 }) throw new UsageException("--ekpfs must be 64 hexadecimal characters.");
        return bytes;
    }

    private static SigningMode ParseSigningMode(Args a)
    {
        string? s = a.Get("signing");
        if (s == null) return SigningMode.Fake;
        return s.ToLowerInvariant() switch
        {
            "fake" => SigningMode.Fake,
            "retail" => SigningMode.Retail,
            _ => throw new UsageException("--signing must be \"fake\" or \"retail\"."),
        };
    }

    private IProgress<JobProgress> ConsoleProgress(string label)
    {
        int lastPercent = -1;
        string lastStage = "";
        var gate = new object();
        return new InlineProgress(p =>
        {
            lock (gate)
            {
                if (p.Total <= 0)
                {
                    if (p.Stage != lastStage) { lastStage = p.Stage; EndLine(); _err.WriteLine($"  {p.Stage}"); }
                    return;
                }
                int percent = (int)(p.Fraction * 100);
                if (_interactive)
                {
                    if (percent == lastPercent) return;
                    lastPercent = percent;
                    _err.Write($"\r  {label}: {percent,3}%  {Format.Size(p.Done)} / {Format.Size(p.Total)}   ");
                    _lineOpen = true;
                }
                else if (percent / 10 != lastPercent / 10 || lastPercent < 0)
                {
                    lastPercent = percent;
                    _err.WriteLine($"  {label}: {percent}%");
                }
            }
        });
    }

    private bool _lineOpen;
    private void EndLine()
    {
        if (_lineOpen) { _err.WriteLine(); _lineOpen = false; }
    }

    private sealed class InlineProgress : IProgress<JobProgress>
    {
        private readonly Action<JobProgress> _a;
        public InlineProgress(Action<JobProgress> a) => _a = a;
        public void Report(JobProgress value) => _a(value);
    }

    // ------------------------------------------------------------------ commands

    private int Unknown(string cmd)
    {
        _err.WriteLine($"Unknown command \"{cmd}\".");
        PrintHelp(null);
        return Usage;
    }

    private int Version()
    {
        _out.WriteLine("PkgForge " + (typeof(CliApp).Assembly.GetName().Version?.ToString(3) ?? "1.0.0"));
        _out.WriteLine("PS4 package engine: LibOrbisPkg (LGPL-3.0)");
        _out.WriteLine("PS5 package engine: ProsperoPkgTool (MIT)");
        return Ok;
    }

    private int Help(Args a)
    {
        PrintHelp(a.Positional.FirstOrDefault());
        return Ok;
    }

    private int Info(Args a)
    {
        bool json = a.Flag("json"), details = a.Flag("details");
        var infos = Load(a);
        if (json) { _out.WriteLine(PackageExport.ToJson(infos, details)); return infos.All(i => i.Error == null) ? Ok : Failed; }
        bool first = true;
        foreach (var p in infos)
        {
            if (!first) _out.WriteLine();
            first = false;
            _out.WriteLine(p.FileName);
            if (p.Error != null) { _out.WriteLine("  Error:        " + p.Error); continue; }
            Row("Title", p.Title);
            Row("Title ID", p.TitleId);
            Row("Content ID", p.ContentId);
            Row("Platform", p.PlatformName);
            Row("Type", p.KindName + (p.CategoryName.Length == 0 ? "" : p.Category.Length > 0 ? $" ({p.Category}: {p.CategoryName})" : $" ({p.CategoryName})"));
            Row("Region", p.Region);
            Row("Version", p.AppVersion.Length > 0 ? $"{p.AppVersion} (master {p.Version})" : p.Version);
            Row("Firmware", p.SystemVersion);
            Row("SDK", p.SdkVersion);
            Row("Created", p.CreationDate);
            Row("Size", $"{Format.Size(p.FileSize)} ({p.FileSize:N0} bytes)");
            Row("Signing", p.Signing);
            Row("Contents", p.CanExtractFiles ? $"extractable ({KeyText(p)})" : "not extractable");
            if (!p.CanExtractFiles && p.LockReason != null) Row("", p.LockReason);
            foreach (var w in p.Warnings) Row("Warning", w);
            if (details)
            {
                Row("Content type", p.ContentType);
                Row("Content flags", p.ContentFlags);
                Row("DRM type", p.DrmType);
                Row("Header digest", p.HeaderDigest);
                Row("Image", p.ImageSize > 0 ? $"offset 0x{p.ImageOffset:X}, {Format.Size(p.ImageSize)}" : "");
                _out.WriteLine("  Parameters:");
                foreach (var f in p.Sfo)
                    _out.WriteLine($"    {f.Name,-28} {f.Value}{(f.Meaning != null ? "   (" + f.Meaning + ")" : "")}");
            }
        }
        return infos.All(i => i.Error == null) ? Ok : Failed;

        void Row(string k, string v)
        {
            if (v.Length > 0) _out.WriteLine($"  {(k.Length > 0 ? k + ":" : ""),-14}{v}");
        }
    }

    private static string KeyText(PackageInfo p) => p.KeyState switch
    {
        KeyState.FakeKey => "fake-signed",
        KeyState.Passcode => p.Passcode == Ps4.Ps4Package.ZeroPasscode ? "default passcode" : "passcode accepted",
        KeyState.SuppliedKey => "key accepted",
        _ => p.KeyState.ToString(),
    };

    private int Entries(Args a)
    {
        var infos = Load(a);
        foreach (var p in infos)
        {
            _out.WriteLine(p.FileName + (p.Error != null ? ": " + p.Error : ""));
            _out.WriteLine("  #    ID      Offset        Size  Enc  Name");
            foreach (var e in p.Entries)
                _out.WriteLine($"  {e.Index,-4} {e.Id:X4}  {e.Offset,10:X}  {e.Size,10}  {(e.Encrypted ? "k" + e.KeyIndex : "  "),-3}  {e.DisplayName}");
        }
        return Ok;
    }

    private int List(Args a)
    {
        if (a.Positional.Count != 1) throw new UsageException("Give exactly one package.");
        var root = PackageBrowser.List(a.Positional[0], Passcode(a, "passcode"), Ekpfs(a));
        foreach (var n in PackageBrowser.Flatten(root))
            _out.WriteLine(n.IsDirectory ? $"{"<dir>",12}  {n.Path}/" : $"{n.Size,12}  {n.Path}");
        _out.WriteLine($"{root.FileCount:N0} files, {Format.Size(root.Size)}");
        return Ok;
    }

    private int Extract(Args a, CancellationToken ct)
    {
        string? outDir = a.Get("out");
        string layoutText = (a.Get("layout") ?? (a.Flag("shared") ? "shared" : "subfolder")).ToLowerInvariant();
        var plan = new OutputPlan
        {
            Destination = outDir == null ? DestinationMode.NextToSource : DestinationMode.ChosenFolder,
            ChosenFolder = outDir,
            Layout = layoutText switch
            {
                "subfolder" or "separate" => FolderLayout.SubfolderPerPackage,
                "shared" or "flat" or "merge" => FolderLayout.Shared,
                _ => throw new UsageException("--layout must be \"subfolder\" or \"shared\"."),
            },
            FolderTemplate = a.Get("name") ?? NameTemplate.DefaultFolder,
            NewFolderIfExists = a.Flag("new-folder"),
        };
        var options = new ExtractOptions
        {
            Files = !a.Flag("no-files"),
            SystemEntries = !a.Flag("no-sys"),
            WriteGp4 = a.Flag("gp4"),
            RawEntries = a.Flag("raw-entries"),
            Existing = (a.Get("existing") ?? "overwrite").ToLowerInvariant() switch
            {
                "overwrite" => ExistingPolicy.Overwrite,
                "skip" => ExistingPolicy.Skip,
                "keep-both" or "keepboth" or "rename" => ExistingPolicy.KeepBoth,
                _ => throw new UsageException("--existing must be overwrite, skip or keep-both."),
            },
            Only = a.All("only") is { Count: > 0 } only ? only : null,
            Threads = int.TryParse(a.Get("threads"), out int th) ? th : 0,
        };
        bool dry = a.Flag("dry-run");
        var infos = Load(a);
        options.Passcode = Passcode(a, "passcode");
        options.Ekpfs = Ekpfs(a);

        var steps = OutputPlanner.Resolve(infos.Where(i => i.Error == null), plan);
        foreach (var bad in infos.Where(i => i.Error != null))
            _err.WriteLine($"Skipping {bad.FileName}: {bad.Error}");
        if (dry)
        {
            foreach (var s in steps)
                _out.WriteLine($"{s.Package.FileName}  ->  {s.OutputDirectory}{(s.Note != null ? "   [" + s.Note + "]" : "")}");
            return Ok;
        }
        int failures = infos.Count(i => i.Error != null), n = 0;
        foreach (var s in steps)
        {
            ct.ThrowIfCancellationRequested();
            n++;
            _err.WriteLine($"[{n}/{steps.Count}] {s.Package.FileName} -> {s.OutputDirectory}");
            var r = Extractor.Extract(s.Package.Path, s.OutputDirectory, options, ConsoleProgress("Extracting"), ct);
            EndLine();
            foreach (var w in r.Warnings) _err.WriteLine("  Warning: " + w);
            switch (r.Status)
            {
                case ExtractStatus.Completed:
                case ExtractStatus.CompletedWithWarnings:
                    _out.WriteLine($"  Extracted {r.FilesWritten:N0} files ({Format.Size(r.BytesWritten)}) in {Format.Duration(r.Elapsed)}" +
                                   (r.FilesSkipped > 0 ? $", {r.FilesSkipped:N0} skipped" : "") + (r.Gp4Path != null ? ", project written" : ""));
                    break;
                case ExtractStatus.MetadataOnly:
                    _out.WriteLine($"  Metadata only: {r.FilesWritten:N0} files written.");
                    failures++;
                    break;
                default:
                    _err.WriteLine("  Failed: " + r.Error);
                    failures++;
                    if (r.Status == ExtractStatus.Cancelled) return Failed;
                    break;
            }
        }
        return failures == 0 ? Ok : Failed;
    }

    private int Gp4(Args a)
    {
        if (a.Positional.Count != 1) throw new UsageException("Give the folder to describe.");
        string path = Gp4Writer.CreateFromFolder(a.Positional[0], new Gp4FromFolderOptions
        {
            OutputPath = a.Get("out"),
            Passcode = Passcode(a, "passcode"),
            ContentId = a.Get("content-id"),
            Type = a.Get("type") is string t ? VolumeTypeUtil.OfString(t) : null,
            EntitlementKey = a.Get("entitlement-key"),
        });
        var project = Gp4Writer.Load(path);
        _out.WriteLine($"Wrote {path} ({project.volume.Type}, {project.files.Items.Count:N0} files)");
        return Ok;
    }

    private int Build(Args a, CancellationToken ct)
    {
        if (a.Positional.Count != 1) throw new UsageException("Give a .gp4 project or a prepared folder.");
        string input = Path.GetFullPath(a.Positional[0]);
        string gp4;
        if (Directory.Exists(input))
        {
            gp4 = Gp4Writer.CreateFromFolder(input, new Gp4FromFolderOptions
            {
                Passcode = Passcode(a, "passcode"), ContentId = a.Get("content-id"),
                OutputPath = Path.Combine(input, "Project.gp4"),
            });
            _err.WriteLine("Created project " + gp4);
        }
        else if (File.Exists(input)) gp4 = input;
        else throw new UsageException("Not found: " + input);
        string output = a.Get("out") ?? Path.GetDirectoryName(gp4)!;
        bool verbose = a.Flag("verbose");
        var r = PackageBuilder.Build(gp4, output, verbose ? line => _err.WriteLine("  " + line) : null, verbose ? null : ConsoleProgress("Building"), ct, ParseSigningMode(a));
        EndLine();
        foreach (var w in r.Warnings) _err.WriteLine("Warning: " + w);
        if (!r.Succeeded) { _err.WriteLine("Build failed: " + r.Error); return Failed; }
        _out.WriteLine($"Built {r.OutputPath} ({Format.Size(r.Size)}) in {Format.Duration(r.Elapsed)}");
        return Ok;
    }

    private RebuildOptions RebuildOptionsFrom(Args a)
    {
        var o = new RebuildOptions
        {
            SourcePasscode = Passcode(a, "passcode"),
            SourceEkpfs = Ekpfs(a),
            NewPasscode = Passcode(a, "new-passcode"),
            NewContentId = a.Get("content-id"),
            OverlayFolder = a.Get("overlay"),
            IconFile = a.Get("icon"),
            WorkDirectory = a.Get("work"),
            KeepWorkDirectory = a.Flag("keep-work"),
            Threads = int.TryParse(a.Get("threads"), out int th) ? th : 0,
            Signing = ParseSigningMode(a),
        };
        foreach (string set in a.All("set"))
        {
            int eq = set.IndexOf('=');
            if (eq <= 0) throw new UsageException("--set expects KEY=VALUE.");
            o.SfoChanges[set[..eq]] = set[(eq + 1)..];
        }
        foreach (string key in a.All("unset")) o.SfoChanges[key] = null;
        if (a.Get("title") is string title) o.SfoChanges["TITLE"] = title;
        if (a.Get("app-ver") is string av) o.SfoChanges["APP_VER"] = av;
        return o;
    }

    private int Rebuild(Args a, CancellationToken ct)
    {
        if (a.Positional.Count != 1) throw new UsageException("Give exactly one package.");
        string pkg = Path.GetFullPath(a.Positional[0]);
        var options = RebuildOptionsFrom(a);
        string output = a.Get("out") ?? Path.Combine(Path.GetDirectoryName(pkg)!, Path.GetFileNameWithoutExtension(pkg) + " (rebuilt).pkg");
        var r = Rebuilder.Rebuild(pkg, output, options, ConsoleProgress("Working"), a.Flag("verbose") ? l => { EndLine(); _err.WriteLine("  " + l); } : null, ct);
        EndLine();
        return Report(r, "Rebuilt");
    }

    private int Merge(Args a, CancellationToken ct)
    {
        if (a.Positional.Count < 2) throw new UsageException("Give the base game package followed by one or more update packages.");
        string basePkg = Path.GetFullPath(a.Positional[0]);
        var options = RebuildOptionsFrom(a);
        string output = a.Get("out") ?? Path.Combine(Path.GetDirectoryName(basePkg)!, Path.GetFileNameWithoutExtension(basePkg) + " (merged).pkg");
        var r = Rebuilder.Merge(basePkg, a.Positional.Skip(1).ToList(), output, options, ConsoleProgress("Working"),
            a.Flag("verbose") ? l => { EndLine(); _err.WriteLine("  " + l); } : null, ct);
        EndLine();
        return Report(r, "Merged");
    }

    private int Update(Args a, CancellationToken ct)
    {
        if (a.Positional.Count != 2) throw new UsageException("Give the base game package and the update project (a .gp4 file or a folder).");
        string basePkg = Path.GetFullPath(a.Positional[0]);
        string updateProject = Path.GetFullPath(a.Positional[1]);
        var options = new StandaloneUpdateOptions
        {
            BasePackage = basePkg,
            UpdateProject = updateProject,
            Output = a.Get("out"),
            Passcode = Passcode(a, "passcode"),
            Signing = ParseSigningMode(a),
        };
        foreach (string set in a.All("set"))
        {
            int eq = set.IndexOf('=');
            if (eq <= 0) throw new UsageException("--set expects KEY=VALUE.");
            options.SfoChanges[set[..eq]] = set[(eq + 1)..];
        }
        foreach (string key in a.All("unset")) options.SfoChanges[key] = null;
        if (!StandaloneUpdateBuilder.IsAvailable)
            throw new UsageException("The orbis-pub-cmd publishing tool was not found. Standalone updates need it; check the tools folder in Settings.");
        var r = StandaloneUpdateBuilder.Build(options, ConsoleProgress("Building"),
            a.Flag("verbose") ? l => { EndLine(); _err.WriteLine("  " + l); } : null, ct);
        EndLine();
        foreach (var w in r.Warnings) _err.WriteLine("Warning: " + w);
        if (!r.Succeeded) { _err.WriteLine("Failed: " + r.Error); return Failed; }
        _out.WriteLine($"Built standalone update: {r.OutputPath} ({Format.Size(r.Size)}) in {Format.Duration(r.Elapsed)}");
        return Ok;
    }

    private int Report(RebuildResult r, string verb)
    {
        foreach (var w in r.Warnings) _err.WriteLine("Warning: " + w);
        if (!r.Succeeded) { _err.WriteLine("Failed: " + r.Error); return Failed; }
        _out.WriteLine($"{verb}: {r.OutputPath} ({Format.Size(r.Size)}) in {Format.Duration(r.Elapsed)}");
        if (r.WorkDirectory != null) _out.WriteLine("Work folder kept: " + r.WorkDirectory);
        return Ok;
    }

    private int Validate(Args a, CancellationToken ct)
    {
        bool verbose = a.Flag("verbose");
        var files = PackageScanner.Expand(a.Positional, a.Flag("recursive"));
        if (files.Count == 0) throw new UsageException("No package given.");
        int bad = 0;
        foreach (string f in files)
        {
            var report = PackageValidator.Validate(f, null, ct);
            _out.WriteLine($"{Path.GetFileName(f)}: {report.Summary}");
            foreach (var i in report.Items)
            {
                if (!verbose && i.Outcome == ValidationOutcome.Ok) continue;
                string tag = i.Outcome switch { ValidationOutcome.Ok => "ok  ", ValidationOutcome.Failed => "FAIL", _ => "n/a " };
                _out.WriteLine($"  [{tag}] {i.Name} @0x{i.Location:X}{(i.Detail != null ? " - " + i.Detail : "")}");
            }
            if (!report.Passed) bad++;
        }
        return bad == 0 ? Ok : Failed;
    }

    private int Rename(Args a)
    {
        string template = a.Get("name") ?? NameTemplate.DefaultRename;
        bool dry = a.Flag("dry-run");
        var infos = Load(a);
        var plans = PackageRenamer.Plan(infos, template);
        foreach (var p in plans)
        {
            if (p.Unchanged) { if (p.Problem != null) _err.WriteLine($"{p.Package.FileName}: {p.Problem}"); continue; }
            _out.WriteLine($"{p.Package.FileName}  ->  {Path.GetFileName(p.NewPath)}{(p.Problem != null ? "   [" + p.Problem + "]" : "")}");
        }
        if (dry) return Ok;
        var (renamed, errors) = PackageRenamer.Apply(plans);
        foreach (var e in errors) _err.WriteLine("Error: " + e);
        _out.WriteLine($"{renamed} file{(renamed == 1 ? "" : "s")} renamed.");
        return errors.Count == 0 ? Ok : Failed;
    }

    private int Export(Args a)
    {
        string? csv = a.Get("csv"), json = a.Get("json");
        if (csv == null && json == null) throw new UsageException("Give --csv FILE and/or --json FILE.");
        var infos = Load(a);
        if (csv != null) { File.WriteAllText(csv, PackageExport.ToCsv(infos), new UTF8Encoding(true)); _out.WriteLine("Wrote " + Path.GetFullPath(csv)); }
        if (json != null) { File.WriteAllText(json, PackageExport.ToJson(infos, a.Flag("details"))); _out.WriteLine("Wrote " + Path.GetFullPath(json)); }
        return Ok;
    }

    private int Sfo(Args a)
    {
        if (a.Positional.Count < 2) throw new UsageException("Usage: sfo show|set|unset <param.sfo> [KEY=VALUE | KEY]...");
        string action = a.Positional[0].ToLowerInvariant();
        string file = a.Positional[1];
        var sfo = SfoEditor.Load(file);
        switch (action)
        {
            case "show":
                break;
            case "set":
                foreach (string pair in a.Positional.Skip(2))
                {
                    int eq = pair.IndexOf('=');
                    if (eq <= 0) throw new UsageException("set expects KEY=VALUE.");
                    SfoEditor.Set(sfo, pair[..eq], pair[(eq + 1)..]);
                }
                SfoEditor.Save(sfo, a.Get("out") ?? file);
                break;
            case "unset":
                foreach (string key in a.Positional.Skip(2))
                    if (!SfoEditor.Remove(sfo, key)) _err.WriteLine($"Note: {key} was not present.");
                SfoEditor.Save(sfo, a.Get("out") ?? file);
                break;
            default:
                throw new UsageException("Unknown sfo action: " + action);
        }
        foreach (var f in SfoEditor.Describe(sfo))
            _out.WriteLine($"{f.Name,-28} {f.Type,-7} {f.Length,4}/{f.MaxLength,-4} {f.Value}{(f.Meaning != null ? "   (" + f.Meaning + ")" : "")}");
        return Ok;
    }

    private int Join(Args a, CancellationToken ct)
    {
        if (a.Positional.Count != 1) throw new UsageException("Give any one part of the set, e.g. game_0.pkg.");
        var parts = PartJoiner.FindParts(a.Positional[0]);
        if (parts.Count == 0) { _err.WriteLine("No numbered parts (name_0.pkg, name_1.pkg, ...) found for that file."); return Failed; }
        string output = a.Get("out") ?? PartJoiner.DefaultOutput(parts);
        var (ok, message) = PartJoiner.Join(parts, output, ConsoleProgress("Joining"), ct);
        EndLine();
        (ok ? _out : _err).WriteLine(message);
        return ok ? Ok : Failed;
    }

    // ------------------------------------------------------------------ online

    /// <summary>Accepts a title ID, a content ID or a package path and returns what online lookups need.</summary>
    private static OnlineQuery Query(string arg)
    {
        if (File.Exists(arg))
        {
            var info = PackageInspector.Inspect(arg);
            if (info.Error != null) throw new UsageException($"{Path.GetFileName(arg)}: {info.Error}");
            return OnlineQuery.FromPackage(info);
        }
        return OnlineQuery.Parse(arg) ?? throw new UsageException($"\"{arg}\" is neither a package file nor a title ID such as CUSA00001 or PPSA01234.");
    }

    private int Lookup(Args a, CancellationToken ct)
    {
        if (a.Positional.Count != 1) throw new UsageException("Give a title ID (CUSA00001) or a package file.");
        var q = Query(a.Positional[0]);
        using var client = new OnlineClient();
        var meta = client.GetTitleMetadataAsync(q, ct).GetAwaiter().GetResult();
        if (a.Flag("json")) { _out.WriteLine(System.Text.Json.JsonSerializer.Serialize(meta, new System.Text.Json.JsonSerializerOptions { WriteIndented = true })); return meta.Found ? Ok : Failed; }
        _out.WriteLine(q.TitleId);
        if (!meta.Found) { _out.WriteLine("  Nothing found online. " + string.Join(" ", meta.Notes)); return Failed; }
        void Row(string k, string? v) { if (!string.IsNullOrEmpty(v)) _out.WriteLine($"  {k + ":",-14}{v}"); }
        Row("Name", meta.Name);
        Row("Publisher", meta.Publisher);
        Row("Platform", meta.Platform);
        Row("Edition", meta.Edition);
        Row("Released", meta.ReleaseDate);
        Row("Genres", string.Join(", ", meta.Genres));
        Row("Content ID", meta.ContentId);
        Row("Region", meta.Region);
        Row("Other IDs", string.Join(", ", meta.RelatedTitleIds));
        Row("Cover", meta.CoverUrl);
        Row("Background", meta.BackgroundUrl);
        foreach (var n in meta.Notes) Row("Note", n);
        foreach (var s in meta.Sources) Row("Source", $"{s.Name} - {s.Url}");
        return Ok;
    }

    private int Updates(Args a, CancellationToken ct)
    {
        if (a.Positional.Count != 1) throw new UsageException("Give a title ID (CUSA00001), a package file, or a link to a version XML / manifest JSON.");
        using var client = new OnlineClient();
        string arg = a.Positional[0];
        UpdateLookup result = Uri.TryCreate(arg, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? client.GetUpdatesFromLinkAsync(arg, ct).GetAwaiter().GetResult()
            : client.GetUpdatesAsync(Query(arg), ct).GetAwaiter().GetResult();
        if (a.Flag("json")) { _out.WriteLine(System.Text.Json.JsonSerializer.Serialize(result, new System.Text.Json.JsonSerializerOptions { WriteIndented = true })); return result.Updates.Count > 0 ? Ok : Failed; }
        PrintUpdates(result);
        return result.Error == null ? Ok : Failed;
    }

    private void PrintUpdates(UpdateLookup result)
    {
        _out.WriteLine(result.TitleId.Length > 0 ? result.TitleId : "Updates");
        if (result.Error != null) _out.WriteLine("  " + result.Error);
        foreach (var n in result.Notes) _out.WriteLine("  Note: " + n);
        foreach (var u in result.Updates)
        {
            _out.WriteLine($"  Version {u.Version}  {(u.Size > 0 ? Format.Size(u.Size) : "size unknown")}{(u.RequiredFirmware.Length > 0 ? "  firmware " + u.RequiredFirmware : "")}{(u.Mandatory ? "  mandatory" : "")}{(u.Kind.Length > 0 ? "  " + u.Kind : "")}");
            if (u.Title.Length > 0) _out.WriteLine($"    Title:     {u.Title}");
            if (u.ContentId.Length > 0) _out.WriteLine($"    Content:   {u.ContentId}");
            if (u.Digest.Length > 0) _out.WriteLine($"    Digest:    {u.Digest}");
            if (u.ManifestUrl.Length > 0) _out.WriteLine($"    Manifest:  {u.ManifestUrl}");
            if (u.DeltaUrl.Length > 0) _out.WriteLine($"    Delta:     {u.DeltaUrl}");
            for (int i = 0; i < u.Pieces.Count; i++)
                _out.WriteLine($"    Part {i + 1,2}/{u.Pieces.Count}: {u.Pieces[i].Url}  ({Format.Size(u.Pieces[i].Size)})");
        }
        foreach (var s in result.Sources) _out.WriteLine($"  Source: {s.Name} - {s.Url}");
        if (result.HistoryUrl.Length > 0) _out.WriteLine($"  Older versions: {result.HistoryUrl}");
    }

    private int Download(Args a, CancellationToken ct)
    {
        if (a.Positional.Count != 1) throw new UsageException("Give a title ID, a package file, or a link to a version XML / manifest JSON / .pkg.");
        using var client = new OnlineClient();
        string arg = a.Positional[0];
        bool isLink = Uri.TryCreate(arg, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
        UpdateLookup result = isLink
            ? client.GetUpdatesFromLinkAsync(arg, ct).GetAwaiter().GetResult()
            : client.GetUpdatesAsync(Query(arg), ct).GetAwaiter().GetResult();
        PrintUpdates(result);
        var update = result.Updates.FirstOrDefault(u => u.Pieces.Count > 0);
        if (update == null) { _err.WriteLine("Nothing to download."); return Failed; }
        string outDir = a.Get("out") ?? Directory.GetCurrentDirectory();
        string target = outDir.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) ? outDir : Path.Combine(outDir, update.SuggestedFileName);
        _err.WriteLine($"Downloading to {target}");
        var r = client.DownloadAsync(update, target, verify: !a.Flag("no-verify"), ConsoleProgress("Downloading"), ct).GetAwaiter().GetResult();
        EndLine();
        (r.Ok ? _out : _err).WriteLine(r.Message);
        return r.Ok ? Ok : Failed;
    }

    // ------------------------------------------------------------------ help

    private void PrintHelp(string? command)
    {
        string e = _exe;
        if (command != null && HelpTopics.TryGetValue(command.ToLowerInvariant(), out var topic))
        {
            _out.WriteLine(topic.Replace("{exe}", e));
            return;
        }
        _out.WriteLine($@"PkgForge - PS4/PS5 package manager

Usage: {e}                         open the app
       {e} <file.pkg | folder>...  open the app with these packages
       {e} <command> [options]     run a command and exit

Look
  info      Show title, IDs, version, firmware, signing and extractability
  entries   List the entries stored in the package body
  list      List the files inside a package
  validate  Check digests and signatures

Extract
  extract   Extract one or many packages (next to the source, or into a folder;
            each in its own subfolder, or all into one shared folder)
  join      Join split parts (name_0.pkg, name_1.pkg, ...) into one file

Create
  build     Build a package from a .gp4 project or a prepared folder
  gp4       Create a .gp4 project for a prepared folder
  rebuild   Extract, change and rebuild a package in one step
  merge     Merge a game with its updates into one updated package
  update    Build a standalone update (patch) package with orbis-pub-cmd
  sfo       Show or edit a param.sfo file

Organise
  rename    Rename package files from a naming template
  export    Write a CSV or JSON list of packages

Online
  lookup    Fetch name, cover, edition and region for a title
  updates   Show the latest official update and its download links
  download  Download the latest official update (resumable, verified)

  help <command>   Details and examples for one command
  install          Install for the current user (Start menu, optional shell menu)
  uninstall        Remove the installation");
    }

    private static readonly Dictionary<string, string> HelpTopics = new()
    {
        ["info"] = @"{exe} info <pkg|folder>... [--details] [--json] [--recursive] [--passcode P]

Shows what can be read from each package without extracting it.
  --details     add header fields and every param.sfo / param.json value
  --json        machine-readable output
  --recursive   look inside sub-folders too
  --passcode P  32-character passcode to try (the default all-zero one is always tried)",
        ["extract"] = @"{exe} extract <pkg|folder>... [options]

Where the output goes
  (default)            next to each source package
  --out DIR            into DIR instead
  --layout subfolder   each package in its own subfolder (default)
  --layout shared      everything directly into the destination; packages are
                       applied game -> updates (oldest first) -> DLC, so the
                       result is one patched tree
  --name TEMPLATE      subfolder name, default {file_name}. Tokens: {title} {title_id}
                       {content_id} {region} {type} {category} {app_ver} {version}
                       {sys_ver} {platform} {label} {file_name}
  --new-folder         if the subfolder exists and is not empty, use ""name (2)""
  --dry-run            only print where each package would go

What is extracted
  --no-files           skip the game files (metadata only)
  --no-sys             skip the sce_sys entries from the package body
  --gp4                also write Project.gp4 so the folder can be rebuilt
  --raw-entries        also dump every raw entry into _pkg_entries
  --only PATH          only this file or folder inside the package (repeatable)
  --existing MODE      overwrite (default), skip or keep-both

Keys and speed
  --passcode P         32-character passcode    --ekpfs HEX   64-hex EKPFS key
  --threads N          worker threads           --recursive   scan sub-folders

Examples
  {exe} extract game.pkg
  {exe} extract D:\pkgs --recursive --out E:\dump --name ""{title} [{title_id}]""
  {exe} extract base.pkg update.pkg --out E:\merged --layout shared",
        ["build"] = @"{exe} build <project.gp4 | folder> [--out FILE|DIR] [--passcode P] [--content-id ID] [--signing fake|retail] [--verbose]

Builds a PS4 package. A folder must contain sce_sys\param.sfo; a project is
generated for it first. With --out DIR (or no --out) the file is named
{ContentId}-A0100-V0100.pkg. Supported kinds: game/app, DLC with data, DLC
unlock key. Update packages cannot be built on their own - see ""merge"".
  --signing fake    fake-signed (default), installs on a jailbroken console
  --signing retail  retail-signed with the retail key, installs on an
                    unmodified console (needs a retail key in Settings)",
        ["rebuild"] = @"{exe} rebuild <pkg> [--out FILE] [changes]

Extracts the package, applies changes and builds a new one.
  --title TEXT            new TITLE          --app-ver 01.05     new APP_VER
  --set KEY=VALUE         set any param.sfo value (repeatable)
  --unset KEY             delete a param.sfo key (repeatable)
  --content-id ID         new content ID (TITLE_ID follows it)
  --new-passcode P        passcode for the new package
  --signing fake|retail   how the new package is signed (default fake)
  --overlay DIR           copy this folder over the files (replace or add)
  --icon FILE.png         replace icon0.png
  --work DIR --keep-work  where to put / whether to keep the working files
  --passcode P / --ekpfs HEX   key for the source package",
        ["merge"] = @"{exe} merge <base.pkg> <update.pkg>... [--out FILE]

Makes ONE game package that already contains the updates. Updates are applied
in version order whatever order you list them in. The result installs as the
game at the newest update's version. Accepts the same change options as
""rebuild"".",
        ["update"] = @"{exe} update <base.pkg> <update.gp4 | folder> [--out FILE|DIR] [--signing fake|retail]

Builds a STANDALONE update (patch) package with the leaked Sony publishing tool
orbis-pub-cmd, tied to its base game. The built-in engine cannot do this on its
own. The update project is a pkg_ps4_patch GP4 or a folder to describe as one.
  --signing fake|retail   how the update is signed (default fake)
  --set KEY=VALUE / --unset KEY   param.sfo changes
  --passcode P            passcode for the update package",
        ["rename"] = @"{exe} rename <pkg|folder>... [--name TEMPLATE] [--dry-run] [--recursive]

Default template: {title} [{title_id}] [{type}] v{app_ver}
Clashing names are numbered; unreadable files are left alone.",
        ["updates"] = @"{exe} updates <TITLEID | pkg | link> [--json]

Asks Sony's update server for the latest official update of a title and prints
its version, size, required firmware and direct download links, with the URL
every fact came from. PS4 works from a bare title ID. PS5 needs a package (the
update address is stored inside it) or a pasted link to a version XML or
manifest JSON. Only the title ID or address is sent.",
        ["download"] = @"{exe} download <TITLEID | pkg | link> [--out DIR|FILE] [--no-verify]

Downloads the latest official update. Split updates are fetched part by part
and written as one .pkg. Interrupted downloads resume. Each part is checked
against the hash Sony publishes unless --no-verify is given.",
        ["lookup"] = @"{exe} lookup <TITLEID | pkg> [--json]

Fetches the public name, publisher, edition, release date, cover and background
art for a title, and lists the sources used.",
        ["sfo"] = @"{exe} sfo show <param.sfo>
{exe} sfo set <param.sfo> KEY=VALUE... [--out FILE]
{exe} sfo unset <param.sfo> KEY... [--out FILE]

Integers accept decimal or 0x hexadecimal. Text is checked against the field size.",
        ["validate"] = @"{exe} validate <pkg|folder>... [--verbose] [--recursive]

Recomputes every digest in the package and checks the signatures that can be
checked with public keys. Exit code 1 if any package fails.",
    };
}
