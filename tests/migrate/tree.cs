using System;
using System.Collections.Generic;

class Node<T> where T : IComparable<T>
{
    public T Value;
    public Node<T>? Left;
    public Node<T>? Right;
    public Node(T value) { Value = value; }
}

class SortedTree<T> where T : IComparable<T>
{
    private Node<T>? root;
    public int Count { get; private set; }

    public void Insert(T value)
    {
        root = Insert(root, value);
    }

    private Node<T> Insert(Node<T>? node, T value)
    {
        if (node == null) { Count++; return new Node<T>(value); }
        int c = value.CompareTo(node.Value);
        if (c < 0) node.Left = Insert(node.Left, value);
        else if (c > 0) node.Right = Insert(node.Right, value);
        return node;
    }

    public bool Contains(T value)
    {
        var n = root;
        while (n != null)
        {
            int c = value.CompareTo(n.Value);
            if (c == 0) return true;
            n = c < 0 ? n.Left : n.Right;
        }
        return false;
    }

    public void Walk(Action<T> visit) => Walk(root, visit);
    private static void Walk(Node<T>? n, Action<T> visit)
    {
        if (n == null) return;
        Walk(n.Left, visit);
        visit(n.Value);
        Walk(n.Right, visit);
    }
}

class Program
{
    static void Main()
    {
        var t = new SortedTree<int>();
        foreach (var x in new[] { 5, 3, 8, 1, 4, 8 }) t.Insert(x);
        t.Walk(v => Console.Write($"{v} "));
        Console.WriteLine(t.Count);
        Console.WriteLine(t.Contains(4));
        Console.WriteLine(t.Contains(6));
    }
}
