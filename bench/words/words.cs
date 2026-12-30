// Counts the words of a generated text and lists the most frequent: strings, a hash table and a sort.
using System.Runtime.InteropServices;
using System.Text;

Run(int.Parse(args[0]));

static ulong Next(ulong x) => unchecked(x * 6364136223846793005UL + 1442695040888963407UL);

static string Text(int words)
{
    var sb = new StringBuilder();
    ulong x = 42UL;
    for (int i = 0; i < words; i++)
    {
        x = Next(x);
        ulong a = (x >> 33) % 300UL;
        x = Next(x);
        ulong b = (x >> 33) % 300UL;
        if (i > 0) sb.Append(' ');
        sb.Append("word");
        sb.Append((long)(a * b));
    }
    return sb.ToString();
}

static void Run(int words)
{
    var text = Text(words);
    var counts = new Dictionary<string, int>();
    foreach (var word in text.Split(' ')) CollectionsMarshal.GetValueRefOrAddDefault(counts, word, out _)++;
    var list = new List<(string Word, int Count)>();
    foreach (var (word, count) in counts) list.Add((word, count));
    list.Sort((a, b) => a.Count != b.Count ? b.Count - a.Count : string.CompareOrdinal(a.Word, b.Word));
    for (int i = 0; i < 5; i++) Console.WriteLine($"{list[i].Word} {list[i].Count}");
    Console.WriteLine(list.Count);
}
