namespace Shop.Models;

public class Line(string name, decimal price, int count)
{
    public string Name { get; } = name;
    public decimal Total => price * count;
}

public class Cart
{
    private readonly List<Line> _lines = [];
    public int Count => _lines.Count;
    public void Add(string name, decimal price, int count = 1)
    {
        if (count < 1) throw new ArgumentOutOfRangeException(nameof(count));
        _lines.Add(new Line(name, price, count));
    }
    public decimal Total() => _lines.Sum(l => l.Total);
    public IEnumerable<string> Receipt() { foreach (var l in _lines) yield return $"{l.Name,-10}{l.Total,8:F2}"; }
}
