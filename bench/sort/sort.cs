// Sorts numbers with the library's sort.
Run(int.Parse(args[0]));

static ulong Next(ulong x) => unchecked(x * 6364136223846793005UL + 1442695040888963407UL);

static void Run(int count)
{
    var numbers = new List<long>(count);
    ulong x = 42UL;
    for (int i = 0; i < count; i++) { x = Next(x); numbers.Add((long)(x >> 20)); }
    numbers.Sort();
    long check = 0;
    for (int i = 0; i < count; i += 1000) check ^= numbers[i];
    Console.WriteLine(check);
}
