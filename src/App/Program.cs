using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using Microsoft.Win32.SafeHandles;
using PkgForge.App.Infrastructure;
using PkgForge.Core.Cli;

namespace PkgForge.App;

/// <summary>
/// One executable, three roles: the desktop app (no arguments, or package paths), the command-line
/// tool (first argument is a command) and the installer/uninstaller ("install" / "uninstall").
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0)
        {
            string first = args[0].ToLowerInvariant();
            if (first is "install" or "uninstall")
                return ConsoleHost.Run(host => RunInstaller(first, args.Skip(1).ToArray(), host));
            if (CliApp.IsCommand(first))
                return ConsoleHost.Run(host => new CliApp(host.Out, host.Error, host.Interactive, "pkgforge").Run(args, host.Cancellation));
        }

        var app = new App(args);
        app.InitializeComponent();
        return app.Run();
    }

    private static int RunInstaller(string verb, string[] args, ConsoleHost host)
    {
        bool quiet = args.Contains("--quiet", StringComparer.OrdinalIgnoreCase) || args.Contains("-q");
        bool unknown = args.Any(a => a is not ("--quiet" or "-q" or "--desktop" or "--no-start-menu" or "--no-shell-menu" or "--no-path" or "--purge"));
        if (unknown)
        {
            host.Say("Usage: pkgforge install [--desktop] [--no-start-menu] [--no-shell-menu] [--no-path] [--quiet]\n" +
                     "       pkgforge uninstall [--purge] [--quiet]", error: true, quiet: false);
            return CliApp.Usage;
        }
        try
        {
            if (verb == "install")
            {
                string summary = Installer.Install(new InstallOptions
                {
                    StartMenuShortcut = !args.Contains("--no-start-menu"),
                    DesktopShortcut = args.Contains("--desktop"),
                    ExplorerMenu = !args.Contains("--no-shell-menu"),
                    AddToPath = !args.Contains("--no-path"),
                });
                host.Say("PkgForge is installed. " + summary, error: false, quiet);
                return CliApp.Ok;
            }

            // Started from Windows' "Installed apps" there is no terminal: confirm with a dialog
            if (!quiet && !host.HasConsole)
            {
                var answer = MessageBox.Show("Remove PkgForge from this computer?\n\nYour preferences are kept.", "Uninstall PkgForge",
                    MessageBoxButton.OKCancel, MessageBoxImage.Question);
                if (answer != MessageBoxResult.OK) return CliApp.Failed;
            }
            string result = Installer.Uninstall(removeSettings: args.Contains("--purge"));
            host.Say(result, error: false, quiet);
            return CliApp.Ok;
        }
        catch (Exception e)
        {
            host.Say((verb == "install" ? "Installation failed: " : "Uninstall failed: ") + e.Message, error: true, quiet: false);
            return CliApp.Failed;
        }
    }
}

/// <summary>
/// Gives a windowed program working console output: uses redirected handles when present, otherwise
/// attaches to the terminal that launched it.
/// </summary>
public sealed class ConsoleHost
{
    public TextWriter Out { get; private set; } = TextWriter.Null;
    public TextWriter Error { get; private set; } = TextWriter.Null;
    /// <summary>True when writing straight to a terminal window (progress can be drawn in place).</summary>
    public bool Interactive { get; private set; }
    /// <summary>True when there is any terminal or redirected output to talk to.</summary>
    public bool HasConsole { get; private set; }
    public CancellationToken Cancellation => _cts.Token;
    private readonly CancellationTokenSource _cts = new();

    public static int Run(Func<ConsoleHost, int> body)
    {
        var host = new ConsoleHost();
        host.Attach();
        int code;
        try
        {
            code = body(host);
        }
        catch (Exception e)
        {
            host.Error.WriteLine("Unexpected error: " + e.Message);
            code = 1;
        }
        host.Out.Flush();
        host.Error.Flush();
        return code;
    }

    /// <summary>Prints to the terminal, or shows a dialog when there is none.</summary>
    public void Say(string message, bool error, bool quiet)
    {
        if (HasConsole) (error ? Error : Out).WriteLine(message);
        else if (!quiet) MessageBox.Show(message, "PkgForge", MessageBoxButton.OK, error ? MessageBoxImage.Error : MessageBoxImage.Information);
    }

    private void Attach()
    {
        var utf8 = new UTF8Encoding(false);
        bool outRedirected = IsRedirected(-11), errRedirected = IsRedirected(-12);
        bool attached = false;
        if (!outRedirected || !errRedirected)
        {
            attached = AttachConsole(-1);
            if (attached) SetConsoleOutputCP(65001);
        }
        if (outRedirected) Out = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };
        else if (attached && OpenConsole() is Stream o) Out = new StreamWriter(o, utf8) { AutoFlush = true };
        if (errRedirected) Error = new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true };
        else if (attached && OpenConsole() is Stream e) Error = new StreamWriter(e, utf8) { AutoFlush = true };
        Interactive = attached && !errRedirected;
        HasConsole = outRedirected || errRedirected || attached;
        if (attached && !outRedirected)
        {
            // The shell has already printed its next prompt; start on a clean line
            Out.WriteLine();
        }
        if (HasConsole)
        {
            _handler = type =>
            {
                _cts.Cancel();
                // Give the running command a moment to stop cleanly (delete partial files)
                Thread.Sleep(1500);
                return false;
            };
            SetConsoleCtrlHandler(_handler, true);
        }
    }

    private ConsoleCtrlDelegate? _handler;

    private static bool IsRedirected(int stdHandle)
    {
        IntPtr h = GetStdHandle(stdHandle);
        if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;
        uint type = GetFileType(h);
        return type is 1 or 3; // disk file or pipe
    }

    private static Stream? OpenConsole()
    {
        var handle = CreateFile("CONOUT$", 0x40000000, 2, IntPtr.Zero, 3, 0, IntPtr.Zero);
        return handle.IsInvalid ? null : new FileStream(handle, FileAccess.Write, 1);
    }

    private delegate bool ConsoleCtrlDelegate(int ctrlType);

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(int processId);
    [DllImport("kernel32.dll")] private static extern bool SetConsoleOutputCP(uint codePage);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GetStdHandle(int handle);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate handler, bool add);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
}
