using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using BSharp.Migrate;
using Converting = BSharp.Migrate.Migration;
using Microsoft.CodeAnalysis;

namespace BSharp;

public static partial class Cli
{
    private const string MigrateHelp = """
        Reads C# with the C# rules, writes B#, compiles the result and says what is ready and what is not.
        `-` reads a text from the standard input. A project needs the .NET SDK, because MSBuild reads it.

          -o, --output PATH    where to write: a folder for a project or several files, a file for one.
                               Without it, one file or text is printed, and the report goes to the standard error
          --json               print the result and the report as one JSON object
          --force              write into a folder that is not empty

        Nothing changes its meaning in silence. What has no sure translation stays in C#, under a
        `// TODO(migrate): …` comment, and in the report with its place, the reason and what to do. Code that
        compiles in both languages and may behave in another way has a `// CHECK(migrate): …` comment.

        The exit code is 0 when the result compiles, 2 when a person still has something to decide,
        and 1 when the C# itself has errors.
        """;

    private static int Migrate(string[] args)
    {
        var a = new Arguments(args, ["--json", "--force"], ["-o|--output"]);
        if (a.Positional.Count == 0) throw new CliError("say what to convert: a .csproj, a folder, .cs files, or `-` for the standard input");
        var output = a.Get("--output") is { } path ? Path.GetFullPath(path) : null;
        var (input, single) = MigrationInput(a.Positional);

        var errors = input.Errors();
        if (errors.Count > 0)
        {
            if (a.Has("--json")) Console.WriteLine(Json(new JsonObject { ["errors"] = new JsonArray([.. errors.Select(e => (JsonNode)Text(e))]) }));
            else
            {
                foreach (var e in errors.Take(20)) Console.Error.WriteLine(Text(e));
                Console.Error.WriteLine($"error: the C# has {errors.Count} error{(errors.Count == 1 ? "" : "s")}; make it compile first");
                if (errors.Any(e => e.Id is "CS0534" or "CS8795" or "CS9248")) Console.Error.WriteLine("help: what a source generator writes is not read; put the generated files with the others, or take that part out");
            }
            return 1;
        }

        var result = Converting.Run(input, single);
        int code = result.Compiles && !result.Decisions.Any() ? 0 : 2;
        if (output != null && single)
        {
            if (Directory.Exists(output)) output = Path.Combine(output, Path.GetFileName(result.Files[0].To));
            File.WriteAllText(output, result.Files[0].Text);
        }
        else if (output != null) WriteProject(input, result, output, a.Has("--force"));
        else if (!single && !a.Has("--json")) throw new CliError("say where to write the project: `-o FOLDER`");

        if (a.Has("--json")) { Console.WriteLine(Json(MigrationJson(result))); return code; }
        if (output is null) Console.Write(result.Files[0].Text);
        (output is null ? Console.Error : Console.Out).Write(MigrationReport.Short(result, output is null ? null : Projects.Display(output)));
        return code;

        static string Json(JsonNode n)
        {
            using var to = new MemoryStream();
            using (var w = new Utf8JsonWriter(to, new() { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) n.WriteTo(w);
            return Encoding.UTF8.GetString(to.ToArray());
        }
        static string Text(Diagnostic d) { var p = d.Location.GetLineSpan(); return $"{(d.Location.IsInSource ? $"{p.Path}:{p.StartLinePosition.Line + 1}:{p.StartLinePosition.Character + 1}: " : "")}error {d.Id}: {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}"; }
    }

    private static (CSharpInput, bool Single) MigrationInput(List<string> paths)
    {
        if (paths is ["-"]) return (CSharpInput.FromTexts([("program.cs", Console.In.ReadToEnd())], "", "program"), true);
        foreach (var p in paths) if (!File.Exists(p) && !Directory.Exists(p)) throw new CliError($"`{p}` does not exist");
        if (paths is [var one])
        {
            if (one.EndsWith(".csproj")) return (CSharpInput.FromProject(one), false);
            if (Directory.Exists(one))
            {
                var projects = Directory.GetFiles(one, "*.csproj");
                if (projects.Length > 1) throw new CliError($"`{one}` has more than one project; name one of them");
                if (projects is [var project]) return (CSharpInput.FromProject(project), false);
                var bin = new[] { "bin", "obj", ".git", "node_modules" };
                var files = Directory.EnumerateFiles(one, "*.cs", SearchOption.AllDirectories).Where(f => !Path.GetRelativePath(one, f).Split(Path.DirectorySeparatorChar).Any(bin.Contains)).Order(StringComparer.Ordinal).ToList();
                if (files.Count == 0) throw new CliError($"`{one}` has no C# files");
                return (CSharpInput.FromTexts([.. files.Select(f => (Path.GetFullPath(f), File.ReadAllText(f)))], Path.GetFullPath(one), Path.GetFileName(Path.GetFullPath(one))), false);
            }
            if (one.EndsWith(".cs")) return (CSharpInput.FromTexts([(Path.GetFullPath(one), File.ReadAllText(one))], Path.GetDirectoryName(Path.GetFullPath(one))!, Path.GetFileNameWithoutExtension(one)), true);
        }
        if (paths.Find(p => !p.EndsWith(".cs")) is { } odd) throw new CliError($"`{odd}` is not a C# file");
        return (CSharpInput.FromTexts([.. paths.Select(f => (Path.GetFullPath(f), File.ReadAllText(f)))], Environment.CurrentDirectory, "program"), false);
    }

    private static void WriteProject(CSharpInput input, MigrationResult result, string folder, bool force)
    {
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any() && !force) throw new CliError($"{Projects.Display(folder)} is not empty; choose another folder, or write over it with --force");
        void Write(string file, string text)
        {
            var f = Path.GetFullPath(Path.Combine(folder, file));
            // A project may include files from outside its folder.
            if (!f.StartsWith(folder + Path.DirectorySeparatorChar)) f = Path.Combine(folder, "src", Path.GetFileName(file));
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllText(f, text);
        }
        foreach (var f in result.Files) Write(Path.Combine("src", f.To), f.Text);
        var name = System.Text.RegularExpressions.Regex.Replace(input.Name, "[^A-Za-z0-9_-]+", "-").Trim('-');
        if (name == "" || !char.IsAsciiLetter(name[0])) name = "_" + name;
        Write("bsharp.toml", $"[package]\nname = \"{name}\"\nversion = \"0.1.0\"\n\n[dependencies]\n");
        Write("MIGRATION.md", MigrationReport.Full(result, input));
    }

    private static JsonObject MigrationJson(MigrationResult r) => new()
    {
        ["compiles"] = r.Compiles,
        ["functions"] = r.Functions,
        ["ready"] = r.Ready,
        ["arithmetic"] = r.Arithmetic,
        ["files"] = new JsonArray([.. r.Files.Select(f => (JsonNode)new JsonObject { ["from"] = f.From, ["to"] = f.To, ["text"] = f.Text })]),
        ["notes"] = new JsonArray([.. r.Notes.Select(n => (JsonNode)new JsonObject
        {
            ["kind"] = n.Kind == FindingKind.Decision ? "decision" : "check", ["code"] = n.Code, ["reason"] = n.Reason, ["advice"] = n.Advice,
            ["from"] = n.From, ["fromLine"] = n.FromLine, ["to"] = n.To, ["toLine"] = n.ToLine,
        })]),
    };
}
