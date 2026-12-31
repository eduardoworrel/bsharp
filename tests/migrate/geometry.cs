var points = new List<Vec> { new(3, 4), new(0, 0), new(-1, 2.5) };
points.Sort((a, b) => a.Length.CompareTo(b.Length));
foreach (var p in points) Console.WriteLine($"{p} {p.Length:F3}");
var sum = points.Aggregate(new Vec(0, 0), (a, b) => a + b);
Console.WriteLine(sum);
var grid = new Grid(4, 3);
grid[1, 2] = '#'; grid[0, 0] = '@';
grid.Print();
uint h = 2166136261;
foreach (char c in "hash me") { h ^= c; h *= 16777619; }
Console.WriteLine(h);
Console.WriteLine(Shapes.Area(new Circle(2)) + Shapes.Area(new Rect(2, 3)));
int? none = null;
Console.WriteLine(none ?? -1);
var (q, r) = Divide(17, 5);
Console.WriteLine($"{q} rem {r}");
static (int, int) Divide(int a, int b) => (a / b, a % b);

readonly record struct Vec(double X, double Y)
{
    public double Length => Math.Sqrt(X * X + Y * Y);
    public static Vec operator +(Vec a, Vec b) => new(a.X + b.X, a.Y + b.Y);
    public override string ToString() => $"<{X}, {Y}>";
}

class Grid
{
    private readonly char[,] cells;
    public int Width { get; }
    public int Height { get; }
    public Grid(int width, int height)
    {
        Width = width; Height = height;
        cells = new char[height, width];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++) cells[y, x] = '.';
    }
    public char this[int x, int y] { get => cells[y, x]; set => cells[y, x] = value; }
    public void Print()
    {
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++) Console.Write(this[x, y]);
            Console.WriteLine();
        }
    }
}

interface IShape { double Area(); }
record Circle(double R) : IShape { public double Area() => Math.PI * R * R; }
record Rect(double W, double H) : IShape { public double Area() => W * H; }
static class Shapes { public static double Area(IShape s) => Math.Round(s.Area(), 2); }
