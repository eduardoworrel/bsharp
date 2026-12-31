# User interfaces

One app runs in a terminal, in a window and in a browser page. It holds its state, describes what is on screen and changes when something happens:

```csharp
using System.UI;

enum Msg { More, Less }

class Counter : App<Msg>
{
    private int _count;

    public void View(mut Ui<Msg> ui)
    {
        ui.Text($"Count: {_count}");
        ui.Row((mut ui) =>
        {
            ui.Button("Less", Msg.Less, default, _count == 0);
            ui.PrimaryButton("More", Msg.More);
        }, new Style { Gap = 1 });
    }

    public mut void On(move Msg message, mut Commands<Msg> commands) => _count += message is Msg.More ? 1 : -1;
}

UiApp.Run(new Counter(), "Counter", 320, 160);
```

```
bsharp run counter.bs                   # terminal
bsharp run counter.bs -- --window       # window
bsharp run counter.bs --web             # page, served on this machine
bsharp build counter.bs --web -o site   # page to publish: static files
```

`View` only reads the state (`this` is a read-only borrow there), so describing the screen can never change the app. `On` gets each message once, by `move`. After every message the app is asked for a new view and only what is different is drawn.

Complete programs: [counter](../examples/ui/counter.bs), [task list](../examples/ui/tasks.bs), [gallery of controls](../examples/ui/gallery.bs), [board of cards](../demos/board/board.bs).

## Where it runs

| Call | Runs in |
|---|---|
| `UiApp.Run(app, title)` | the page in a browser; elsewhere the terminal, or a window when there is no terminal. `--window` and `--terminal` choose |
| `TerminalApp.Run(app)` | the terminal, on a separate screen that goes away at the end |
| `WindowApp.Run(app, title, width, height)` | a window; returns false when there is no screen |
| `WebApp.Run(app)` | the page, in programs built with `--web` |

- **Terminal**: colours up to 24 bits, mouse, pasted text, and the terminal back as it was even when the program fails or is killed.
- **Window**: drawn by the library, with no other libraries to install. Linux (X11, also under Wayland), Windows and macOS. Follows the light or dark theme and the density of the screen.
- **Page**: real elements, so the browser gives its own text editing, selection and accessibility. Text is never read as HTML and links that would run code are dropped.

## Elements

All of them are methods of `Ui<M>`. Messages are values of the app's own type; controls that carry data take a function that makes the message.

| Containers | |
|---|---|
| `Column`, `Row` | children one below the other or side by side |
| `Panel(title, …)` | a column with a border and a title |
| `Scroll(key, …)` | scrolls when the content does not fit |
| `VirtualList(key, count, row)` | long lists: only the rows in sight are described |
| `Dialog(title, …)`, `Overlay` | over everything else; takes all input |
| `Tabs(names, selected, select)`, `Table(header, widths, rows)` | |

| Content | |
|---|---|
| `Text`, `Heading`, `Muted`, `Link` | |
| `Progress(part)`, `Divider()`, `Spacer()` | |
| `Canvas(width, height, draw)` | lines, boxes, circles and text in coordinates of your own. In a terminal they become braille dots |

| Controls | Sends |
|---|---|
| `Button`, `PrimaryButton`, `Checkbox`, `Switch`, `Radio`, `Item` | the message, when pressed |
| `Input`, `Password`, `TextArea` | the whole new text. The app keeps it and passes it back as `value`, so it can also refuse it |
| `Slider` | the new number |

`OnEnter(message)` after an `Input` sends a message when Enter is pressed there.

`OnDrag(message)` and `OnDrop(message)` are called inside a container, about that container. The first lets the pointer pick it up and says when that begins; the second is sent to the place where it is left. The app remembers what is being carried. A finger picks up after resting for a moment. Offer buttons too, for those who use a keyboard: [board.bs](../demos/board/board.bs) does.

Two calls belong to no element: `Shortcut(key, message)`, for keys that nothing focused uses, and `Every(name, milliseconds, message)`, a timer that lives while the view declares it.

`double x = ui.Motion("name", target, milliseconds)` gives a number that moves smoothly to `target` each time the target changes. Use it for a size, a colour (`Color.Mix`) or a drawing.

### Keys

Focus, scroll position and cursor belong to an element. Without a key, an element is known by its place among its siblings. Give a `key` to what can move, appear or go away, and to what `Commands.Focus` must find.

## Looks

`Style` holds colours, border, text look and layout. Lengths are in units: one cell in a terminal, 8 pixels (1/12 inch) in windows and pages.

- `Grow` shares the room that is left; `Width`, `Height`, `MinWidth`, `MaxWidth`, `MinHeight` and `MaxHeight` set limits.
- `Align` places children across the container, `Self` overrides it for one element, `Justify` spreads them along it.
- `Color.Accent`, `Muted`, `Border`, `Danger` and the other roles follow the theme. `Color.Rgb` and `Color.Hex` do not.

`ui.Width` and `ui.Height` tell the room there is, for views that adapt to it.

## Scripts and directions

Windows and pages show any script the system has fonts for. Emoji have their colours. Letters that join (Arabic), marks and the syllables of the scripts of India, Southeast Asia and other regions take the form their font gives them, and text that mixes directions is put in order. A text that begins with a letter of a right-to-left script starts at the right side, in fields too. In a terminal, that is up to the terminal.

Chinese, Japanese, Korean and other languages are written through the input method of the system: IBus or fcitx on Linux, and the ones that come with Windows and macOS. What is being composed shows underlined in the field, and only finished text reaches the app. Password fields do not use them.

## Screen readers

Pages are plain HTML, which browsers already explain to screen readers. Terminals show their text. A window tells what it holds through the system: UI Automation on Windows, NSAccessibility on macOS and AT-SPI on Linux. Narrator, VoiceOver, Orca and other assistive programs learn the kind, name, state and place of each control, the text of labels and fields letter by letter, and what changes. They can also press controls, move the focus, select text and write in fields.

Names come from what is written on a control. A field takes its placeholder, or its key when it has none; so do `Slider` and its key. While a dialog is open, only the dialog can be reached. A password shows only how long it is.

Nothing is prepared or sent while no assistive program runs. In tests, `FakeWindow.Reader` plays one: `Parts` is what it was told, and `Ask` acts in its name.

## Pages that draw by themselves

A page can also use a B# program without `App`, as a part that computes. The program implements `PageModule`: `Call(name, numbers)` answers the scripts, and `Numbers` is an array that they read in place.

```csharp
PageModule.Run(new Particles());
```

```js
import { load } from './module.js';
const program = await load('app.wasm');   // also in a worker
program.call('advance', x, y);
draw(program.numbers());                  // a Float32Array over the program's memory, valid until the next call
```

Build it with `--web` in a folder that has your own `index.html`: the build does not replace it. [demos/particles](../demos/particles) is a whole page.

## Commands

`On` receives `Commands<M>` to ask for more than a change of state:

| | |
|---|---|
| `Run(() => …)` | works in another task and sends the message it returns; `Run(sender => …)` sends several |
| `Fetch(address, r => …)` | makes an HTTP request. The browser makes it in a page; elsewhere `HttpClient` does. `Status` 0 means there was no answer |
| `After(milliseconds, message)` | sends the message once, later |
| `Focus(key)`, `SetTitle`, `Copy`, `Open(address)`, `Quit()` | |

The interface goes on while tasks and requests run. When the app ends, tasks that still run are cancelled.

A page has one thread, so its tasks take turns with the interface: they give their turn when they wait, use a channel or call `Task.Yield()`. A long calculation that does none of these holds the page until it ends.

A function given to `Run` must own what it uses, because it runs on another task: the compiler refuses one that borrows the app's state.

## Testing

`AppTester` uses an app the way a person would, without a screen. Time is virtual in `test` blocks.

```csharp
test "counts"
{
    var app = new AppTester<Msg>(new Counter());
    app.Click("More");
    app.Press(Key.Tab);
    Assert.True(app.Shows("Count: 1"));
}
```

- `Click(name)` finds a control by text or key and fails when it is not there or something covers it.
- `Drag(name, onto)` carries an element to another, both known by key, text or title.
- `Advance(milliseconds)` lets timers, tasks and movements run.
- `Requests` lists what the app asked for with `Fetch`, and `Reply(status, body)` answers. Tests never use the network.
- `new AppTester<Msg>(app, 600, 400, scale: 1.0)` tests the app as a window: sizes are pixels, and `Draw()` gives the picture.

`FakeTerminal` and `FakeWindow` replace the whole terminal or window. They play a script of events, and `TerminalApp.RunOn` and `WindowApp.RunOn` use them through `provide`.

## Lower levels

- `System.Tty`: the `Terminal` service, decoded keys and mouse, a `Grid` of cells that writes only its differences, and an `Emulator` that reads what a program wrote.
- `Picture`: shapes and text on pixels, `Save` as PNG. It does not need a window.
- `Window`: the window as a service, for programs that draw by themselves.

## How it works

`Ui` records a flat `Tree` of nodes. `Tree.Layout` places them with a few rules of flexbox, measuring text with the backend (`TextMetrics`). `Scene` keeps focus, scrolling and text editing for terminals and windows. `TerminalPainter` and `WindowPainter` draw the scene; `WebApp` turns the same tree into changes to the page. `Host` turns input into messages and keeps timers, tasks and movements.

In C: `runtime/tty.c` (terminal), `runtime/gfx.c` (shapes, TrueType and CFF fonts) with `runtime/gfx/bidi.h` (the order of mixed directions, UAX #9) and `runtime/gfx/shape.h` (OpenType substitution and positioning, with `southeast.h` for Khmer and Burmese and `universal.h` for the scripts of the Universal Shaping Engine) and `runtime/gfx/color.h` (emoji: PNG pictures and COLR outlines), `runtime/win.c` with one file for each system in `runtime/win/` (Linux: the X11 protocol in `x11.h`, input methods in `ibus.h` and screen readers in `atspi.h`, both over D-Bus in `dbus.h`), and `runtime/web.c` and `runtime/bsmodule.c` with the page in `runtime/web/`. A file is linked only when the program uses it. `eng/fonts.py` made the fonts in `runtime/fonts/`, and `eng/chars.py` the table of characters.

Checks that need more than `bsharp test`: `eng/run-tty.py` (a real terminal), `eng/run-window.py` (a virtual screen), `eng/run-uia.py` (UI Automation, in Wine), `eng/run-cocoa.py` (the window of macOS, on a Mac or with GNUstep), `eng/run-text.py` (compares shaping with HarfBuzz and order with ICU) and `eng/run-web.mjs` (Chromium).

## Not there yet

- The letter rules of a few scripts are written from their descriptions and were not compared with another program, because there was no font to test with: Old Uyghur, Chorasmian, Makasar, Nandinagari, Dives Akuru, Khitan small script, Cypro-Minoan, Tangsa, Toto, Vithkuqi, Kawi and Nag Mundari.
- The macOS window has not been tried on a Mac. Its tests on Linux use GNUstep in the place of Cocoa, which checks how it opens and what it tells screen readers, not what it draws.
