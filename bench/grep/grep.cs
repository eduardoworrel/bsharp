// Prints the lines of a file that contain a text, or that match a regular expression with -e, and then how many.
using System.Text.RegularExpressions;

using var output = new StreamWriter(Console.OpenStandardOutput(), bufferSize: 65536);
if (args is ["-e", var pattern, var file])
{
    var regex = new Regex(pattern, RegexOptions.Compiled);
    Search(file, line => regex.IsMatch(line));
}
else if (args is [var text, var path]) Search(path, line => line.Contains(text));
else output.WriteLine("usage: grep [-e] PATTERN FILE");

void Search(string path, Func<string, bool> wanted)
{
    long found = 0;
    foreach (var line in File.ReadLines(path))
        if (wanted(line)) { output.WriteLine(line); found++; }
    output.WriteLine(found);
}
