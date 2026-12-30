using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace BSharp;

/// <summary>
/// The third-party C code of runtime/vendor. It is large and never changes between builds, so its objects are kept in the user's cache,
/// one directory for each combination of sources, clang version and target.
/// </summary>
internal static class Vendor
{
    /// <summary>What the runtime's own C files need to use it.</summary>
    public static IEnumerable<string> Includes(string runtime)
    {
        var vendor = Path.Combine(runtime, "vendor");
        var mbedtls = Path.Combine(vendor, "mbedtls");
        var psa = Path.Combine(mbedtls, "tf-psa-crypto");
        string[] dirs = [Path.Combine(vendor, "config"), Path.Combine(vendor, "monocypher"), Path.Combine(mbedtls, "include"), Path.Combine(psa, "include"), Path.Combine(psa, "drivers", "builtin", "include")];
        return [.. dirs.Select(d => "-I" + d), "-DTF_PSA_CRYPTO_CONFIG_FILE=\"crypto_config.h\"", "-DMBEDTLS_CONFIG_FILE=\"tls_config.h\""];
    }

    /// <summary>Compiles what is missing and returns the object files. <paramref name="target"/> holds the flags that choose the platform.</summary>
    public static IReadOnlyList<string> Objects(string runtime, IReadOnlyList<string> target)
    {
        var vendor = Path.Combine(runtime, "vendor");
        var mbedtls = Path.Combine(vendor, "mbedtls");
        var psa = Path.Combine(mbedtls, "tf-psa-crypto");
        string[] inner = [Path.Combine(mbedtls, "library"), .. new[] { "core", "dispatch", "extras", "platform", "utilities", "drivers/builtin/src" }.Select(d => Path.Combine(psa, d))];
        // Each function in its own section, so that the linker keeps only what the program reaches.
        string[] flags = ["-std=gnu17", "-w", "-O2", "-ffunction-sections", "-fdata-sections", .. Includes(runtime), .. inner.Select(d => "-I" + d), .. target];

        var files = Directory.EnumerateFiles(vendor, "*", SearchOption.AllDirectories).Where(f => f.EndsWith(".c") || f.EndsWith(".h")).Order(StringComparer.Ordinal).ToList();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(Run(["--version"]).Output + string.Join('\n', flags)));
        foreach (var f in files) { hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(vendor, f) + "\n")); hash.AppendData(File.ReadAllBytes(f)); }
        var cache = Path.Combine(CacheRoot(), "vendor", Convert.ToHexStringLower(hash.GetHashAndReset())[..32]);

        if (!Directory.Exists(cache))
        {
            // Built aside and moved into place, so that builds running at the same time never see half of it.
            var work = cache + "." + Guid.NewGuid().ToString("n");
            Directory.CreateDirectory(work);
            try
            {
                Parallel.ForEach(files.Where(f => f.EndsWith(".c")), f =>
                {
                    var (code, output) = Run([.. flags, "-c", f, "-o", Path.Combine(work, Path.GetRelativePath(vendor, f).Replace(Path.DirectorySeparatorChar, '_') + ".o")]);
                    if (code != 0) throw new InvalidOperationException(output);
                });
                try { Directory.Move(work, cache); } catch (IOException) when (Directory.Exists(cache)) { }
            }
            finally { if (Directory.Exists(work)) Directory.Delete(work, true); }
        }
        return Directory.GetFiles(cache, "*.o").Order(StringComparer.Ordinal).ToList();
    }

    private static string CacheRoot()
    {
        if (Environment.GetEnvironmentVariable("BSHARP_CACHE") is { Length: > 0 } set) return set;
        var local = Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } xdg ? xdg
            : OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : OperatingSystem.IsMacOS() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
        return Path.Combine(local, "bsharp");
    }

    private static (int Code, string Output) Run(IEnumerable<string> args)
    {
        using var p = Process.Start(new ProcessStartInfo("clang", args) { RedirectStandardError = true, RedirectStandardOutput = true })!;
        var err = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output + err.Result);
    }
}
