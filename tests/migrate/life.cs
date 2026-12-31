using System;
using System.Text;

class Life
{
    private bool[,] cells;
    private readonly int width, height;

    public Life(int width, int height)
    {
        this.width = width;
        this.height = height;
        cells = new bool[height, width];
    }

    public void Set(int x, int y) { cells[y, x] = true; }

    private int Neighbours(int x, int y)
    {
        int n = 0;
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                int nx = (x + dx + width) % width, ny = (y + dy + height) % height;
                if (cells[ny, nx]) n++;
            }
        return n;
    }

    public void Step()
    {
        var next = new bool[height, width];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int n = Neighbours(x, y);
                next[y, x] = n == 3 || (cells[y, x] && n == 2);
            }
        cells = next;
    }

    public override string ToString()
    {
        var sb = new StringBuilder();
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++) sb.Append(cells[y, x] ? '#' : '.');
            sb.AppendLine();
        }
        return sb.ToString();
    }
}

class Program
{
    static void Main()
    {
        var life = new Life(6, 6);
        life.Set(1, 0); life.Set(2, 1); life.Set(0, 2); life.Set(1, 2); life.Set(2, 2);
        for (int i = 0; i < 4; i++) life.Step();
        Console.Write(life);
    }
}
