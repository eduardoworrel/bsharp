using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp.Dotnet;

/// <summary>The .NET libraries a program refers to with `#:package`, `#:project`, `#:reference`, `#:sdk` and `#:property`.</summary>
public sealed class DotnetReferences
{
    public const string BridgeName = "bsharp.bridge";

    public IReadOnlyList<string> Assemblies { get; private init; } = [];
    /// <summary>What `dotnet publish` produced for the libraries, or null when the program uses only .NET itself.</summary>
    public string? Published { get; private init; }

    private sealed record Directive(string Kind, string Text, Location At, string Directory);

    public static DotnetReferences Resolve(IReadOnlyList<SyntaxTree> trees, List<Diag> diags)
    {
        var all = new List<Directive>();
        foreach (var t in trees)
            foreach (var trivia in t.GetRoot().DescendantTrivia().Where(x => x.IsDirective))
                if (trivia.GetStructure() is IgnoredDirectiveTriviaSyntax d)
                {
                    var parts = d.Content.ToString().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    var x = new Directive(parts.ElementAtOrDefault(0) ?? "", parts.ElementAtOrDefault(1) ?? "", d.GetLocation(), Path.GetDirectoryName(Path.GetFullPath(t.FilePath))!);
                    if (x.Kind is not ("package" or "project" or "reference" or "sdk" or "property")) diags.Add(new Diag("BS7001", x.At, $"unknown directive `#:{x.Kind}`", "use `#:package`, `#:project`, `#:reference`, `#:sdk` or `#:property`"));
                    else if (x.Text.Length == 0) diags.Add(new Diag("BS7001", x.At, $"`#:{x.Kind}` needs a value"));
                    else all.Add(x);
                }
        if (diags.Count > 0) return new();
        if (all.Count == 0)
        {
            if (Framework() is { } files) return new() { Assemblies = files };
            diags.Add(new Diag("BS7002", Location.None, "the .NET reference assemblies were not found", "install the .NET SDK, or set DOTNET_ROOT to its directory"));
            return new();
        }
        return Restore(all, diags);
    }

    // ---- .NET itself ----

    private static readonly Lazy<string> s_root = new(FindRoot);
    private static string Root => s_root.Value;

    /// <summary>The .NET installation: DOTNET_ROOT, the one that runs this compiler, the `dotnet` on the PATH, or the usual places.</summary>
    private static string FindRoot()
    {
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } set) return set;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var tool = Processes.Which("dotnet");
        List<string?> places = [
            // A compiler built ahead of time runs without .NET, and then this is its own directory.
            Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..")),
            tool == null ? null : Path.GetDirectoryName(new FileInfo(tool).ResolveLinkTarget(true)?.FullName ?? tool),
            Path.Combine(home, ".dotnet"), "/usr/share/dotnet", "/usr/lib/dotnet", "/usr/local/share/dotnet",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet")];
        return places.FirstOrDefault(p => p != null && Directory.Exists(Path.Combine(p, "shared", "Microsoft.NETCore.App"))) ?? home;
    }

    private static string[]? Framework()
    {
        static string? Newest(string dir) => !Directory.Exists(dir) ? null : Directory.EnumerateDirectories(dir)
            .Select(d => (Dir: d, V: Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : null)).Where(x => x.V?.Major == Environment.Version.Major).OrderBy(x => x.V).LastOrDefault().Dir;
        var pack = Newest(Path.Combine(Root, "packs", "Microsoft.NETCore.App.Ref"));
        if (pack != null && Path.Combine(pack, "ref", $"net{Environment.Version.Major}.0") is var r && Directory.Exists(r)) return Directory.GetFiles(r, "*.dll");
        // Without the SDK, the implementation assemblies describe the same types.
        return Newest(Path.Combine(Root, "shared", "Microsoft.NETCore.App")) is { } shared ? [.. Directory.GetFiles(shared, "*.dll").Where(IsManaged)] : null;
    }

    private static bool IsManaged(string file)
    {
        using var s = File.OpenRead(file);
        using var pe = new System.Reflection.PortableExecutable.PEReader(s);
        try { return pe.HasMetadata; } catch (BadImageFormatException) { return false; }
    }

    public static string RuntimeConfig => $$"""
        {
          "runtimeOptions": {
            "tfm": "net{{Environment.Version.Major}}.0",
            "rollForward": "LatestMajor",
            "framework": { "name": "Microsoft.NETCore.App", "version": "{{Environment.Version.Major}}.0.0" }
          }
        }

        """;

    // ---- packages and projects ----

    private static DotnetReferences Restore(List<Directive> all, List<Diag> diags)
    {
        static string X(string s) => System.Security.SecurityElement.Escape(s);
        const string plain = "Microsoft.NET.Sdk";
        Directive? sdk = null;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var packages = new Dictionary<string, (string Name, string Version)>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>();
        var properties = new StringBuilder();
        var items = new StringBuilder();
        bool local = false;
        foreach (var d in all)
        {
            string Full() => Path.GetFullPath(Path.Combine(d.Directory, d.Text));
            switch (d.Kind)
            {
                case "sdk":
                    // The plain one is part of every other.
                    if (sdk is null || sdk.Text == plain) sdk = d;
                    else if (d.Text != plain && d.Text != sdk.Text) diags.Add(new Diag("BS7001", d.At, $"the program already uses the SDK `{sdk.Text}`, and it can have only one"));
                    break;
                case "property":
                    var p = d.Text.Split('=', 2);
                    if (p.Length != 2 || !System.Xml.XmlReader.IsName(p[0])) diags.Add(new Diag("BS7001", d.At, "`#:property` needs the form `Name=Value`"));
                    else if (values.TryGetValue(p[0], out var other)) { if (other != p[1]) diags.Add(new Diag("BS7001", d.At, $"the program already sets the property `{p[0]}` to `{other}`")); }
                    else if (values.TryAdd(p[0], p[1])) properties.Append($"    <{p[0]}>{X(p[1])}</{p[0]}>\n");
                    break;
                case "package":
                    var v = d.Text.Split('@', 2);
                    if (v.Length != 2 || v[1].Length == 0) diags.Add(new Diag("BS7001", d.At, "`#:package` needs a version", $"write `#:package {v[0]}@1.0.0`"));
                    else if (!packages.TryGetValue(v[0], out var known)) packages.Add(v[0], (v[0], v[1]));
                    // Two parts of a program may ask for different versions: like NuGet, the higher one serves both.
                    else if (known.Version != v[1])
                    {
                        if (Order(known.Version) is not { } a || Order(v[1]) is not { } b)
                            diags.Add(new Diag("BS7001", d.At, $"the program already uses `{known.Name}` {known.Version}, which cannot be compared with {v[1]}", "ask for the same version in both places"));
                        else if (b.CompareTo(a) > 0) packages[v[0]] = (known.Name, v[1]);
                    }
                    break;
                case "project" or "reference":
                    var path = Full();
                    if (d.Kind == "project" && Directory.Exists(path) && Directory.GetFiles(path, "*.*proj") is [var only]) path = only;
                    if (!File.Exists(path)) { diags.Add(new Diag("BS7001", d.At, $"`{d.Text}` does not exist")); break; }
                    if (!paths.Add(d.Kind + path)) break;
                    // Their contents may change without any change in the directives.
                    local = true;
                    items.Append(d.Kind == "project" ? $"    <ProjectReference Include=\"{X(path)}\" />\n" : $"    <Reference Include=\"{X(Path.GetFileNameWithoutExtension(path))}\" HintPath=\"{X(path)}\" />\n");
                    break;
            }
        }
        if (diags.Count > 0) return new();
        foreach (var (name, version) in packages.Values) items.Append($"    <PackageReference Include=\"{X(name)}\" Version=\"{X(version)}\" />\n");

        var project = $"""
            <Project Sdk="{X((sdk?.Text ?? plain).Replace('@', '/'))}">
              <PropertyGroup>
                <TargetFramework>net{Environment.Version.Major}.0</TargetFramework>
                <OutputType>Library</OutputType>
                <AssemblyName>{BridgeName}</AssemblyName>
                <EnableDynamicLoading>true</EnableDynamicLoading>
                <RollForward>LatestMajor</RollForward>
                <EnableDefaultItems>false</EnableDefaultItems>
                <GenerateAssemblyInfo>false</GenerateAssemblyInfo>
                <SatelliteResourceLanguages>en</SatelliteResourceLanguages>
                <DebugType>none</DebugType>
            {properties}  </PropertyGroup>
              <ItemGroup>
            {items}  </ItemGroup>
              <Target Name="ListReferences" AfterTargets="FindReferenceAssembliesForReferences">
                <WriteLinesToFile File="$(MSBuildProjectDirectory)/references.txt" Lines="@(ReferencePathWithRefAssemblies)" Overwrite="true" />
              </Target>
            </Project>

            """;
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(project)))[..24];
        var dir = Path.Combine(Cache, key);
        Directory.CreateDirectory(dir);
        // One restore at a time per set of libraries; other compilations wait for its result.
        using var gate = Lock(Path.Combine(dir, "lock"));
        var done = Path.Combine(dir, "done");
        // Libraries on this disk are built again every time, so each compilation gets its own copy and removes it after use.
        var published = Path.Combine(dir, local ? "out-" + Guid.NewGuid().ToString("N") : "out");
        if (local || !File.Exists(done))
        {
            File.Delete(done);
            if (Directory.Exists(published)) Directory.Delete(published, true);
            foreach (var old in Directory.GetDirectories(dir, "out-*")) if (Directory.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddHours(-1)) Directory.Delete(old, true);
            File.WriteAllText(Path.Combine(dir, BridgeName + ".csproj"), project);
            var log = Run(dir, "publish", BridgeName + ".csproj", "-c", "Release", "-o", published, "-v", "q", "-nologo",
                // C# projects are built here, not in their own folders, which may belong to a package that must not change.
                "--artifacts-path", Path.Combine(dir, "artifacts"));
            if (log != null) { diags.Add(new Diag("BS7003", all[0].At, "the .NET libraries could not be restored:\n" + log)); return new(); }
            File.WriteAllText(done, "");
        }
        return new() { Assemblies = [.. File.ReadLines(Path.Combine(dir, "references.txt")).Where(File.Exists).Distinct()], Published = published };
    }

    /// <summary>The position of an exact NuGet version, which has up to four numbers. Null for ranges and patterns.</summary>
    private static (Version Numbers, SemVersion Pre)? Order(string version)
    {
        var parts = version.Split('+')[0].Split('-', 2);
        var numbers = parts[0].Split('.');
        if (numbers.Length > 4 || !numbers.All(n => int.TryParse(n, System.Globalization.NumberStyles.None, null, out _))) return null;
        return (Version.Parse(string.Join('.', numbers.Concat(Enumerable.Repeat("0", 4 - numbers.Length)))), new SemVersion(0, 0, 0, parts.ElementAtOrDefault(1) ?? ""));
    }

    private static string Cache => Path.Combine(Environment.GetEnvironmentVariable("BSHARP_CACHE") is { Length: > 0 } c ? c
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify) is { Length: > 0 } d ? d : Path.GetTempPath(), "bsharp"), "dotnet");

    private static FileStream Lock(string path)
    {
        for (int wait = 20; ; wait = Math.Min(wait * 2, 500))
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (File.Exists(path)) { Thread.Sleep(wait); }
        }
    }

    /// <summary>Runs the dotnet command; returns its errors, or null when it worked.</summary>
    private static string? Run(string directory, params string[] args)
    {
        var tool = Path.Combine(Root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var info = new ProcessStartInfo(File.Exists(tool) ? tool : "dotnet", args) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var name in new[] { "MSBuildSDKsPath", "MSBuildExtensionsPath", "MSBUILD_EXE_PATH" }) info.Environment.Remove(name);
        info.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        info.Environment["DOTNET_NOLOGO"] = "1";
        try
        {
            using var p = Process.Start(info)!;
            var err = p.StandardError.ReadToEndAsync();
            var text = p.StandardOutput.ReadToEnd() + err.Result;
            p.WaitForExit();
            if (p.ExitCode == 0) return null;
            var errors = text.Split('\n').Where(l => l.Contains("error")).Select(l => System.Text.RegularExpressions.Regex.Replace(l.Trim(), @"^.*?: error |\s*\[[^\]]*\]$", "")).Distinct().ToList();
            return "  " + (errors.Count > 0 ? string.Join("\n  ", errors) : text.Trim());
        }
        catch (System.ComponentModel.Win32Exception) { return "  the `dotnet` command was not found; install the .NET SDK"; }
    }
}
