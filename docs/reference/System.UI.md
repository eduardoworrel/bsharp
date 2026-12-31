# System.UI

## Align

Position of children across the direction of their container. `Auto`: containers and text fill, controls keep their size.

```csharp
enum Align { Auto, Start, Center, End, Stretch }
```

## App<M>

A program with a user interface. The object holds the state; `View` describes it and `On` changes it.
The same app runs in a terminal (`TerminalApp.Run`), a window (`WindowApp.Run`) and a browser (`WebApp.Run`).

```csharp
interface App<[Owned] M>
{
    void View(mut Ui<M> ui);
    mut void On(move M message, mut Commands<M> commands);
    /// Runs once, before the first view.
    mut void Start(mut Commands<M> commands);
}
```

## AppRequest

A request that an app made and that waits for `AppTester.Reply`.

```csharp
struct AppRequest
{
    string Method;
    string Address;
    string Body;
}
```

## AppTester<M>

Uses an app the way a person would, without a screen. Time is virtual inside `test` blocks.

```csharp
class AppTester<[Owned] M>
{
    string Title { get; }
    /// Last text the app copied.
    string Clipboard { get; }
    /// Last address the app opened.
    string Opened { get; }
    /// What the app asked for with `Commands.Fetch` and has no answer yet, oldest first. Tests never use the network.
    view List<AppRequest> Requests { get; }
    /// The app in a terminal, with sizes in cells.
    AppTester(move App<M> app, int width = 60, int height = 20) : this(move app, new TerminalMetrics(), 1, width, height);
    /// The app in a window, with sizes in pixels. `scale` 2 is a screen with twice the usual density.
    AppTester(move App<M> app, int width, int height, double scale) : this(move app, new WindowMetrics(scale), 4, width, height);
    bool IsRunning { get; }
    mut void Press(Key key);
    mut void Type(string text);
    mut void Paste(string text);
    mut void Point(Pointer pointer);
    mut void Resize(int width, int height);
    /// Answers the oldest request. Status 0 is a request that failed, with the reason as body.
    mut void Reply(int status, string body);
    /// Clicks the control with this text or key. Fails the test if there is none that can be used.
    mut void Click(string name);
    /// Takes an element with the pointer and leaves it on another. Both are known by key, text or title.
    mut void Drag(string name, string onto);
    bool Has(string name);
    /// Key or text of the element that has the keyboard; empty when none has.
    string Focused();
    /// Lets time pass: timers fire and background work runs.
    mut void Advance(int milliseconds);
    /// What the app shows, as text. In a window: the texts in sight, one per line.
    string Screen();
    bool Shows(string text);
    /// The window as the person sees it. Only for apps tested in a window.
    Picture Draw(bool dark = false);
    /// Place and size of the control with this text or key, in cells or pixels.
    (int X, int Y, int Width, int Height) Bounds(string name);
}
```

## Area

A rectangle of the window, in pixels.

```csharp
record struct Area(int X, int Y, int Width, int Height);
```

## BorderKind

```csharp
enum BorderKind { None, Line, Rounded, Double, Thick }
```

## BrowserDom

```csharp
layer BrowserDom : Dom
{
    mut void Create(int element, string tag);
    mut void Insert(int parent, int element, int before);
    mut void Remove(int element);
    mut void Set(int element, string attribute, string value);
    mut void Unset(int element, string attribute);
    mut void Text(int element, string text);
    mut void Value(int element, string text);
    mut void Draw(int element, string commands);
    mut void Focus(int element, bool inside);
    mut void SetTitle(string title);
    mut void Copy(string text);
    mut void Open(string address);
    mut void Request(int id, string method, string address, string body);
    int Width();
    int Height();
}
```

## Color

A colour: the default of its context, a theme role, a terminal palette entry or 24-bit RGB.

```csharp
record struct Color(uint Bits)
{
    static Color Default { get; }
    static Color Of(Role role);
    static Color Palette(int index);
    static Color Rgb(int r, int g, int b);
    static Color Hex(uint rgb);
    static Color Text { get; }
    static Color Muted { get; }
    static Color Accent { get; }
    static Color OnAccent { get; }
    static Color Surface { get; }
    static Color Raised { get; }
    static Color Border { get; }
    static Color Success { get; }
    static Color Warning { get; }
    static Color Danger { get; }
    static Color Black { get; }
    static Color Red { get; }
    static Color Green { get; }
    static Color Yellow { get; }
    static Color Blue { get; }
    static Color Magenta { get; }
    static Color Cyan { get; }
    static Color White { get; }
    static Color Gray { get; }
    bool IsDefault { get; }
    bool IsRole { get; }
    bool IsPalette { get; }
    bool IsRgb { get; }
    Role Role { get; }
    int Index { get; }
    int R { get; }
    int G { get; }
    int B { get; }
    /// 24-bit value of a colour that is neither default nor a role.
    uint ToRgb();
    /// Nearest entry of the 256-colour palette.
    int ToPalette256();
    /// Nearest of the 16 basic colours.
    int ToPalette16();
    /// Mixes two RGB colours: 0 gives this one, 1 the other.
    Color Mix(Color other, double t);
}
```

## Commands<M>

What `On` can ask for besides changing the state.

```csharp
class Commands<[Owned] M>
{
    mut void Quit();
    mut void SetTitle(string title);
    mut void Copy(string text);
    /// Moves the keyboard to the element with this key.
    mut void Focus(string key);
    /// Opens an address outside the app.
    mut void Open(string address);
    /// Sends the message once, later.
    mut void After(int milliseconds, move M message);
    /// Makes an HTTP request without blocking the interface and sends the message made from the answer.
    mut void Fetch(string address, move ResponseMessage<M> answer);
    mut void Fetch(string method, string address, string body, move ResponseMessage<M> answer);
    /// Runs `work` in its own task and sends what it returns. The interface stays responsive meanwhile.
    mut void Run(move Func<M> work);
    /// Like `Run`, for work that sends messages as it advances.
    mut void Run(move Action<Sender<M>> work);
}
```

## Composition

Text that an input method is still building. Positions count bytes of the text.

```csharp
struct Composition
{
    string Text;
    int Caret;
    /// The part being converted; empty when there is none.
    int From;
    int To;
}
```

## Content<M>

```csharp
delegate void Content<[Owned] M>(mut Ui<M> ui);
```

## Dom

The page an app is shown in. Elements are numbers chosen by the app: 0 is none, 1 the main content, 2 the layer for dialogs.

```csharp
service Dom
{
    mut void Create(int element, string tag);
    /// Puts an element inside `parent`, before a sibling or at the end (0).
    mut void Insert(int parent, int element, int before);
    mut void Remove(int element);
    mut void Set(int element, string attribute, string value);
    mut void Unset(int element, string attribute);
    mut void Text(int element, string text);
    /// Text or number inside an input, without disturbing the cursor.
    mut void Value(int element, string text);
    mut void Draw(int element, string commands);
    /// Gives the keyboard to an element, or to the first control inside it.
    mut void Focus(int element, bool inside);
    mut void SetTitle(string title);
    mut void Copy(string text);
    mut void Open(string address);
    mut void Request(int id, string method, string address, string body);
    /// Size of the room for the app, in pixels.
    int Width();
    int Height();
}
```

## Drawing

```csharp
delegate void Drawing(mut Painter painter);
```

## Edges

Space on the four sides, in units.

```csharp
record struct Edges(int Top, int Right, int Bottom, int Left)
{
    Edges(int all) : this(all, all, all, all);
    Edges(int vertical, int horizontal) : this(vertical, horizontal, vertical, horizontal);
    static implicit operator Edges(int all);
}
```

## FakeWindow

A window without a screen, for tests: events come from a script and the last picture stays available.

```csharp
layer FakeWindow : Window
{
    bool Dark;
    bool IsOpen { get; }
    string Title;
    string Clipboard;
    string Opened;
    PointerShape Shape { get; }
    /// Plays a screen reader: the program tells what the window holds.
    bool Reader;
    /// What the program told last.
    List<Part> Parts { get; }
    mut void Ask(ulong part, move PartRequest request);
    /// Where the program says that the person types.
    Option<Area> Caret { get; }
    /// How many pictures the program showed.
    int Shown { get; }
    FakeWindow(int width = 800, int height = 600, double scale = 1.0);
    /// The last picture shown.
    view Picture Last { get; }
    mut void Send(Key key);
    mut void Type(string text);
    mut void Send(move WindowEvent e);
    /// An input method shows text that is not finished, with the cursor after it.
    mut void Compose(string text);
    mut void Click(int x, int y);
    /// Nothing happens for a while: the program can draw and work.
    mut void Pause(int milliseconds);
    mut bool Open(string title, int width, int height);
    mut void Close();
    Size Size();
    double Scale();
    bool IsDark();
    mut void Show(Picture picture);
    mut void SetTitle(string title);
    mut void Copy(string text);
    mut void Browse(string address);
    mut void SetPointer(PointerShape shape);
    mut void SetCaret(Option<Area> caret);
    bool IsRead();
    mut void Describe(move List<Part> parts);
    long Now();
    mut Option<WindowEvent> Read(int timeout);
}
```

## IndexMessage<M>

```csharp
delegate M IndexMessage<M>(int index);
```

## Justify

How spare room along the container is used.

```csharp
enum Justify { Start, Center, End, Between }
```

## Key

A key press. `Char` holds the character when `Code` is `KeyCode.Char`.

```csharp
record struct Key(KeyCode Code, char Char, KeyMods Mods)
{
    static Key Of(char c);
    static Key Of(KeyCode code, KeyMods mods = KeyMods.None);
    static Key Ctrl(char c);
    static Key Alt(char c);
    static Key Enter { get; }
    static Key Tab { get; }
    static Key Escape { get; }
    static Key Backspace { get; }
    static Key Up { get; }
    static Key Down { get; }
    static Key Left { get; }
    static Key Right { get; }
    bool Has(KeyMods mod);
    /// The key types its character: no Ctrl, Alt or Super held.
    bool IsText { get; }
    string ToString();
}
```

## KeyCode

```csharp
enum KeyCode
{
    Char, Enter, Tab, Backspace, Delete, Insert, Escape, Up, Down, Left, Right, Home, End, PageUp, PageDown,
    F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,
}
```

## KeyMods

```csharp
enum KeyMods { None = 0, Shift = 1, Alt = 2, Ctrl = 4, Super = 8 }
```

## Node

One element, described by the app and placed by the layout.

```csharp
class Node
{
    NodeKind Kind;
    /// Identity across redraws: comes from the keys and positions of the element and its containers.
    ulong Id;
    string Key;
    string Text;
    /// Placeholder, title or address, depending on the kind.
    string Extra;
    Style Style;
    int Parent;
    /// Index after the last descendant.
    int End;
    bool Disabled;
    bool Secret;
    bool AutoFocus;
    bool Checked;
    double Value;
    double Min;
    double Max;
    double Step;
    /// Lines of text a TextArea shows.
    int Rows;
    List<Shape> Shapes;
    int Message;
    int Change;
    int Submit;
    int Drag;
    int Drop;
    int X;
    int Y;
    int W;
    int H;
    List<TextLine> Lines;
    /// Full height of what a Scroll or TextArea holds.
    int ContentHeight;
    int Offset;
    int Caret;
    int Anchor;
    /// Part of the text that an input method is still building, and the part of it being converted.
    int ComposedFrom;
    int ComposedTo;
    int ConvertedFrom;
    int ConvertedTo;
    bool IsContainer { get; }
    bool IsEditor { get; }
    bool CanFocus { get; }
    bool Contains(int x, int y);
}
```

## NodeKind

```csharp
enum NodeKind
{
    Column, Row, Scroll, Overlay, Text, Button, Input, TextArea, Checkbox, Switch, Radio, Slider, Progress, Divider, Spacer, Canvas, Item, Link,
}
```

## NumberMessage<M>

```csharp
delegate M NumberMessage<M>(double value);
```

## PageModule

A program without an interface of its own, for a page that draws by itself: its scripts call the program and read what
it holds. Build it with `--web`; the page loads it with `load` of `module.js`, also inside a worker.

```csharp
interface PageModule
{
    /// What a script asked for with `call(name, ...numbers)`. The script gets the result.
    mut double Call(string name, double[] numbers);
    /// What `numbers()` gives to the script, without a copy.
    float[] Numbers { get; }
    /// Keeps the program ready for the scripts. It does not return.
    static void Run(move PageModule module);
}
```

## Painter

Records what a `Canvas` shows. Coordinates go from 0 to the size given to the canvas.

```csharp
struct Painter
{
    Painter();
    mut void Line(double x1, double y1, double x2, double y2, Color color, double thickness = 1.0);
    mut void Box(double x, double y, double w, double h, Color color);
    mut void Circle(double x, double y, double radius, Color color);
    mut void Text(double x, double y, string text, Color color);
}
```

## Part

A part of a window as screen readers and other assistive programs see it.

```csharp
class Part
{
    ulong Id;
    /// Index of the part that holds it; -1 for the window.
    int Parent;
    PartRole Role;
    string Name;
    /// The text of a label or a field. A password shows only how long it is.
    string Text;
    Area Place;
    /// Some of it is on screen, not scrolled away.
    bool Visible;
    bool Focusable;
    bool Focused;
    bool Disabled;
    bool Checked;
    /// It answers to `Press`.
    bool Pressable;
    double Value;
    double Min;
    double Max;
    double Step;
    int Caret;
    int Anchor;
    double TextSize;
    TextLook Look;
    int LineHeight;
    List<PartLine> Lines;
}
```

## PartLine

A line of text on the screen: bytes [Start, Start + Length) of the text of its part, with the left and the top in pixels.

```csharp
record struct PartLine(int Start, int Length, int X, int Y, bool Right);
```

## PartRequest

What an assistive program asks a part to do in the name of the person.

```csharp
enum PartRequest
{
    Press,
    Focus,
    /// Changes the whole text of a field.
    Write(string Text),
    Set(double Value),
    /// Moves the cursor to `Caret`, selecting from `Anchor`.
    Select(int Anchor, int Caret)
}
```

## PartRole

What a part of a window is, for those who do not see it.

```csharp
enum PartRole { Window, Dialog, Group, List, Scroll, Text, Heading, Button, Field, TextArea, Password, Checkbox, Switch, Radio, Slider, Progress, Item, Link, Image }
```

## Picture

Pixels to draw on. Shapes have smooth edges; text uses the fonts that come with the library, and those of the system for other scripts.
Colours must be RGB or palette entries: roles are for `View`.

```csharp
class Picture
{
    int Width { get; }
    int Height { get; }
    Picture(int width, int height);
    Picture Clone();
    /// Limits drawing to an area; right and bottom are outside it.
    mut void Clip(int left, int top, int right, int bottom);
    mut void NoClip();
    mut void Fill(int x, int y, int width, int height, Color color, double opacity = 1.0);
    /// A box with round corners.
    mut void Box(double x, double y, double width, double height, double radius, Color color, double opacity = 1.0);
    /// The edge of a box, drawn on the inside.
    mut void Outline(double x, double y, double width, double height, double radius, double thickness, Color color, double opacity = 1.0);
    mut void Circle(double x, double y, double radius, Color color, double opacity = 1.0);
    mut void Line(double x1, double y1, double x2, double y2, double thickness, Color color, double opacity = 1.0);
    /// `y` is the line the letters stand on.
    mut void Text(double x, double y, string text, double size, Color color, TextLook look = TextLook.None, double opacity = 1.0);
    static double TextWidth(string text, double size, TextLook look = TextLook.None);
    /// Whether the text goes from right to left: its first letter decides.
    static bool FromRight(string text);
    /// How far from the left of a line of text the caret stands before the character at `at`.
    static double CaretX(string text, int at, double size, TextLook look = TextLook.None);
    /// The place in a line of text nearest to `x`.
    static int OffsetAt(string text, double x, double size, TextLook look = TextLook.None);
    /// The `index`th stretch that a part of a line covers, from the left; false when there are no more.
    /// A part has several when the line mixes directions.
    static bool TextSpan(string text, int from, int to, int index, double size, TextLook look, mut double left, mut double right);
    Color At(int x, int y);
    /// Writes a PNG file. False when it could not.
    bool Save(string path);
}
```

## Pointer

Mouse or touch. Coordinates are the backend's own: cells in a terminal, pixels in a window.

```csharp
record struct Pointer(PointerKind Kind, PointerButton Button, int X, int Y, int WheelX, int WheelY, KeyMods Mods);
```

## PointerButton

```csharp
enum PointerButton { None, Left, Middle, Right }
```

## PointerKind

```csharp
enum PointerKind { Down, Up, Move, Wheel }
```

## PointerShape

```csharp
enum PointerShape { Arrow, Text, Hand }
```

## Response

Answer to a request made with `Commands.Fetch`. `Status` 0 means there was no answer; `Body` then says why.

```csharp
struct Response
{
    int Status;
    string Body;
    bool IsOk { get; }
}
```

## ResponseMessage<M>

```csharp
delegate M ResponseMessage<M>(move Response response);
```

## Role

What a colour is for. Each backend picks the actual value, in light and dark variants.

```csharp
enum Role { Text, Muted, Accent, OnAccent, Surface, Raised, Border, Success, Warning, Danger }
```

## RowContent<M>

```csharp
delegate void RowContent<[Owned] M>(mut Ui<M> ui, int index);
```

## Sender<M>

Lets a task talk to the interface.

```csharp
class Sender<[Owned] M>
{
    void Send(move M message);
}
```

## Shape

Drawing on a `Canvas`, in the coordinates the canvas declares.

```csharp
enum Shape
{
    Line(double X1, double Y1, double X2, double Y2, double Thickness, Color Color),
    Box(double X, double Y, double W, double H, Color Color),
    Circle(double X, double Y, double Radius, Color Color),
    Label(double X, double Y, string Text, Color Color)
}
```

## Style

Looks and size of an element. Lengths are in units: one cell in a terminal, 8 pixels in windows and browsers.

```csharp
record struct Style
{
    Color Fg;
    Color Bg;
    Color BorderColor;
    BorderKind Border;
    bool Bold;
    bool Italic;
    bool Underline;
    bool Strike;
    bool Dim;
    bool Mono;
    /// One line, cut at the edge, instead of wrapping.
    bool NoWrap;
    /// Text size relative to normal: 2 is twice as big. 0 means 1. Terminals have a single size.
    double Scale;
    Edges Padding;
    int Gap;
    /// Fixed and limiting sizes; 0 means not set.
    int Width;
    int Height;
    int MinWidth;
    int MaxWidth;
    int MinHeight;
    int MaxHeight;
    /// Share of the spare room in the container.
    int Grow;
    Align Align;
    /// Overrides the container's `Align` for this element.
    Align Self;
    Justify Justify;
    /// Position of the text inside its element.
    Align TextAlign;
}
```

## SystemWindow

A window of the system the program runs in: X11 (also under Wayland), Windows or macOS.

```csharp
layer SystemWindow : Window
{
    mut bool Open(string title, int width, int height);
    mut void Close();
    Size Size();
    double Scale();
    bool IsDark();
    mut void Show(Picture picture);
    mut void SetTitle(string title);
    mut void Copy(string text);
    mut void Browse(string address);
    mut void SetPointer(PointerShape shape);
    mut void SetCaret(Option<Area> caret);
    bool IsRead();
    mut void Describe(move List<Part> parts);
    long Now();
    mut Option<WindowEvent> Read(int timeout);
}
```

## TerminalApp

Runs apps in the terminal.

```csharp
static class TerminalApp
{
    /// Takes over the terminal until the app quits. Ctrl+C also quits, unless the app uses it.
    static void Run<[Owned] M>(move App<M> app);
    /// Same, on the terminal provided by the caller.
    static void RunOn<[Owned] M>(move App<M> app) needs Terminal;
}
```

## TextLine

Bytes [Start, Start + Length) of a text, shown on one line `Width` wide.
`Right`: the line belongs to a text that goes from right to left.

```csharp
record struct TextLine(int Start, int Length, int Width, bool Right = false);
```

## TextLook

`FromRight` and `FromLeft` give the direction of a line; without them its first letter decides.

```csharp
enum TextLook { None = 0, Bold = 1, Italic = 2, Mono = 4, FromRight = 8, FromLeft = 16 }
```

## TextMessage<M>

```csharp
delegate M TextMessage<M>(move string text);
```

## TextMetrics

What the layout needs to know about a backend.

```csharp
interface TextMetrics
{
    int UnitX { get; }
    int UnitY { get; }
    int BorderSize { get; }
    int TextWidth(string text, Style style);
    int LineHeight(Style style);
    /// Whether the text goes from right to left.
    bool FromRight(string text);
    /// How far from the left the caret stands before the character at `at` of a line. `right`: the direction of the line.
    int CaretX(string line, int at, Style style, bool right);
    /// The place in a line nearest to `x`.
    int OffsetAt(string line, int x, Style style, bool right);
    /// Room a control needs around its text.
    int ControlWidth(NodeKind kind);
    int ControlHeight(NodeKind kind);
    /// Room for the title of a container above its content; 0 when it is written on the border.
    int TitleHeight { get; }
}
```

## TextUnits

Text as people see it: whole characters (grapheme clusters) and the columns they take.

```csharp
static class TextUnits
{
    /// Columns the text takes in a terminal.
    static int Width(string text);
    /// Columns of a single character: 0, 1 or 2.
    static int Width(char c);
    /// End of the visible character that starts at `at`.
    static int Next(string text, int at, mut int width);
    static int Next(string text, int at);
    /// Start of the visible character that ends at `at`.
    static int Previous(string text, int at);
    static int LineStart(string text, int at);
    static int LineEnd(string text, int at);
    static int WordLeft(string text, int at);
    static int WordRight(string text, int at);
    /// Moves an offset back to the start of the character it falls in.
    static int Align(string text, int at);
}
```

## Tree

The elements of one view, in the order they were declared: each is followed by its descendants.

```csharp
class Tree
{
    List<Node> Nodes;
    int Next(int i);
    int Find(ulong id);
    int FindKey(string key);
    /// The element that takes all input: the last overlay, or the root.
    int Top();
    /// Deepest element at a point, or -1.
    int Hit(int x, int y);
    mut void Layout(TextMetrics m, int width, int height);
    /// A divider separates what is on both sides of it.
    bool Vertical(int i);
    /// `Align` in force for a child.
    Align CrossAlign(int child);
    /// Breaks text into lines at most `width` wide, between words where it can.
    static List<TextLine> Wrap(TextMetrics m, string text, int width, Style style);
}
```

## Ui<M>

Describes what is on screen. An app's `View` calls it from top to bottom every time something changes.

```csharp
struct Ui<[Owned] M>
{
    /// Room available, in units, for views that adapt to it.
    int Width { get; }
    int Height { get; }
    /// Children one below the other.
    mut void Column(Content<M> content, Style style = default, string key = "");
    /// Children side by side.
    mut void Row(Content<M> content, Style style = default, string key = "");
    /// A column with a border and a title.
    mut void Panel(string title, Content<M> content, Style style = default, string key = "");
    /// A column that scrolls when its content does not fit. The key keeps its position between redraws.
    mut void Scroll(string key, Content<M> content, Style style = default);
    /// Covers everything else and takes all input while it is shown.
    mut void Overlay(Content<M> content, Style style = default, string key = "");
    /// A box in the middle of the screen, over everything else.
    mut void Dialog(string title, Content<M> content, Style style = default);
    /// Long lists: only the rows in sight are described. `rowHeight` is in units; 0 is one line of text.
    mut void VirtualList(string key, int count, RowContent<M> row, int rowHeight = 0, Style style = default);
    mut void Text(string text, Style style = default);
    mut void Heading(string text);
    mut void Muted(string text);
    /// Opens an address, outside the app.
    mut void Link(string text, string address);
    /// Takes the spare room of its container.
    mut void Spacer();
    /// A line across its container.
    mut void Divider();
    /// How much is done, from 0 to 1.
    mut void Progress(double part, Style style = default);
    /// Free drawing, `width` by `height` in its own coordinates and stretched to the size of the element.
    mut void Canvas(double width, double height, Drawing draw, Style style = default);
    mut void Button(string text, move M press, Style style = default, bool disabled = false, string key = "");
    /// The main action of its screen.
    mut void PrimaryButton(string text, move M press, bool disabled = false, string key = "");
    mut void Checkbox(string text, bool on, move M toggle, bool disabled = false);
    mut void Switch(string text, bool on, move M toggle, bool disabled = false);
    mut void Radio(string text, bool selected, move M select, bool disabled = false);
    /// One entry of a list, highlighted when selected.
    mut void Item(string text, bool selected, move M select);
    /// A row of names, one of them selected.
    mut void Tabs(string[] names, int selected, IndexMessage<M> select);
    /// A line of text the person can change. `change` receives the whole new text; the app keeps it and passes it back as `value`.
    mut void Input(string key, string value, move TextMessage<M> change, string placeholder = "", bool focus = false, Style style = default);
    /// Text that is not shown as it is typed.
    mut void Password(string key, string value, move TextMessage<M> change, string placeholder = "");
    /// Several lines of text. `rows` is how many are visible, unless the style says a height.
    mut void TextArea(string key, string value, move TextMessage<M> change, string placeholder = "", Style style = default, int rows = 5);
    /// Sent when Enter is pressed in the input declared just before.
    mut void OnEnter(move M message);
    /// Lets the pointer pick up the container that is being described, and tells the app when that begins.
    mut void OnDrag(move M message);
    /// Lets what was picked up be left on the container that is being described. The app knows what it was from `OnDrag`.
    mut void OnDrop(move M message);
    mut void Slider(string key, double value, double min, double max, move NumberMessage<M> change, double step = 0.0, Style style = default);
    /// Columns of text with a header. `widths` are shares of the room.
    mut void Table(string[] header, int[] widths, List<string[]> rows);
    /// A number that moves smoothly to `target` whenever the app gives another one, fast at first and slower at the end.
    /// The first time it is already there. The name tells movements apart.
    mut double Motion(string name, double target, int milliseconds = 200);
    /// Sends a message when the key is pressed and nothing focused uses it.
    mut void Shortcut(Key key, move M message);
    /// Sends a message again and again, for as long as the view declares it. The name tells timers apart.
    mut void Every(string name, int milliseconds, move M message);
}
```

## UiApp

Runs an app wherever the program is: in a page, in a terminal or in a window.

```csharp
static class UiApp
{
    /// In a browser the app takes the page. Elsewhere it takes the terminal, or opens a window when there is no
    /// terminal, as when the program is started from the desktop. The arguments `--window` and `--terminal` choose one.
    static void Run<[Owned] M>(move App<M> app, string title, int width = 900, int height = 640);
}
```

## WebApp

Runs apps in a browser page. Build the program with `--web`.

```csharp
static class WebApp
{
    /// The program is running inside a page.
    static bool IsAvailable { get; }
    /// Shows the app in the page. It does not return: the page keeps the program alive and calls it when something happens.
    static void Run<[Owned] M>(move App<M> app);
}
```

## Window

The window of a program. Sizes and positions are in pixels of the screen.

```csharp
service Window
{
    /// Opens the window; the size is in units of 1/96 inch. False when there is no screen.
    mut bool Open(string title, int width, int height);
    mut void Close();
    Size Size();
    /// Pixels in 1/96 inch: 2 on a screen with twice the usual density.
    double Scale();
    bool IsDark();
    mut void Show(Picture picture);
    mut void SetTitle(string title);
    mut void Copy(string text);
    /// Opens an address in the program that the system uses for it.
    mut void Browse(string address);
    mut void SetPointer(PointerShape shape);
    /// Where the person types, so that input methods show their candidates beside it. None when no field takes text: the keys are commands then.
    mut void SetCaret(Option<Area> caret);
    /// Whether a screen reader or another assistive program wants to know what the window holds.
    bool IsRead();
    /// Tells assistive programs what the window holds now. The first part is the window; the others come after the one that holds them.
    mut void Describe(move List<Part> parts);
    /// Next event, or none after `timeout` milliseconds (-1 waits forever).
    mut Option<WindowEvent> Read(int timeout);
    /// Milliseconds of a clock that only moves forward.
    long Now();
}
```

## WindowApp

Runs apps in a window of their own.

```csharp
static class WindowApp
{
    /// Opens a window and returns when the app quits or the person closes it. False when there is no screen to open it on.
    /// The size is in units of 1/96 inch.
    static bool Run<[Owned] M>(move App<M> app, string title, int width = 900, int height = 640);
    /// Same, on the window provided by the caller.
    static bool RunOn<[Owned] M>(move App<M> app, string title, int width = 900, int height = 640) needs Window;
}
```

## WindowEvent

```csharp
enum WindowEvent
{
    Press(Key Key),
    Paste(string Text),
    Mouse(Pointer Pointer),
    Resized,
    /// An input method is building text, as people do to write Chinese or Japanese: it shows at the cursor and is not part of the field yet. Empty when it ends.
    Compose(Composition Text),
    /// A screen reader or another assistive program asks a part to do something.
    Ask(ulong Part, PartRequest Request),
    /// The system changed between light and dark.
    ThemeChanged,
    /// The person asked to close the window.
    Closed
}
```
