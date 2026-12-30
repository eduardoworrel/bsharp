using System.Net;
using System.Net.Sockets;
using System.Text;

namespace BSharp;

/// <summary>`--web`: a folder with a page that runs the program, ready for any static file server.</summary>
public static class WebBundle
{
    /// <summary>Where the program goes inside the folder.</summary>
    public static string Program(string folder) => Path.Combine(folder, "app.wasm");

    /// <summary>Copies the page. Files that already exist are the author's own version, except the script, which matches the compiler.</summary>
    public static void WritePage(string folder)
    {
        foreach (var f in Directory.EnumerateFiles(Path.Combine(Frontend.Root, "runtime", "web")))
        {
            var to = Path.Combine(folder, Path.GetFileName(f));
            if (Path.GetExtension(f) == ".js" || !File.Exists(to)) File.Copy(f, to, true);
        }
    }

    /// <summary>Serves the folder on this machine until interrupted.</summary>
    public static int Serve(string folder, int port = 0)
    {
        var root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        Console.WriteLine($"http://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/  (Ctrl+C to stop)");
        while (true)
        {
            var client = listener.AcceptTcpClient();
            ThreadPool.QueueUserWorkItem(_ => { try { using (client) Answer(client.GetStream(), root); } catch (IOException) { } catch (SocketException) { } });
        }
    }

    private static void Answer(NetworkStream stream, string root)
    {
        stream.ReadTimeout = 10_000;
        using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
        var request = reader.ReadLine()?.Split(' ');
        while (reader.ReadLine() is { Length: > 0 }) { }
        if (request is not [("GET" or "HEAD") and var method, var target, ..]) { Send(stream, "405 Method Not Allowed", "text/plain", [], true); return; }
        var path = Uri.UnescapeDataString(target.Split('?')[0]).TrimStart('/');
        var file = Path.GetFullPath(Path.Combine(root, path == "" ? "index.html" : path));
        // Never leave the folder.
        if (!file.StartsWith(root, StringComparison.Ordinal) || !File.Exists(file)) { Send(stream, "404 Not Found", "text/plain", "not found"u8.ToArray(), method == "GET"); return; }
        var type = Path.GetExtension(file) switch { ".html" => "text/html; charset=utf-8", ".js" or ".mjs" => "text/javascript; charset=utf-8", ".css" => "text/css; charset=utf-8", ".wasm" => "application/wasm", ".json" => "application/json", ".svg" => "image/svg+xml", ".png" => "image/png", _ => "application/octet-stream" };
        Send(stream, "200 OK", type, File.ReadAllBytes(file), method == "GET");
    }

    private static void Send(NetworkStream stream, string status, string type, byte[] body, bool withBody)
    {
        stream.Write(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n"));
        if (withBody) stream.Write(body);
    }
}
