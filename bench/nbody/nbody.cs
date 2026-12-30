// Planets around the sun: floating point arithmetic over a small array of structs.
Run(int.Parse(args[0]));

static Body[] Planets() => new Body[] {
    new Body(0.0, 0.0, 0.0, 0.0, 0.0, 0.0, Sun.Mass),
    new Body(4.84143144246472090, -1.16032004402742839, -0.103622044471123109, 0.00166007664274403694 * Sun.Days, 0.00769901118419740425 * Sun.Days, -0.0000690460016972063023 * Sun.Days, 0.000954791938424326609 * Sun.Mass),
    new Body(8.34336671824457987, 4.12479856412430479, -0.403523417114321381, -0.00276742510726411831 * Sun.Days, 0.00499852801234917238 * Sun.Days, 0.0000230417297573763929 * Sun.Days, 0.000285885980666130812 * Sun.Mass),
    new Body(12.8943695621391310, -15.1111514016986312, -0.223307578892655734, 0.00296460137564761618 * Sun.Days, 0.00237847173959480950 * Sun.Days, -0.0000296589568540237556 * Sun.Days, 0.0000436624404335156298 * Sun.Mass),
    new Body(15.3796971148509165, -25.9193146099879641, 0.179258772950371181, 0.00268067772490389322 * Sun.Days, 0.00162824170038242295 * Sun.Days, -0.0000951592254519715870 * Sun.Days, 0.0000515138902046611451 * Sun.Mass),
};

static void Advance(Body[] bodies, double dt)
{
    for (int i = 0; i < bodies.Length; i++)
    {
        for (int j = i + 1; j < bodies.Length; j++)
        {
            double dx = bodies[i].X - bodies[j].X, dy = bodies[i].Y - bodies[j].Y, dz = bodies[i].Z - bodies[j].Z;
            double d2 = dx * dx + dy * dy + dz * dz;
            double mag = dt / (d2 * Math.Sqrt(d2));
            double mi = bodies[i].Mass * mag, mj = bodies[j].Mass * mag;
            bodies[i].Vx -= dx * mj; bodies[i].Vy -= dy * mj; bodies[i].Vz -= dz * mj;
            bodies[j].Vx += dx * mi; bodies[j].Vy += dy * mi; bodies[j].Vz += dz * mi;
        }
    }
    for (int i = 0; i < bodies.Length; i++)
    {
        bodies[i].X += dt * bodies[i].Vx; bodies[i].Y += dt * bodies[i].Vy; bodies[i].Z += dt * bodies[i].Vz;
    }
}

static double Energy(Body[] bodies)
{
    double e = 0.0;
    for (int i = 0; i < bodies.Length; i++)
    {
        double v2 = bodies[i].Vx * bodies[i].Vx + bodies[i].Vy * bodies[i].Vy + bodies[i].Vz * bodies[i].Vz;
        e += 0.5 * bodies[i].Mass * v2;
        for (int j = i + 1; j < bodies.Length; j++)
        {
            double dx = bodies[i].X - bodies[j].X, dy = bodies[i].Y - bodies[j].Y, dz = bodies[i].Z - bodies[j].Z;
            e -= bodies[i].Mass * bodies[j].Mass / Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }
    return e;
}

static void Run(int steps)
{
    var bodies = Planets();
    double px = 0.0, py = 0.0, pz = 0.0;
    foreach (var b in bodies) { px += b.Vx * b.Mass; py += b.Vy * b.Mass; pz += b.Vz * b.Mass; }
    bodies[0].Vx = -px / Sun.Mass; bodies[0].Vy = -py / Sun.Mass; bodies[0].Vz = -pz / Sun.Mass;
    for (int i = 0; i < steps; i++) Advance(bodies, 0.01);
    Console.WriteLine((long)(Energy(bodies) * 1000000000.0));
}

struct Body
{
    public double X, Y, Z, Vx, Vy, Vz, Mass; public Body(double x, double y, double z, double vx, double vy, double vz, double mass) { X = x; Y = y; Z = z; Vx = vx; Vy = vy; Vz = vz; Mass = mass; }
}

static class Sun
{
    public const double Mass = 4.0 * Math.PI * Math.PI;
    public const double Days = 365.24;
}
