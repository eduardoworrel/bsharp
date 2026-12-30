# System.Tty

## Cell

One column of the screen. `Glyph` is a character, a cluster of the grid, or 0 for the right half of a wide character.

```csharp
record struct Cell(int Glyph, CellStyle Style);
```

## CellStyle

Colours and attributes of one cell. Colours are default, palette or RGB; roles are resolved before drawing.

```csharp
record struct CellStyle(Color Fg, Color Bg, TextAttributes Attributes)
{
    static CellStyle Plain { get; }
    static CellStyle Ink(Color fg, TextAttributes attributes = TextAttributes.None);
}
```

## Emulator

Interprets terminal output into a grid of cells: what a person would see.

```csharp
class Emulator
{
    bool CursorVisible { get; }
    bool FullScreen { get; }
    string Title { get; }
    /// Last text the program sent to the clipboard, still in base64.
    string Clipboard { get; }
    int CursorX { get; }
    int CursorY { get; }
    Emulator(int width, int height);
    view Grid Screen { get; }
    /// The characters on the screen, without trailing spaces.
    string Text();
    mut void Feed(string output);
}
```

## FakeTerminal

A terminal for tests: it draws on an `Emulator` and its events come from a script. Its time is the time of tasks, virtual inside `test` blocks.

```csharp
layer FakeTerminal : Terminal
{
    bool IsActive { get; }
    /// Everything written, as sent.
    System.Text.StringBuilder Output { get; }
    FakeTerminal(int width = 80, int height = 24);
    view Emulator Emulator { get; }
    /// What the screen shows, without trailing spaces.
    string Screen();
    /// Queues raw bytes, as a terminal would send them.
    mut void Send(string bytes);
    mut void Send(Key key);
    mut void Type(string text);
    /// Nothing happens for a while: the program can draw and work.
    mut void Pause(int milliseconds);
    mut void Resize(int width, int height);
    Size Size();
    int Colors();
    mut bool Enter(TerminalModes modes);
    mut void Leave();
    mut void Write(string text);
    long Now();
    mut Option<TerminalEvent> Read(int timeout);
}
```

## Grid

A rectangle of cells.

```csharp
class Grid
{
    int Width { get; }
    int Height { get; }
    Grid(int width, int height);
    mut void Clear();
    mut void Fill(int x, int y, int w, int h, CellStyle style);
    Cell At(int x, int y);
    /// Text of one cell; empty for the right half of a wide character.
    string TextAt(int x, int y);
    /// Changes only the style of a cell.
    mut void Restyle(int x, int y, CellStyle style);
    /// Writes one line of text inside the columns [clipLeft, clipRight) and returns the column after it. A default background keeps what is there.
    mut int Write(int x, int y, string text, CellStyle style, int clipLeft, int clipRight);
    mut int Write(int x, int y, string text, CellStyle style);
    /// The characters of one line, without trailing spaces.
    string Line(int y);
    /// All lines, without trailing spaces or trailing empty lines.
    string ToString();
    /// Terminal output that turns `shown` (null: an unknown screen) into this grid. `colors`: 0 none, 1 basic, 2 palette of 256, 3 RGB.
    string Diff(Grid? shown, int colors);
}
```

## InputDecoder

Turns the bytes a terminal sends into events. Bytes may arrive cut at any point.

```csharp
class InputDecoder
{
    bool IsEmpty { get; }
    /// Bytes are waiting for more: a lone Escape looks like the start of a sequence until time passes.
    bool IsWaiting { get; }
    mut TerminalEvent Take();
    mut void Feed(string bytes);
    /// No more bytes came: what is pending stands for itself.
    mut void Flush();
}
```

## Size

```csharp
record struct Size(int Width, int Height);
```

## SystemTerminal

The terminal the program runs in.

```csharp
layer SystemTerminal : Terminal
{
    Size Size();
    int Colors();
    mut bool Enter(TerminalModes modes);
    mut void Leave();
    mut void Write(string text);
    long Now();
    mut Option<TerminalEvent> Read(int timeout);
}
```

## Terminal

Control of a terminal: size, modes, output and input events.

```csharp
service Terminal
{
    Size Size();
    /// Colours it can show: 0 none, 1 basic, 2 palette of 256, 3 RGB.
    int Colors();
    /// Takes the terminal over. False when input or output is not a terminal.
    mut bool Enter(TerminalModes modes);
    /// Gives the terminal back as it was. Also happens by itself if the program fails.
    mut void Leave();
    mut void Write(string text);
    /// Next event, or none after `timeout` milliseconds (-1 waits forever).
    mut Option<TerminalEvent> Read(int timeout);
    /// Milliseconds of a clock that only moves forward.
    long Now();
}
```

## TerminalEvent

Something the person or the terminal did.

```csharp
enum TerminalEvent
{
    Press(Key Key),
    Paste(string Text),
    Mouse(Pointer Pointer),
    Resized,
    Focused,
    Unfocused,
    /// Answer to `TerminalModes.AskBackground`: the background colour of the terminal.
    Background(Color Color),
    Closed
}
```

## TerminalModes

Modes to turn on while a program owns the terminal.

```csharp
struct TerminalModes
{
    /// Draws on a separate screen; what was there comes back at the end.
    bool FullScreen;
    bool Mouse;
    /// Pasted text arrives whole, as `TerminalEvent.Paste`.
    bool Paste;
    /// Reports when the terminal window gains or loses focus.
    bool Focus;
    /// Tells Ctrl+Enter from Enter and similar pairs, where the terminal can.
    bool KeyDetails;
    static TerminalModes App { get; }
    /// Asks for the background colour; terminals that know it answer with `TerminalEvent.Background`.
    bool AskBackground;
    string On();
    string Off();
}
```

## TextAttributes

```csharp
enum TextAttributes { None = 0, Bold = 1, Dim = 2, Italic = 4, Underline = 8, Reverse = 16, Strike = 32 }
```
