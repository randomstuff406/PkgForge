using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using PkgForge.Core;
using PkgForge.Core.Extract;

namespace PkgForge.App.Infrastructure;

/// <summary>
/// User preferences. Stored beside the executable when the app runs portably (and the folder is
/// writable), or under %APPDATA%\PkgForge when it is installed.
/// </summary>
public sealed class Settings
{
    public string Theme { get; set; } = "auto";
    public string LibraryView { get; set; } = "list";

    public DestinationMode Destination { get; set; } = DestinationMode.NextToSource;
    public string ChosenFolder { get; set; } = "";
    public FolderLayout Layout { get; set; } = FolderLayout.SubfolderPerPackage;
    public string FolderTemplate { get; set; } = NameTemplate.DefaultFolder;
    public bool NewFolderIfExists { get; set; }
    public ExistingPolicy Existing { get; set; } = ExistingPolicy.Overwrite;
    public bool ExtractFiles { get; set; } = true;
    public bool ExtractSystem { get; set; } = true;
    public bool WriteGp4 { get; set; }
    public bool OpenFolderWhenDone { get; set; }
    public int Threads { get; set; }

    public string RenameTemplate { get; set; } = NameTemplate.DefaultRename;
    public string OutputFolder { get; set; } = "";
    public string DownloadFolder { get; set; } = "";

    /// <summary>Extra passcodes to try when opening packages (the all-zero default is always tried).</summary>
    public List<string> Passcodes { get; set; } = new();

    /// <summary>Look titles up online automatically when a package is selected. Off until the user turns it on.</summary>
    public bool AutoOnlineLookup { get; set; }
    public bool RememberLibrary { get; set; } = true;
    public List<string> Library { get; set; } = new();
    public bool ScanSubfolders { get; set; } = true;

    public double WindowWidth { get; set; } = 1320;
    public double WindowHeight { get; set; } = 820;
    public bool WindowMaximized { get; set; }

    // ------------------------------------------------------------------ keys, sources, SDK, signing

    /// <summary>Community key database: content ID → passcode / EKPFS, one per line "CID=passcode" or "CID=ekpfs".</summary>
    public List<string> KeyEntries { get; set; } = new();

    /// <summary>Retail signing key as hex (RSA-2048). Empty means "use the fake keyset".</summary>
    public string RetailKeyHex { get; set; } = "";

    /// <summary>Extra hosts the app may contact, beyond the built-in sources.</summary>
    public List<string> ExtraHosts { get; set; } = new();

    /// <summary>Ids of built-in sources the user turned off.</summary>
    public List<string> DisabledSources { get; set; } = new();

    /// <summary>Folder the leaked Sony publishing tools are looked for in. Empty means next to the exe.</summary>
    public string SdkToolsFolder { get; set; } = "";

    /// <summary>How built packages are signed by default: "fake" or "retail".</summary>
    public string DefaultSigning { get; set; } = "fake";

    // ------------------------------------------------------------------ PS5 retail package key

    /// <summary>
    /// The 32-character passcode a retail PS5 package was downloaded with. A retail package's outer
    /// PFS is keyed by the console-provisioned passcode, not the all-zero debug default, so without
    /// this the game files stay locked. Empty means "try the all-zero default".
    /// </summary>
    public string Ps5RetailPasscode { get; set; } = "";

    /// <summary>
    /// The console-provisioned pfs-image-key as 64 hex characters (32 bytes), the LibUltraPkg
    /// sidecar's <c>pfs_image_key.bin</c>. When set it is used as the outer-PFS EKPFS directly,
    /// bypassing the passcode derivation. Empty means "derive it from the passcode".
    /// </summary>
    public string Ps5PfsImageKeyHex { get; set; } = "";

    /// <summary>
    /// The outer-PFS seed as 32 hex characters (16 bytes), the sidecar's <c>pfs_image_seed.bin</c>.
    /// Only needed when the pfs-image-key is supplied and must be paired with its seed.
    /// </summary>
    public string Ps5PfsImageSeedHex { get; set; } = "";

    // ------------------------------------------------------------------ storage

    [JsonIgnore] public string FilePath { get; private set; } = "";
    [JsonIgnore] public bool IsPortable { get; private set; }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public const string PortableFileName = "PkgForge.settings.json";

    public static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "PkgForge.exe");
    public static string ExeDirectory => Path.GetDirectoryName(ExePath) ?? AppContext.BaseDirectory;
    public static string AppDataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PkgForge");

    public static Settings Load()
    {
        bool installed = Installer.IsRunningInstalled;
        string portable = Path.Combine(ExeDirectory, PortableFileName);
        string roaming = Path.Combine(AppDataDirectory, "settings.json");
        bool usePortable = !installed && (File.Exists(portable) || CanWrite(ExeDirectory));
        string path = usePortable ? portable : roaming;
        Settings s;
        try
        {
            s = File.Exists(path) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Json) ?? new Settings() : new Settings();
        }
        catch
        {
            s = new Settings();
        }
        s.FilePath = path;
        s.IsPortable = usePortable;
        s.Passcodes ??= new List<string>();
        s.Library ??= new List<string>();
        s.KeyEntries ??= new List<string>();
        s.ExtraHosts ??= new List<string>();
        s.DisabledSources ??= new List<string>();
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch
        {
            // Preferences are a convenience; never let saving them break the app
        }
    }

    private static bool CanWrite(string directory)
    {
        try
        {
            string probe = Path.Combine(directory, ".pkgforge-write-test-" + Guid.NewGuid().ToString("N")[..6]);
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public OutputPlan ToOutputPlan() => new()
    {
        Destination = Destination,
        ChosenFolder = ChosenFolder,
        Layout = Layout,
        FolderTemplate = FolderTemplate,
        NewFolderIfExists = NewFolderIfExists,
    };
}
