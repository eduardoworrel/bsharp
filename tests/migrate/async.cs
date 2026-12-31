using System;
using System.Collections.Generic;
using System.Threading.Tasks;

class Loader
{
    private int calls;
    public async Task<int> LoadAsync(int id)
    {
        await Task.Delay(5);
        calls++;
        if (id < 0) throw new ArgumentException("negative id");
        return id * 10;
    }
    public async Task<int> LoadAll(List<int> ids)
    {
        int sum = 0;
        foreach (var id in ids) sum += await LoadAsync(id);
        return sum;
    }
    public int Calls => calls;
}

class Program
{
    static async Task Main()
    {
        var loader = new Loader();
        Console.WriteLine(await loader.LoadAll(new List<int> { 1, 2, 3 }));
        try { await loader.LoadAsync(-1); }
        catch (ArgumentException e) { Console.WriteLine(e.Message); }
        Console.WriteLine(loader.Calls);
    }
}
