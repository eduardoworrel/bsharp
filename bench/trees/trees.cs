// Builds and frees many small trees: allocation and release of memory.
Run(int.Parse(args[0]));

static Node Build(int depth) => depth == 0 ? new Node(null, null) : new Node(Build(depth - 1), Build(depth - 1));

static void Run(int max)
{
    var kept = Build(max);
    for (int depth = 4; depth <= max; depth += 4)
    {
        int rounds = 1 << (max - depth + 4);
        long nodes = 0;
        for (int i = 0; i < rounds; i++) nodes += (long)Build(depth).Count();
        Console.WriteLine($"{rounds} trees of depth {depth}: {nodes}");
    }
    Console.WriteLine($"kept: {kept.Count()}");
}

class Node(Node? left, Node? right)
{
    public Node? Left = left;
    public Node? Right = right;
    public int Count() => 1 + (Left?.Count() ?? 0) + (Right?.Count() ?? 0);
}
