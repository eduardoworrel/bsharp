using System;
using System.Collections.Generic;
using System.Linq;

public enum Category { Tool, Food, Toy }

public record Item(string Name, Category Category, int Quantity, double Price)
{
    public double Total => Quantity * Price;
    public override string ToString() => $"{Name} x{Quantity}";
}

public class Inventory
{
    private readonly Dictionary<string, Item> items = new Dictionary<string, Item>();
    public int Count { get { return items.Count; } }

    public void Add(Item item)
    {
        if (items.ContainsKey(item.Name))
        {
            var old = items[item.Name];
            items[item.Name] = old with { Quantity = old.Quantity + item.Quantity };
        }
        else
        {
            items.Add(item.Name, item);
        }
    }

    public bool Remove(string name) => items.Remove(name);

    public Item? Find(string name) => items.TryGetValue(name, out var item) ? item : null;

    public double Value() => items.Values.Sum(i => i.Total);

    public IEnumerable<Item> OfCategory(Category c) => items.Values.Where(i => i.Category == c);
}

public class Program
{
    static string Describe(Item? item) => item switch
    {
        null => "nothing",
        { Quantity: 0 } => "sold out",
        { Category: Category.Toy } => $"toy {item.Name}",
        _ => $"{item.Name} x{item.Quantity}",
    };

    public static void Main()
    {
        var inv = new Inventory();
        inv.Add(new Item("hammer", Category.Tool, 3, 12.5));
        inv.Add(new Item("apple", Category.Food, 10, 0.25));
        inv.Add(new Item("robot", Category.Toy, 1, 40));
        inv.Add(new Item("apple", Category.Food, 5, 0.25));
        Console.WriteLine(inv.Count);
        Console.WriteLine(inv.Value());
        Console.WriteLine(Describe(inv.Find("apple")));
        Console.WriteLine(Describe(inv.Find("robot")));
        Console.WriteLine(Describe(inv.Find("pear")));
        foreach (var i in inv.OfCategory(Category.Food)) Console.WriteLine(i);
        Console.WriteLine(inv.Remove("hammer"));
        Console.WriteLine(inv.Count);
    }
}
