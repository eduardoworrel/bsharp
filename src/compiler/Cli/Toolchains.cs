using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace BSharp;

/// <summary>
/// The versions of B# installed for this user. Each one is a directory `toolchains/VERSION` with its own compiler and library;
/// `default` names the one that `bsharp` runs, and a project can ask for another in bsharp.toml.
/// </summary>
public static class Toolchains
{
    public static string Home { get; } = Environment.GetEnvironmentVariable("BSHARP_INSTALL") is { Length: > 0 } d ? Path.GetFullPath(d)
        : OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "bsharp")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bsharp");
    private static string All => Path.Combine(Home, "toolchains");
    private static string DefaultFile => Path.Combine(Home, "default");
    private static string Exe => OperatingSystem.IsWindows() ? "bsharp.exe" : "bsharp";

    public static string Dir(SemVersion v) => Path.Combine(All, v.ToString());
    public static string Program(SemVersion v) => Path.Combine(Dir(v), "bin", Exe);
    public static bool Installed(SemVersion v) => File.Exists(Program(v));
    public static List<SemVersion> List() => !Directory.Exists(All) ? [] : [.. Directory.EnumerateDirectories(All).Select(d => SemVersion.TryParse(Path.GetFileName(d))).OfType<SemVersion>().Where(Installed).Order()];
    public static SemVersion? Default => File.Exists(DefaultFile) ? SemVersion.TryParse(File.ReadAllText(DefaultFile).Trim()) : null;

    private static readonly string s_self = Environment.ProcessPath is { } p ? new FileInfo(p).ResolveLinkTarget(true)?.FullName ?? Path.GetFullPath(p) : "";
    /// <summary>Whether this compiler is one of the installed ones, or the command that starts them. A compiler built from source never hands over.</summary>
    private static bool Managed => s_self.StartsWith(Real(Home) + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    private static bool IsLauncher => Managed && !s_self.StartsWith(Path.Combine(Real(Home), "toolchains") + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // The home folder can itself be behind a link, as /tmp is on macOS, while the system reports the program's real path.
    private static string Real(string dir)
    {
        var d = new DirectoryInfo(dir);
        if (d.Parent is null) return d.FullName;
        return d.Exists && d.ResolveLinkTarget(true) is { } to ? Real(to.FullName) : Path.Combine(Real(d.Parent.FullName), d.Name);
    }

    // ---- which version runs ----

    /// <summary>Runs the command with the version the project asks for, if it is another one. Null when this version is the right one.</summary>
    public static int? HandOver(string[] args)
    {
        // These work on the installation or move a project to a new version, so they run as they are.
        bool own = args.Length > 0 && args[0] is "update" or "toolchain" or "rewrite";
        var asked = Environment.GetEnvironmentVariable("BSHARP_TOOLCHAIN");
        if (asked == "local") return null;
        SemVersion? want = asked is { Length: > 0 } ? SemVersion.TryParse(asked) ?? throw new CliError($"BSHARP_TOOLCHAIN is `{asked}`; it must be a version or `local`") : own ? null : Pinned();
        if (!Managed) return null;
        if (want is null && IsLauncher) want = Default ?? throw new CliError($"no version of B# is installed in {Home}; run the installer again", 1);
        if (want is not { } v || v.ToString() == Cli.VersionText && !IsLauncher) return null;
        if (!Installed(v))
        {
            Console.Error.WriteLine($"This project uses B# {v}, which is not installed.");
            Install(v);
        }
        return Start(Program(v), args);
    }

    /// <summary>The version in the nearest bsharp.toml that names one. Its other keys may belong to a later B#, so they are not read here.</summary>
    private static SemVersion? Pinned()
    {
        for (var d = new DirectoryInfo(Environment.CurrentDirectory); d != null; d = d.Parent)
        {
            var file = Path.Combine(d.FullName, Manifest.FileName);
            if (!File.Exists(file)) continue;
            try
            {
                var t = Toml.Load(file);
                foreach (var name in new[] { "workspace", "package" })
                    if (t.ContainsKey(name) && t.Table(name).Text("toolchain") is { } s) return SemVersion.TryParse(s);
                if (t.ContainsKey("workspace")) return null;
            }
            catch (CliError) { return null; } // the command itself reports it
        }
        return null;
    }

    private static int Start(string program, string[] args)
    {
        if (OperatingSystem.IsWindows()) return Processes.Run(program, args);
        // Takes this process's place, so signals and the exit code need no relay.
        var argv = new string?[args.Length + 2];
        argv[0] = program;
        args.CopyTo(argv, 1);
        execv(program, argv);
        throw new CliError($"cannot run {program}: {Marshal.GetLastPInvokeErrorMessage()}", 1);
    }
    [DllImport("libc", SetLastError = true)]
    private static extern int execv([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string?[] argv);

    // ---- installing ----

    public const string Repository = "eduardoworrel/bsharp";

    public sealed record Release(SemVersion Version, string Page, Dictionary<string, string> Files);

    /// <summary>A published version, or the newest stable one.</summary>
    public static Release Find(SemVersion? v)
    {
        var url = $"{Http.Api}/repos/{Repository}/releases/" + (v is { } x ? $"tags/v{x}" : "latest");
        System.Text.Json.Nodes.JsonNode j;
        try { j = Http.Json(url); }
        catch (CliError e) when (e.Message.Contains(" 404 ")) { throw new CliError(v is null ? "no version of B# has been published yet" : $"B# {v} was not published", 1); }
        return new(SemVersion.Parse((string)j["tag_name"]!), (string?)j["html_url"] ?? "", j["assets"]!.AsArray().ToDictionary(a => (string)a!["name"]!, a => (string)a!["url"]!));
    }

    private static string Platform => (OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux") + "-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

    public static void Install(SemVersion v) { if (!Installed(v)) Install(Find(v)); }

    public static void Install(Release r)
    {
        if (Installed(r.Version)) return;
        var file = $"bsharp-{r.Version}-{Platform}" + (OperatingSystem.IsWindows() ? ".zip" : ".tar.gz");
        if (!r.Files.TryGetValue(file, out var url)) throw new CliError($"B# {r.Version} was not published for {Platform}", 1);
        if (!r.Files.TryGetValue("SHA256SUMS", out var sums)) throw new CliError($"B# {r.Version} has no checksums, so it cannot be verified", 1);
        Directory.CreateDirectory(All);
        // Prepared aside and moved into place, so that a version is there whole or not at all.
        var work = Path.Combine(All, $".{r.Version}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        try
        {
            Console.Error.WriteLine($"Downloading B# {r.Version} for {Platform}...");
            Http.Download(sums, Path.Combine(work, "sums"));
            Http.Download(url, Path.Combine(work, file));
            var want = File.ReadLines(Path.Combine(work, "sums")).Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).FirstOrDefault(p => p.Length == 2 && p[1].TrimStart('*') == file)?[0];
            using (var s = File.OpenRead(Path.Combine(work, file)))
                if (!string.Equals(want, Convert.ToHexString(SHA256.HashData(s)), StringComparison.OrdinalIgnoreCase)) throw new CliError($"{file} does not match its checksum; nothing was installed", 1);
            var tree = Path.Combine(work, "tree");
            Directory.CreateDirectory(tree);
            if (OperatingSystem.IsWindows()) ZipFile.ExtractToDirectory(Path.Combine(work, file), tree);
            else
            {
                using var z = new GZipStream(File.OpenRead(Path.Combine(work, file)), CompressionMode.Decompress);
                TarFile.ExtractToDirectory(z, tree, false);
            }
            var root = Path.Combine(tree, $"bsharp-{r.Version}-{Platform}");
            var (code, output, error) = Processes.Capture(Path.Combine(root, "bin", Exe), ["--version"], new Dictionary<string, string> { ["BSHARP_TOOLCHAIN"] = "local" });
            if (code != 0 || output.Trim() != $"bsharp {r.Version}") throw new CliError($"the downloaded B# {r.Version} does not run on this system: {(output + error).Trim()}", 1);
            try { Directory.Move(root, Dir(r.Version)); }
            catch (IOException) when (Installed(r.Version)) { } // another command installed it meanwhile
        }
        finally { Directory.Delete(work, true); }
    }

    /// <summary>Makes `bsharp` run this version.</summary>
    public static void SetDefault(SemVersion v)
    {
        var bin = Path.Combine(Home, "bin");
        Directory.CreateDirectory(bin);
        var temp = DefaultFile + "." + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, v + "\n");
        File.Move(temp, DefaultFile, true);
        var command = Path.Combine(bin, Exe);
        if (OperatingSystem.IsWindows())
        {
            // A copy that only starts the default version. Windows refuses to replace a running program, but lets it be renamed.
            if (File.Exists(command)) return;
            File.Copy(Program(v), command);
            return;
        }
        var link = command + "." + Guid.NewGuid().ToString("N");
        File.CreateSymbolicLink(link, Path.Combine("..", "toolchains", v.ToString(), "bin", Exe));
        File.Move(link, command, true);
    }

    public static void Remove(SemVersion v)
    {
        if (!Installed(v)) throw new CliError($"B# {v} is not installed");
        if (Default == v) throw new CliError($"B# {v} is the default; choose another first with `bsharp toolchain default`");
        Directory.Delete(Dir(v), true);
    }
}
