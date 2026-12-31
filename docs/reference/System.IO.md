# System.IO

## ByteBuffer

Growing byte array.

```csharp
class ByteBuffer
{
    ByteBuffer();
    int Length { get; }
    /// The storage; only the first `Length` bytes hold data.
    ref byte[] Data { get; }
    byte this[int index] { get; }
    /// Makes room for at least `count` more bytes and returns how many fit now.
    mut int Reserve(int count);
    /// Appends what one read of the stream gives and returns how many bytes that was; 0 is the end.
    mut int Fill<[Owned] S>(mut S from, int room = 16384) fails IoError where S : Stream;
    /// Counts as data the `count` bytes that the caller wrote in `Data`, after the first `Length`.
    mut void Advance(int count);
    mut void Add(byte value);
    mut void Add(byte[] data);
    mut void Add(byte[] data, int offset, int count);
    mut void Add(string text);
    /// Drops the first `count` bytes and moves the rest down.
    mut void Consume(int count);
    mut void Clear();
    /// Cuts the end or adds zeros.
    mut void Resize(int length);
    /// Replaces bytes from `at` on, growing if they go past the end.
    mut void WriteAt(int at, byte[] data, int offset, int count);
    /// The contents as an array of the exact size; the buffer is left empty.
    mut byte[] Take();
    byte[] ToArray();
}
```

## Directory

```csharp
static class Directory
{
    static bool Exists(string path) needs FileSystem;
    /// Creates the directory and any missing parent. An existing one is fine.
    static void Create(string path) needs FileSystem fails IoError;
    /// Removes the directory and everything inside. Links are removed, not followed.
    static void Delete(string path) needs FileSystem fails IoError;
    /// Paths of all files below the directory, in name order. Links to directories are listed, not entered.
    static List<string> Walk(string path) needs FileSystem fails IoError;
    static void Copy(string from, string to) needs FileSystem fails IoError;
    /// New empty directory with an unused name inside the system's temporary one.
    static string CreateTemp(string prefix) needs FileSystem, Random, Environment fails IoError;
}
```

## DirectoryEntry

```csharp
record struct DirectoryEntry(string Name, FileKind Kind);
```

## File

Common file work, through whatever `FileSystem` is provided.

```csharp
static class File
{
    static bool Exists(string path) needs FileSystem;
    static FileStream Open(string path) needs FileSystem fails IoError;
    static FileStream Create(string path) needs FileSystem fails IoError;
    static byte[] ReadAllBytes(string path) needs FileSystem fails IoError;
    /// The file must be UTF-8; a byte order mark at the start is dropped.
    static string ReadAllText(string path) needs FileSystem fails IoError;
    /// Lines without their ends (`\n` or `\r\n`).
    static List<string> ReadAllLines(string path) needs FileSystem fails IoError;
    static void WriteAllBytes(string path, byte[] data) needs FileSystem fails IoError;
    static void WriteAllText(string path, string text) needs FileSystem fails IoError;
    static void AppendAllText(string path, string text) needs FileSystem fails IoError;
    /// Replaces the content in one step: whoever reads sees the old file or the new one, never half of it.
    static void WriteAtomically(string path, byte[] data) needs FileSystem, Random fails IoError;
}
```

## FileInfo

```csharp
readonly record struct FileInfo(FileKind Kind, long Length, DateTime Modified, int Permissions)
{
    bool IsFile { get; }
    bool IsDirectory { get; }
}
```

## FileKind

```csharp
enum FileKind { File, Directory, SymbolicLink, Other }
```

## FileMode

```csharp
enum FileMode
{
    /// Read an existing file.
    Read,
    /// Write from the start; what the file had is gone.
    Create,
    /// Read and write a file that must not exist yet.
    CreateNew,
    /// Write after the end; the file is created if needed.
    Append,
    /// Read and write; the file is created if needed and keeps its content.
    ReadWrite,
}
```

## FileStream

An open file. Closed when its owner's scope ends.

```csharp
abstract class FileStream : Stream
{
    abstract mut long Position() fails IoError;
    /// Moves to a byte counted from the start.
    abstract mut void Seek(long position) fails IoError;
    abstract mut void SeekToEnd() fails IoError;
    abstract mut long Length() fails IoError;
    abstract mut void SetLength(long length) fails IoError;
    /// Waits until the content is safe on the device.
    abstract mut void Sync() fails IoError;
    /// Takes the file's advisory lock, held until `Unlock` or close.
    abstract mut void Lock(bool shared = false) fails IoError;
    /// Same without waiting; false when someone else holds it.
    abstract mut bool TryLock(bool shared = false) fails IoError;
    abstract mut void Unlock() fails IoError;
    /// Closes now and reports what the destructor would have to ignore.
    abstract mut void Close() fails IoError;
}
```

## FileSystem

Files as a service. `HostFileSystem` is the disk; `MemoryFileSystem` lives in memory, for tests.

```csharp
shareable service FileSystem
{
        FileStream Open(string path, FileMode mode) fails IoError;
        /// Follows links.
    FileInfo GetInfo(string path) fails IoError;
        /// Describes a link itself.
    FileInfo GetLinkInfo(string path) fails IoError;
        /// Entries in name order, without `.` and `..`.
    List<DirectoryEntry> List(string directory) fails IoError;
        /// Creates one directory; its parent must exist.
    void CreateDirectory(string path) fails IoError;
        /// Removes a file or a link.
    void Remove(string path) fails IoError;
        /// Removes an empty directory.
    void RemoveDirectory(string path) fails IoError;
        /// Renames in one step, replacing a file that has the new name.
    void Rename(string from, string to) fails IoError;
        void Copy(string from, string to) fails IoError;
        void CreateLink(string path, string target) fails IoError;
        string ReadLink(string path) fails IoError;
        void SetPermissions(string path, int mode) fails IoError;
        void SetModified(string path, DateTime time) fails IoError;
        /// Absolute path without links.
    string GetRealPath(string path) fails IoError;
}
```

## HostFileSystem

```csharp
layer HostFileSystem : FileSystem
{
    FileStream Open(string path, FileMode mode) fails IoError;
    FileInfo GetInfo(string path) fails IoError;
    FileInfo GetLinkInfo(string path) fails IoError;
    List<DirectoryEntry> List(string directory) fails IoError;
    void CreateDirectory(string path) fails IoError;
    void Remove(string path) fails IoError;
    void RemoveDirectory(string path) fails IoError;
    void Rename(string from, string to) fails IoError;
    void Copy(string from, string to) fails IoError;
    void CreateLink(string path, string target) fails IoError;
    string ReadLink(string path) fails IoError;
    void SetPermissions(string path, int mode) fails IoError;
    void SetModified(string path, DateTime time) fails IoError;
    string GetRealPath(string path) fails IoError;
}
```

## IoError

Failure of a file, network, process or TLS operation.

```csharp
class IoError
{
    readonly IoErrorKind Kind;
    /// What was being done, as in "open".
    readonly string Operation;
    /// The path, address or program involved; may be empty.
    readonly string Target;
    /// Extra explanation; may be empty.
    readonly string Detail;
    IoError(IoErrorKind kind, string operation, string target, string detail = "");
    string ToString();
    static string Describe(IoErrorKind kind);
}
```

## IoErrorKind

What went wrong. The numbers are shared with runtime/bsio.h.

```csharp
enum IoErrorKind
{
    Other = 1, NotFound, PermissionDenied, AlreadyExists, NotADirectory, IsADirectory, DirectoryNotEmpty, InvalidInput, TimedOut, ConnectionRefused, ConnectionReset,
    AddressInUse, Unreachable, HostNotFound, Unsupported, BrokenPipe, UnexpectedEnd, StorageFull, InvalidData, Closed, Cancelled, Busy, Security,
}
```

## LineReader<S>

Reads a stream line by line, keeping only the current one in memory, whatever the size of the whole.

    var lines = new LineReader(File.Open("server.log")?);
    while (lines.Read()?) if (lines.Line.Contains("error")) Console.WriteLine(lines.Line);

```csharp
class LineReader<[Owned] S> where S : Stream
{
    LineReader(move S from);
    /// The line that the last `Read` arrived at, without its end (`\n` or `\r\n`). Bytes that are not UTF-8 stay as they are.
    view string Line { get; }
    /// Goes to the next line; false when there are no more.
    mut bool Read() fails IoError;
}
```

## MemoryFileSystem

Files in memory, for tests. Starts with only `/`, which is also what relative paths start from.
Behaves like a POSIX disk: links, permissions, locks, and open files that outlive their removal.

```csharp
layer MemoryFileSystem : FileSystem
{
    /// Every operation on this path fails with the given error until `ClearFailures`.
    void FailOn(string path, IoErrorKind kind);
    void ClearFailures();
    /// The modification time given to files from now on.
    void SetTime(DateTime now);
    FileStream Open(string path, FileMode mode) fails IoError;
    FileInfo GetInfo(string path) fails IoError;
    FileInfo GetLinkInfo(string path) fails IoError;
    List<DirectoryEntry> List(string directory) fails IoError;
    void CreateDirectory(string path) fails IoError;
    void Remove(string path) fails IoError;
    void RemoveDirectory(string path) fails IoError;
    void Rename(string from, string to) fails IoError;
    void Copy(string from, string to) fails IoError;
    void CreateLink(string path, string target) fails IoError;
    string ReadLink(string path) fails IoError;
    void SetPermissions(string path, int mode) fails IoError;
    void SetModified(string path, DateTime time) fails IoError;
    string GetRealPath(string path) fails IoError;
}
```

## MemoryStream

Stream over memory: reads what is written to it, or a given content.

```csharp
class MemoryStream : Stream
{
    MemoryStream();
    MemoryStream(byte[] content);
    MemoryStream(string content);
    mut int Read(mut byte[] buffer, int offset, int count) fails IoError;
    mut void Write(byte[] data, int offset, int count) fails IoError;
    byte[] ToArray();
}
```

## Path

Path text. Nothing here touches the disk. `/` separates everywhere; `\` and drive letters are also understood on Windows.

```csharp
static class Path
{
    static bool IsAbsolute(string path);
    /// Joins with one separator. An absolute second part replaces the first.
    static string Join(string a, string b);
    static string Join(string a, string b, string c);
    /// Last part of the path: `c.txt` in `/a/b/c.txt`.
    static view string GetFileName(string path);
    /// Everything before the last part, or null for a root or a bare name.
    static view string? GetDirectoryName(string path);
    /// With the dot, as in `.txt`; empty when there is none. `.profile` is a name, not an extension.
    static view string GetExtension(string path);
    static view string GetFileNameWithoutExtension(string path);
    static string ChangeExtension(string path, string extension);
    /// Resolves `.` and `..` in the text and removes repeated separators. Links are not followed.
    static string Normalize(string path);
    /// How to reach `path` from the directory `from`. Both must be absolute or both relative.
    static string GetRelative(string from, string path);
}
```

## Stream

Bytes in order: a file, a connection, a pipe or memory. Freed when its owner's scope ends.

```csharp
abstract class Stream
{
    /// Reads up to `count` bytes into `buffer` from `offset` on. Returns how many arrived; 0 is the end.
    abstract mut int Read(mut byte[] buffer, int offset, int count) fails IoError;
    /// Writes all of the given bytes.
    abstract mut void Write(byte[] data, int offset, int count) fails IoError;
    virtual mut void Flush() fails IoError;
    mut void Write(byte[] data) fails IoError;
    mut void Write(string text) fails IoError;
    /// Fills the range or fails with `UnexpectedEnd`.
    mut void ReadExactly(mut byte[] buffer, int offset, int count) fails IoError;
    /// Everything that is left, up to `limit` bytes; more than that fails with `InvalidData`.
    mut byte[] ReadToEnd(int limit = int.MaxValue) fails IoError;
    mut string ReadTextToEnd(int limit = int.MaxValue) fails IoError;
    /// Copies what is left to another stream and returns how many bytes that was.
    mut long CopyTo<[Owned] S>(mut S to) fails IoError where S : Stream;
}
```
