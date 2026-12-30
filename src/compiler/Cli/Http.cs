using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BSharp;

/// <summary>Requests to GitHub. A token in GITHUB_TOKEN is only sent to GitHub's API.</summary>
public static class Http
{
    public static string Api { get; } = Environment.GetEnvironmentVariable("BSHARP_GITHUB_API") is { Length: > 0 } a ? a.TrimEnd('/') : "https://api.github.com";

    private static readonly Lazy<HttpClient> s_client = new(() =>
    {
        // The timeout covers reaching the server and its headers; downloads have their own.
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(100) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("bsharp/" + Cli.VersionText);
        return c;
    });

    private static HttpResponseMessage Send(string url, string accept)
    {
        // Without it .NET ends the process instead of throwing.
        if (OperatingSystem.IsLinux() && url.StartsWith("https:") && !new[] { "3", "1.1", "1.0.2", "10" }.Any(v => NativeLibrary.TryLoad("libssl.so." + v, out _)))
            throw new CliError("downloads need OpenSSL; install it with your system's package manager (the package is called libssl3 or openssl-libs)", 1);
        var r = new HttpRequestMessage(HttpMethod.Get, url);
        r.Headers.Accept.ParseAdd(accept);
        if (url.StartsWith(Api + "/") && (Environment.GetEnvironmentVariable("GITHUB_TOKEN") ?? Environment.GetEnvironmentVariable("GH_TOKEN")) is { Length: > 0 } token)
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage a;
        try { a = s_client.Value.Send(r, HttpCompletionOption.ResponseHeadersRead); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { throw new CliError($"cannot reach {new Uri(url).Host}: {e.Message}", 1); }
        if (a.IsSuccessStatusCode) return a;
        a.Dispose();
        throw new CliError($"{new Uri(url).Host} answered {(int)a.StatusCode} {a.ReasonPhrase}"
            + ((int)a.StatusCode is 401 or 403 or 404 ? "; if the repository is private, set GITHUB_TOKEN" : ""), 1);
    }

    public static JsonNode Json(string url)
    {
        using var a = Send(url, "application/vnd.github+json");
        try { return JsonNode.Parse(a.Content.ReadAsStream())!; }
        catch (JsonException) { throw new CliError($"{new Uri(url).Host} did not answer with JSON", 1); }
    }

    public static void Download(string url, string path)
    {
        using var a = Send(url, "application/octet-stream");
        using var from = a.Content.ReadAsStream();
        using var to = File.Create(path);
        from.CopyTo(to);
    }
}
