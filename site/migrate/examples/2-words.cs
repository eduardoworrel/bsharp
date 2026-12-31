var text = "one fish two fish red fish blue fish";
var counts = new Dictionary<string, int>();
foreach (var word in text.Split(' '))
{
    if (counts.TryGetValue(word, out var n)) counts[word] = n + 1;
    else counts[word] = 1;
}

foreach (var (word, n) in counts.OrderByDescending(p => p.Value).ThenBy(p => p.Key).Take(3))
    Console.WriteLine($"{word}: {n}");

var lengths = await Task.FromResult(counts.Keys.Select(w => w.Length).ToList());
Console.WriteLine(lengths.Max());
