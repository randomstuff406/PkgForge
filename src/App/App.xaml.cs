using System.IO;
using System.Windows;
using System.Windows.Threading;
using PkgForge.App.Infrastructure;
using PkgForge.App.Themes;
using PkgForge.App.Views;
using PkgForge.Core.Keys;
using PkgForge.Core.Online;
using PkgForge.Core.Ps5;
using PkgForge.Core.Sdk;

namespace PkgForge.App;

public partial class App : Application
{
    private readonly string[] _args;

    public static Settings Settings { get; private set; } = new();
    public static JobQueue Jobs { get; } = new();
    public static OnlineClient Online { get; } = new();

    public App(string[] args)
    {
        _args = args;
        DispatcherUnhandledException += OnUnhandled;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var snapshot = SnapshotOptions.Parse(_args, out string? theme, out var rest);
        // Snapshot mode starts from clean defaults and never touches the user's preferences
        Settings = snapshot != null ? new Settings() : Settings.Load();
        ThemeManager.Apply(theme ?? Settings.Theme);
        ApplySettings();

        bool extractHere = false;
        var paths = new List<string>();
        foreach (string a in rest)
        {
            if (a.Equals("--extract-here", StringComparison.OrdinalIgnoreCase)) extractHere = true;
            else if (!a.StartsWith("--", StringComparison.Ordinal)) paths.Add(a);
        }

        var window = new MainWindow(paths, extractHere, snapshot);
        MainWindow = window;
        window.Show();
    }

    /// <summary>Pushes the user's preferences into the key ring, the source allow-list, the SDK tools and the PS5 retail key.</summary>
    public static void ApplySettings()
    {
        KeyRing.SetEntries(Settings.KeyEntries
            .Select(ParseKeyEntry)
            .Where(e => e != null)
            .Select(e => e!));
        SourceRegistry.Configure(Settings.ExtraHosts, Settings.DisabledSources);
        SdkTools.ToolsFolderOverride = Settings.SdkToolsFolder.Length > 0 ? Settings.SdkToolsFolder : null;
        Ps5FakePackage.RetailEkpfs = ParseHex(Settings.Ps5PfsImageKeyHex, 32);
    }

    /// <summary>Parses a hex string into bytes, or null when it is empty or the wrong length.</summary>
    private static byte[]? ParseHex(string hex, int byteCount)
    {
        hex = hex.Trim();
        if (hex.Length == 0) return null;
        if (hex.Length != byteCount * 2) return null;
        try { return Convert.FromHexString(hex); }
        catch (FormatException) { return null; }
    }

    private static KeyEntry? ParseKeyEntry(string line)
    {
        // "CID=passcode" or "CID=ekpfs" (64 hex). A 32-char value is a passcode, a 64-char one an EKPFS.
        int eq = line.IndexOf('=');
        if (eq <= 0) return null;
        string cid = line[..eq].Trim();
        string val = line[(eq + 1)..].Trim();
        if (cid.Length != 36 || val.Length is not (32 or 64)) return null;
        return val.Length == 32
            ? new KeyEntry(cid, val, null, "settings")
            : new KeyEntry(cid, null, val, "settings");
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (Settings.FilePath.Length > 0) Settings.Save();
        Online.Dispose();
        base.OnExit(e);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Keep the app alive and tell the user what happened instead of vanishing
        e.Handled = true;
        try
        {
            string log = Path.Combine(Path.GetTempPath(), "PkgForge-error.log");
            File.AppendAllText(log, $"{DateTime.Now:u}\n{e.Exception}\n\n");
            Dialogs.Message(MainWindow, "Something went wrong", e.Exception.Message + "\n\nDetails were written to " + log, isError: true);
        }
        catch
        {
            // Last resort: nothing more can be done safely
        }
    }
}
