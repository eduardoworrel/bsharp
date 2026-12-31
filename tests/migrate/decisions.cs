using System;
using System.Collections.Generic;
using System.Linq;

class TreeNode
{
    public string Name;
    public TreeNode? Parent;
    public List<TreeNode> Children = new();
    public TreeNode(string name) { Name = name; }
    public void Add(TreeNode child) { child.Parent = this; Children.Add(child); }
    public string Path => Parent == null ? Name : Parent.Path + "/" + Name;
}

class Bus
{
    public event Action<string>? Said;
    private static int count;
    private readonly object gate = new();
    public void Say(string s) { lock (gate) { count++; } Said?.Invoke(s); }
}

class Program
{
    static void Main()
    {
        var root = new TreeNode("root");
        var kid = new TreeNode("kid");
        root.Add(kid);
        Console.WriteLine(kid.Path);
        var bus = new Bus();
        bus.Said += s => Console.WriteLine(s);
        bus.Say("hi");
        dynamic d = 3;
        Console.WriteLine(d + 1);
        Console.WriteLine(root.GetType().Name);
        var random = new Random(42);
        Console.WriteLine(random.Next(10) < 10);
    }
}
