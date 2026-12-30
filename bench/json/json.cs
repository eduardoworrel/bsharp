// Writes and reads a list of records as JSON, with the code that the source generator writes for the type.
using System.Text.Json;
using System.Text.Json.Serialization;

Run(int.Parse(args[0]));

static List<Item> Items(int count)
{
    var items = new List<Item>();
    for (int i = 0; i < count; i++) items.Add(new Item(i, $"item {i}", (double)i * 0.25, new List<string> { "red", $"tag{i % 10}" }, i % 3 == 0));
    return items;
}

static void Run(int count)
{
    var items = Items(count);
    double total = 0.0;
    int active = 0;
    for (int round = 0; round < 5; round++)
    {
        var text = JsonSerializer.Serialize(items, Shapes.Default.ListItem);
        items = JsonSerializer.Deserialize(text, Shapes.Default.ListItem)!;
        foreach (var item in items) { total += item.Price + (double)item.Tags[1].Length; if (item.Active) active++; }
    }
    Console.WriteLine($"{(long)total} {active}");
}

record Item(int Id, string Name, double Price, List<string> Tags, bool Active);

[JsonSerializable(typeof(List<Item>))]
partial class Shapes : JsonSerializerContext;
