var orders = new List<string> { "paid", "cancelled", "paid" };

foreach (var order in orders)
    if (order == "cancelled")
        orders.Remove(order);

Console.WriteLine(orders.Count);
