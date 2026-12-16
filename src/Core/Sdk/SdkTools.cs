using System.Diagnostics;
using System.Text;

namespace PkgForge.Core.Sdk;

/// <summary>One bundled Sony publishing tool.</summary>
public sealed record SdkTool(string Name, string Platform, string Path)
{
    public string FileName => System.IO.Path.GetFileName(Path);
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";
}

/// <summary>The result of running an SDK tool.</summary>
public sealed class SdkRunResult
{
    public int ExitCode { get; init; }
    public string Output { get; init; } = "";
    public bool Ok => ExitCode == 0;
}

/// <summary>
/// Locates and runs the leaked Sony publishing tools: orbis-pub-cmd builds PS4 packages and
/// prospero-pub-cmd builds PS5 packages. They are bundled in a "tools" folder next to the
/// executable; Settings can point somewhere else. Community tools build standalone update packages
/// with these, which is what makes a standalone PS4 update possible.
/// </summary>
public static class SdkTools
{
    /// <summary>Overrides the tools folder, when Settings points at a different one.</summary>
    public static string? ToolsFolderOverride { get; set; }

    /// <summary>The folder the tools are looked for in.</summary>
    public static string ToolsFolder => ToolsFolderOverride
        ?? Environment.GetEnvironmentVariable("PKGFORGE_TOOLS")
        ?? System.IO.Path.Combine(AppContext.BaseDirectory, "tools");

    public static SdkTool? FindOrbis() => Find("orbis-pub", "orbis-pub-cmd.exe", "PS4");
    public static SdkTool? FindProspero() => Find("prospero-pub", "prospero-pub-cmd.exe", "PS5");

    public static bool IsAvailable => FindOrbis() != null || FindProspero() != null;

    private static SdkTool? Find(string folder, string exe, string platform)
    {
        string path = System.IO.Path.Combine(ToolsFolder, folder, exe);
        return System.IO.File.Exists(path) ? new SdkTool(exe, platform, path) : null;
    }

    /// <summary>Runs a tool, streaming its output to <paramref name="log"/>. Returns the exit code and full output.</summary>
    public static SdkRunResult Run(SdkTool tool, IEnumerable<string> args, Action<string>? log = null, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = tool.Path,
            WorkingDirectory = tool.Folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);

        var sb = new StringBuilder();
        var gate = new object();
        using var proc = new Process { StartInfo = psi };
        proc.OutputDataReceived += (_, e) => { if (e.Data is { } line) { lock (gate) sb.AppendLine(line); log?.Invoke(line); } };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is { } line) lock (gate) sb.AppendLine(line); };
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* best effort */ } });
        proc.WaitForExit();
        string output;
        lock (gate) output = sb.ToString();
        return new SdkRunResult { ExitCode = proc.ExitCode, Output = output };
    }
}