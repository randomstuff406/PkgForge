using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using LibOrbisPkg.GP4;
using LibOrbisPkg.PFS;
using LibOrbisPkg.PKG;
using LibOrbisPkg.SFO;
using PkgForge.Core;
using PkgForge.Core.Build;
using PkgForge.Core.Extract;
using PkgForge.Core.Model;
using PkgForge.Core.Ps4;
using PackageInfo = PkgForge.Core.Model.PackageInfo;

namespace PkgForge.Tests;

/// <summary>
/// End-to-end tests. They build real fake-signed packages with the engine, then inspect, validate,
/// extract, rebuild and merge them and compare every byte with the source files.
/// Usage: PkgForge.Tests [work-folder] [--keep] [--only name]
/// </summary>
public static class Program
{
    private static int _passed, _failed;
    private static string _root = "";
    private static readonly List<string> Failures = new();

    public static int Main(string[] args)
    {
        if (args.Length > 2 && args[0] == "samples")
            return MakeSamples(args[1], args[2]);
        if (args.Length > 0 && args[0] == "cli")
            return new PkgForge.Core.Cli.CliApp(Console.Out, Console.Error, interactive: false).Run(args[1..]);
        string? only = null;
        bool keep = false;
        string? rootArg = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--keep") keep = true;
            else if (args[i] == "--only" && i + 1 < args.Length) only = args[++i];
            else rootArg = args[i];
        }
        _root = Path.GetFullPath(rootArg ?? Path.Combine(Path.GetTempPath(), "pkgforge-tests"));
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        Directory.CreateDirectory(_root);
        Console.WriteLine("Work folder: " + _root);

        var tests = new (string Name, Action Body)[]
        {
            ("names", NamingTests),
            ("sfo", SfoTests),
            ("pfsc", PfscCompressedReadTest),
            ("app", AppRoundTrip),
            ("passcode", PasscodeTests),
            ("layouts", OutputLayoutTests),
            ("selective", SelectiveAndPolicies),
            ("dlc", DlcTests),
            ("rebuild", RebuildTests),
            ("merge", MergeTests),
            ("damaged", DamagedInputs),
            ("ps5", Ps5Synthetic),
            ("ps5fake", Ps5FakeRoundTrip),
            ("library", LibraryTests),
            ("playgo", PlaygoSizing),
            ("cli", CliTests),
            ("keys", KeyRingTests),
            ("sources", SourceRegistryTests),
            ("signing", RetailSigningTests),
            ("standalone", StandaloneUpdateTests),
            ("ps5container", Ps5ContainerTests),
        };
        foreach (var (name, body) in tests)
        {
            if (only != null && name != only) continue;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int before = _failed;
            try { body(); }
            catch (Exception e)
            {
                _failed++;
                Failures.Add($"[{name}] threw {e.GetType().Name}: {e.Message}\n{e.StackTrace}");
            }
            Console.WriteLine($"{(_failed == before ? "PASS" : "FAIL")}  {name}  ({sw.Elapsed.TotalSeconds:0.0}s)");
        }
        Console.WriteLine();
        foreach (var f in Failures) Console.WriteLine("  ! " + f);
        Console.WriteLine($"{_passed} checks passed, {_failed} failed");
        if (!keep && _failed == 0)
        {
            try { Directory.Delete(_root, true); } catch { }
        }
        return _failed == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ helpers

    private static void Check(bool condition, string what, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (condition) { _passed++; return; }
        _failed++;
        Failures.Add($"line {line}: {what}");
    }

    private static void Eq<T>(T actual, T expected, string what, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (EqualityComparer<T>.Default.Equals(actual, expected)) { _passed++; return; }
        _failed++;
        Failures.Add($"line {line}: {what}: expected <{expected}>, got <{actual}>");
    }

    private static string Dir(params string[] parts)
    {
        string p = Path.Combine(new[] { _root }.Concat(parts).ToArray());
        Directory.CreateDirectory(p);
        return p;
    }

    private static byte[] Bytes(int seed, int length, bool compressible = false)
    {
        var data = new byte[length];
        if (compressible)
        {
            byte[] pattern = Encoding.ASCII.GetBytes($"pkgforge-test-pattern-{seed:D6}|");
            for (int i = 0; i < length; i++) data[i] = pattern[i % pattern.Length];
        }
        else
        {
            new Random(seed).NextBytes(data);
        }
        return data;
    }

    private static byte[] FakePng(int w = 512, int h = 512)
    {
        var png = new byte[64];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(png, 0);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), w);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), h);
        return png;
    }

    private static byte[] MakeSfo(string contentId, string title, string category, string appVer = "01.00", string version = "01.00")
    {
        var sfo = new ParamSfo();
        if (category.StartsWith('g'))
        {
            sfo["APP_TYPE"] = new IntegerValue("APP_TYPE", 1);
            sfo["APP_VER"] = new Utf8Value("APP_VER", appVer, 8);
            sfo["DOWNLOAD_DATA_SIZE"] = new IntegerValue("DOWNLOAD_DATA_SIZE", 0);
            sfo["PARENTAL_LEVEL"] = new IntegerValue("PARENTAL_LEVEL", 1);
            sfo["SYSTEM_VER"] = new IntegerValue("SYSTEM_VER", 0x05050000);
        }
        sfo["ATTRIBUTE"] = new IntegerValue("ATTRIBUTE", 0);
        sfo["CATEGORY"] = new Utf8Value("CATEGORY", category, 4);
        sfo["CONTENT_ID"] = new Utf8Value("CONTENT_ID", contentId, 48);
        sfo["FORMAT"] = new Utf8Value("FORMAT", "obs", 4);
        sfo["TITLE"] = new Utf8Value("TITLE", title, 128);
        sfo["TITLE_ID"] = new Utf8Value("TITLE_ID", contentId.Substring(7, 9), 12);
        sfo["VERSION"] = new Utf8Value("VERSION", version, 8);
        return sfo.Serialize();
    }

    /// <summary>A source tree: package path → bytes. Written to disk under names that are legal on Windows.</summary>
    private sealed class Tree
    {
        public readonly Dictionary<string, byte[]> Files = new(StringComparer.Ordinal);
        public readonly List<string> EmptyDirs = new();

        /// <summary>Writes the tree and a project; odd package names are stored under plain disk names.</summary>
        public string WriteProject(string folder, Gp4Settings settings)
        {
            Directory.CreateDirectory(folder);
            var list = new List<ExtractedFile>();
            int n = 0;
            foreach (var (target, data) in Files)
            {
                bool plain = target.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-') && !target.Contains("AUX") && !target.Contains("Case");
                string disk = plain ? target : $"_odd/{n++:D3}.bin";
                string path = Path.Combine(folder, disk.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, data);
                list.Add(new ExtractedFile(target, disk));
            }
            var project = Gp4Writer.Compose(settings, list, EmptyDirs);
            string gp4 = Path.Combine(folder, "Project.gp4");
            Gp4Writer.Save(project, gp4);
            return gp4;
        }
    }

    private const string GameId = "UP0000-TEST00001_00-PKGFORGETESTGAME";

    private static Tree GameTree(string appVer = "01.00", string category = "gd", string title = "PkgForge Test: Game™")
    {
        var t = new Tree();
        t.Files["eboot.bin"] = Bytes(1, 3 * 1024 * 1024 + 123);
        t.Files["sce_module/libc.prx"] = Bytes(2, 700_001);
        t.Files["sce_module/libSceFios2.prx"] = Bytes(3, 65_536);
        t.Files["sce_sys/param.sfo"] = MakeSfo(GameId, title, category, appVer);
        t.Files["sce_sys/icon0.png"] = FakePng();
        t.Files["sce_sys/pic1.png"] = Bytes(4, 150_000);
        t.Files["sce_sys/trophy/trophy00.trp"] = Bytes(5, 90_000);
        t.Files["sce_sys/changeinfo/changeinfo.xml"] = Encoding.UTF8.GetBytes("<changeinfo><changes app_ver=\"01.00\"><![CDATA[First]]></changes></changeinfo>");
        t.Files["sce_sys/about/right.sprx"] = Bytes(6, 40_000);
        t.Files["data/big.pak"] = Bytes(7, 24 * 1024 * 1024 + 7, compressible: true);
        t.Files["data/exact64k.bin"] = Bytes(8, 65_536);
        t.Files["data/empty.bin"] = Array.Empty<byte>();
        t.Files["data/one.bin"] = new byte[] { 42 };
        for (int i = 0; i < 300; i++)
            t.Files[$"data/small/f{i:D4}.dat"] = Bytes(1000 + i, 1 + (i * 977) % 9000);
        // Names that are legal in a package but not on Windows
        t.Files["data/odd/AUX.txt"] = Bytes(9, 100);
        t.Files["data/odd/Case.txt"] = Bytes(10, 200);
        t.Files["data/odd/case.txt"] = Bytes(11, 300);
        t.Files["data/odd/na:me?.bin"] = Bytes(12, 400);
        t.Files["data/odd/trailing."] = Bytes(13, 500);
        t.EmptyDirs.Add("data/emptydir");
        return t;
    }

    private static string BuildGame(string name, Tree tree, string? passcode = null, VolumeType type = VolumeType.pkg_ps4_app, string contentId = GameId)
    {
        string src = Dir("src", name);
        string gp4 = tree.WriteProject(src, new Gp4Settings
        {
            Type = type, ContentId = contentId, Passcode = passcode ?? Ps4Package.ZeroPasscode,
            CreationDate = "2024-03-05 10:20:30", VolumeTimestampUtc = new DateTime(2024, 3, 5, 10, 20, 30, DateTimeKind.Utc),
        });
        string output = Path.Combine(Dir("pkg"), name + ".pkg");
        var r = PackageBuilder.Build(gp4, output);
        Check(r.Succeeded, $"build {name}: {r.Error}");
        return output;
    }

    /// <summary>Compares an extraction with the source tree using the extraction's own name map.</summary>
    private static void CompareTree(Tree tree, ExtractResult ex, string label, Func<string, bool>? expected = null)
    {
        var map = ex.Files.ToDictionary(f => f.TargetPath, f => f.DiskPath, StringComparer.Ordinal);
        int bad = 0;
        foreach (var (target, data) in tree.Files)
        {
            if (expected != null && !expected(target)) continue;
            if (!map.TryGetValue(target, out var disk)) { bad++; Failures.Add($"{label}: missing from extraction: {target}"); continue; }
            string path = Path.Combine(ex.OutputDirectory, disk.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) { bad++; Failures.Add($"{label}: not on disk: {target}"); continue; }
            byte[] got = File.ReadAllBytes(path);
            // param.sfo gains PUBTOOL keys when built; compare it by values instead
            if (target == "sce_sys/param.sfo")
            {
                var a = ParamSfo.Deserialize(data); var b = ParamSfo.Deserialize(got);
                foreach (var v in a.Values)
                    if (b[v.Name]?.ToString() != v.ToString()) { bad++; Failures.Add($"{label}: param.sfo {v.Name} differs"); }
                continue;
            }
            if (!got.AsSpan().SequenceEqual(data)) { bad++; Failures.Add($"{label}: content differs: {target} ({got.Length} vs {data.Length} bytes)"); }
        }
        if (bad > 0) _failed++; else _passed++;
    }

    // ------------------------------------------------------------------ tests

    private static void NamingTests()
    {
        var info = new PackageInfo
        {
            Path = @"C:\x\My Game.pkg", Title = "Spider: Man/2™ <Deluxe>", TitleId = "CUSA12345",
            ContentId = "EP0000-CUSA12345_00-ABCDEFGHIJKLMNOP", AppVersion = "01.05", Version = "01.00",
            Region = "EU", Kind = PackageKind.Patch, Category = "gp", Format = PackageFormat.Ps4,
        };
        Eq(NameTemplate.Expand("{file_name}", info), "My Game", "file_name");
        Eq(NameTemplate.Expand("{title} [{title_id}] [{type}] v{app_ver}", info), "Spider- Man-2 Deluxe [CUSA12345] [Update] v01.05", "full template");
        Eq(NameTemplate.Expand("{title_id}_{region}_{label}", info), "CUSA12345_EU_ABCDEFGHIJKLMNOP", "label");
        var empty = new PackageInfo { Path = @"C:\x\unknown.pkg" };
        Eq(NameTemplate.Expand("{title} [{title_id}] v{app_ver}", empty), "unknown", "empty tokens fall back to file name");
        Eq(PkgForge.Core.Util.PathSafety.SafeComponent("CON"), "_CON", "reserved");
        Eq(PkgForge.Core.Util.PathSafety.SafeComponent("aux.txt"), "_aux.txt", "reserved with ext");
        Eq(PkgForge.Core.Util.PathSafety.SafeComponent("a:b?c"), "a_b_c", "invalid chars");
        Eq(PkgForge.Core.Util.PathSafety.SafeComponent("dots.."), "dots__", "trailing dots");
        Eq(PkgForge.Core.Util.PathSafety.SafeComponent(".."), "__", "dotdot");
        Eq(PkgForge.Core.Util.PathSafety.SafeComponent("normal.bin"), "normal.bin", "unchanged");
        Eq(PkgForge.Core.Util.Format.SystemVersion(0x05050000), "5.05", "fw 5.05");
        Eq(PkgForge.Core.Util.Format.SystemVersion(0x10508000), "10.50", "fw 10.50");
        Eq(PkgForge.Core.Util.Format.Size(1536), "1.5 KB", "size");
        Eq(PackageBuilder.StandardFileName(GameId, "01.05", "01.00"), GameId + "-A0105-V0100.pkg", "standard name");
        Eq(PackageBuilder.StandardFileName(GameId, "", ""), GameId + "-A0000-V0100.pkg", "standard name defaults");
    }

    private static void SfoTests()
    {
        var sfo = ParamSfo.Deserialize(MakeSfo(GameId, "Title", "gd"));
        SfoEditor.Set(sfo, "TITLE", "New Title ü");
        Eq(PackageInspector.Str(sfo, "TITLE"), "New Title ü", "set utf8");
        SfoEditor.Set(sfo, "SYSTEM_VER", "0x09008000");
        Eq(((IntegerValue)sfo["SYSTEM_VER"]).Value, 0x09008000, "set hex int");
        SfoEditor.Set(sfo, "ATTRIBUTE2", "4");
        Check(sfo["ATTRIBUTE2"] is IntegerValue, "new known int key");
        SfoEditor.Set(sfo, "TITLE_01", "Localised");
        Eq(sfo["TITLE_01"].MaxLength, 128, "localised title size");
        bool threw = false;
        try { SfoEditor.Set(sfo, "APP_VER", "123456789"); } catch (ArgumentException) { threw = true; }
        Check(threw, "too long value rejected");
        threw = false;
        try { SfoEditor.Set(sfo, "SYSTEM_VER", "abc"); } catch (ArgumentException) { threw = true; }
        Check(threw, "non-numeric int rejected");
        Check(SfoEditor.Remove(sfo, "TITLE_01") && sfo["TITLE_01"] == null, "remove");
        var again = ParamSfo.Deserialize(sfo.Serialize());
        Eq(PackageInspector.Str(again, "TITLE"), "New Title ü", "round trip");
        Check(SfoEditor.IsValidContentId(GameId), "valid content id");
        Check(!SfoEditor.IsValidContentId("UP0000-TEST00001_00-short"), "invalid content id");
    }

    /// <summary>Builds a PFSC image with genuinely compressed sectors and reads it back through the engine.</summary>
    private static void PfscCompressedReadTest()
    {
        const int block = 0x10000;
        int blocks = 40;
        byte[] plain = new byte[blocks * block];
        for (int b = 0; b < blocks; b++)
        {
            // Alternate very compressible, random and mixed blocks
            byte[] part = (b % 3) switch
            {
                0 => Bytes(b, block, compressible: true),
                1 => Bytes(b, block),
                _ => Bytes(b, block / 2, true).Concat(Bytes(b, block / 2)).ToArray(),
            };
            part.CopyTo(plain, b * block);
        }
        using var ms = new MemoryStream();
        long dataStart = 0x10000;
        var offsets = new long[blocks + 1];
        ms.Position = dataStart;
        int compressedBlocks = 0;
        for (int b = 0; b < blocks; b++)
        {
            offsets[b] = ms.Position;
            using var tmp = new MemoryStream();
            using (var z = new ZLibStream(tmp, CompressionLevel.SmallestSize, leaveOpen: true))
                z.Write(plain, b * block, block);
            if (tmp.Length < block) { tmp.Position = 0; tmp.CopyTo(ms); compressedBlocks++; }
            else ms.Write(plain, b * block, block);
        }
        offsets[blocks] = ms.Position;
        ms.Position = 0;
        var w = new BinaryWriter(ms);
        w.Write(0x43534650); w.Write(0); w.Write(6); w.Write(block); w.Write((long)block); w.Write(0x400L); w.Write(dataStart); w.Write((long)plain.Length);
        ms.Position = 0x400;
        foreach (long o in offsets) w.Write(o);
        w.Flush();
        Check(compressedBlocks >= blocks / 3, "test image has compressed sectors");

        var reader = new PFSCReader(new LibOrbisPkg.Util.StreamReader(new MemoryStream(ms.ToArray())));
        var got = new byte[plain.Length];
        reader.Read(0, got, 0, got.Length);
        Check(got.AsSpan().SequenceEqual(plain), "PFSC full read matches");
        var mid = new byte[150_000];
        reader.Read(123_457, mid, 0, mid.Length);
        Check(mid.AsSpan().SequenceEqual(plain.AsSpan(123_457, mid.Length)), "PFSC unaligned read matches");
        // Concurrent reads must not interfere
        bool ok = true;
        Parallel.For(0, 32, i =>
        {
            var buf = new byte[block * 2];
            int pos = (i * 71_003) % (plain.Length - buf.Length);
            reader.Read(pos, buf, 0, buf.Length);
            if (!buf.AsSpan().SequenceEqual(plain.AsSpan(pos, buf.Length))) ok = false;
        });
        Check(ok, "PFSC concurrent reads match");
    }

    private static string? _gamePkg;
    private static Tree? _gameTree;

    private static string GamePkg()
    {
        if (_gamePkg != null) return _gamePkg;
        _gameTree = GameTree();
        return _gamePkg = BuildGame("game", _gameTree);
    }

    private static void AppRoundTrip()
    {
        string pkg = GamePkg();
        var tree = _gameTree!;

        var info = PackageInspector.Inspect(pkg);
        Eq(info.Error, null, "inspect error");
        Eq(info.Format, PackageFormat.Ps4, "format");
        Eq(info.ContentId, GameId, "content id");
        Eq(info.TitleId, "TEST00001", "title id");
        Eq(info.Title, "PkgForge Test: Game™", "title");
        Eq(info.Kind, PackageKind.Game, "kind");
        Eq(info.AppVersion, "01.00", "app ver");
        Eq(info.SystemVersion, "5.05", "system ver");
        Eq(info.Region, "US", "region");
        Eq(info.CreationDate, "2024-03-05 10:20:30", "creation date survives unchanged");
        Check(info.IsFake, "fake signed");
        Eq(info.KeyState, KeyState.Passcode, "key state");
        Check(info.CanExtractFiles, "can extract");
        Check(!info.IsTruncated, "not truncated");
        Check(info.Icon != null && info.Icon.Length == 64, "icon read");
        Check(info.Entries.Any(e => e.Name == "trophy/trophy00.trp"), "nested trophy stored as entry");
        Check(info.Entries.Any(e => e.Name == "changeinfo/changeinfo.xml"), "nested changeinfo stored as entry");
        Check(info.Entries.Count(e => e.Name == "param.sfo") == 1, "single param.sfo entry");
        Eq(info.Warnings.Count, 0, "no warnings: " + string.Join("; ", info.Warnings));

        var report = PackageValidator.Validate(pkg);
        Check(report.Passed, "validation: " + report.Summary + " " + string.Join(", ", report.Items.Where(i => i.Outcome != ValidationOutcome.Ok).Select(i => i.Name)));
        Eq(report.UnverifiableCount, 0, "fake package fully verifiable");

        var root = PackageBrowser.List(pkg);
        var flat = PackageBrowser.Flatten(root).ToList();
        Check(flat.Any(n => n.Path == "data/big.pak" && n.Size == 24 * 1024 * 1024 + 7), "browse finds big file");
        Check(flat.Any(n => n.Path == "data/emptydir" && n.IsDirectory), "browse finds empty dir");
        Check(flat.Any(n => n.Path == "sce_sys/about/right.sprx"), "non-entry sce_sys file is in the image");
        Check(!flat.Any(n => n.Path == "sce_sys/trophy/trophy00.trp"), "entry file is not duplicated in the image");

        string outDir = Path.Combine(Dir("out"), "game-full");
        var progress = new List<JobProgress>();
        var ex = Extractor.Extract(pkg, outDir, new ExtractOptions { WriteGp4 = true }, new SyncProgress(progress));
        Eq(ex.Status, ExtractStatus.CompletedWithWarnings, "status (warnings for renamed names): " + ex.Error);
        Check(ex.Warnings.Count >= 3 && ex.Warnings.All(w => w.Contains("was written as")), "only rename warnings: " + string.Join(" | ", ex.Warnings));
        CompareTree(tree, ex, "full extract");
        Check(Directory.Exists(Path.Combine(outDir, "data", "emptydir")), "empty dir created");
        Check(File.Exists(Path.Combine(outDir, "sce_sys", "keystone")), "keystone extracted");
        Check(File.Exists(Path.Combine(outDir, "sce_sys", "license.dat")), "license.dat extracted (decrypted)");
        Check(progress.Count > 0 && progress[^1].Done == progress[^1].Total, "progress reaches total");
        Check(ex.Gp4Path != null && File.Exists(ex.Gp4Path), "gp4 written");

        var project = Gp4Writer.Load(ex.Gp4Path!);
        Eq(project.volume.Type, VolumeType.pkg_ps4_app, "gp4 type");
        Eq(project.volume.Package.ContentId, GameId, "gp4 content id");
        Eq(project.volume.Package.CreationDate, "2024-03-05 10:20:30", "gp4 c_date");
        Check(project.files.Items.Any(f => f.TargetPath == "data/odd/na:me?.bin" && f.OrigPath != f.TargetPath), "gp4 keeps original odd name");
        Check(project.files.Items.Any(f => f.TargetPath == "data/odd/case.txt") && project.files.Items.Any(f => f.TargetPath == "data/odd/Case.txt"), "gp4 keeps both case variants");
        Check(!project.files.Items.Any(f => f.TargetPath is "sce_sys/license.dat" or "sce_sys/playgo-chunk.dat" or "sce_sys/psreserved.dat"), "generated entries not in gp4");
        Check(project.files.Items.Any(f => f.TargetPath == "sce_sys/keystone"), "keystone kept in gp4");

        // Rebuild straight from the extracted project and compare again
        string rebuilt = Path.Combine(Dir("pkg"), "game-rebuilt.pkg");
        var build = PackageBuilder.Build(ex.Gp4Path!, rebuilt);
        Check(build.Succeeded, "rebuild from gp4: " + build.Error);
        var info2 = PackageInspector.Inspect(rebuilt);
        Eq(info2.Title, info.Title, "rebuilt title");
        Eq(info2.CreationDate, info.CreationDate, "rebuilt creation date");
        Eq(info2.FileSize, info.FileSize, "rebuilt size equals original");
        Check(PackageValidator.Validate(rebuilt).Passed, "rebuilt validates");
        var ex2 = Extractor.Extract(rebuilt, Path.Combine(Dir("out"), "game-rebuilt"), new ExtractOptions());
        Check(ex2.Succeeded, "extract rebuilt: " + ex2.Error);
        CompareTree(tree, ex2, "rebuilt extract");
        Check(File.ReadAllBytes(Path.Combine(outDir, "sce_sys", "keystone")).AsSpan().SequenceEqual(
              File.ReadAllBytes(Path.Combine(ex2.OutputDirectory, "sce_sys", "keystone"))), "keystone preserved through rebuild");

        // Build output into a folder uses the standard name
        var build3 = PackageBuilder.Build(ex.Gp4Path!, Dir("pkg", "named"));
        Check(build3.Succeeded && Path.GetFileName(build3.OutputPath!) == GameId + "-A0100-V0100.pkg", "standard output name: " + build3.OutputPath);

        // gengp4 equivalent on a clean extraction
        string clean = Path.Combine(Dir("out"), "game-clean");
        var ex3 = Extractor.Extract(pkg, clean, new ExtractOptions());
        Check(ex3.Succeeded, "clean extract");
        string gp4b = Gp4Writer.CreateFromFolder(clean);
        var pb = Gp4Writer.Load(gp4b);
        Eq(pb.volume.Type, VolumeType.pkg_ps4_app, "folder gp4 type");
        Check(!pb.files.Items.Any(f => f.TargetPath.EndsWith(".gp4") || f.TargetPath == "sce_sys/license.dat"), "folder gp4 exclusions");
        var build4 = PackageBuilder.Build(gp4b, Path.Combine(Dir("pkg"), "game-from-folder.pkg"));
        Check(build4.Succeeded, "build from folder: " + build4.Error);

        // A project that wrongly lists files the builder generates itself must not yield duplicate entries
        var dup = Gp4Writer.Load(gp4b);
        int listed = 0;
        foreach (string gen in new[] { "license.dat", "license.info", "playgo-chunk.dat", "playgo-chunk.sha", "psreserved.dat" })
        {
            if (!File.Exists(Path.Combine(clean, "sce_sys", gen))) continue;
            dup.files.Items.Add(new Gp4File { TargetPath = "sce_sys/" + gen, OrigPath = "sce_sys/" + gen });
            listed++;
        }
        Check(listed >= 3, "extraction left generated entries on disk to test with");
        string dupGp4 = Path.Combine(clean, "Dup.gp4");
        Gp4Writer.Save(dup, dupGp4);
        var dupBuild = PackageBuilder.Build(dupGp4, Path.Combine(Dir("pkg"), "game-dup.pkg"));
        Check(dupBuild.Succeeded, "build with generated files listed: " + dupBuild.Error);
        var dupInfo = PackageInspector.Inspect(dupBuild.OutputPath!);
        Check(dupInfo.Entries.GroupBy(e => e.Id).All(g => g.Count() == 1), "no duplicate entries in the built package");
        Check(PackageValidator.Validate(dupBuild.OutputPath!).Passed, "package built from such a project validates");
    }

    private sealed class SyncProgress : IProgress<JobProgress>
    {
        private readonly List<JobProgress> _list;
        public SyncProgress(List<JobProgress> list) => _list = list;
        public void Report(JobProgress value) { lock (_list) _list.Add(value); }
    }

    private static void PasscodeTests()
    {
        const string pass = "AbCdEfGhIjKlMnOpQrStUvWxYz012345";
        var tree = new Tree();
        tree.Files["eboot.bin"] = Bytes(21, 200_000);
        tree.Files["sce_sys/param.sfo"] = MakeSfo(GameId, "Passcode Test", "gd");
        string pkg = BuildGame("passcode", tree, pass);

        var plain = PackageInspector.Inspect(pkg);
        Eq(plain.KeyState, KeyState.FakeKey, "fake key recovered without passcode");
        Check(plain.CanExtractFiles, "extractable without passcode");
        var with = PackageInspector.Inspect(pkg, pass);
        Eq(with.KeyState, KeyState.Passcode, "passcode accepted");
        Eq(with.Passcode, pass, "passcode reported");
        var wrong = PackageInspector.Inspect(pkg, "00000000000000000000000000000001");
        Eq(wrong.KeyState, KeyState.FakeKey, "wrong passcode falls back to fake key");

        using (var p = Ps4Package.Open(pkg))
        {
            var k1 = p.ResolveKey();
            var k2 = p.ResolveKey(pass);
            Check(k1.Ekpfs!.AsSpan().SequenceEqual(k2.Ekpfs), "both routes give the same EKPFS");
            var k3 = p.ResolveKey(null, k1.Ekpfs);
            Eq(k3.State, KeyState.SuppliedKey, "explicit EKPFS accepted");
            var bad = new byte[32];
            Eq(p.ResolveKey(null, bad).State, KeyState.FakeKey, "bad EKPFS ignored");
        }
        var ex = Extractor.Extract(pkg, Path.Combine(Dir("out"), "passcode"), new ExtractOptions { WriteGp4 = true });
        Check(ex.Succeeded, "extract: " + ex.Error);
        CompareTree(tree, ex, "passcode extract");
        // Without the passcode the project falls back to zeros; with it the passcode is kept
        Eq(Gp4Writer.Load(ex.Gp4Path!).volume.Package.Passcode, Ps4Package.ZeroPasscode, "gp4 passcode unknown → zeros");
        var ex2 = Extractor.Extract(pkg, Path.Combine(Dir("out"), "passcode2"), new ExtractOptions { WriteGp4 = true, Passcode = pass });
        Eq(Gp4Writer.Load(ex2.Gp4Path!).volume.Package.Passcode, pass, "gp4 passcode kept");
    }

    private static void OutputLayoutTests()
    {
        string a = Dir("layout", "A"), b = Dir("layout", "B"), dest = Path.Combine(_root, "layout", "dest");
        PackageInfo P(string path, string title, string titleId, PackageKind kind, string ver) => new()
        {
            Path = path, Title = title, TitleId = titleId, Kind = kind, AppVersion = ver, Format = PackageFormat.Ps4,
            ContentId = $"UP0000-{titleId}_00-0000000000000000", Region = "US",
        };
        var p1 = P(Path.Combine(a, "game.pkg"), "Game", "CUSA00001", PackageKind.Game, "01.00");
        var p2 = P(Path.Combine(a, "update.pkg"), "Game", "CUSA00001", PackageKind.Patch, "01.05");
        var p3 = P(Path.Combine(b, "game.pkg"), "Game", "CUSA00001", PackageKind.Game, "01.00");
        var p4 = P(Path.Combine(b, "dlc.pkg"), "Game DLC", "CUSA00001", PackageKind.Dlc, "");
        var all = new[] { p2, p1, p3, p4 };

        var next = OutputPlanner.Resolve(all, new OutputPlan { Destination = DestinationMode.NextToSource, Layout = FolderLayout.SubfolderPerPackage });
        Eq(next.First(x => x.Package == p1).OutputDirectory, Path.Combine(a, "game"), "next to source / subfolder");
        Eq(next.First(x => x.Package == p3).OutputDirectory, Path.Combine(b, "game"), "same name in another folder is independent");

        var chosen = OutputPlanner.Resolve(all, new OutputPlan { Destination = DestinationMode.ChosenFolder, ChosenFolder = dest, Layout = FolderLayout.SubfolderPerPackage });
        Eq(chosen.First(x => x.Package == p1).OutputDirectory, Path.Combine(dest, "game"), "chosen / subfolder");
        Eq(chosen.First(x => x.Package == p3).OutputDirectory, Path.Combine(dest, "game (2)"), "name clash inside one batch is numbered");
        Check(chosen.Select(x => x.OutputDirectory).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 4, "all output folders distinct");

        var templ = OutputPlanner.Resolve(all, new OutputPlan { Destination = DestinationMode.ChosenFolder, ChosenFolder = dest, FolderTemplate = "{title} [{title_id}] [{type}]" });
        Eq(Path.GetFileName(templ.First(x => x.Package == p2).OutputDirectory), "Game [CUSA00001] [Update]", "template folder name");

        var shared = OutputPlanner.Resolve(all, new OutputPlan { Destination = DestinationMode.ChosenFolder, ChosenFolder = dest, Layout = FolderLayout.Shared });
        Check(shared.All(x => x.OutputDirectory == dest), "shared layout: everything in the destination");
        Check(shared[0].Package.Kind == PackageKind.Game && shared[^1].Package.Kind == PackageKind.Dlc, "shared layout order: game first, DLC last");
        Check(shared.FindIndex(x => x.Package == p2) > shared.FindIndex(x => x.Package == p1), "update after its game");

        var sharedNext = OutputPlanner.Resolve(all, new OutputPlan { Destination = DestinationMode.NextToSource, Layout = FolderLayout.Shared });
        Eq(sharedNext.First(x => x.Package == p4).OutputDirectory, b, "shared next to source: the source's own folder");

        Directory.CreateDirectory(Path.Combine(dest, "game"));
        File.WriteAllText(Path.Combine(dest, "game", "x.txt"), "x");
        var fresh = OutputPlanner.Resolve(new[] { p1 }, new OutputPlan { Destination = DestinationMode.ChosenFolder, ChosenFolder = dest, NewFolderIfExists = true });
        Eq(fresh[0].OutputDirectory, Path.Combine(dest, "game (2)"), "existing non-empty folder → new folder when asked");
        var merge = OutputPlanner.Resolve(new[] { p1 }, new OutputPlan { Destination = DestinationMode.ChosenFolder, ChosenFolder = dest });
        Eq(merge[0].OutputDirectory, Path.Combine(dest, "game"), "existing folder reused by default");
        Check(merge[0].Note != null, "existing folder is flagged");

        bool threw = false;
        try { OutputPlanner.Resolve(all, new OutputPlan { Destination = DestinationMode.ChosenFolder }); } catch (ArgumentException) { threw = true; }
        Check(threw, "chosen folder is required");
    }

    private static void SelectiveAndPolicies()
    {
        string pkg = GamePkg();
        var tree = _gameTree!;
        string dir = Path.Combine(Dir("out"), "selective");
        var ex = Extractor.Extract(pkg, dir, new ExtractOptions { Only = new[] { "sce_module", "data/one.bin", "sce_sys/param.sfo" } });
        Check(ex.Succeeded, "selective extract: " + ex.Error);
        Eq(ex.FilesWritten, 4, "selective file count");
        Check(File.Exists(Path.Combine(dir, "sce_module", "libc.prx")) && !File.Exists(Path.Combine(dir, "eboot.bin")), "only selected files written");
        Check(!Directory.Exists(Path.Combine(dir, "data", "small")), "unselected folders not created");

        var sysOnly = Extractor.Extract(pkg, Path.Combine(Dir("out"), "sysonly"), new ExtractOptions { Files = false });
        Check(sysOnly.Succeeded && File.Exists(Path.Combine(sysOnly.OutputDirectory, "sce_sys", "icon0.png")) && !File.Exists(Path.Combine(sysOnly.OutputDirectory, "eboot.bin")), "metadata-only extraction");

        var raw = Extractor.Extract(pkg, Path.Combine(Dir("out"), "raw"), new ExtractOptions { Files = false, SystemEntries = false, RawEntries = true });
        Check(raw.Succeeded && Directory.GetFiles(Path.Combine(raw.OutputDirectory, "_pkg_entries")).Length == PackageInspector.Inspect(pkg).Entries.Count, "raw entry dump");

        // Existing-file policies
        string one = Path.Combine(dir, "data", "one.bin");
        File.WriteAllBytes(one, new byte[] { 1, 2, 3 });
        var skip = Extractor.Extract(pkg, dir, new ExtractOptions { Only = new[] { "data/one.bin" }, Existing = ExistingPolicy.Skip });
        Check(skip.FilesSkipped == 1 && File.ReadAllBytes(one).Length == 3, "skip keeps existing file");
        var both = Extractor.Extract(pkg, dir, new ExtractOptions { Only = new[] { "data/one.bin" }, Existing = ExistingPolicy.KeepBoth });
        Check(both.Succeeded && File.ReadAllBytes(one).Length == 3 && File.ReadAllBytes(Path.Combine(dir, "data", "one (2).bin")).SequenceEqual(new byte[] { 42 }), "keep both writes a numbered copy");
        var over = Extractor.Extract(pkg, dir, new ExtractOptions { Only = new[] { "data/one.bin" } });
        Check(over.Succeeded && File.ReadAllBytes(one).SequenceEqual(new byte[] { 42 }), "overwrite replaces");

        var none = Extractor.Extract(pkg, Path.Combine(Dir("out"), "none"), new ExtractOptions { Only = new[] { "does/not/exist" } });
        Eq(none.Status, ExtractStatus.Failed, "nothing selected fails clearly");

        // Cancellation leaves no partial file behind
        using var cts = new CancellationTokenSource();
        string cdir = Path.Combine(Dir("out"), "cancel");
        var cancelProgress = new CancelAfter(cts, 4 << 20);
        var cancelled = Extractor.Extract(pkg, cdir, new ExtractOptions { Threads = 1 }, cancelProgress, cts.Token);
        Eq(cancelled.Status, ExtractStatus.Cancelled, "cancel status");
        if (Directory.Exists(cdir))
        {
            var bigPath = Path.Combine(cdir, "data", "big.pak");
            Check(!File.Exists(bigPath) || new FileInfo(bigPath).Length == tree.Files["data/big.pak"].Length, "no partial file after cancel");
        }

        // Single-threaded and many-threaded extraction give the same result
        var st = Extractor.Extract(pkg, Path.Combine(Dir("out"), "threads1"), new ExtractOptions { Threads = 1 });
        CompareTree(tree, st, "single thread");
        var mt = Extractor.Extract(pkg, Path.Combine(Dir("out"), "threads16"), new ExtractOptions { Threads = 16 });
        CompareTree(tree, mt, "16 threads");
    }

    private sealed class CancelAfter : IProgress<JobProgress>
    {
        private readonly CancellationTokenSource _cts;
        private readonly long _bytes;
        public CancelAfter(CancellationTokenSource cts, long bytes) { _cts = cts; _bytes = bytes; }
        public void Report(JobProgress value) { if (value.Done >= _bytes) _cts.Cancel(); }
    }

    private static void DlcTests()
    {
        const string dlcId = "UP0000-TEST00001_00-PKGFORGETESTDLC1";
        var tree = new Tree();
        tree.Files["sce_sys/param.sfo"] = MakeSfo(dlcId, "Test DLC", "ac");
        tree.Files["sce_sys/icon0.png"] = FakePng();
        tree.Files["dlc/content.bin"] = Bytes(31, 500_000);
        string pkg = BuildGame("dlc", tree, type: VolumeType.pkg_ps4_ac_data, contentId: dlcId);
        var info = PackageInspector.Inspect(pkg);
        Eq(info.Kind, PackageKind.Dlc, "dlc kind");
        Check(info.CanExtractFiles, "dlc extractable");
        Check(PackageValidator.Validate(pkg).Passed, "dlc validates");
        var ex = Extractor.Extract(pkg, Path.Combine(Dir("out"), "dlc"), new ExtractOptions { WriteGp4 = true });
        Check(ex.Succeeded, "dlc extract: " + ex.Error);
        CompareTree(tree, ex, "dlc");
        var proj = Gp4Writer.Load(ex.Gp4Path!);
        Eq(proj.volume.Type, VolumeType.pkg_ps4_ac_data, "dlc gp4 type");
        Eq(proj.volume.Package.EntitlementKey?.Length, 32, "entitlement key recovered");
        var rb = PackageBuilder.Build(ex.Gp4Path!, Path.Combine(Dir("pkg"), "dlc-rebuilt.pkg"));
        Check(rb.Succeeded, "dlc rebuild: " + rb.Error);

        var keyTree = new Tree();
        keyTree.Files["sce_sys/param.sfo"] = MakeSfo(dlcId, "Test Unlock", "ac");
        keyTree.Files["sce_sys/icon0.png"] = FakePng();
        string keyPkg = BuildGame("dlckey", keyTree, type: VolumeType.pkg_ps4_ac_nodata, contentId: dlcId);
        var kinfo = PackageInspector.Inspect(keyPkg);
        Eq(kinfo.Kind, PackageKind.DlcKey, "unlock kind");
        Eq(kinfo.KeyState, KeyState.NoImage, "unlock has no image");
        Check(!kinfo.CanExtractFiles && kinfo.LockReason != null, "unlock explains itself");
        var kex = Extractor.Extract(keyPkg, Path.Combine(Dir("out"), "dlckey"), new ExtractOptions { WriteGp4 = true });
        Check(kex.Succeeded && File.Exists(Path.Combine(kex.OutputDirectory, "sce_sys", "param.sfo")), "unlock extracts metadata: " + kex.Error);
        Eq(Gp4Writer.Load(kex.Gp4Path!).volume.Type, VolumeType.pkg_ps4_ac_nodata, "unlock gp4 type");
        var krb = Rebuilder.Rebuild(keyPkg, Path.Combine(Dir("pkg"), "dlckey-rebuilt.pkg"), new RebuildOptions());
        Check(krb.Succeeded, "unlock rebuild: " + krb.Error);
    }

    private static void RebuildTests()
    {
        string pkg = GamePkg();
        var tree = _gameTree!;
        string overlay = Dir("overlay");
        Directory.CreateDirectory(Path.Combine(overlay, "data", "mods"));
        File.WriteAllBytes(Path.Combine(overlay, "eboot.bin"), Bytes(77, 1_000_000));
        File.WriteAllBytes(Path.Combine(overlay, "data", "mods", "new.bin"), Bytes(78, 12_345));
        string icon = Path.Combine(_root, "icon-new.png");
        File.WriteAllBytes(icon, FakePng().Concat(new byte[] { 1, 2, 3 }).ToArray());

        const string newId = "EP1234-TEST00002_00-REBUILTREBUILT00";
        var opt = new RebuildOptions { NewContentId = newId, OverlayFolder = overlay, IconFile = icon };
        opt.SfoChanges["TITLE"] = "Rebuilt Title";
        opt.SfoChanges["APP_VER"] = "01.07";
        opt.SfoChanges["PARENTAL_LEVEL"] = null;
        var log = new List<string>();
        var r = Rebuilder.Rebuild(pkg, Path.Combine(Dir("pkg"), "rebuilt-edit.pkg"), opt, null, log.Add);
        Check(r.Succeeded, "rebuild with edits: " + r.Error);
        Check(r.WorkDirectory == null, "work folder removed");
        Check(!Directory.GetDirectories(Path.Combine(_root, "pkg"), ".pkgforge-work-*").Any(), "no work folder left behind");

        var info = PackageInspector.Inspect(r.OutputPath!);
        Eq(info.ContentId, newId, "new content id");
        Eq(info.TitleId, "TEST00002", "title id follows content id");
        Eq(info.Title, "Rebuilt Title", "new title");
        Eq(info.AppVersion, "01.07", "new app ver");
        Eq(info.Region, "EU", "new region");
        Check(info.Sfo.All(f => f.Name != "PARENTAL_LEVEL"), "key removed");
        Check(PackageValidator.Validate(r.OutputPath!).Passed, "edited package validates");

        var ex = Extractor.Extract(r.OutputPath!, Path.Combine(Dir("out"), "rebuilt-edit"), new ExtractOptions());
        Check(ex.Succeeded, "extract edited: " + ex.Error);
        Check(File.ReadAllBytes(Path.Combine(ex.OutputDirectory, "eboot.bin")).AsSpan().SequenceEqual(Bytes(77, 1_000_000)), "overlay replaced a file");
        Check(File.ReadAllBytes(Path.Combine(ex.OutputDirectory, "data", "mods", "new.bin")).AsSpan().SequenceEqual(Bytes(78, 12_345)), "overlay added a file");
        Check(File.ReadAllBytes(Path.Combine(ex.OutputDirectory, "sce_sys", "icon0.png")).Length == 67, "icon replaced");
        CompareTree(tree, ex, "untouched files after edit", t => t is not ("eboot.bin" or "sce_sys/param.sfo" or "sce_sys/icon0.png"));

        var bad = Rebuilder.Rebuild(pkg, Path.Combine(Dir("pkg"), "bad.pkg"), new RebuildOptions { NewContentId = "nope" });
        Check(!bad.Succeeded && bad.Error!.Contains("content ID"), "bad content id refused");
        var keep = Rebuilder.Rebuild(pkg, Path.Combine(Dir("pkg"), "keep.pkg"), new RebuildOptions { KeepWorkDirectory = true, WorkDirectory = Path.Combine(_root, "keepwork") });
        Check(keep.Succeeded && Directory.Exists(Path.Combine(_root, "keepwork", "sce_sys")), "work folder kept on request");
    }

    /// <summary>Makes an update-shaped package with the raw engine, which the public builder (rightly) refuses.</summary>
    private static string BuildPatch(string name, Tree tree)
    {
        string src = Dir("src", name);
        string gp4 = tree.WriteProject(src, new Gp4Settings { Type = VolumeType.pkg_ps4_patch, ContentId = GameId });
        var project = Gp4Writer.Load(gp4);
        Eq(project.volume.Type, VolumeType.pkg_ps4_patch, "patch project type");
        var (errors, _) = PackageBuilder.Validate(project, src);
        Check(errors.Count == 1 && errors[0].Contains("Merge update into base"), "public builder refuses updates with advice");
        var props = new PkgProperties
        {
            ContentId = GameId, VolumeType = VolumeType.pkg_ps4_patch, Passcode = Ps4Package.ZeroPasscode,
            TimeStamp = DateTime.UtcNow, RootDir = PfsProperties.BuildFSTree(project, src),
        };
        string output = Path.Combine(Dir("pkg"), name + ".pkg");
        new PkgBuilder(props).Write(output, _ => { });
        return output;
    }

    private static void MergeTests()
    {
        string basePkg = GamePkg();
        var baseTree = _gameTree!;

        var u1 = new Tree();
        u1.Files["eboot.bin"] = Bytes(101, 2_000_000);
        u1.Files["data/patch1.bin"] = Bytes(102, 50_000);
        u1.Files["data/small/f0001.dat"] = Bytes(103, 777);
        u1.Files["sce_sys/param.sfo"] = MakeSfo(GameId, "PkgForge Test: Game™", "gp", "01.02");
        u1.Files["sce_sys/changeinfo/changeinfo.xml"] = Encoding.UTF8.GetBytes("<changeinfo>1.02</changeinfo>");
        var u2 = new Tree();
        u2.Files["eboot.bin"] = Bytes(111, 2_500_000);
        u2.Files["data/patch2.bin"] = Bytes(112, 60_000);
        u2.Files["sce_sys/param.sfo"] = MakeSfo(GameId, "PkgForge Test: Game™", "gp", "01.05");
        string p1 = BuildPatch("update102", u1), p2 = BuildPatch("update105", u2);

        var i1 = PackageInspector.Inspect(p1);
        Eq(i1.Kind, PackageKind.Patch, "update recognised");
        Eq(i1.AppVersion, "01.02", "update version");
        var patchEx = Extractor.Extract(p1, Path.Combine(Dir("out"), "update102"), new ExtractOptions { WriteGp4 = true });
        Check(patchEx.Succeeded, "update extracts: " + patchEx.Error);
        Eq(Gp4Writer.Load(patchEx.Gp4Path!).volume.Type, VolumeType.pkg_ps4_patch, "update gp4 keeps its type");
        var refuse = Rebuilder.Rebuild(p1, Path.Combine(Dir("pkg"), "x.pkg"), new RebuildOptions());
        Check(!refuse.Succeeded && refuse.Error!.Contains("Merge"), "update rebuild refused with advice");

        // Deliberately pass the updates newest-first: they must still be applied in version order
        var r = Rebuilder.Merge(basePkg, new[] { p2, p1 }, Path.Combine(Dir("pkg"), "merged.pkg"), new RebuildOptions());
        Check(r.Succeeded, "merge: " + r.Error);
        var info = PackageInspector.Inspect(r.OutputPath!);
        Eq(info.Kind, PackageKind.Game, "merged is a game");
        Eq(info.Category, "gd", "merged category");
        Eq(info.AppVersion, "01.05", "merged version is the newest update's");
        Eq(info.ContentId, GameId, "merged content id");
        Check(info.Sfo.Any(f => f.Name == "APP_TYPE"), "keys only in the base are kept");
        Check(PackageValidator.Validate(r.OutputPath!).Passed, "merged validates");
        var ex = Extractor.Extract(r.OutputPath!, Path.Combine(Dir("out"), "merged"), new ExtractOptions());
        Check(ex.Succeeded, "extract merged: " + ex.Error);
        string o = ex.OutputDirectory;
        Check(File.ReadAllBytes(Path.Combine(o, "eboot.bin")).AsSpan().SequenceEqual(Bytes(111, 2_500_000)), "newest eboot wins");
        Check(File.ReadAllBytes(Path.Combine(o, "data", "patch1.bin")).AsSpan().SequenceEqual(Bytes(102, 50_000)), "file from first update present");
        Check(File.ReadAllBytes(Path.Combine(o, "data", "patch2.bin")).AsSpan().SequenceEqual(Bytes(112, 60_000)), "file from second update present");
        Check(File.ReadAllBytes(Path.Combine(o, "data", "small", "f0001.dat")).AsSpan().SequenceEqual(Bytes(103, 777)), "base file replaced by update");
        Check(File.ReadAllBytes(Path.Combine(o, "data", "big.pak")).AsSpan().SequenceEqual(baseTree.Files["data/big.pak"]), "untouched base file intact");
        CompareTree(baseTree, ex, "merged base files", t => t is not ("eboot.bin" or "data/small/f0001.dat" or "sce_sys/param.sfo" or "sce_sys/changeinfo/changeinfo.xml"));

        var wrong = Rebuilder.Merge(p1, new[] { p2 }, Path.Combine(Dir("pkg"), "x2.pkg"), new RebuildOptions());
        Check(!wrong.Succeeded && wrong.Error!.Contains("not a game"), "update as base refused");

        // Shared-folder batch extraction gives the same patched tree
        var infos = new[] { p2, basePkg, p1 }.Select(p => PackageInspector.Inspect(p)).ToList();
        string sharedDir = Path.Combine(Dir("out"), "shared");
        var plan = OutputPlanner.Resolve(infos, new OutputPlan { Destination = DestinationMode.ChosenFolder, ChosenFolder = sharedDir, Layout = FolderLayout.Shared });
        Eq(plan[0].Package.Kind, PackageKind.Game, "shared: base first");
        foreach (var step in plan)
            Check(Extractor.Extract(step.Package.Path, step.OutputDirectory, new ExtractOptions()).Succeeded, "shared extract step");
        Check(File.ReadAllBytes(Path.Combine(sharedDir, "eboot.bin")).AsSpan().SequenceEqual(Bytes(111, 2_500_000)), "shared overlay: newest eboot wins");
    }

    private static void DamagedInputs()
    {
        string pkg = GamePkg();
        string dir = Dir("damaged");

        string truncated = Path.Combine(dir, "truncated.pkg");
        using (var s = File.OpenRead(pkg))
        using (var d = File.Create(truncated))
        {
            var buf = new byte[3 * 1024 * 1024];
            s.ReadExactly(buf);
            d.Write(buf);
        }
        var t = PackageInspector.Inspect(truncated);
        Eq(t.Error, null, "truncated still inspects");
        Check(t.IsTruncated && !t.CanExtractFiles, "truncated flagged");
        Eq(t.Title, "PkgForge Test: Game™", "truncated metadata readable");
        Check(t.Warnings.Any(w => w.Contains("smaller than its header")), "truncated warning");
        var tex = Extractor.Extract(truncated, Path.Combine(dir, "t-out"), new ExtractOptions());
        Eq(tex.Status, ExtractStatus.MetadataOnly, "truncated extracts metadata only");
        Check(File.Exists(Path.Combine(tex.OutputDirectory, "sce_sys", "param.sfo")), "truncated metadata written");
        Check(!PackageValidator.Validate(truncated).Passed, "truncated fails validation");
        bool threw = false;
        try { PackageBrowser.List(truncated); } catch (PackageFormatException) { threw = true; }
        Check(threw, "browsing truncated explains itself");

        string garbage = Path.Combine(dir, "garbage.pkg");
        File.WriteAllBytes(garbage, Bytes(5, 100_000));
        var g = PackageInspector.Inspect(garbage);
        Check(g.Error != null && g.Format == PackageFormat.Unknown, "garbage rejected");
        Eq(Extractor.Extract(garbage, Path.Combine(dir, "g-out"), new ExtractOptions()).Status, ExtractStatus.Failed, "garbage extract fails");

        string tiny = Path.Combine(dir, "tiny.pkg");
        File.WriteAllBytes(tiny, new byte[] { 0x7F, (byte)'C', (byte)'N', (byte)'T', 0, 0 });
        Check(PackageInspector.Inspect(tiny).Error != null, "tiny file rejected");
        string empty = Path.Combine(dir, "empty.pkg");
        File.WriteAllBytes(empty, Array.Empty<byte>());
        Check(PackageInspector.Inspect(empty).Error != null, "empty file rejected");
        Check(PackageInspector.Inspect(Path.Combine(dir, "missing.pkg")).Error != null, "missing file reported");

        // A header that parses but points at nonsense must not crash
        string broken = Path.Combine(dir, "broken.pkg");
        byte[] bytes = File.ReadAllBytes(pkg)[..(2 * 1024 * 1024)];
        new Random(9).NextBytes(bytes.AsSpan(0x2000, 0x3000));
        File.WriteAllBytes(broken, bytes);
        var b = PackageInspector.Inspect(broken);
        Check(b.Error != null || b.Warnings.Count > 0 || !b.CanExtractFiles, "corrupt body handled");

        // One flipped byte in the image is caught by validation
        string flipped = Path.Combine(dir, "flipped.pkg");
        File.Copy(pkg, flipped, true);
        using (var f = new FileStream(flipped, FileMode.Open, FileAccess.ReadWrite))
        {
            f.Position = f.Length - 5_000_000;
            int v = f.ReadByte();
            f.Position--;
            f.WriteByte((byte)(v ^ 0xFF));
        }
        var rep = PackageValidator.Validate(flipped);
        Check(!rep.Passed && rep.Items.Any(i => i.Name == "PFS Image Digest" && i.Outcome == ValidationOutcome.Failed), "bit flip detected by image digest");

        // Simulated retail lock: no passcode and no fake key → locked, metadata still available
        string locked = Path.Combine(dir, "locked.pkg");
        File.Copy(pkg, locked, true);
        using (var p = Ps4Package.Open(pkg))
        using (var f = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite))
        {
            // Destroy the key digests so no candidate key can be confirmed
            var keys = p.FindEntry(EntryId.ENTRY_KEYS)!;
            f.Position = keys.DataOffset + 32;
            f.Write(new byte[32 * 7]);
        }
        var l = PackageInspector.Inspect(locked);
        Eq(l.KeyState, KeyState.Locked, "locked state");
        Check(!l.CanExtractFiles && l.LockReason!.Contains("retail-encrypted"), "locked reason given");
        var lex = Extractor.Extract(locked, Path.Combine(dir, "l-out"), new ExtractOptions { WriteGp4 = true });
        Eq(lex.Status, ExtractStatus.MetadataOnly, "locked extracts metadata only");
        Check(lex.Gp4Path == null, "no project for a locked package");
        using (var p = Ps4Package.Open(pkg))
        {
            var key = p.ResolveKey();
            var lex2 = Extractor.Extract(locked, Path.Combine(dir, "l-out2"), new ExtractOptions { Ekpfs = key.Ekpfs });
            Eq(lex2.Status, ExtractStatus.MetadataOnly, "a key that cannot be confirmed is not used");
        }
    }

    /// <summary>Synthetic PS5 containers following the public layout notes; checks identification and metadata paths.</summary>
    private static void Ps5Synthetic()
    {
        string dir = Dir("ps5");
        const string cid = "UP9000-PPSA99999_00-HELLOWORLD000001";
        string json = "{\"titleId\":\"PPSA99999\",\"contentId\":\"" + cid + "\",\"contentVersion\":\"01.002.003\",\"masterVersion\":\"01.00\"," +
                      "\"requiredSystemSoftwareVersion\":\"0x0700000000000000\",\"applicationCategoryType\":0," +
                      "\"versionFileUri\":\"https://example.invalid/PPSA99999_00/abc-version.xml\"," +
                      "\"localizedParameters\":{\"defaultLanguage\":\"en-US\",\"en-US\":{\"titleName\":\"Hello PS5\"},\"ja-JP\":{\"titleName\":\"こんにちは\"}}," +
                      "\"pubtools\":{\"creationDate\":\"2026-01-02\"}}";
        byte[] cnt = MakeCnt(cid, 0x20, new (uint, byte[], bool)[]
        {
            (0x1200, FakePng(), false),
            (0x2000, Encoding.UTF8.GetBytes(json), false),
            (0x0400, new byte[0x400], true),
        });

        byte[] Fih(byte signing, long imageSize, bool withCnt)
        {
            var file = new byte[0x10000 + imageSize + (withCnt ? cnt.Length : 0)];
            file[0] = 0x7F; file[1] = (byte)'F'; file[2] = (byte)'I'; file[3] = (byte)'H';
            file[5] = signing;
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(6), 3);
            BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(0x10), 0x10000);
            BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(0x18), (ulong)imageSize);
            BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(0x58), (ulong)(0x10000 + imageSize));
            if (withCnt) cnt.CopyTo(file, 0x10000 + imageSize);
            return file;
        }

        string debug = Path.Combine(dir, "debug.pkg");
        File.WriteAllBytes(debug, Fih(0x00, 0x20000, true));
        var d = PackageInspector.Inspect(debug);
        Eq(d.Error, null, "ps5 debug inspects");
        Eq(d.Format, PackageFormat.Ps5, "ps5 format");
        Eq(d.Title, "Hello PS5", "ps5 title");
        Eq(d.TitleId, "PPSA99999", "ps5 title id");
        Eq(d.ContentId, cid, "ps5 content id");
        Eq(d.AppVersion, "01.002.003", "ps5 content version");
        Eq(d.SystemVersion, "7.00", "ps5 firmware");
        Eq(d.Kind, PackageKind.Game, "ps5 kind");
        Eq(d.Signing, "Debug (fPKG)", "ps5 signing");
        Eq(d.KeyState, KeyState.Unsupported, "ps5 debug state");
        Check(d.Icon != null, "ps5 icon");
        Check(!d.CanExtractFiles && d.LockReason != null, "ps5 explains what it cannot do");
        Eq(d.SfoValue("versionFileUri"), "https://example.invalid/PPSA99999_00/abc-version.xml", "ps5 version uri exposed");
        Eq(d.PlatformName, "PS5", "platform name");
        var dex = Extractor.Extract(debug, Path.Combine(dir, "debug-out"), new ExtractOptions());
        Eq(dex.Status, ExtractStatus.MetadataOnly, "ps5 extracts metadata only");
        Check(File.Exists(Path.Combine(dex.OutputDirectory, "sce_sys", "param.json")) && File.Exists(Path.Combine(dex.OutputDirectory, "sce_sys", "icon0.png")), "ps5 metadata files written");
        Check(!File.Exists(Path.Combine(dex.OutputDirectory, "sce_sys", "license.dat")), "encrypted ps5 entry not written");
        Check(PackageValidator.Validate(debug).Items.Count >= 3, "ps5 structural validation");

        string retail = Path.Combine(dir, "retail.pkg");
        File.WriteAllBytes(retail, Fih(0x80, 0x20000, true));
        var r = PackageInspector.Inspect(retail);
        Eq(r.Signing, "Retail", "ps5 retail signing");
        Eq(r.KeyState, KeyState.Locked, "ps5 retail locked");
        Check(r.LockReason!.Contains("only the console"), "ps5 retail reason");

        // Split set: part 0 has no CNT, the _sc part carries it
        string part0 = Path.Combine(dir, "game_0.pkg"), sc = Path.Combine(dir, "game_sc.pkg");
        File.WriteAllBytes(part0, Fih(0x80, 0x20000, false));
        File.WriteAllBytes(sc, cnt);
        var s = PackageInspector.Inspect(part0);
        Eq(s.Title, "Hello PS5", "split part reads title from _sc");
        Eq(s.MetadataSource, sc, "split metadata source");
        Check(s.Warnings.Any(w => w.Contains("split")), "split warning");
        var scInfo = PackageInspector.Inspect(sc);
        Eq(scInfo.Format, PackageFormat.Ps5, "_sc identified as PS5");
        Eq(scInfo.Title, "Hello PS5", "_sc title");
        Eq(PackageInspector.Identify(GamePkg()), PackageFormat.Ps4, "PS4 CNT still PS4");

        // Later parts of a split set borrow their details from the first part
        string set0 = Path.Combine(dir, "set_0.pkg"), set1 = Path.Combine(dir, "set_1.pkg"), set2 = Path.Combine(dir, "set_2.pkg");
        File.WriteAllBytes(set0, Fih(0x00, 0x20000, true));
        File.WriteAllBytes(set1, Bytes(41, 70_000));
        File.WriteAllBytes(set2, Bytes(42, 50_000));
        var p2 = PackageInspector.Inspect(set2);
        Eq(p2.Error, null, "split part is not an error");
        Eq(p2.Title, "Hello PS5", "split part shows the set's title");
        Eq(p2.Signing, "Split part 3 of 3", "split part numbering");
        Check(!p2.CanExtractFiles && p2.LockReason!.Contains("Join the parts"), "split part explains what to do");
        Check(PackageInspector.Inspect(Path.Combine(dir, "lonely_1.pkg")) is { Error: not null } || !File.Exists(Path.Combine(dir, "lonely_1.pkg")), "no first part, no borrowing");
        string lonely = Path.Combine(dir, "lonely_1.pkg");
        File.WriteAllBytes(lonely, Bytes(43, 1000));
        Check(PackageInspector.Inspect(lonely).Error != null, "a stray _1 file without its first part is still reported");

        // PS5 patch (0x23) and delta update
        const string pcid = "UP9000-PPSA99999_00-HELLOWORLD000001";
        byte[] patchCnt = MakeCnt(pcid, 0x23, new (uint, byte[], bool)[] { (0x2000, Encoding.UTF8.GetBytes(json), false) });
        BinaryPrimitives.WriteUInt32BigEndian(patchCnt.AsSpan(0x78), 0x43440000);
        string dp = Path.Combine(dir, "game-DP.pkg");
        File.WriteAllBytes(dp, patchCnt);
        var dpi = PackageInspector.Inspect(dp);
        Eq(dpi.Format, PackageFormat.Ps5, "0x23 CNT is PS5");
        Eq(dpi.Kind, PackageKind.Patch, "delta is an update");
        Eq(dpi.Signing, "Delta update", "delta labelled");
        Check(dpi.LockReason!.Contains("only the changes"), "delta explained");
        string merged = Path.Combine(dir, "merged.pkg");
        var mergedBytes = Fih(0x80, 0x20000, false).Concat(patchCnt).ToArray();
        File.WriteAllBytes(merged, mergedBytes);
        Eq(PackageInspector.Inspect(merged).Kind, PackageKind.Patch, "finalized 0x23 package is an update");

        // PPSA title in a PS4 container is reported as such
        var ps4ForPs5 = new PackageInfo { Format = PackageFormat.Ps4, TitleId = "PPSA01234" };
        Eq(ps4ForPs5.PlatformName, "PS5 (PS4 container)", "PPSA in CNT");
    }

    /// <summary>
    /// Builds a real PS5 debug package with the engine's own builder (Kraken-compressed inner image)
    /// and checks that PkgForge inspects, lists and extracts it byte for byte.
    /// </summary>
    private static void Ps5FakeRoundTrip()
    {
        string dir = Dir("ps5fake");
        const string cid = "UP9000-PPSA99998_00-PKGFORGEPS5TEST0";
        var files = new Dictionary<string, byte[]>
        {
            ["eboot.bin"] = Bytes(301, 2_500_000),
            ["data/big.bin"] = Bytes(302, 70 * 1024 * 1024 + 123, compressible: true),
            ["data/random.bin"] = Bytes(303, 5 * 1024 * 1024 + 7),
            ["data/one.bin"] = new byte[] { 7 },
            ["data/deep/a/b/c.txt"] = Encoding.UTF8.GetBytes("hello from a PS5 fake package"),
        };
        string json = "{\"titleId\":\"PPSA99998\",\"contentId\":\"" + cid + "\",\"contentVersion\":\"01.000.000\",\"masterVersion\":\"01.00\"," +
                      "\"applicationCategoryType\":0,\"applicationDrmType\":\"standard\",\"localizedParameters\":{\"defaultLanguage\":\"en-US\",\"en-US\":{\"titleName\":\"PS5 Round Trip\"}}}";
        string pkg = Path.Combine(dir, "ps5-fake.pkg");
        var inner = files.Select(kv => new ProsperoPkgTool.Containers.ProsperoInnerImageAssembler.InnerFile { Path = "/" + kv.Key, Data = kv.Value }).ToList();
        ProsperoPkgTool.Containers.ProsperoDebugPackageBuilder.Build(inner, new ProsperoPkgTool.Containers.DebugPackageBuildOptions
        {
            OutputPath = pkg,
            ContentId = cid,
            Passcode = Ps5FakePackageDefault,
            ParamJson = Encoding.UTF8.GetBytes(json),
            Compression = ProsperoPkgTool.Containers.ProsperoInnerCompressionMode.Auto,
            SkipFreeSpaceCheck = true,
            SweepStaleTempWorkspaces = false,
            TempDirectory = Dir("ps5fake", "tmp"),
            FakeSignModules = false,
            InjectRightSprx = false,
        });
        Check(File.Exists(pkg) && new FileInfo(pkg).Length < 40L * 1024 * 1024, "engine built a compressed PS5 package");

        var info = PackageInspector.Inspect(pkg);
        Eq(info.Error, null, "ps5 fake inspects");
        Eq(info.Format, PackageFormat.Ps5, "ps5 fake format");
        Eq(info.Signing, "Debug (fPKG)", "ps5 fake signing");
        Eq(info.KeyState, KeyState.Passcode, "ps5 fake opens with the default passcode");
        Check(info.CanExtractFiles && info.LockReason == null, "ps5 fake is extractable");
        Eq(info.Title, "PS5 Round Trip", "ps5 fake title");

        var root = PackageBrowser.List(pkg);
        var flat = PackageBrowser.Flatten(root).ToList();
        Check(flat.Any(n => n.Path == "data/deep/a/b/c.txt" && n.Size == 29), "ps5 browse finds nested file");
        Check(flat.Any(n => n.Path == "data/big.bin" && n.Size == files["data/big.bin"].Length), "ps5 browse sizes");

        void Same(ExtractResult ex, string label, Func<string, bool>? which = null)
        {
            int bad = 0;
            foreach (var (target, data) in files)
            {
                if (which != null && !which(target)) continue;
                string path = Path.Combine(ex.OutputDirectory, target.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(data)) { bad++; Failures.Add($"{label}: {target} differs or is missing"); }
            }
            if (bad > 0) _failed++; else _passed++;
            Check(!Directory.EnumerateFiles(ex.OutputDirectory, "*" + Extractor.PartialSuffix, SearchOption.AllDirectories).Any(), label + ": no partial files left");
        }

        var one = Extractor.Extract(pkg, Path.Combine(dir, "one"), new ExtractOptions { Threads = 1 });
        Eq(one.Status, ExtractStatus.Completed, "ps5 extract single thread: " + one.Error + string.Join(";", one.Warnings));
        Same(one, "ps5 single thread");
        Check(File.Exists(Path.Combine(one.OutputDirectory, "sce_sys", "param.json")), "ps5 param.json extracted");
        var many = Extractor.Extract(pkg, Path.Combine(dir, "many"), new ExtractOptions { Threads = 8 });
        Same(many, "ps5 eight threads");

        var only = Extractor.Extract(pkg, Path.Combine(dir, "only"), new ExtractOptions { Only = new[] { "data/deep" } });
        Check(only.Succeeded && only.FilesWritten == 1, "ps5 selective extraction");
        Same(only, "ps5 selective", t => t.StartsWith("data/deep/"));

        // Existing files: skip keeps them, keep-both numbers, a failed overwrite never deletes the original
        string keepDir = Path.Combine(dir, "many");
        string oneBin = Path.Combine(keepDir, "data", "one.bin");
        File.WriteAllBytes(oneBin, new byte[] { 1, 2 });
        var skip = Extractor.Extract(pkg, keepDir, new ExtractOptions { Only = new[] { "data/one.bin" }, Existing = ExistingPolicy.Skip });
        Check(skip.FilesSkipped == 1 && File.ReadAllBytes(oneBin).Length == 2, "ps5 skip keeps existing");
        var both = Extractor.Extract(pkg, keepDir, new ExtractOptions { Only = new[] { "data/one.bin" }, Existing = ExistingPolicy.KeepBoth });
        Check(both.Succeeded && File.ReadAllBytes(Path.Combine(keepDir, "data", "one (2).bin")).SequenceEqual(new byte[] { 7 }), "ps5 keep both");

        // Cancelling part-way leaves no partial file behind
        using (var cts = new CancellationTokenSource())
        {
            var cancelled = Extractor.Extract(pkg, Path.Combine(dir, "cancel"), new ExtractOptions { Threads = 2 }, new CancelAfter(cts, 20 << 20), cts.Token);
            Eq(cancelled.Status, ExtractStatus.Cancelled, "ps5 cancel status");
            string big = Path.Combine(dir, "cancel", "data", "big.bin");
            Check(!File.Exists(big) || new FileInfo(big).Length == files["data/big.bin"].Length, "ps5 cancel: no truncated file");
            Check(!Directory.Exists(Path.Combine(dir, "cancel")) || !Directory.EnumerateFiles(Path.Combine(dir, "cancel"), "*" + Extractor.PartialSuffix, SearchOption.AllDirectories).Any(), "ps5 cancel: partial files removed");
        }

        // A wrong supplied passcode still falls back to the default one
        Eq(PackageInspector.Inspect(pkg, "ABCDEFGHIJKLMNOPQRSTUVWXYZ012345").KeyState, KeyState.Passcode, "wrong passcode falls back to default");
        // Truncated copy: metadata only, no crash
        string cut = Path.Combine(dir, "cut.pkg");
        using (var src = File.OpenRead(pkg)) using (var dst = File.Create(cut)) { var buf = new byte[600_000]; src.ReadExactly(buf); dst.Write(buf); }
        var cutInfo = PackageInspector.Inspect(cut);
        Check(cutInfo.Error == null && !cutInfo.CanExtractFiles, "truncated ps5 fake is not offered for extraction");
    }

    private const string Ps5FakePackageDefault = "00000000000000000000000000000000";

    private static byte[] MakeCnt(string contentId, uint contentType, (uint Id, byte[] Data, bool Encrypted)[] entries)
    {
        const int table = 0x2A80;
        int dataStart = 0x3000;
        int total = dataStart + entries.Sum(e => (e.Data.Length + 15) & ~15);
        total = (total + 0xFFFF) & ~0xFFFF;
        var cnt = new byte[total];
        cnt[0] = 0x7F; cnt[1] = (byte)'C'; cnt[2] = (byte)'N'; cnt[3] = (byte)'T';
        cnt[5] = 2; cnt[7] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(cnt.AsSpan(0x0C), 0x0C);
        BinaryPrimitives.WriteUInt32BigEndian(cnt.AsSpan(0x10), (uint)entries.Length);
        BinaryPrimitives.WriteUInt32BigEndian(cnt.AsSpan(0x18), table);
        Encoding.ASCII.GetBytes(contentId).CopyTo(cnt, 0x40);
        BinaryPrimitives.WriteUInt32BigEndian(cnt.AsSpan(0x74), contentType);
        int pos = dataStart;
        for (int i = 0; i < entries.Length; i++)
        {
            var e = cnt.AsSpan(table + i * 0x20, 0x20);
            BinaryPrimitives.WriteUInt32BigEndian(e, entries[i].Id);
            BinaryPrimitives.WriteUInt32BigEndian(e[8..], entries[i].Encrypted ? 0x80000000 : 0x08000000);
            BinaryPrimitives.WriteUInt32BigEndian(e[16..], (uint)pos);
            BinaryPrimitives.WriteUInt32BigEndian(e[20..], (uint)entries[i].Data.Length);
            entries[i].Data.CopyTo(cnt, pos);
            pos += (entries[i].Data.Length + 15) & ~15;
        }
        return cnt;
    }

    private static void LibraryTests()
    {
        string pkg = GamePkg();
        string lib = Dir("library");
        string sub = Dir("library", "sub");
        File.Copy(pkg, Path.Combine(lib, "a.pkg"), true);
        File.Copy(Path.Combine(_root, "pkg", "passcode.pkg"), Path.Combine(sub, "b.pkg"), true);
        File.WriteAllText(Path.Combine(lib, "notes.txt"), "x");
        File.WriteAllBytes(Path.Combine(lib, "junk.pkg"), new byte[10]);

        Eq(PackageScanner.Expand(new[] { lib }, recursive: false).Count, 2, "scan flat");
        var files = PackageScanner.Expand(new[] { lib, Path.Combine(lib, "a.pkg") }, recursive: true);
        Eq(files.Count, 3, "scan recursive without duplicates");
        var infos = PackageScanner.InspectAll(files);
        Eq(infos.Count(i => i.Error == null), 2, "two readable packages");

        string csv = PackageExport.ToCsv(infos);
        Check(csv.Split('\n')[0].StartsWith("File,Title,TitleId") && csv.Contains("TEST00001"), "csv export");
        string jsonText = PackageExport.ToJson(infos, includeDetails: true);
        using (var doc = System.Text.Json.JsonDocument.Parse(jsonText))
            Eq(doc.RootElement.GetArrayLength(), 3, "json export");

        var plans = PackageRenamer.Plan(infos, "{title_id} - {title} v{app_ver}");
        var good = plans.Where(p => !p.Unchanged).ToList();
        Eq(good.Count, 2, "two renames planned");
        Check(plans.Any(p => p.Unchanged && p.Problem != null), "unreadable file left alone");
        Eq(Path.GetFileName(good[0].NewPath), "TEST00001 - PkgForge Test- Game v01.00.pkg", "rename target");
        var (renamed, errors) = PackageRenamer.Apply(plans);
        Check(renamed == 2 && errors.Count == 0 && File.Exists(good[0].NewPath), "renames applied");
        // Two packages that expand to the same name in one folder get numbered
        File.Copy(good[0].NewPath, Path.Combine(lib, "copy.pkg"), true);
        var again = PackageRenamer.Plan(PackageScanner.InspectAll(PackageScanner.Expand(new[] { lib }, false)).Where(i => i.Error == null), "{title_id} - {title} v{app_ver}");
        Check(again.Count(p => p.Unchanged) == 1 && again.Any(p => p.NewPath.EndsWith(" (2).pkg")), "clash numbered: " + string.Join(", ", again.Select(p => Path.GetFileName(p.NewPath))));

        // Split parts
        string parts = Dir("parts");
        byte[] whole = File.ReadAllBytes(pkg);
        int cut1 = whole.Length / 3, cut2 = 2 * whole.Length / 3;
        File.WriteAllBytes(Path.Combine(parts, "game_0.pkg"), whole[..cut1]);
        File.WriteAllBytes(Path.Combine(parts, "game_1.pkg"), whole[cut1..cut2]);
        File.WriteAllBytes(Path.Combine(parts, "game_2.pkg"), whole[cut2..]);
        var found = PartJoiner.FindParts(Path.Combine(parts, "game_1.pkg"));
        Eq(found.Count, 3, "parts found from any member");
        Check(PackageInspector.Inspect(found[0]).IsTruncated, "first part alone is flagged incomplete");
        string joined = PartJoiner.DefaultOutput(found);
        Eq(Path.GetFileName(joined), "game.pkg", "joined name");
        var (ok, message) = PartJoiner.Join(found, joined);
        Check(ok && message.StartsWith("Joined 3 parts into"), "join: " + message);
        Check(SHA256.HashData(File.ReadAllBytes(joined)).AsSpan().SequenceEqual(SHA256.HashData(whole)), "joined file identical to the original");
        Eq(PartJoiner.FindParts(pkg).Count, 0, "ordinary file has no parts");
    }

    /// <summary>Builds a small, varied set of demo packages (used for screenshots and manual testing).</summary>
    private static int MakeSamples(string outDir, string iconDir)
    {
        _root = Path.GetFullPath(outDir);
        Directory.CreateDirectory(_root);
        byte[] Icon(string name) { string f = Path.Combine(iconDir, name + ".png"); return File.Exists(f) ? File.ReadAllBytes(f) : FakePng(); }
        string Make(string file, string contentId, string title, string category, string ver, VolumeType type, string icon, int payloadMb, bool raw = false)
        {
            var t = new Tree();
            t.Files["sce_sys/param.sfo"] = MakeSfo(contentId, title, category, ver);
            t.Files["sce_sys/icon0.png"] = Icon(icon);
            if (type != VolumeType.pkg_ps4_ac_nodata)
            {
                t.Files["eboot.bin"] = Bytes(file.GetHashCode(), 900_000);
                t.Files["sce_module/libc.prx"] = Bytes(3, 300_000);
                for (int i = 0; i < payloadMb; i++) t.Files[$"data/level{i:D2}.pak"] = Bytes(i + 50, 1 << 20, compressible: true);
                t.Files["data/config/settings.ini"] = Encoding.UTF8.GetBytes("[game]\nquality=high\n");
            }
            string src = Path.Combine(_root, "_src", Path.GetFileNameWithoutExtension(file));
            string gp4 = t.WriteProject(src, new Gp4Settings { Type = type, ContentId = contentId, CreationDate = "2026-11-02 09:30:00" });
            string output = Path.Combine(_root, file);
            if (raw)
            {
                var project = Gp4Writer.Load(gp4);
                var props = new PkgProperties { ContentId = contentId, VolumeType = type, Passcode = Ps4Package.ZeroPasscode, TimeStamp = DateTime.UtcNow, RootDir = PfsProperties.BuildFSTree(project, src) };
                new PkgBuilder(props).Write(output, _ => { });
            }
            else
            {
                var r = PackageBuilder.Build(gp4, output);
                if (!r.Succeeded) Console.WriteLine("FAILED " + file + ": " + r.Error);
            }
            return output;
        }
        const string a = "UP4096-CUSA41001_00-STARFALLODYSSEY0", b = "EP2204-CUSA52718_00-NEONDRIFTLEGENDS";
        string game = Make("Starfall Odyssey.pkg", a, "Starfall Odyssey", "gd", "01.00", VolumeType.pkg_ps4_app, "starfall", 9);
        Make("Starfall Odyssey update 1.04.pkg", a, "Starfall Odyssey", "gp", "01.04", VolumeType.pkg_ps4_patch, "starfall", 3, raw: true);
        Make("Starfall Odyssey - Nebula Pack.pkg", "UP4096-CUSA41001_00-NEBULAPACK000001", "Starfall Odyssey: Nebula Pack", "ac", "01.00", VolumeType.pkg_ps4_ac_data, "nebula", 2);
        Make("Starfall unlock key.pkg", "UP4096-CUSA41001_00-SOUNDTRACKUNLOCK", "Starfall Odyssey: Soundtrack Unlock", "ac", "01.00", VolumeType.pkg_ps4_ac_nodata, "nebula", 0);
        Make("EP2204-CUSA52718_00-NEONDRIFTLEGENDS-A0102-V0100.pkg", b, "Neon Drift Legends", "gd", "01.02", VolumeType.pkg_ps4_app, "neon", 6);
        Make("Pixel Garden.pkg", "JP0177-CUSA33090_00-PIXELGARDEN00001", "Pixel Garden", "gd", "01.00", VolumeType.pkg_ps4_app, "garden", 4);

        // A retail-style locked package: same container, keys that cannot be confirmed
        string locked = Path.Combine(_root, "Crimson Tide (retail).pkg");
        string lockedSrc = Make("_tmp.pkg", "UP9000-CUSA60555_00-CRIMSONTIDE00001", "Crimson Tide", "gd", "01.00", VolumeType.pkg_ps4_app, "crimson", 5);
        File.Move(lockedSrc, locked, true);
        using (var p = Ps4Package.Open(locked))
        {
            long offset = p.FindEntry(EntryId.ENTRY_KEYS)!.DataOffset + 32;
            p.Dispose();
            using var f = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite);
            f.Position = offset;
            f.Write(new byte[32 * 7]);
        }

        // A synthetic PS5 debug package with metadata and artwork
        const string cid = "UP9000-PPSA70412_00-AURORALINE000001";
        string json = "{\"titleId\":\"PPSA70412\",\"contentId\":\"" + cid + "\",\"contentVersion\":\"01.003.000\",\"masterVersion\":\"01.00\"," +
                      "\"requiredSystemSoftwareVersion\":\"0x0900000000000000\",\"sdkVersion\":\"0x0900000000000000\",\"applicationCategoryType\":0,\"applicationDrmType\":\"standard\"," +
                      "\"localizedParameters\":{\"defaultLanguage\":\"en-US\",\"en-US\":{\"titleName\":\"Aurora Line\"}},\"pubtools\":{\"creationDate\":\"2026-10-18\"}}";
        byte[] cnt = MakeCnt(cid, 0x20, new (uint, byte[], bool)[] { (0x1200, Icon("aurora"), false), (0x2000, Encoding.UTF8.GetBytes(json), false), (0x0400, new byte[0x400], true) });
        long image = 6 << 20;
        var ps5 = new byte[0x10000 + image + cnt.Length];
        ps5[0] = 0x7F; ps5[1] = (byte)'F'; ps5[2] = (byte)'I'; ps5[3] = (byte)'H'; ps5[5] = 0x80;
        BinaryPrimitives.WriteUInt16LittleEndian(ps5.AsSpan(6), 3);
        BinaryPrimitives.WriteUInt64LittleEndian(ps5.AsSpan(0x10), 0x10000);
        BinaryPrimitives.WriteUInt64LittleEndian(ps5.AsSpan(0x18), (ulong)image);
        BinaryPrimitives.WriteUInt64LittleEndian(ps5.AsSpan(0x58), (ulong)(0x10000 + image));
        cnt.CopyTo(ps5, 0x10000 + image);
        File.WriteAllBytes(Path.Combine(_root, "Aurora Line (PS5).pkg"), ps5);

        Directory.Delete(Path.Combine(_root, "_src"), true);
        Console.WriteLine("Samples written to " + _root + (File.Exists(game) ? "" : " (with errors)"));
        return 0;
    }

    private static (int Code, string Out, string Err) Cli(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        int code = new PkgForge.Core.Cli.CliApp(o, e, interactive: false).Run(args);
        return (code, o.ToString(), e.ToString());
    }

    private static void CliTests()
    {
        string pkg = GamePkg();
        string dir = Dir("cli");
        string a = Path.Combine(dir, "a.pkg"), b = Path.Combine(dir, "b.pkg");
        File.Copy(pkg, a, true);
        File.Copy(Path.Combine(_root, "pkg", "dlc.pkg"), b, true);

        var r = Cli("info", a);
        Check(r.Code == 0 && r.Out.Contains("TEST00001") && r.Out.Contains("extractable"), "cli info: " + r.Out + r.Err);
        r = Cli("info", a, "--json", "--details");
        using (var doc = System.Text.Json.JsonDocument.Parse(r.Out))
            Eq(doc.RootElement[0].GetProperty("titleId").GetString(), "TEST00001", "cli info json");
        r = Cli("entries", a);
        Check(r.Code == 0 && r.Out.Contains("param.sfo"), "cli entries");
        r = Cli("list", a);
        Check(r.Code == 0 && r.Out.Contains("data/big.pak") && r.Out.Contains("files,"), "cli list");
        r = Cli("validate", a, "--verbose");
        Check(r.Code == 0 && r.Out.Contains("checks passed") && r.Out.Contains("[ok  ]"), "cli validate: " + r.Out);

        r = Cli("extract", dir, "--dry-run");
        Check(r.Code == 0 && r.Out.Contains(Path.Combine(dir, "a")) && r.Out.Contains(Path.Combine(dir, "b")), "cli dry run next to source: " + r.Out);
        string outDir = Path.Combine(dir, "out");
        r = Cli("extract", a, b, "--out", outDir, "--name", "{title_id} {type}", "--gp4");
        Check(r.Code == 0, "cli extract: " + r.Out + r.Err);
        Check(File.Exists(Path.Combine(outDir, "TEST00001 Game", "eboot.bin")) && File.Exists(Path.Combine(outDir, "TEST00001 DLC", "dlc", "content.bin")), "cli extract layout");
        Check(File.Exists(Path.Combine(outDir, "TEST00001 Game", "Project.gp4")), "cli extract gp4");
        r = Cli("extract", a, "--out", Path.Combine(dir, "sel"), "--layout", "shared", "--only", "sce_module");
        Check(r.Code == 0 && File.Exists(Path.Combine(dir, "sel", "sce_module", "libc.prx")) && !File.Exists(Path.Combine(dir, "sel", "eboot.bin")), "cli shared + only");
        r = Cli("extract", a, "--layout", "bogus");
        Eq(r.Code, 2, "cli bad option is a usage error");

        r = Cli("build", Path.Combine(outDir, "TEST00001 Game", "Project.gp4"), "--out", Path.Combine(dir, "built.pkg"));
        Check(r.Code == 0 && File.Exists(Path.Combine(dir, "built.pkg")), "cli build: " + r.Out + r.Err);
        r = Cli("rebuild", a, "--out", Path.Combine(dir, "re.pkg"), "--title", "CLI Title", "--set", "APP_VER=01.09");
        Check(r.Code == 0, "cli rebuild: " + r.Out + r.Err);
        r = Cli("info", Path.Combine(dir, "re.pkg"));
        Check(r.Out.Contains("CLI Title") && r.Out.Contains("01.09"), "cli rebuild applied");
        r = Cli("merge", a, Path.Combine(_root, "pkg", "update102.pkg"), "--out", Path.Combine(dir, "merged.pkg"));
        Check(r.Code == 0 && File.Exists(Path.Combine(dir, "merged.pkg")), "cli merge: " + r.Out + r.Err);

        string sfo = Path.Combine(outDir, "TEST00001 Game", "sce_sys", "param.sfo");
        r = Cli("sfo", "set", sfo, "TITLE=From CLI");
        Check(r.Code == 0 && r.Out.Contains("From CLI"), "cli sfo set");
        r = Cli("sfo", "set", sfo, "APP_VER=waytoolongvalue");
        Eq(r.Code, 1, "cli sfo rejects oversize value");

        r = Cli("export", dir, "--csv", Path.Combine(dir, "list.csv"), "--json", Path.Combine(dir, "list.json"));
        Check(r.Code == 0 && File.ReadAllText(Path.Combine(dir, "list.csv")).Contains("TEST00001"), "cli export");
        Check(File.Exists(Path.Combine(dir, "list.json")) && File.ReadAllText(Path.Combine(dir, "list.json")).Contains("TEST00001"), "cli export json goes to the named file");
        Check(!File.Exists("true"), "no stray file from option parsing");
        r = Cli("rename", a, "--dry-run", "--name", "{title_id}-{region}");
        Check(r.Code == 0 && r.Out.Contains("TEST00001-US.pkg") && File.Exists(a), "cli rename dry run");
        r = Cli("help");
        Check(r.Code == 0 && r.Out.Contains("extract") && r.Out.Contains("merge"), "cli help");
        r = Cli("help", "extract");
        Check(r.Out.Contains("--layout shared"), "cli help topic");
        r = Cli("nonsense");
        Eq(r.Code, 2, "cli unknown command");
        r = Cli("info", Path.Combine(dir, "missing.pkg"));
        Eq(r.Code, 2, "cli missing file");
        Check(PkgForge.Core.Cli.CliApp.IsCommand("extract") && !PkgForge.Core.Cli.CliApp.IsCommand("game.pkg"), "command detection");

        // Offline parts of the online module
        var q = PkgForge.Core.Online.OnlineQuery.Parse("cusa00001");
        Check(q != null && q.TitleId == "CUSA00001" && !q.IsPs5, "query parse title id");
        var q2 = PkgForge.Core.Online.OnlineQuery.Parse("EP9000-PPSA01234_00-0000000000000000");
        Check(q2 != null && q2.TitleId == "PPSA01234" && q2.IsPs5 && q2.Region == "EU", "query parse content id");
        Check(PkgForge.Core.Online.OnlineQuery.Parse("hello") == null, "query rejects junk");
        Eq(PkgForge.Core.Online.OnlineClient.Ps4UpdateXmlUrl("CUSA00001"),
            "http://gs-sec.ww.np.dl.playstation.net/plo/np/CUSA00001/1123f23c1f00810a5e43fcb409ada7823bc5ad21b357817e314b6c4832cf6f9f/CUSA00001-ver.xml", "ps4 update url");
        Eq(PkgForge.Core.Online.OnlineClient.TmdbUrl("CUSA07408"),
            "https://tmdb.np.dl.playstation.net/tmdb2/CUSA07408_00_FE5A72034118C5540B68C3A10C7D8B874FA672FC/CUSA07408_00.json", "tmdb url");
        Check(PkgForge.Core.Online.OnlineClient.IsSonyHost("gs2.ww.prod.dl.playstation.net") && !PkgForge.Core.Online.OnlineClient.IsSonyHost("evil.example.com")
              && !PkgForge.Core.Online.OnlineClient.IsSonyHost("playstation.net.evil.com"), "host allow-list");
        using var client = new PkgForge.Core.Online.OnlineClient();
        var bad = client.GetUpdatesFromLinkAsync("https://example.com/x.json").GetAwaiter().GetResult();
        Check(bad.Error != null && bad.Error.Contains("Sony"), "non-Sony link refused without any request");
        var ps5 = client.GetUpdatesAsync(new PkgForge.Core.Online.OnlineQuery { TitleId = "PPSA01234", IsPs5 = true }).GetAwaiter().GetResult();
        Check(ps5.Error != null && ps5.HistoryUrl == "https://prosperopatches.com/PPSA01234", "ps5 without address explains and links out");
        var up = new PkgForge.Core.Online.UpdatePackage { ContentId = "UP9000-CUSA07408_00-00000000GODOFWAR", Version = "01.36" };
        up.Pieces.Add(new PkgForge.Core.Online.UpdatePiece { Url = "http://gs2.ww.prod.dl.playstation.net/x/UP9000-CUSA07408_00-00000000GODOFWAR-A0136-V0100_0.pkg" });
        Eq(up.SuggestedFileName, "UP9000-CUSA07408_00-00000000GODOFWAR-A0136-V0100.pkg", "download file name");
    }

    /// <summary>Builds packages across a 512 KiB body boundary to prove the chunk-hash sizing never under-allocates.</summary>
    private static void PlaygoSizing()
    {
        // Sweep payload sizes; any under-allocation makes the engine throw during the build
        int built = 0;
        foreach (int kb in new[] { 1, 300, 449, 450, 451, 452, 460, 700, 900, 1500 })
        {
            var tree = new Tree();
            tree.Files["eboot.bin"] = Bytes(kb, 4096);
            tree.Files["sce_sys/param.sfo"] = MakeSfo(GameId, "Sizing", "gd");
            // pic1.png is an entry, so it grows the package body rather than the image
            tree.Files["sce_sys/pic1.png"] = Bytes(kb + 1, kb * 1024);
            string src = Dir("src", "size" + kb);
            string gp4 = tree.WriteProject(src, new Gp4Settings { ContentId = GameId });
            var r = PackageBuilder.Build(gp4, Path.Combine(Dir("pkg", "sizes"), kb + ".pkg"));
            if (r.Succeeded && PackageValidator.Validate(r.OutputPath!).Passed) built++;
            else Failures.Add($"sizing {kb} KiB: {r.Error ?? "validation failed"}");
        }
        Eq(built, 10, "all body sizes build and validate");
    }

    // ------------------------------------------------------------------ new-feature tests

    private static void KeyRingTests()
    {
        // The bundled leaked keys are present and usable.
        Check(PkgForge.Core.Keys.KeyRing.BundledKeys.Count >= 3, "bundled keys present");
        Check(PkgForge.Core.Keys.KeyRing.BundledKeys.Any(k => k.Keyset == LibOrbisPkg.Util.RSAKeyset.FakeKeyset), "fake key bundled");
        Check(PkgForge.Core.Keys.KeyRing.BundledKeys.Any(k => k.Keyset == LibOrbisPkg.Util.RSAKeyset.PkgDerivedKey3Keyset), "dk3 key bundled");

        // The community key database resolves a content ID.
        PkgForge.Core.Keys.KeyRing.SetEntries(new[]
        {
            new PkgForge.Core.Keys.KeyEntry(GameId, Ps4Package.ZeroPasscode, null, "test"),
        });
        var found = PkgForge.Core.Keys.KeyRing.Find(GameId);
        Check(found != null && found.Passcode == Ps4Package.ZeroPasscode, "community key found");
        Check(PkgForge.Core.Keys.KeyRing.Find("UP0000-NOPE00001_00-PKGFORGETESTNOPE") == null, "unknown id not found");

        // A package built with a known passcode resolves through the community database.
        string pkg = BuildGame("keyring", GameTree(), passcode: Ps4Package.ZeroPasscode);
        var info = PackageInspector.Inspect(pkg);
        Check(info.CanExtractFiles, "keyring package extractable");
        PkgForge.Core.Keys.KeyRing.SetEntries(null);
    }

    private static void SourceRegistryTests()
    {
        var reg = PkgForge.Core.Online.SourceRegistry.Sources;
        Check(PkgForge.Core.Online.SourceRegistry.IsAllowed("orbispatches.com"), "orbispatches allowed");
        Check(PkgForge.Core.Online.SourceRegistry.IsAllowed("www.orbispatches.com"), "orbispatches subdomain allowed");
        Check(PkgForge.Core.Online.SourceRegistry.IsAllowed("prosperopatches.com"), "prosperopatches allowed");
        Check(PkgForge.Core.Online.SourceRegistry.IsAllowed("gs-sec.ww.np.dl.playstation.net"), "sony allowed");
        Check(!PkgForge.Core.Online.SourceRegistry.IsAllowed("example.com"), "unknown host refused");

        var orbis = reg.First(s => s.Id == "orbispatches");
        Eq(orbis.Tag, PkgForge.Core.Online.SourceTag.Unofficial, "orbispatches tagged unofficial");
        var sony = reg.First(s => s.Id == "sony");
        Eq(sony.Tag, PkgForge.Core.Online.SourceTag.Official, "sony tagged official");

        // Extra hosts can be added and removed.
        PkgForge.Core.Online.SourceRegistry.AddExtraHost("crackwatch.example");
        Check(PkgForge.Core.Online.SourceRegistry.IsAllowed("crackwatch.example"), "extra host allowed");
        Check(PkgForge.Core.Online.SourceRegistry.RemoveExtraHost("crackwatch.example"), "extra host removed");
        Check(!PkgForge.Core.Online.SourceRegistry.IsAllowed("crackwatch.example"), "removed extra host refused");

        // A disabled source is refused.
        PkgForge.Core.Online.SourceRegistry.Configure(null, new[] { "orbispatches" });
        Check(!PkgForge.Core.Online.SourceRegistry.IsAllowed("orbispatches.com"), "disabled source refused");
        PkgForge.Core.Online.SourceRegistry.Configure(null, null);
        Check(PkgForge.Core.Online.SourceRegistry.IsAllowed("orbispatches.com"), "re-enabled source allowed");

        // Search URLs are built from the template.
        string? search = PkgForge.Core.Online.SourceRegistry.SearchUrlFor(orbis, "CUSA00001");
        Check(search != null && search.Contains("CUSA00001"), "search url built");
    }

    private static void RetailSigningTests()
    {
        // A retail-signed build uses the retail keyset when one is supplied.
        PkgForge.Core.Keys.KeyRing.RetailKeyset = LibOrbisPkg.Util.RSAKeyset.FakeKeyset;
        var tree = GameTree();
        string src = Dir("src", "retail");
        string gp4 = tree.WriteProject(src, new Gp4Settings
        {
            Type = VolumeType.pkg_ps4_app, ContentId = GameId, Passcode = Ps4Package.ZeroPasscode,
            CreationDate = "2024-03-05 10:20:30", VolumeTimestampUtc = new DateTime(2024, 3, 5, 10, 20, 30, DateTimeKind.Utc),
        });
        string retail = Path.Combine(Dir("pkg"), "retail.pkg");
        var r = PackageBuilder.Build(gp4, retail, signing: PkgForge.Core.Keys.SigningMode.Retail);
        Check(r.Succeeded, "retail build: " + r.Error);
        Check(PackageValidator.Validate(retail).Passed, "retail package validates");
        var info = PackageInspector.Inspect(retail);
        Check(info.CanExtractFiles, "retail package extractable");

        // Fake and retail builds of the same project both succeed and read back.
        string fake = Path.Combine(Dir("pkg"), "fake.pkg");
        var rf = PackageBuilder.Build(gp4, fake, signing: PkgForge.Core.Keys.SigningMode.Fake);
        Check(rf.Succeeded, "fake build: " + rf.Error);
        Check(PackageValidator.Validate(fake).Passed, "fake package validates");
        PkgForge.Core.Keys.KeyRing.RetailKeyset = null;
    }

    private static void StandaloneUpdateTests()
    {
        if (!PkgForge.Core.Build.StandaloneUpdateBuilder.IsAvailable)
        {
            // The orbis-pub-cmd tool is not bundled in the test output; skip without failing.
            Console.WriteLine("  (standalone update skipped: orbis-pub-cmd not found)");
            return;
        }
        // Build a base game, then a standalone update tied to it.
        string basePkg = GamePkg();
        var updTree = new Tree();
        updTree.Files["eboot.bin"] = Bytes(50, 200_000);
        updTree.Files["sce_sys/param.sfo"] = MakeSfo(GameId, "PkgForge Test: Game™", "gp", appVer: "01.05");
        updTree.Files["sce_sys/icon0.png"] = FakePng();
        string updSrc = Dir("src", "standalone-upd");
        string updGp4 = updTree.WriteProject(updSrc, new Gp4Settings
        {
            Type = VolumeType.pkg_ps4_patch, ContentId = GameId, Passcode = Ps4Package.ZeroPasscode,
            CreationDate = "2024-03-06 10:20:30", VolumeTimestampUtc = new DateTime(2024, 3, 6, 10, 20, 30, DateTimeKind.Utc),
        });
        var r = PkgForge.Core.Build.StandaloneUpdateBuilder.Build(new PkgForge.Core.Build.StandaloneUpdateOptions
        {
            BasePackage = basePkg,
            UpdateProject = updGp4,
            Output = Path.Combine(Dir("pkg"), "standalone-upd.pkg"),
        });
        Check(r.Succeeded, "standalone update: " + r.Error);
        if (r.Succeeded)
        {
            var info = PackageInspector.Inspect(r.OutputPath!);
            Eq(info.Kind, PackageKind.Patch, "standalone update kind");
            Check(info.CanExtractFiles, "standalone update extractable");
        }
    }

    private static void Ps5ContainerTests()
    {
        // Folder backend: an unpacked application folder is detected, listed and extracted.
        string folder = Dir("ps5container", "app");
        Directory.CreateDirectory(Path.Combine(folder, "sce_sys"));
        File.WriteAllBytes(Path.Combine(folder, "eboot.bin"), Bytes(1, 4096));
        File.WriteAllBytes(Path.Combine(folder, "sce_sys", "param.sfo"), Bytes(2, 512));
        File.WriteAllBytes(Path.Combine(folder, "sce_sys", "icon0.png"), FakePng());
        Eq(PackageInspector.Identify(folder), PackageFormat.Folder, "folder detected");
        using (var container = PkgForge.Core.Ps5.Ps5Container.TryOpen(folder, out string? folderError))
        {
            Check(container != null, "folder container opens: " + folderError);
            if (container != null)
            {
                Eq(container.FormatId, "folder", "folder format id");
                var entries = container.ListEntries();
                Eq(entries.Count, 3, "folder lists three files");
                Check(entries.Any(e => e.Path == "eboot.bin"), "folder lists eboot.bin");
                Check(entries.Any(e => e.Path == "sce_sys/param.sfo"), "folder lists sce_sys/param.sfo");
                string outDir = Dir("ps5container", "out");
                container.ExtractTo(outDir);
                Check(File.Exists(Path.Combine(outDir, "eboot.bin")), "folder extraction writes eboot.bin");
                Check(File.Exists(Path.Combine(outDir, "sce_sys", "param.sfo")), "folder extraction writes sce_sys/param.sfo");
            }
        }

        // FFPFSC backend: a PFSC container is detected and decoded.
        string pfsc = Path.Combine(Dir("ps5container"), "image.ffpfsc");
        WritePfscContainer(pfsc);
        Eq(PackageInspector.Identify(pfsc), PackageFormat.Ffpfsc, "ffpfsc detected");
        using (var container = PkgForge.Core.Ps5.Ps5Container.TryOpen(pfsc, out string? pfscError))
        {
            Check(container != null, "ffpfsc container opens: " + pfscError);
            if (container != null) Eq(container.FormatId, "ffpfsc", "ffpfsc format id");
        }

        // exFAT backend: a raw exFAT image is detected.
        string exfat = Path.Combine(Dir("ps5container"), "image.exfat");
        WriteExFatImage(exfat);
        Eq(PackageInspector.Identify(exfat), PackageFormat.ExFat, "exfat detected");
        using (var container = PkgForge.Core.Ps5.Ps5Container.TryOpen(exfat, out string? exfatError))
        {
            Check(container != null, "exfat container opens: " + exfatError);
            if (container != null) Eq(container.FormatId, "exfat", "exfat format id");
        }

        // UFS2 backend: an FFPKG/UFS2 image is detected.
        string ffpkg = Path.Combine(Dir("ps5container"), "image.ffpkg");
        WriteUfs2Image(ffpkg);
        Eq(PackageInspector.Identify(ffpkg), PackageFormat.Ffpkg, "ffpkg detected");
        using (var container = PkgForge.Core.Ps5.Ps5Container.TryOpen(ffpkg, out string? ffpkgError))
        {
            Check(container != null, "ffpkg container opens: " + ffpkgError);
            if (container != null) Eq(container.FormatId, "ffpkg", "ffpkg format id");
        }
    }

    /// <summary>Writes a minimal PFSC container wrapping a small payload.</summary>
    private static void WritePfscContainer(string path)
    {
        const int block = 0x10000;
        byte[] payload = Bytes(7, block);
        using var ms = new MemoryStream();
        long dataStart = 0x10000;
        ms.Position = dataStart;
        ms.Write(payload);
        ms.Position = 0;
        var w = new BinaryWriter(ms);
        w.Write(0x43534650); w.Write(0); w.Write(6); w.Write(block); w.Write((long)block);
        w.Write(0x400L); w.Write(dataStart); w.Write((long)payload.Length);
        ms.Position = 0x400;
        w.Write(dataStart); w.Write(dataStart + payload.Length);
        w.Flush();
        File.WriteAllBytes(path, ms.ToArray());
    }

    /// <summary>Writes a minimal exFAT image: a boot sector plus a root directory with one file.</summary>
    private static void WriteExFatImage(string path)
    {
        int sector = 512;
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
        // Boot sector (sector 0).
        ms.Write(new byte[sector]);
        ms.Position = 3; w.Write("EXFAT   "u8.ToArray());
        ms.Position = 0x0B; w.Write((long)2);            // FAT offset (sector 2)
        ms.Position = 0x15; w.Write((long)3);            // cluster heap offset (sector 3)
        ms.Position = 0x50; w.Write(1);                  // FAT length (1 sector)
        ms.Position = 0x68; w.Write(2u);                 // root directory cluster 2
        ms.Position = 0x6C; w.Write((byte)9);            // sector size shift -> 512
        // FAT (sector 2): cluster 2 = EOF (0xFFF7).
        ms.Position = sector * 2;
        w.Write((ushort)0xFFF7);
        ms.Write(new byte[sector - 2]);
        // Cluster heap (sector 3): root directory with one file entry "H".
        ms.Position = sector * 3;
        ms.Write(new byte[sector]);
        ms.Position = sector * 3;
        w.Write((byte)0x82);                             // file entry
        w.Write((byte)1);                                // name length 1
        ms.Position = sector * 3 + 2; w.Write("H"u8.ToArray()); // name "H"
        ms.Position = sector * 3 + 0x14; w.Write(2u);    // first cluster 2
        ms.Position = sector * 3 + 0x20; w.Write((long)5); // length 5
        ms.Write(new byte[sector - 0x28]);
        // File data (cluster 2 -> sector 4).
        ms.Position = sector * 4;
        w.Write("hello"u8.ToArray());
        ms.Write(new byte[sector - 5]);
        w.Flush();
        File.WriteAllBytes(path, ms.ToArray());
    }

    /// <summary>Writes a minimal UFS2 image: a superblock at 1024 plus a root directory inode.</summary>
    private static void WriteUfs2Image(string path)
    {
        int block = 1024;
        int inodeSize = 256;
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
        // Superblock at byte 1024.
        ms.Position = 1024;
        w.Write((uint)0x0004F553);                       // UFS2 magic
        ms.Position = 1024 + 0x18; w.Write((uint)block); // block size
        ms.Position = 1024 + 0x20; w.Write((uint)8);     // cylinder group size (blocks)
        ms.Position = 1024 + 0x2C; w.Write((uint)inodeSize); // inode size
        ms.Position = 1024 + 0x30; w.Write((uint)4);     // inodes per group
        ms.Position = 1024 + 0x38; w.Write((uint)1);     // first inode
        // Inode table starts after the superblock block. Inode 2 = root directory.
        long inodeTable = 2L * block;
        ms.Position = inodeTable + 1 * inodeSize;         // inode 2 (first inode is 1)
        w.Write((ushort)0x0010);                          // mode: directory
        ms.Position = inodeTable + 1 * inodeSize + 0x18; w.Write((ulong)block); // size
        ms.Position = inodeTable + 1 * inodeSize + 0x28; w.Write((ulong)3);     // direct block 3
        // Root directory block (block 3): one entry "f" -> inode 3.
        ms.Position = 3L * block;
        w.Write((uint)3);                                 // child inode 3
        w.Write((ushort)8);                               // entry length
        w.Write((byte)1);                                 // name length
        w.Write((byte)0x01);                              // type: regular
        w.Write("f"u8.ToArray());
        // Inode 3 (a regular file) — size 0, no blocks.
        ms.Position = inodeTable + 2 * inodeSize;
        w.Write((ushort)0x8000);                          // mode: regular
        ms.Position = inodeTable + 2 * inodeSize + 0x18; w.Write((ulong)0);
        w.Flush();
        File.WriteAllBytes(path, ms.ToArray());
    }
}
