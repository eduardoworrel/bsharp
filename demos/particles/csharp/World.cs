// Particle Life: each kind of particle is attracted or repelled by each other kind, and groups that look alive appear.
// The idea is of Jeffrey Ventrella (Clusters) and was made popular by Hunar Ahmad (Particle Life).
// bsharp/world.bs is the same program in B#, line by line. Lengths are in units of how far a particle feels another.

struct Particle { public float X, Y, Vx, Vy; public int Kind; }

sealed class World
{
    public const int Kinds = 6;
    private const int Density = 12;       // particles in a square of side 1
    private const float Near = 0.3f;      // closer than this, all repel
    private const float Friction = 0.7071068f;
    private const float Force = 10f;
    private const float Step = 0.02f;
    private const float Reach = 3f;       // of the pointer

    private Particle[] _particles;
    private Particle[] _sorted;           // by cell, so that neighbours are together in memory
    private int[] _start;                 // where each cell begins in _sorted
    private float[] _pull = new float[Kinds * Kinds];
    private float[] _points;              // x, y and kind of each particle, for the page to draw
    private uint _random;

    public int Columns { get; private set; }
    public int Rows { get; private set; }
    public float[] Points => _points;

    public World(int count, float aspect, uint seed)
    {
        Columns = Math.Max(4, (int)(MathF.Sqrt((float)count / (float)Density * aspect) + 0.5f));
        Rows = Math.Max(4, (int)((float)Columns / aspect + 0.5f));
        _particles = new Particle[count];
        _sorted = new Particle[count];
        _start = new int[Columns * Rows + 1];
        _points = GC.AllocateArray<float>(count * 3, pinned: true); // stays where the page looks for it
        NewRules(seed);
        for (int i = 0; i < count; i++)
            _particles[i] = new Particle { X = Next() * (float)Columns, Y = Next() * (float)Rows, Kind = i % Kinds };
        Show();
    }

    public void NewRules(uint seed)
    {
        _random = seed * 2u + 1u;
        for (int i = 0; i < 8; i++) Next();
        for (int i = 0; i < _pull.Length; i++) _pull[i] = Next() * 2f - 1f;
    }

    // From 0 to 1 (xorshift).
    private float Next()
    {
        _random ^= _random << 13;
        _random ^= _random >> 17;
        _random ^= _random << 5;
        return (float)(int)(_random >> 8) / 16777216f;
    }

    private int CellOf(float x, float y) => Math.Min((int)y, Rows - 1) * Columns + Math.Min((int)x, Columns - 1);

    // Counting sort by cell.
    private void Sort()
    {
        for (int c = 0; c < _start.Length; c++) _start[c] = 0;
        for (int i = 0; i < _particles.Length; i++) _start[CellOf(_particles[i].X, _particles[i].Y)]++;
        int sum = 0;
        for (int c = 0; c < _start.Length; c++) { sum += _start[c]; _start[c] = sum; }
        for (int i = _particles.Length - 1; i >= 0; i--)
        {
            int c = CellOf(_particles[i].X, _particles[i].Y);
            _start[c]--;
            _sorted[_start[c]] = _particles[i];
        }
    }

    // `strength` is how much the pointer, at (px, py), pushes what is around it. Negative pulls.
    public void Advance(float px, float py, float strength)
    {
        Sort();
        float width = (float)Columns, height = (float)Rows;
        for (int row = 0; row < Rows; row++)
            for (int column = 0; column < Columns; column++)
            {
                int cell = row * Columns + column;
                for (int i = _start[cell]; i < _start[cell + 1]; i++)
                {
                    var p = _sorted[i];
                    int rules = p.Kind * Kinds;
                    float fx = 0f, fy = 0f;
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            // The world has no edges: what leaves on one side comes back on the other.
                            int r = row + dy, c = column + dx;
                            float x = p.X, y = p.Y;
                            if (r < 0) { r += Rows; y += height; } else if (r >= Rows) { r -= Rows; y -= height; }
                            if (c < 0) { c += Columns; x += width; } else if (c >= Columns) { c -= Columns; x -= width; }
                            int other = r * Columns + c;
                            int end = _start[other + 1];
                            for (int j = _start[other]; j < end; j++)
                            {
                                float ex = _sorted[j].X - x, ey = _sorted[j].Y - y;
                                float d2 = ex * ex + ey * ey;
                                if (d2 >= 1f || d2 == 0f) continue;
                                float d = MathF.Sqrt(d2);
                                float f = d < Near ? d / Near - 1f : _pull[rules + _sorted[j].Kind] * (1f - MathF.Abs(2f * d - 1f - Near) / (1f - Near));
                                fx += ex / d * f;
                                fy += ey / d * f;
                            }
                        }
                    if (strength != 0f)
                    {
                        float ex = p.X - px, ey = p.Y - py;
                        float d2 = ex * ex + ey * ey;
                        if (d2 < Reach * Reach && d2 > 0f)
                        {
                            float d = MathF.Sqrt(d2);
                            float f = strength * (1f - d / Reach);
                            fx += ex / d * f;
                            fy += ey / d * f;
                        }
                    }
                    p.Vx = p.Vx * Friction + fx * Force * Step;
                    p.Vy = p.Vy * Friction + fy * Force * Step;
                    p.X = Wrap(p.X + p.Vx * Step, width);
                    p.Y = Wrap(p.Y + p.Vy * Step, height);
                    _particles[i] = p;
                }
            }
        Show();
    }

    private static float Wrap(float v, float size) => v < 0f ? v + size : v >= size ? v - size : v;

    private void Show()
    {
        for (int i = 0; i < _particles.Length; i++)
        {
            _points[i * 3] = _particles[i].X;
            _points[i * 3 + 1] = _particles[i].Y;
            _points[i * 3 + 2] = (float)_particles[i].Kind;
        }
    }
}
