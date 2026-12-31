static int Total(string quantity, int price)
{
    int.TryParse(quantity, out var count);
    return count * price;
}

Console.WriteLine(Total("3 units", 20));
