class Connection : IDisposable
{
    private bool _closed;
    public string Query(string sql)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        return "42 rows";
    }
    public void Dispose() => _closed = true;
}

class Program
{
    static void Finish(Connection connection)
    {
        Console.WriteLine(connection.Query("commit"));
        connection.Dispose();
    }

    static void Main()
    {
        var connection = new Connection();
        Finish(connection);
        Console.WriteLine(connection.Query("select"));
    }
}
