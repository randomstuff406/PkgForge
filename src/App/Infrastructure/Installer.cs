using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PkgForge.App.Infrastructure;

public sealed class InstallOptions
{
    public bool StartMenuShortcut { get; set; } = true;
    public bool DesktopShortcut { get; set; }
    /// <summary>Adds "Open with PkgForge" and "Extract here with PkgForge" to the right-click menu of .pkg files.</summary>
    public bool ExplorerMenu { get; set; } = true;
    /// <summary>Adds the install folder to the user's PATH so "pkgforge" works in any terminal.</summary>
    public bool AddToPath { get; set; } = true;
}

/// <summary>
/// Per-user installation with no administrator rights: copies this executable to
/// %LOCALAPPDATA%\Programs\PkgForge and registers shortcuts and an uninstall entry. The same single
/// file is the portable app, the installer and the uninstaller.
/// </summary>
public static class Installer
{
    public const string AppName = "PkgForge";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PkgForge";
    private const string ShellKeyBase = @"Software\Classes\SystemFileAssociations\.pkg\shell";

    public static string InstallDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppName);

    public static string InstalledExe => Path.Combine(InstallDirectory, "PkgForge.exe");

    public static bool IsInstalled => File.Exists(InstalledExe);

    /// <summary>True when the running executable is the installed copy.</summary>
    public static bool IsRunningInstalled =>
        string.Equals(Path.GetFullPath(Settings.ExePath), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase);

    public static string Version => typeof(Installer).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    private static string StartMenuLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName + ".lnk");
    private static string DesktopLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk");

    /// <summary>Installs or updates. Returns a human-readable summary; throws on failure.</summary>
    public static string Install(InstallOptions options)
    {
        string source = Path.GetFullPath(Settings.ExePath);
        Directory.CreateDirectory(InstallDirectory);
        if (!IsRunningInstalled)
        {
            try
            {
                File.Copy(source, InstalledExe, overwrite: true);
            }
            catch (IOException e)
            {
                throw new IOException("The installed copy is in use. Close PkgForge and try again. (" + e.Message + ")");
            }
        }
        // A batch shim makes the command line wait for the app and print to the terminal
        File.WriteAllText(Path.Combine(InstallDirectory, "pkgforge.cmd"), "@echo off\r\n\"%~dp0PkgForge.exe\" %*\r\n");

        // The leaked Sony publishing tools live in a "tools" folder next to the exe (SdkTools looks
        // there); a single-file publish cannot embed programs that have to be run, so copy the folder
        // alongside the installed exe. Without it the installed copy loses standalone updates.
        CopyToolsFolder(source, InstallDirectory);

        var done = new List<string> { "Installed to " + InstallDirectory };
        if (options.StartMenuShortcut) { CreateShortcut(StartMenuLink, InstalledExe); done.Add("Start menu shortcut"); }
        else TryDelete(StartMenuLink);
        if (options.DesktopShortcut) { CreateShortcut(DesktopLink, InstalledExe); done.Add("desktop shortcut"); }

        using (var key = Registry.CurrentUser.CreateSubKey(UninstallKey))
        {
            key.SetValue("DisplayName", AppName);
            key.SetValue("DisplayVersion", Version);
            key.SetValue("Publisher", "PkgForge");
            key.SetValue("InstallLocation", InstallDirectory);
            key.SetValue("DisplayIcon", InstalledExe);
            key.SetValue("UninstallString", $"\"{InstalledExe}\" uninstall");
            key.SetValue("QuietUninstallString", $"\"{InstalledExe}\" uninstall --quiet");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            try { key.SetValue("EstimatedSize", (int)(new FileInfo(InstalledExe).Length / 1024), RegistryValueKind.DWord); } catch { }
        }

        if (options.ExplorerMenu) { SetExplorerMenu(true); done.Add("right-click menu for .pkg files"); }
        else SetExplorerMenu(false);

        if (options.AddToPath) { if (SetPath(true)) done.Add("\"pkgforge\" command (new terminals)"); }
        else SetPath(false);

        return string.Join(", ", done) + ".";
    }

    /// <summary>
    /// Copies the leaked Sony publishing tools ("tools" folder) from the source exe's directory into
    /// the install directory, so the installed copy keeps the standalone-update feature. The source
    /// folder is the one next to the running exe; when it is absent (a bare portable exe with no
    /// tools beside it) nothing is copied and the installed copy simply has no tools, which is the
    /// same state the source was in.
    /// </summary>
    private static void CopyToolsFolder(string sourceExe, string installDirectory)
    {
        string sourceTools = Path.Combine(Path.GetDirectoryName(sourceExe)!, "tools");
        if (!Directory.Exists(sourceTools)) return;
        string destTools = Path.Combine(installDirectory, "tools");
        CopyDirectory(sourceTools, destTools);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(source, destination, StringComparison.OrdinalIgnoreCase));
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            string target = file.Replace(source, destination, StringComparison.OrdinalIgnoreCase);
            File.Copy(file, target, overwrite: true);
        }
    }

    /// <summary>
    /// Removes everything Install created. The install folder is deleted by a short-lived helper after
    /// this process exits when the running executable lives inside it. Preferences are kept unless
    /// <paramref name="removeSettings"/> is set.
    /// </summary>
    public static string Uninstall(bool removeSettings)
    {
        TryDelete(StartMenuLink);
        TryDelete(DesktopLink);
        SetExplorerMenu(false);
        SetPath(false);
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false); } catch { }
        if (removeSettings)
        {
            try { if (Directory.Exists(Settings.AppDataDirectory)) Directory.Delete(Settings.AppDataDirectory, true); } catch { }
        }
        if (!Directory.Exists(InstallDirectory)) return "PkgForge was not installed; shortcuts and registry entries were cleaned up.";

        if (IsRunningInstalled)
        {
            // A running program cannot delete itself: hand the folder to cmd, which waits for us to exit
            var psi = new ProcessStartInfo("cmd.exe")
            {
                Arguments = $"/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"{InstallDirectory}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                WorkingDirectory = Path.GetTempPath(),
            };
            Process.Start(psi);
            return "PkgForge has been uninstalled. Its folder is removed as soon as this window closes.";
        }
        try
        {
            Directory.Delete(InstallDirectory, true);
            return "PkgForge has been uninstalled.";
        }
        catch (Exception e)
        {
            return "Shortcuts and registry entries were removed, but the folder could not be deleted (" + e.Message + "). Close the installed copy and delete " + InstallDirectory + ".";
        }
    }

    public static bool ExplorerMenuEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(ShellKeyBase + @"\PkgForge.Open");
            return key != null;
        }
    }

    private static void SetExplorerMenu(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                Registry.CurrentUser.DeleteSubKeyTree(ShellKeyBase + @"\PkgForge.Open", false);
                Registry.CurrentUser.DeleteSubKeyTree(ShellKeyBase + @"\PkgForge.Extract", false);
                return;
            }
            string exe = InstalledExe;
            using (var open = Registry.CurrentUser.CreateSubKey(ShellKeyBase + @"\PkgForge.Open"))
            {
                open.SetValue("", "Open with PkgForge");
                open.SetValue("Icon", exe);
                open.SetValue("MultiSelectModel", "Player");
                using var cmd = open.CreateSubKey("command");
                cmd.SetValue("", $"\"{exe}\" \"%1\"");
            }
            using (var extract = Registry.CurrentUser.CreateSubKey(ShellKeyBase + @"\PkgForge.Extract"))
            {
                extract.SetValue("", "Extract here with PkgForge");
                extract.SetValue("Icon", exe);
                using var cmd = extract.CreateSubKey("command");
                cmd.SetValue("", $"\"{exe}\" --extract-here \"%1\"");
            }
        }
        catch
        {
            // Shell integration is optional
        }
    }

    /// <summary>Adds or removes the install folder from the user PATH. Returns true when PATH now contains it.</summary>
    private static bool SetPath(bool add)
    {
        try
        {
            using var env = Registry.CurrentUser.OpenSubKey("Environment", writable: true);
            if (env == null) return false;
            string current = env.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
            var parts = current.Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
            bool has = parts.Any(p => string.Equals(p.TrimEnd('\\'), InstallDirectory, StringComparison.OrdinalIgnoreCase));
            if (add == has) return has;
            if (add) parts.Add(InstallDirectory);
            else parts.RemoveAll(p => string.Equals(p.TrimEnd('\\'), InstallDirectory, StringComparison.OrdinalIgnoreCase));
            env.SetValue("Path", string.Join(';', parts), RegistryValueKind.ExpandString);
            SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, IntPtr.Zero, "Environment", 2, 1000, out _);
            return add;
        }
        catch
        {
            return false;
        }
    }

    private static void CreateShortcut(string linkPath, string target)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            dynamic shell = Activator.CreateInstance(shellType)!;
            try
            {
                dynamic link = shell.CreateShortcut(linkPath);
                link.TargetPath = target;
                link.WorkingDirectory = Path.GetDirectoryName(target);
                link.Description = "PS4/PS5 package manager";
                link.IconLocation = target + ",0";
                link.Save();
                Marshal.FinalReleaseComObject(link);
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }
        catch
        {
            // A missing shortcut is not worth failing the installation for
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);
}
