// Points of the Mandelbrot set, one task per group of rows: independent work on every processor.
using System.Threading.Tasks;

Run(int.Parse(args[0]));

static int Row(int y, int size)
{
    int inside = 0;
    double ci = 2.0 * (double)y / (double)size - 1.0;
    for (int x = 0; x < size; x++)
    {
        double cr = 2.0 * (double)x / (double)size - 1.5;
        double zr = 0.0, zi = 0.0;
        int i = 0;
        while (i < 200 && zr * zr + zi * zi <= 4.0)
        {
            double t = zr * zr - zi * zi + cr;
            zi = 2.0 * zr * zi + ci;
            zr = t;
            i++;
        }
        if (i == 200) inside++;
    }
    return inside;
}

static void Run(int size)
{
    var rows = new int[size];
    Parallel.For(0, size, y => rows[y] = Row(y, size));
    long total = 0;
    foreach (var n in rows) total += n;
    Console.WriteLine(total);
}
