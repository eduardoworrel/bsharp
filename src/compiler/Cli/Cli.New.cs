using System.Text.RegularExpressions;

namespace BSharp;

public static partial class Cli
{
    private static int New(string[] args)
    {
        var a = new Arguments(args, ["--lib", "--workspace"], ["--name"]);
        if (a.Positional is not [var path]) throw new CliError("usage: bsharp new PATH [--lib | --workspace]");
        if (a.Has("--lib") && a.Has("--workspace")) throw new CliError("choose either --lib or --workspace");
        var dir = Path.GetFullPath(path);
        if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any(e => Path.GetFileName(e) != ".git")) throw new CliError($"{dir} is not empty", 1);
        var name = a.Get("--name") ?? Regex.Replace(Path.GetFileName(dir), "[^A-Za-z0-9_-]+", "-").Trim('-');
        if (name.Length > 0 && !char.IsAsciiLetter(name[0]) && a.Get("--name") is null) name = "_" + name;
        Manifest.CheckName(name);

        void Write(string file, string text)
        {
            var f = Path.Combine(dir, file);
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllText(f, text);
        }
        Write(".gitignore", ".bsharp/\n");
        if (a.Has("--workspace"))
        {
            Write("bsharp.toml", $"[workspace]\nmembers = [\"packages/*\"]\ntoolchain = \"{VersionText}\"\n");
            Directory.CreateDirectory(Path.Combine(dir, "packages"));
            Console.WriteLine($"created workspace {path}\n\n  cd {path}\n  bsharp new packages/app");
            return 0;
        }

        // Inside a workspace, the compiler version is the workspace's.
        bool inside = Manifest.Find(Path.GetDirectoryName(dir)!) is { } near && (near.Members ?? Projects.Workspace(near).Root.Members) != null;
        Write("bsharp.toml", $"[package]\nname = \"{name}\"\nversion = \"0.1.0\"\n{(inside ? "" : $"toolchain = \"{VersionText}\"\n")}\n[dependencies]\n");
        var space = string.Concat(name.Split('-', '_', '.').Where(p => p != "").Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
        if (space == "" || char.IsAsciiDigit(space[0])) space = "Lib" + space;
        if (a.Has("--lib"))
        {
            Write("src/Greeting.bs", $$"""
                namespace {{space}};

                /// Greets people by name.
                public static class Greeting
                {
                    public static string For(string name) => $"Hello, {name}!";
                }

                """);
            Write("tests/GreetingTests.bs", $$"""
                using {{space}};

                test "greets by name" { Assert.Equal("Hello, Ana!", Greeting.For("Ana")); }

                """);
        }
        else
        {
            Write("src/Main.bs", """
                Console.WriteLine(Greeting.For("world"));

                """);
            Write("src/Greeting.bs", """
                static class Greeting
                {
                    public static string For(string name) => $"Hello, {name}!";
                }

                """);
            Write("tests/GreetingTests.bs", """
                test "greets by name" { Assert.Equal("Hello, Ana!", Greeting.For("Ana")); }

                """);
        }
        Console.WriteLine($"created {(a.Has("--lib") ? "library" : "program")} `{name}`\n\n  cd {path}\n  bsharp test{(a.Has("--lib") ? "" : "\n  bsharp run")}");
        return 0;
    }
}
