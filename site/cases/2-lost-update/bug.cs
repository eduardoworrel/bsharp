int sold = 0;

void Sell()
{
    for (int i = 0; i < 1_000_000; i++) sold += 1;
}

await Task.WhenAll(Task.Run(Sell), Task.Run(Sell));

Console.WriteLine(sold);
