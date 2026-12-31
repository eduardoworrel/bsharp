using System;
using System.Collections.Generic;
using System.Linq;

interface IShape { double Area(); string Name { get; } }

abstract class Shape : IShape
{
    public abstract double Area();
    public virtual string Name => GetTypeName();
    protected abstract string GetTypeName();
    public override string ToString() => $"{Name} with area {Area():F2}";
}

class Circle : Shape
{
    private readonly double radius;
    public Circle(double radius) { this.radius = radius; }
    public override double Area() => Math.PI * radius * radius;
    protected override string GetTypeName() => "circle";
}

class Rectangle : Shape
{
    public double Width { get; set; }
    public double Height { get; set; }
    public override double Area() { return Width * Height; }
    protected override string GetTypeName() { return "rectangle"; }
}

sealed class Square : Rectangle
{
    public Square(double side) { Width = side; Height = side; }
    public override string Name => "square";
}

static class Program
{
    static void Main()
    {
        List<Shape> shapes = new List<Shape> { new Circle(1.5), new Rectangle { Width = 2, Height = 3 }, new Square(4) };
        foreach (Shape s in shapes) Console.WriteLine(s);
        double total = 0;
        for (int i = 0; i < shapes.Count; i++) total += shapes[i].Area();
        Console.WriteLine("total {0:F3}", total);
        Shape biggest = shapes[0];
        foreach (var s in shapes) if (s.Area() > biggest.Area()) biggest = s;
        Console.WriteLine(biggest.Name);
        Console.WriteLine(shapes.Any(s => s is Circle));
        IShape first = shapes.First();
        Console.WriteLine(first.Name);
        Console.WriteLine(shapes.Max(s => s.Area()) > 15);
    }
}
