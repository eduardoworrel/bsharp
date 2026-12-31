// What the page calls.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.JavaScript;

public static partial class Particles
{
    private static World s_world = new World(6, 1f, 0u);

    public static void Main() { }

    [JSExport] internal static void Start(int count, float aspect, int seed) => s_world = new World(count, aspect, (uint)seed);
    [JSExport] internal static void Rules(int seed) => s_world.NewRules((uint)seed);
    [JSExport] internal static void Advance(float x, float y, float strength) => s_world.Advance(x, y, strength);
    [JSExport] internal static int Columns() => s_world.Columns;
    [JSExport] internal static int Rows() => s_world.Rows;
    [JSExport] internal static int Count() => s_world.Points.Length;
    // The page reads the numbers in place, as it does with B#. The array is pinned.
    [JSExport] internal static unsafe int Address() => (int)Unsafe.AsPointer(ref s_world.Points[0]);
}
