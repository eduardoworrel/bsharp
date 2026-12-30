// Input methods of Linux: how people write Chinese, Japanese, Korean and others, where several keys make one character.
// The program that knows the language is IBus, or fcitx, which answers to the same calls. Keys go to it first.
static dbus s_ime = { .fd = -1 };
static char s_ime_path[256];
static bool s_focused, s_typing; // the window has the keyboard; a field takes text
static bool s_ime_in; // the input method was told so
static area s_caret, s_ime_caret; // where the person types; where the input method believes that is, on the screen
static int s_ime_late;
static int64_t s_ime_tried = -10000;
static char* s_preedit; static int32_t s_preedit_len; static bool s_preedit_keep; // the text being composed; whether leaving keeps it
#define IBUS "org.freedesktop.IBus"
#define IBUS_RELEASE (1u << 30)

static void on_symbol(int code, uint32_t state, uint32_t sym, bool shift);

static void compose(const char* t, size_t n, int32_t caret, int32_t from, int32_t to) {
    if (!n && !s_preedit_len) return;
    free(s_preedit); s_preedit = malloc(n + 1); memcpy(s_preedit, t, n); s_preedit_len = (int32_t)n;
    push_text(EV_COMPOSE, t, (int32_t)n);
    event* e = &s_queue[s_last - 1]; e->code = caret; e->x = from; e->y = to;
}
static void commit(const char* t, size_t n) {
    bs_str s = { (char*)t, (int32_t)n, 0 };
    for (int32_t i = 0; i < s.len;) { uint32_t c; i = bs_string_decode(s, i, &c); if (c >= 32 && c != 127) push((event){ .kind = EV_KEY, .c = (int32_t)c }); }
}
static int32_t byte_of(const char* t, size_t len, uint32_t chars) { size_t i = 0; while (i < len && chars) { i++; while (i < len && ((uint8_t)t[i] & 0xc0) == 0x80) i++; chars--; } return (int32_t)i; }

// An IBusText: ("IBusText", a{sv}, text, ("IBusAttrList", a{sv}, [("IBusAttribute", a{sv}, type, value, start, end)])).
// `from` and `to` get the part that is being converted, which IBus paints with a background of its own.
static const char* ibus_text(dread* r, uint32_t* from, uint32_t* to) {
    const char *sig = get_sig(r), *more = "a{sv}"; *from = *to = 0;
    if (strcmp(sig, "(sa{sv}sv)")) { r->bad = true; return ""; }
    get_align(r, 8); get_str(r); get_past(r, &more, 0);
    const char* text = get_str(r); sig = get_sig(r);
    if (strcmp(sig, "(sa{sv}av)")) { get_past(r, &sig, 0); return text; }
    get_align(r, 8); get_str(r); more = "a{sv}"; get_past(r, &more, 0);
    size_t n = get_u32(r), end = r->at + n;
    while (!r->bad && r->at < end) {
        sig = get_sig(r);
        if (strcmp(sig, "(sa{sv}uuuu)")) { get_past(r, &sig, 0); continue; }
        get_align(r, 8); get_str(r); more = "a{sv}"; get_past(r, &more, 0);
        uint32_t type = get_u32(r); get_u32(r); uint32_t a = get_u32(r), b = get_u32(r);
        if (type == 3 && b > a) { *from = a; *to = b; }
    }
    return text;
}

static void ime_message(dbus* d, dmsg* m) {
    (void)d;
    if (m->type != DBUS_SIGNAL || strcmp(m->path, s_ime_path)) return;
    dread* r = &m->body; uint32_t from, to;
    if (!strcmp(m->member, "CommitText")) { const char* t = ibus_text(r, &from, &to); if (!r->bad) commit(t, strlen(t)); }
    else if (!strcmp(m->member, "UpdatePreeditText") || !strcmp(m->member, "UpdatePreeditTextWithMode")) {
        const char* t = ibus_text(r, &from, &to); uint32_t at = get_u32(r), seen = get_u32(r); size_t n = strlen(t);
        if (r->bad) return;
        s_preedit_keep = m->member[17] ? get_u32(r) == 1 : false;
        if (seen) compose(t, n, byte_of(t, n, at), byte_of(t, n, from), byte_of(t, n, to)); else compose("", 0, 0, 0, 0);
    }
    else if (!strcmp(m->member, "HidePreeditText")) compose("", 0, 0, 0, 0);
    else if (!strcmp(m->member, "ForwardKeyEvent")) {
        uint32_t sym = get_u32(r), code = get_u32(r), state = get_u32(r);
        if (!r->bad && !(state & IBUS_RELEASE)) on_symbol((int)code + 8, state & 0xffff, sym, state & 1);
    }
}
static void ime_send(const char* member, const char* sig, const dbuf* b) { dbus_send(&s_ime, DBUS_CALL, 0, IBUS, s_ime_path, IBUS ".InputContext", member, sig, b); }

// Where it listens: in a file named after the computer and the screen, or in a variable.
static bool ime_address(char* out, size_t size) {
    const char* given = getenv("IBUS_ADDRESS");
    if (given && *given) { snprintf(out, size, "%s", given); return true; }
    char id[64] = "", dir[512], file[1024], line[1024];
    FILE* f = fopen("/var/lib/dbus/machine-id", "r"); if (!f) f = fopen("/etc/machine-id", "r");
    if (!f) return false;
    if (!fgets(id, sizeof id, f)) id[0] = 0;
    fclose(f); id[strcspn(id, "\r\n")] = 0;
    const char *config = getenv("XDG_CONFIG_HOME"), *home = getenv("HOME"), *wayland = getenv("WAYLAND_DISPLAY"), *x = getenv("DISPLAY");
    if (config && *config) snprintf(dir, sizeof dir, "%s", config); else snprintf(dir, sizeof dir, "%s/.config", home ? home : "");
    for (int i = 0; i < 2; i++) {
        if (i == 0) { if (!wayland || !*wayland) continue; snprintf(file, sizeof file, "%s/ibus/bus/%s-unix-%s", dir, id, wayland); }
        else {
            const char* colon = x ? strrchr(x, ':') : 0;
            if (!colon) continue;
            int host = (int)(colon - x), number = (int)strcspn(colon + 1, ".");
            snprintf(file, sizeof file, "%s/ibus/bus/%s-%.*s-%.*s", dir, id, host ? host : 4, host ? x : "unix", number, colon + 1);
        }
        bool found = false; f = fopen(file, "r");
        while (f && !found && fgets(line, sizeof line, f)) if (!strncmp(line, "IBUS_ADDRESS=", 13)) { line[strcspn(line, "\r\n")] = 0; snprintf(out, size, "%s", line + 13); found = true; }
        if (f) fclose(f);
        if (found) return true;
    }
    return false;
}
static bool ime_open(void) {
    if (s_ime.fd >= 0) return true;
    // Without one, look again now and then: it may start later.
    if (now_ms() - s_ime_tried < 5000) return false;
    s_ime_tried = now_ms(); s_ime_in = false; s_ime_late = 0; s_ime_caret = (area){ 0 };
    char address[1024];
    if (!ime_address(address, sizeof address) || !dbus_open(&s_ime, address)) return false;
    dbuf b = { 0 }; dmsg m; put_str(&b, "bsharp");
    size_t n = dbus_call(&s_ime, IBUS, "/org/freedesktop/IBus", IBUS, "CreateInputContext", "s", &b, 1000, &m, 0);
    free(b.p);
    if (!n) { dbus_close(&s_ime); return false; }
    snprintf(s_ime_path, sizeof s_ime_path, "%s", get_str(&m.body)); dbus_drop(&s_ime, n);
    char rule[400]; snprintf(rule, sizeof rule, "type='signal',path='%s'", s_ime_path);
    b = (dbuf){ 0 }; put_str(&b, rule);
    n = dbus_call(&s_ime, "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "AddMatch", "s", &b, 1000, &m, 0); dbus_drop(&s_ime, n);
    free(b.p);
    b = (dbuf){ 0 }; put_u32(&b, 1 | 8); ime_send("SetCapabilities", "u", &b); free(b.p); // the window shows the text being composed, and tells who has the keyboard
    // Leaving a field in the middle of a character is settled here, in order with what the person does, and not by a message that comes later.
    b = (dbuf){ 0 }; put_str(&b, IBUS ".InputContext"); put_str(&b, "ClientCommitPreedit"); put_sig(&b, "(b)"); put_align(&b, 8); put_u32(&b, 1);
    dbus_send(&s_ime, DBUS_CALL, 0, IBUS, s_ime_path, "org.freedesktop.DBus.Properties", "Set", "ssv", &b); free(b.p);
    return s_ime.fd >= 0;
}

/// Ends what is being composed: kept as text when the input method wants it so and the field is still there.
static void ime_finish(bool keep) {
    if (!s_preedit_len) return;
    if (keep && s_preedit_keep) commit(s_preedit, (size_t)s_preedit_len);
    compose("", 0, 0, 0, 0);
    ime_send("Reset", 0, 0);
}
static void ime_place(void) {
    if (!s_ime_in) return;
    uint8_t* r = answer(REQ(40, 0, s_win, s_root, two((uint32_t)s_caret.x, (uint32_t)s_caret.y)));
    if (!r) return;
    area a = { (int16_t)get16(r + 12), (int16_t)get16(r + 14), s_caret.w, s_caret.h };
    free(r);
    if (!memcmp(&a, &s_ime_caret, sizeof a)) return;
    s_ime_caret = a;
    dbuf b = { 0 }; put_u32(&b, (uint32_t)a.x); put_u32(&b, (uint32_t)a.y); put_u32(&b, (uint32_t)a.w); put_u32(&b, (uint32_t)a.h);
    ime_send("SetCursorLocation", "iiii", &b); free(b.p);
}
static void ime_focus(void) {
    bool in = s_focused && s_typing;
    if (in && !ime_open()) return;
    if (s_ime.fd < 0) { s_ime_in = false; return; }
    if (in != s_ime_in) { s_ime_in = in; s_ime_caret = (area){ 0 }; ime_send(in ? "FocusIn" : "FocusOut", 0, 0); }
}
/// Offers a key. True when the input method took it.
static bool ime_key(int code, uint32_t state, uint32_t sym, bool down) {
    if (s_ime.fd < 0) ime_focus();
    if (!s_ime_in || s_ime.fd < 0 || !sym) return false;
    dbuf b = { 0 }; dmsg m; put_u32(&b, sym); put_u32(&b, (uint32_t)(code - 8)); put_u32(&b, (state & 0xffff) | (down ? 0 : IBUS_RELEASE));
    size_t n = dbus_call(&s_ime, IBUS, s_ime_path, IBUS ".InputContext", "ProcessKeyEvent", "uuu", &b, 1000, &m, ime_message);
    free(b.p);
    // One that does not answer must not make every key wait.
    if (!n) { if (s_ime.fd < 0 || ++s_ime_late == 3) { dbus_close(&s_ime); s_ime_in = false; compose("", 0, 0, 0, 0); } return false; }
    bool taken = get_u32(&m.body) != 0;
    dbus_drop(&s_ime, n); s_ime_late = 0;
    return taken;
}
static void ime_arrived(void) {
    dmsg m; size_t n;
    dbus_fill(&s_ime);
    while ((n = dbus_take(&s_ime, &m))) { ime_message(&s_ime, &m); dbus_drop(&s_ime, n); }
    if (s_ime.fd < 0) { s_ime_in = false; compose("", 0, 0, 0, 0); }
}
static void sys_caret(const area* a) {
    s_typing = a != 0;
    if (a) s_caret = *a; else ime_finish(false);
    ime_focus();
    ime_place();
}
static void ime_close(void) { dbus_close(&s_ime); free(s_preedit); s_preedit = 0; s_preedit_len = 0; s_focused = s_typing = s_ime_in = false; s_ime_tried = -10000; }
