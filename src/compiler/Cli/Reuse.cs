using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BSharp;

/// <summary>
/// Finished programs, kept by everything that went into them: the compiler and the library, the options, and the text of every file.
/// The same command over the same files copies the program instead of building it, and a check that passed is not repeated.
/// </summary>
internal static class Reuse
{
    public static string Hash(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..32];

    private const int Most = 40;
    private static string Folder => Path.Combine(PackageCache.Root, "programs");

    /// <summary>Null when the result cannot be known from the files alone.</summary>
    public static string? Key(string command, BuildOptions o, IEnumerable<string> files)
    {
        if (o.KeepC || o.Web || o.Measure != Measure.None) return null;
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string s) { h.AppendData(Encoding.UTF8.GetBytes(s)); h.AppendData([0]); }
        Add(Incremental.Tool.Value);
        Add(NativeToolchain.Stamp);
        Add(command);
        Add((o with { Output = "" }).ToString());
        foreach (var f in files)
        {
            if (!File.Exists(f)) return null;
            var full = Path.GetFullPath(f);
            var bytes = File.ReadAllBytes(full);
            // Programs that use .NET also depend on the libraries installed.
            if (bytes.AsSpan().IndexOf("Dotnet"u8) >= 0) return null;
            Add(full);
            Add(bytes.Length.ToString(CultureInfo.InvariantCulture));
            h.AppendData(bytes);
        }
        return Convert.ToHexStringLower(h.GetHashAndReset())[..32];
    }

    private static readonly string[] s_parts = ["", ".bsdbg", ".tests"];

    public static bool Checked(string? key) => key != null && Touch(Path.Combine(Folder, key));

    public static bool Find(string? key, string output)
    {
        if (key is null || !Touch(Path.Combine(Folder, key))) return false;
        try
        {
            foreach (var p in s_parts)
                if (File.Exists(Path.Combine(Folder, key + p))) File.Copy(Path.Combine(Folder, key + p), output + p, true);
            return true;
        }
        catch (IOException) { return false; }
    }

    /// <param name="output">The program, or null for a check.</param>
    public static void Keep(string? key, string? output)
    {
        if (key is null) return;
        try
        {
            Directory.CreateDirectory(Folder);
            // The program itself last: its presence says that the rest is there.
            foreach (var p in s_parts.Reverse())
            {
                var to = Path.Combine(Folder, key + p);
                if (output is null) { if (p == "") File.WriteAllText(to, ""); continue; }
                if (!File.Exists(output + p)) continue;
                File.Copy(output + p, to + ".new", true);
                File.Move(to + ".new", to, true);
            }
            var programs = new DirectoryInfo(Folder).GetFiles().Where(f => f.Length > 0).OrderByDescending(f => f.LastWriteTimeUtc).Skip(Most * 2).ToList();
            foreach (var f in programs) f.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static bool Touch(string file)
    {
        if (!File.Exists(file)) return false;
        try { File.SetLastWriteTimeUtc(file, DateTime.UtcNow); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return true;
    }
}
