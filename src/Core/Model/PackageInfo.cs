namespace PkgForge.Core.Model;

/// <summary>Container format of a package file.</summary>
public enum PackageFormat
{
    Unknown,
    /// <summary>PS4 "\x7FCNT" container (also used by PS4 titles running on PS5).</summary>
    Ps4,
    /// <summary>PS5 "\x7FFIH" container.</summary>
    Ps5,
    /// <summary>PS5 FFPKG / UFS2 image.</summary>
    Ffpkg,
    /// <summary>PS5 FFPFSC compressed image.</summary>
    Ffpfsc,
    /// <summary>Raw exFAT image (a PS5 install image on an exFAT volume).</summary>
    ExFat,
    /// <summary>An unpacked PS5 application folder.</summary>
    Folder,
}

/// <summary>What a package contains, in plain terms.</summary>
public enum PackageKind
{
    Unknown,
    Game,
    Patch,
    Dlc,
    /// <summary>DLC unlock key without data (pkg_ps4_ac_nodata).</summary>
    DlcKey,
    Theme,
    App,
}

/// <summary>Whether the file contents can be decrypted on this PC.</summary>
public enum KeyState
{
    /// <summary>Not determined yet.</summary>
    Unknown,
    /// <summary>Fake-signed package; the image key can be recovered directly.</summary>
    FakeKey,
    /// <summary>The supplied or default passcode is valid.</summary>
    Passcode,
    /// <summary>An explicit EKPFS key was supplied and verified.</summary>
    SuppliedKey,
    /// <summary>The package has no file system image (e.g. a DLC unlock key).</summary>
    NoImage,
    /// <summary>Retail-encrypted: needs the package passcode or EKPFS, which only the owner has.</summary>
    Locked,
    /// <summary>The format is recognised but reading its file system is not supported.</summary>
    Unsupported,
}

public sealed class PackageEntryInfo
{
    public int Index { get; init; }
    public uint Id { get; init; }
    public string IdName { get; init; } = "";
    public string? Name { get; init; }
    public long Offset { get; init; }
    public long Size { get; init; }
    public bool Encrypted { get; init; }
    public uint KeyIndex { get; init; }
    public uint Flags1 { get; init; }
    public uint Flags2 { get; init; }
    public string DisplayName => Name ?? IdName;
}

public sealed class SfoField
{
    public string Name { get; init; } = "";
    /// <summary>"utf8", "int" or "special".</summary>
    public string Type { get; init; } = "";
    public string Value { get; init; } = "";
    public int Length { get; init; }
    public int MaxLength { get; init; }
    /// <summary>Human readable explanation of the value, when one exists.</summary>
    public string? Meaning { get; init; }
}

/// <summary>Everything PkgForge knows about one package file after a quick header read.</summary>
public sealed class PackageInfo
{
    public string Path { get; init; } = "";
    public string FileName => System.IO.Path.GetFileName(Path);
    public long FileSize { get; init; }
    public DateTime LastWriteUtc { get; init; }
    public PackageFormat Format { get; init; }

    /// <summary>Set when the file could not be parsed; other fields may be empty.</summary>
    public string? Error { get; init; }
    public List<string> Warnings { get; } = new();

    public string ContentId { get; init; } = "";
    public string TitleId { get; init; } = "";
    public string Title { get; init; } = "";
    public string Category { get; init; } = "";
    public string CategoryName { get; init; } = "";
    public PackageKind Kind { get; init; }
    public string AppVersion { get; init; } = "";
    public string Version { get; init; } = "";
    public string SystemVersion { get; init; } = "";
    public string SdkVersion { get; init; } = "";
    public string Region { get; init; } = "";
    public string CreationDate { get; init; } = "";

    public string ContentType { get; init; } = "";
    public string DrmType { get; init; } = "";
    public string ContentFlags { get; init; } = "";
    public string PkgFlags { get; init; } = "";
    public long DeclaredSize { get; init; }
    public long BodyOffset { get; init; }
    public long BodySize { get; init; }
    public long ImageOffset { get; init; }
    public long ImageSize { get; init; }
    public string HeaderDigest { get; init; } = "";
    public string ImageDigest { get; init; } = "";

    /// <summary>True when the file is shorter than its header says (partial download or one part of a split set).</summary>
    public bool IsTruncated { get; init; }
    /// <summary>True for fake-signed (homebrew / backup) packages.</summary>
    public bool IsFake { get; init; }
    public KeyState KeyState { get; init; }
    /// <summary>The passcode that was verified, if any.</summary>
    public string? Passcode { get; init; }
    /// <summary>How the contents were unlocked, when a bundled or community key did it.</summary>
    public string? KeySource { get; init; }

    public IReadOnlyList<PackageEntryInfo> Entries { get; init; } = Array.Empty<PackageEntryInfo>();
    public IReadOnlyList<SfoField> Sfo { get; init; } = Array.Empty<SfoField>();

    /// <summary>Why the contents cannot be extracted, in words, when they cannot.</summary>
    public string? LockReason { get; init; }
    /// <summary>"Retail", "Fake (fPKG)", "Debug"… as far as it can be told.</summary>
    public string Signing { get; init; } = "";
    /// <summary>For a split PS5 download: the metadata part (_sc.pkg) the details were read from.</summary>
    public string? MetadataSource { get; init; }

    /// <summary>icon0.png bytes when present and readable.</summary>
    public byte[]? Icon { get; init; }

    public bool CanExtractFiles => KeyState is KeyState.FakeKey or KeyState.Passcode or KeyState.SuppliedKey && !IsTruncated;

    public string KindName => Kind switch
    {
        PackageKind.Game => "Game",
        PackageKind.Patch => "Update",
        PackageKind.Dlc => "DLC",
        PackageKind.DlcKey => "DLC key",
        PackageKind.Theme => "Theme",
        PackageKind.App => "App",
        _ => "Unknown",
    };

    public string PlatformName => Format switch
    {
        PackageFormat.Ps4 => TitleId.StartsWith("PPSA", StringComparison.OrdinalIgnoreCase) ? "PS5 (PS4 container)" : "PS4",
        PackageFormat.Ps5 => "PS5",
        PackageFormat.Ffpkg => "PS5 (UFS2)",
        PackageFormat.Ffpfsc => "PS5 (PFSC)",
        PackageFormat.ExFat => "PS5 (exFAT)",
        PackageFormat.Folder => "PS5 (folder)",
        _ => "?",
    };

    public string SfoValue(string name) => Sfo.FirstOrDefault(f => f.Name == name)?.Value ?? "";
}
