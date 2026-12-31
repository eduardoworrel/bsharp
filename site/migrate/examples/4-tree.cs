class Folder
{
    public string Name { get; }
    public Folder? Parent { get; private set; }
    public List<Folder> Children { get; } = new();

    public Folder(string name) { Name = name; }

    public void Add(Folder child)
    {
        child.Parent = this;
        Children.Add(child);
    }

    public string Path() => Parent == null ? Name : Parent.Path() + "/" + Name;
}
