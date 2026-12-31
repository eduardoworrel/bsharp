public static class Settings
{
    const string Path = "size.txt";

    public static int PageSize() =>
        File.Exists(Path) && int.TryParse(
            File.ReadAllText(Path), out var n)
        ? n : 25;
}

public class SettingsTests
{
    [Fact]
    public void Page_size_from_a_file()
    {
        // a real file, on the real disk
        File.WriteAllText("size.txt", "50\n");
        Assert.Equal(50, Settings.PageSize());
    }
}
