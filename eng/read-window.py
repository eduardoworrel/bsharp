#!/usr/bin/env python3
"""Reads and works a window as a screen reader does, through AT-SPI. eng/run-window.py starts it, on a session bus of its own:
dbus-run-session -- /usr/bin/python3 eng/read-window.py PROGRAM, with tests/window/form.bs as the program."""
import subprocess, sys, time
launcher = subprocess.Popen(["/usr/libexec/at-spi-bus-launcher"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
app = subprocess.Popen([sys.argv[1]], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)

def run(*args): return subprocess.run(args, capture_output=True, text=True, timeout=20).stdout.strip()
def wait(what, get, limit=20):
    end = time.time() + limit
    while True:
        while loop.iteration(False): pass
        v = get()
        if v: return v
        if time.time() > end: raise AssertionError("waited in vain for " + what)
        time.sleep(0.02)
def reader(on): run("gdbus", "call", "--session", "--dest", "org.a11y.Bus", "--object-path", "/org/a11y/bus", "--method", "org.freedesktop.DBus.Properties.Set", "org.a11y.Status", "IsEnabled", f"<{str(on).lower()}>")

import gi
from gi.repository import GLib
import pyatspi
loop = GLib.MainContext.default()
news = []
def heard(e):
    try: news.append((e.type.split("system")[0].strip(":"), e.source.name, e.detail1, e.detail2, e.any_data))
    except Exception: pass  # what is gone has no name any more
def got(kind, name=None, data=None): return lambda: [n for n in news if n[0].startswith(kind) and (name is None or n[1] == name) and (data is None or n[4] == data)]

try:
    window = wait("the window", lambda: run("xdotool", "search", "--name", "^form").split("\n")[0])
    run("xdotool", "windowfocus", "--sync", window)
    title = lambda: run("xdotool", "getwindowname", window)
    desktop = pyatspi.Registry.getDesktop(0)
    programs = lambda: [a for a in desktop if a and a.name == "bsharp"]
    # A person can start the screen reader when the program already runs.
    reader(True)
    root = wait("the program to show up", programs)[0]
    pyatspi.Registry.registerEventListener(heard, "object", "window")
    frame = wait("its window", lambda: root.childCount and root[0])
    assert frame.getRoleName() == "frame" and frame.name.startswith("form ["), frame.name

    def find(role, name=None):
        found = [c for c in all_of(frame) if c.getRoleName() == role and (name is None or c.name == name)]
        assert len(found) == 1, (role, name, found)
        return found[0]
    def all_of(o):
        yield o
        for c in o:
            if c: yield from all_of(c)
    def on(o, state): return o.getState().contains(state)

    roles = [c.getRoleName() for c in frame]
    assert roles == ["heading", "label", "entry", "password text", "text", "check box", "toggle button", "radio button", "radio button", "slider", "progress bar", "list", "image", "push button", "push button", "push button"], roles
    entry, note, slider = find("entry", "Your name"), find("text", "note"), find("slider")
    assert on(entry, pyatspi.STATE_FOCUSED) and on(frame, pyatspi.STATE_ACTIVE)
    assert not on(find("push button", "Never"), pyatspi.STATE_ENABLED) and on(find("push button", "More"), pyatspi.STATE_ENABLED)
    assert find("image", "drawn") and find("list", "Rows").childCount == 3 and find("list", "Rows")[1].getState().contains(pyatspi.STATE_SELECTED)
    assert entry.parent == frame and find("list item", "Row 2").getIndexInParent() == 2 and frame.parent == root

    # Reading by letters, words and lines, counted in characters and not in bytes.
    said = find("label", "It has one of each. Não é grande.").queryText()
    assert said.characterCount == 33 and said.getText(20, 23) == "Não"
    piece = lambda t, at, unit: tuple(t.getTextAtOffset(at, unit))
    assert piece(said, 24, pyatspi.TEXT_BOUNDARY_CHAR) == ("é", 24, 25), piece(said, 24, pyatspi.TEXT_BOUNDARY_CHAR)
    assert piece(said, 21, pyatspi.TEXT_BOUNDARY_WORD_START) == ("Não ", 20, 24), piece(said, 21, pyatspi.TEXT_BOUNDARY_WORD_START)
    assert piece(said, 25, pyatspi.TEXT_BOUNDARY_SENTENCE_START) == ("Não é grande.", 20, 33), piece(said, 25, pyatspi.TEXT_BOUNDARY_SENTENCE_START)
    lines = note.queryText()
    assert piece(lines, 3, pyatspi.TEXT_BOUNDARY_LINE_START) == ("first line\n", 0, 11) and piece(lines, 15, pyatspi.TEXT_BOUNDARY_LINE_START) == ("second line", 11, 22)

    # Places on the screen: the second line is under the first, and a point leads back to its letter.
    a, b = lines.getCharacterExtents(0, pyatspi.DESKTOP_COORDS), lines.getCharacterExtents(11, pyatspi.DESKTOP_COORDS)
    assert a[0] == b[0] and b[1] == a[1] + a[3] and a[2] > 0, (a, b)
    assert lines.getOffsetAtPoint(b[0] + 1, b[1] + 2, pyatspi.DESKTOP_COORDS) == 11
    box = entry.queryComponent().getExtents(pyatspi.DESKTOP_COORDS)
    assert frame.queryComponent().getAccessibleAtPoint(box.x + 5, box.y + 5, pyatspi.DESKTOP_COORDS) == entry

    # What the person does is told.
    run("xdotool", "key", "B"); wait("the typed letter", got("object:text-changed:insert", "Your name", "B")); wait("the cursor", got("object:text-caret-moved", "Your name"))
    assert entry.queryText().getText(0, -1) == "AnaB"
    run("xdotool", "key", "Tab"); wait("the focus", got("object:state-changed:focused", "secret"))
    run("xdotool", "key", "h", "i"); wait("dots", lambda: find("password text").queryText().getText(0, -1) == "••"); assert "[hi]" in title()
    assert not [n for n in news if n[1] == "secret" and n[4] in ("h", "i")]  # a password is never said
    run("xdotool", "key", "Tab", "Tab", "space"); wait("the check", got("object:state-changed:checked", "I agree"))

    # What the screen reader does is done.
    wait("agreement", lambda: "agree=true" in title())
    find("toggle button", "Dark").queryAction().doAction(0); wait("the switch", lambda: "dark=false" in title())
    find("radio button", "Two").queryAction().doAction(0); wait("the choice", lambda: "pick=1" in title())
    find("list item", "Row 2").queryAction().doAction(0); wait("the row", got("object:state-changed:selected", "Row 2"))
    slider.queryValue().currentValue = 70; wait("the volume", lambda: "volume=70" in title()); wait("its news", got("object:property-change:accessible-value", "volume"))
    entry.queryEditableText().setTextContents("Zoé"); wait("the name", lambda: "[Zoé]" in title())
    entry.queryEditableText().insertText(1, "é", 2); wait("more of it", lambda: "[Zéoé]" in title())
    entry.queryEditableText().deleteText(0, 2); wait("less of it", lambda: "[oé]" in title())
    lines.setCaretOffset(3); wait("the cursor", lambda: lines.caretOffset == 3)
    lines.setSelection(0, 6, 10); wait("the selection", lambda: lines.getNSelections() == 1 and tuple(lines.getSelection(0)) == (6, 10))
    note.queryComponent().grabFocus(); wait("the focus", lambda: on(note, pyatspi.STATE_FOCUSED))
    run("xdotool", "key", "x"); wait("the change", lambda: note.queryText().getText(0, 9) == "first x\ns")

    # Parts come and go. A dialog leaves nothing else to reach.
    more = find("push button", "More").queryAction()
    more.doAction(0); more.doAction(0); wait("the new text", got("object:children-changed:add")); assert find("label", "A lot more")
    find("push button", "Ask").queryAction().doAction(0); wait("the dialog", lambda: [c.getRoleName() for c in frame] == ["dialog"])
    dialog = frame[0]; assert dialog.name == "Really?" and on(dialog, pyatspi.STATE_MODAL) and on(find("push button", "Yes"), pyatspi.STATE_FOCUSED)
    try: more.doAction(0); raise AssertionError("a button behind the dialog answered")
    except GLib.GError: pass
    find("push button", "Yes").queryAction().doAction(0); wait("the form", lambda: "asking=false" in title() and frame.childCount == 17); assert "more=2" in title()

    reader(False); wait("the program to go silent", lambda: not programs())
    reader(True); wait("the program to come back", programs)
    run("xdotool", "key", "Escape")
    said, _ = app.communicate(timeout=10); assert app.returncode == 0 and said.strip() == "closed", said
except Exception as e:
    app.kill(); print("the program said:", app.communicate()[0][:3000]); print(news[-12:]); raise
finally: launcher.terminate()
