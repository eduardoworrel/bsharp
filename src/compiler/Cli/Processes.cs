using System.ComponentModel;
using System.Diagnostics;

namespace BSharp;

public static class Processes
{
    /// <summary>Runs a program and collects what it prints.</summary>
    public static (int Code, string Output, string Error) Capture(string program, IEnumerable<string> args, IReadOnlyDictionary<string, string>? env = null)
    {
        var info = new ProcessStartInfo(program, args) { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8, RedirectStandardInput = true };
        foreach (var (k, v) in env ?? new Dictionary<string, string>()) info.Environment[k] = v;
        using var p = Start(info);
        p.StandardInput.Close();
        var error = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output, error.Result);
    }

    /// <summary>Runs a program connected to this terminal.</summary>
    public static int Run(string program, IEnumerable<string> args, IReadOnlyDictionary<string, string>? env = null)
    {
        var info = new ProcessStartInfo(program, args);
        foreach (var (k, v) in env ?? new Dictionary<string, string>()) info.Environment[k] = v;
        using var p = Start(info);
        // Ctrl+C reaches the child too; this process waits for its answer.
        ConsoleCancelEventHandler wait = (_, e) => e.Cancel = true;
        Console.CancelKeyPress += wait;
        try { p.WaitForExit(); return p.ExitCode; }
        finally { Console.CancelKeyPress -= wait; }
    }

    private static Process Start(ProcessStartInfo info)
    {
        try { return Process.Start(info)!; }
        catch (Win32Exception) { throw new CliError($"cannot run `{info.FileName}`: is it installed and on the PATH?", 1); }
    }

    /// <summary>Full path of a program on the PATH.</summary>
    public static string? Which(string name)
    {
        string[] ends = OperatingSystem.IsWindows() ? [".exe", ".cmd", ""] : [""];
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var e in ends)
                if (File.Exists(Path.Combine(d, name + e))) return Path.Combine(d, name + e);
        return null;
    }
}
