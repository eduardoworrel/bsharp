// Product of two square matrices in flat arrays: loops where every index is checked.
Run(int.Parse(args[0]));

static double[] Matrix(int n, double seed)
{
    var m = new double[n * n];
    for (int i = 0; i < n; i++)
        for (int j = 0; j < n; j++) m[i * n + j] = seed * (double)(i - j) * (double)(i + j);
    return m;
}

static double[] Multiply(double[] a, double[] b, int n)
{
    var c = new double[n * n];
    for (int i = 0; i < n; i++)
        for (int k = 0; k < n; k++)
        {
            double x = a[i * n + k];
            for (int j = 0; j < n; j++) c[i * n + j] += x * b[k * n + j];
        }
    return c;
}

static void Run(int n)
{
    double seed = 1.0 / (double)n / (double)n;
    var c = Multiply(Matrix(n, seed), Matrix(n, seed), n);
    Console.WriteLine((long)(c[(n / 2) * n + n / 2] * 1000000.0));
}
