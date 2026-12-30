namespace BSharp;

public static partial class Cli
{
    private const string UpdateHelp = """
          --check    only say whether there is a newer version: exits with 0 when there is none, and with 1 when there is

        Projects that name a `toolchain` in bsharp.toml keep using it. `bsharp rewrite --to VERSION` moves a project to a new one.
        """;

    private static int Update(string[] args)
    {
        var a = new Arguments(args, ["--check"], []);
        if (a.Positional.Count > 0) throw new CliError("`update` takes no version; use `bsharp toolchain install VERSION`");
        var current = Toolchains.Default ?? SemVersion.Parse(VersionText);
        Toolchains.Release newest;
        try { newest = Toolchains.Find(null); }
        catch (CliError e) when (a.Has("--check")) { throw new CliError(e.Message); }
        if (newest.Version.CompareTo(current) <= 0) { Console.WriteLine($"B# {current} is the newest version"); return 0; }
        if (a.Has("--check")) { Console.WriteLine($"B# {newest.Version} is available; you have {current}. See {newest.Page}"); return 1; }
        Toolchains.Install(newest);
        Toolchains.SetDefault(newest.Version);
        Console.WriteLine($"updated B# from {current} to {newest.Version}. See {newest.Page}");
        if (Manifest.Find(Environment.CurrentDirectory)?.Toolchain is { } pin && pin != newest.Version.ToString()) Console.WriteLine($"this project still uses {pin}; to move it, run `bsharp rewrite --to {newest.Version}`");
        return 0;
    }

    private const string ToolchainHelp = """
          list               versions installed here
          install VERSION    download a version
          default VERSION    run this version outside projects that ask for another
          use VERSION        write the version into this project's bsharp.toml
          remove VERSION     delete a version

        Inside a project, `bsharp` runs the version its bsharp.toml asks for, and downloads it when needed.
        BSHARP_TOOLCHAIN chooses another version for one command; `local` means the one that was started.
        """;

    private static int Toolchain(string[] args)
    {
        var a = new Arguments(args, [], []);
        var command = a.Positional.FirstOrDefault() ?? "list";
        if (command == "list" && a.Positional.Count <= 1)
        {
            foreach (var v in Toolchains.List()) Console.WriteLine($"{v}{(v == Toolchains.Default ? "  (default)" : "")}");
            if (Toolchains.List().Count == 0) Console.WriteLine($"no versions in {Toolchains.Home}; this is {VersionText}, started from {Environment.ProcessPath}");
            return 0;
        }
        string[] known = ["list", "install", "default", "use", "remove"];
        if (!known.Contains(command)) throw new CliError($"unknown command `toolchain {command}`{Suggest(command, known)}");
        if (a.Positional is not [_, var text]) throw new CliError($"usage: bsharp toolchain {command} VERSION");
        var version = SemVersion.Parse(text);
        switch (command)
        {
            case "install": Toolchains.Install(version); Console.WriteLine($"B# {version} is installed"); break;
            case "default": Toolchains.Install(version); Toolchains.SetDefault(version); Console.WriteLine($"`bsharp` now runs {version}"); break;
            case "remove": Toolchains.Remove(version); Console.WriteLine($"removed B# {version}"); break;
            case "use":
                var m = Manifest.Find(Environment.CurrentDirectory) ?? throw new CliError($"there is no {Manifest.FileName} here or above");
                m = Projects.Workspace(m).Root;
                File.WriteAllText(m.Path, Toml.Edit(File.ReadAllText(m.Path), m.Members != null ? "workspace" : "package", "toolchain", Toml.Quote(version.ToString())));
                Console.WriteLine($"{Projects.Display(m.Path)} now asks for B# {version}");
                break;
        }
        return 0;
    }
}
