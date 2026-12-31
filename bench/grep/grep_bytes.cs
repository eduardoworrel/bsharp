// The same search written for speed: it stays in bytes and makes no string for a line. .NET has no regular expressions over bytes, so it has no -e.
using System.Text;

using var output = new BufferedStream(Console.OpenStandardOutput(), 65536);
using var file = File.OpenHandle(args[1], options: FileOptions.SequentialScan);
ReadOnlySpan<byte> wanted = Encoding.UTF8.GetBytes(args[0]);
var buffer = new byte[65536];
long found = 0, position = 0;
int length = 0;
while (true)
{
    if (length == buffer.Length) Array.Resize(ref buffer, length * 2);
    int read = RandomAccess.Read(file, buffer.AsSpan(length), position);
    position += read;
    length += read;
    ReadOnlySpan<byte> data = buffer.AsSpan(0, length);
    // Whole lines only, except at the end of the file.
    int end = read == 0 ? length : data.LastIndexOf((byte)'\n') + 1;
    var rest = data[..end];
    while (!rest.IsEmpty)
    {
        int stop = rest.IndexOf((byte)'\n');
        var line = stop < 0 ? rest : rest[..stop];
        rest = stop < 0 ? default : rest[(stop + 1)..];
        if (line.EndsWith((byte)'\r')) line = line[..^1];
        if (line.IndexOf(wanted) < 0) continue;
        output.Write(line);
        output.WriteByte((byte)'\n');
        found++;
    }
    if (read == 0) break;
    data[end..].CopyTo(buffer);
    length -= end;
}
output.Write(Encoding.UTF8.GetBytes($"{found}\n"));
