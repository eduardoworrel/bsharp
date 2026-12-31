class Visits
{
    private static int _total;
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _pages = new();

    public event Action<string>? Seen;

    public void Add(string page)
    {
        _total++;
        lock (_gate)
        {
            _pages[page] = _pages.GetValueOrDefault(page) + 1;
        }
        Seen?.Invoke(page);
    }

    public int Of(string page) => _pages.GetValueOrDefault(page);
}
