// Screen readers of Linux, such as Orca: AT-SPI over D-Bus. Each part of the window is an object that answers questions,
// and changes go out as signals. Nothing starts until the desktop says that somebody reads.
static dbus s_session = { .fd = -1 }, s_reader = { .fd = -1 };
static char s_desktop[2][256]; // name and path of what holds all programs
static int32_t s_app_id;
#define AT "org.a11y.atspi."
#define AT_ROOT "/org/a11y/atspi/accessible/root"
#define AT_PART "/org/a11y/atspi/accessible/"
#define AT_NULL "/org/a11y/atspi/null"
#define PROPERTIES "org.freedesktop.DBus.Properties"

static void at_ref(dbuf* b, const char* name, const char* path) { put_align(b, 8); put_str(b, name); put_str(b, path); }
static void at_part(dbuf* b, const part* p) { char t[64]; if (!p) { at_ref(b, "", AT_NULL); return; } snprintf(t, sizeof t, AT_PART "%llu", (unsigned long long)p->id); at_ref(b, s_reader.name, t); }
static void at_program(dbuf* b) { at_ref(b, s_reader.name, AT_ROOT); }
static uint32_t at_role(const part* p) {
    static const uint8_t roles[] = { 23, 16, 99, 31, 49, 29, 83, 43, 79, 61, 40, 7, 62, 44, 51, 42, 32, 88, 27 };
    return roles[p->role];
}
static const char* at_role_name(const part* p) {
    static const char* names[] = { "frame", "dialog", "grouping", "list", "scroll pane", "label", "heading", "push button", "entry", "text", "password text", "check box", "toggle button", "radio button", "slider", "progress bar", "list item", "link", "image" };
    return names[p->role];
}
static uint64_t at_state(const part* p) {
#define ON(n) (1ull << (n))
    uint64_t s = ON(30) | (p->state & P_VISIBLE ? ON(25) : 0) | (p->state & P_DISABLED ? 0 : ON(8) | ON(24)) | (p->state & P_FOCUSABLE ? ON(11) : 0) | (p->state & P_FOCUSED && s_focused ? ON(12) : 0);
    if (p->role == R_WINDOW) s |= s_focused ? ON(1) : 0;
    if (p->role == R_DIALOG) s |= ON(16) | (s_focused ? ON(1) : 0);
    if (is_field(p)) s |= ON(7) | ON(38) | (p->role == R_AREA ? ON(17) : ON(26));
    if (has_check(p)) s |= ON(41) | (p->state & P_CHECKED ? ON(4) | (p->role == R_SWITCH ? ON(20) : 0) : 0);
    if (p->role == R_ITEM) s |= ON(22) | (p->state & P_CHECKED ? ON(23) : 0);
    if (p->role == R_SLIDER) s |= ON(14);
    return s;
#undef ON
}

// ---- news ----

static void at_emit_from(const char* path, const char* face, const char* member, const char* detail, int32_t a, int32_t b, const char* sig, const dbuf* value) {
    if (s_reader.fd < 0) return;
    dbuf m = { 0 };
    put_str(&m, detail); put_u32(&m, (uint32_t)a); put_u32(&m, (uint32_t)b);
    put_sig(&m, sig); put_align(&m, dbus_align(*sig)); if (value) memcpy(dbuf_more(&m, value->n), value->p, value->n); else put_u32(&m, 0);
    size_t more = put_array(&m, 8); end_array(&m, more, 8);
    dbus_send(&s_reader, DBUS_SIGNAL, 0, 0, path, face, member, "siiva{sv}", &m); free(m.p);
}
static void at_emit(const part* p, const char* face, const char* member, const char* detail, int32_t a, int32_t b, const char* sig, const dbuf* value) {
    char path[64]; snprintf(path, sizeof path, AT_PART "%llu", (unsigned long long)p->id);
    at_emit_from(path, face, member, detail, a, b, sig, value);
}
static void at_state_news(const part* p, const char* name, bool on) { at_emit(p, AT "Event.Object", "StateChanged", name, on, 0, "i", 0); }
static void at_text_news(const part* p, const part* text, const char* what, int32_t from, int32_t n) {
    if (n <= 0) return;
    dbuf v = { 0 }; put_strn(&v, text->text + from, (size_t)n);
    int32_t at = chars_before(text, from); at_emit(p, AT "Event.Object", "TextChanged", what, at, chars_before(text, from + n) - at, "s", &v); free(v.p);
}
static void sys_news(int what, const part* p, const part* o, int32_t from, int32_t gone, int32_t come) {
    dbuf v = { 0 }; const char* object = AT "Event.Object";
    switch (what) {
        case N_ADDED: at_part(&v, p); if (p->parent < 0) at_emit_from(AT_ROOT, object, "ChildrenChanged", "add", 0, 0, "(so)", &v); else at_emit(s_parts.p + p->parent, object, "ChildrenChanged", "add", index_in(&s_parts, p), 0, "(so)", &v); break;
        case N_REMOVED: at_state_news(o, "defunct", true); at_part(&v, o); at_emit(s_was.p + o->parent, object, "ChildrenChanged", "remove", index_in(&s_was, o), 0, "(so)", &v); break;
        case N_NAME: put_str(&v, p->name); at_emit(p, object, "PropertyChange", "accessible-name", 0, 0, "s", &v); break;
        case N_TEXT: at_text_news(p, o, "delete", from, gone); at_text_news(p, p, "insert", from, come); break;
        case N_CARET:
            at_emit(p, object, "TextCaretMoved", "", chars_before(p, p->caret), 0, "i", 0);
            if (p->caret != p->anchor || o->caret != o->anchor) at_emit(p, object, "TextSelectionChanged", "", 0, 0, "i", 0);
            break;
        case N_VALUE: put_f64(&v, p->value); at_emit(p, object, "PropertyChange", "accessible-value", 0, 0, "d", &v); break;
        case N_CHECKED: at_state_news(p, p->role == R_ITEM ? "selected" : "checked", p->state & P_CHECKED); break;
        case N_DISABLED: at_state_news(p, "enabled", !(p->state & P_DISABLED)); at_state_news(p, "sensitive", !(p->state & P_DISABLED)); break;
        case N_VISIBLE: at_state_news(p, "showing", p->state & P_VISIBLE); break;
        case N_FOCUS: if (o && part_of(o->id)) at_state_news(o, "focused", false); if (s_focused) at_state_news(p, "focused", true); break;
    }
    free(v.p);
}
static void at_window_focus(void) {
    if (s_reader.fd < 0 || !s_parts.n) return;
    at_emit(s_parts.p, AT "Event.Window", s_focused ? "Activate" : "Deactivate", "", 0, 0, "i", 0);
    at_state_news(s_parts.p, "active", s_focused);
    const part* f = focused_part(); if (f) at_state_news(f, "focused", s_focused);
}

// ---- answers ----

// The place of something, on the screen (0), in the window (1) or in what holds it (2).
static area at_place(const part* p, area a, uint32_t of) {
    if (of == 0) { area w = window_place(); a.x += w.x; a.y += w.y; }
    if (of == 2 && parent_of(p)) { a.x -= parent_of(p)->at.x; a.y -= parent_of(p)->at.y; }
    return a;
}
static void at_point(const part* p, int32_t* x, int32_t* y, uint32_t of) { area o = at_place(p, (area){ 0 }, of); *x -= o.x; *y -= o.y; }

// Writes the value of a property as a variant. False when there is none.
static bool at_property(const part* p, const char* face, const char* name, dbuf* b) {
#define IS(f, n) (!strcmp(face, AT f) && !strcmp(name, n))
#define TEXT(v) (put_sig(b, "s"), put_str(b, v), true)
#define INT(v) (put_sig(b, "i"), put_u32(b, (uint32_t)(v)), true)
#define NUMBER(v) (put_sig(b, "d"), put_f64(b, v), true)
    if (IS("Accessible", "Name")) return TEXT(p ? p->name : "bsharp");
    if (IS("Accessible", "Description") || IS("Accessible", "HelpText")) return TEXT("");
    if (IS("Accessible", "Locale")) { const char* l = getenv("LANG"); return TEXT(l ? l : ""); }
    if (IS("Accessible", "AccessibleId")) return TEXT("");
    if (IS("Accessible", "ChildCount")) return INT(p ? kid_count(p) : s_parts.n > 0);
    if (IS("Accessible", "Parent")) { put_sig(b, "(so)"); if (!p) at_ref(b, s_desktop[0], s_desktop[1]); else if (parent_of(p)) at_part(b, parent_of(p)); else at_program(b); return true; }
    if (!p) {
        if (IS("Application", "ToolkitName")) return TEXT("B#");
        if (IS("Application", "Version") || IS("Application", "ToolkitVersion")) return TEXT("1");
        if (IS("Application", "AtspiVersion")) return TEXT("2.1");
        if (IS("Application", "InterfaceVersion")) { put_sig(b, "u"); put_u32(b, 1); return true; }
        if (IS("Application", "Id")) return INT(s_app_id);
        return false;
    }
    if (IS("Action", "NActions")) return INT((p->state & P_PRESSABLE) != 0);
    if (has_text(p) && IS("Text", "CharacterCount")) return INT(chars_before(p, p->len));
    if (has_text(p) && IS("Text", "CaretOffset")) return INT(is_field(p) ? chars_before(p, p->caret) : -1);
    if (has_value(p)) {
        if (IS("Value", "MinimumValue")) return NUMBER(p->min);
        if (IS("Value", "MaximumValue")) return NUMBER(p->max);
        if (IS("Value", "MinimumIncrement")) return NUMBER(p->step);
        if (IS("Value", "CurrentValue")) return NUMBER(p->value);
        if (IS("Value", "Text")) return TEXT("");
    }
    return false;
}

static const char* at_accessible(const part* p, const char* member, dread* r, dbuf* b) {
#define M(n) (!strcmp(member, n))
    if (M("GetChildAtIndex")) { int32_t i = (int32_t)get_u32(r); at_part(b, p ? kid_at(p, i) : i == 0 && s_parts.n ? s_parts.p : 0); return "(so)"; }
    if (M("GetChildren")) {
        size_t a = put_array(b, 8);
        if (!p) { if (s_parts.n) at_part(b, s_parts.p); } else for (const part* k = p + 1; k < s_parts.p + s_parts.n; k++) if (k->parent == p - s_parts.p) at_part(b, k);
        end_array(b, a, 8); return "a(so)";
    }
    if (M("GetIndexInParent")) { put_u32(b, p && parent_of(p) ? (uint32_t)index_in(&s_parts, p) : p ? 0 : (uint32_t)-1); return "i"; }
    if (M("GetRelationSet")) { size_t a = put_array(b, 8); end_array(b, a, 8); return "a(ua(so))"; }
    if (M("GetRole")) { put_u32(b, p ? at_role(p) : 75); return "u"; }
    if (M("GetRoleName") || M("GetLocalizedRoleName")) { put_str(b, p ? at_role_name(p) : "application"); return "s"; }
    if (M("GetState")) { uint64_t s = p ? at_state(p) : 0; size_t a = put_array(b, 4); put_u32(b, (uint32_t)s); put_u32(b, (uint32_t)(s >> 32)); end_array(b, a, 4); return "au"; }
    if (M("GetAttributes")) {
        size_t a = put_array(b, 8);
#define PAIR(k, v) (put_align(b, 8), put_str(b, k), put_str(b, v))
        PAIR("toolkit", "B#");
        if (p && p->role == R_HEADING) PAIR("level", "1");
        end_array(b, a, 8); return "a{ss}";
    }
    if (M("GetApplication")) { at_program(b); return "(so)"; }
    if (M("GetInterfaces")) {
        size_t a = put_array(b, 4); put_str(b, AT "Accessible");
        if (!p) put_str(b, AT "Application");
        else {
            put_str(b, AT "Component");
            if (p->state & P_PRESSABLE) put_str(b, AT "Action");
            if (has_text(p)) put_str(b, AT "Text");
            if (is_field(p)) put_str(b, AT "EditableText");
            if (has_value(p)) put_str(b, AT "Value");
        }
        end_array(b, a, 4); return "as";
    }
    return 0;
}
static const char* at_yes(dbuf* b, bool yes) { put_u32(b, yes); return "b"; }

static const char* at_component(const part* p, const char* member, dread* r, dbuf* b) {
    if (M("GetExtents") || M("GetPosition") || M("GetSize")) {
        area a = at_place(p, p->at, M("GetSize") ? 1 : get_u32(r));
        if (M("GetExtents")) put_align(b, 8);
        if (!M("GetSize")) { put_u32(b, (uint32_t)a.x); put_u32(b, (uint32_t)a.y); }
        if (!M("GetPosition")) { put_u32(b, (uint32_t)a.w); put_u32(b, (uint32_t)a.h); }
        return M("GetExtents") ? "(iiii)" : "ii";
    }
    if (M("Contains") || M("GetAccessibleAtPoint")) {
        int32_t x = (int32_t)get_u32(r), y = (int32_t)get_u32(r); at_point(p, &x, &y, get_u32(r));
        const part* k = part_at(x, y); const part* up = k;
        while (up && up != p) up = parent_of(up);
        if (M("Contains")) return at_yes(b, up != 0);
        at_part(b, up ? k : 0); return "(so)";
    }
    if (M("GetLayer")) { put_u32(b, p->role == R_WINDOW ? 7 : 3); return "u"; }
    if (M("GetMDIZOrder")) { put_align(b, 2); memset(dbuf_more(b, 2), 0, 2); return "n"; }
    if (M("GetAlpha")) { put_f64(b, 1); return "d"; }
    if (M("GrabFocus") || M("ScrollTo") || M("ScrollToPoint")) { bool can = p->state & P_FOCUSABLE; if (can) ask(p, ASK_FOCUS, 0, 0, 0, 0); return at_yes(b, can); }
    if (M("SetExtents") || M("SetPosition") || M("SetSize")) return at_yes(b, false);
    return 0;
}
static const char* at_action(const part* p, const char* member, dbuf* b) {
    const char* name = p->role == R_LINK ? "jump" : has_check(p) ? "toggle" : p->role == R_ITEM ? "select" : "click";
    if (M("DoAction")) { ask(p, ASK_PRESS, 0, 0, 0, 0); return at_yes(b, true); }
    if (M("GetName") || M("GetLocalizedName")) { put_str(b, name); return "s"; }
    if (M("GetDescription") || M("GetKeyBinding")) { put_str(b, ""); return "s"; }
    if (M("GetActions")) { size_t a = put_array(b, 8); put_align(b, 8); put_str(b, name); put_str(b, ""); put_str(b, ""); end_array(b, a, 8); return "a(sss)"; }
    return 0;
}
static const char* at_piece(const part* p, int32_t from, int32_t to, dbuf* b) { put_strn(b, p->text + from, (size_t)(to - from)); put_u32(b, (uint32_t)chars_before(p, from)); put_u32(b, (uint32_t)chars_before(p, to)); return "sii"; }
static const char* at_look(const part* p, dbuf* b, bool range) { size_t a = put_array(b, 8); end_array(b, a, 8); if (!range) return "a{ss}"; put_u32(b, 0); put_u32(b, (uint32_t)chars_before(p, p->len)); return "a{ss}ii"; }

static const char* at_text(const part* p, const char* member, dread* r, dbuf* b) {
    int32_t from, to, low = p->caret < p->anchor ? p->caret : p->anchor, high = p->caret < p->anchor ? p->anchor : p->caret;
    if (M("GetText")) { from = byte_at(p, (int32_t)get_u32(r)); to = byte_at(p, (int32_t)get_u32(r)); if (from > to) { int32_t t = from; from = to; to = t; } put_strn(b, p->text + from, (size_t)(to - from)); return "s"; }
    if (M("GetStringAtOffset")) {
        static const int units[] = { U_CHAR, U_WORD, U_SENTENCE, U_LINE, U_ALL };
        int32_t at = byte_at(p, (int32_t)get_u32(r)); uint32_t unit = get_u32(r);
        unit_at(p, at, units[unit > 4 ? 4 : unit], &from, &to); return at_piece(p, from, to, b);
    }
    if (M("GetTextAtOffset") || M("GetTextBeforeOffset") || M("GetTextAfterOffset")) {
        static const int units[] = { U_CHAR, U_WORD, U_WORD, U_SENTENCE, U_SENTENCE, U_LINE, U_LINE };
        int32_t at = byte_at(p, (int32_t)get_u32(r)); uint32_t k = get_u32(r); int unit = units[k > 6 ? 6 : k];
        unit_at(p, at, unit, &from, &to);
        if (M("GetTextBeforeOffset")) { if (from > 0) unit_at(p, from - 1, unit, &from, &to); else to = from; }
        if (M("GetTextAfterOffset")) { if (to < p->len) unit_at(p, to, unit, &from, &to); else from = to; }
        return at_piece(p, from, to, b);
    }
    if (M("GetCharacterAtOffset")) { int32_t at = byte_at(p, (int32_t)get_u32(r)); uint32_t c = 0; if (at < p->len) bs_string_decode(text_of(p), at, &c); put_u32(b, c); return "i"; }
    if (M("GetAttributes")) return at_look(p, b, true);
    if (M("GetAttributeRun")) return at_look(p, b, true);
    if (M("GetDefaultAttributes") || M("GetDefaultAttributeSet")) return at_look(p, b, false);
    if (M("GetAttributeValue")) { put_str(b, ""); return "s"; }
    if (M("GetCharacterExtents") || M("GetRangeExtents")) {
        int32_t w; from = byte_at(p, (int32_t)get_u32(r)); to = M("GetRangeExtents") ? byte_at(p, (int32_t)get_u32(r)) : from < p->len ? bs_text_cluster(text_of(p), from, &w) : from;
        area a = at_place(p, text_place(p, from, to), get_u32(r));
        put_u32(b, (uint32_t)a.x); put_u32(b, (uint32_t)a.y); put_u32(b, (uint32_t)a.w); put_u32(b, (uint32_t)a.h); return "iiii";
    }
    if (M("GetOffsetAtPoint")) { int32_t x = (int32_t)get_u32(r), y = (int32_t)get_u32(r); at_point(p, &x, &y, get_u32(r)); put_u32(b, (uint32_t)chars_before(p, text_at(p, x, y))); return "i"; }
    if (M("GetNSelections")) { put_u32(b, is_field(p) && low != high); return "i"; }
    if (M("GetSelection")) { put_u32(b, (uint32_t)chars_before(p, low)); put_u32(b, (uint32_t)chars_before(p, high)); return "ii"; }
    if (M("SetCaretOffset")) { from = byte_at(p, (int32_t)get_u32(r)); if (is_field(p)) ask(p, ASK_SELECT, from, from, 0, 0); return at_yes(b, is_field(p)); }
    if (M("AddSelection") || M("SetSelection")) { if (M("SetSelection")) get_u32(r); from = byte_at(p, (int32_t)get_u32(r)); to = byte_at(p, (int32_t)get_u32(r)); if (is_field(p)) ask(p, ASK_SELECT, from, to, 0, 0); return at_yes(b, is_field(p)); }
    if (M("RemoveSelection")) { if (is_field(p)) ask(p, ASK_SELECT, p->caret, p->caret, 0, 0); return at_yes(b, is_field(p)); }
    if (M("ScrollSubstringTo") || M("ScrollSubstringToPoint")) return at_yes(b, false);
    return 0;
}
static void at_replace(const part* p, int32_t from, int32_t to, const char* t, size_t n) {
    dbuf b = { 0 }; memcpy(dbuf_more(&b, (size_t)from + 1), p->text, (size_t)from); b.n = (size_t)from;
    if (n) memcpy(dbuf_more(&b, n), t, n);
    if (p->len > to) memcpy(dbuf_more(&b, (size_t)(p->len - to)), p->text + to, (size_t)(p->len - to));
    ask(p, ASK_WRITE, 0, 0, (const char*)b.p, b.n); ask(p, ASK_SELECT, from + (int32_t)n, from + (int32_t)n, 0, 0); free(b.p);
}
static const char* at_editable(const part* p, const char* member, dread* r, dbuf* b) {
    int32_t from, to; const char* t;
    // The dots of a password say nothing about what they stand for: it can only be written whole.
    bool open = !(p->state & P_DISABLED) && p->role != R_PASSWORD;
    if (M("SetTextContents")) { t = get_str(r); if (r->bad || (p->state & P_DISABLED)) return at_yes(b, false); ask(p, ASK_WRITE, 0, 0, t, strlen(t)); return at_yes(b, true); }
    if (M("InsertText")) { from = byte_at(p, (int32_t)get_u32(r)); t = get_str(r); if (open && !r->bad) at_replace(p, from, from, t, strlen(t)); return at_yes(b, open); }
    if (M("DeleteText") || M("CutText") || M("CopyText")) {
        from = byte_at(p, (int32_t)get_u32(r)); to = byte_at(p, (int32_t)get_u32(r));
        if (open && to > from) { if (!M("DeleteText")) bs_win_copy((bs_str){ p->text + from, to - from, 0 }); if (!M("CopyText")) at_replace(p, from, to, "", 0); }
        return M("CopyText") ? "" : at_yes(b, open);
    }
    if (M("PasteText")) { from = byte_at(p, (int32_t)get_u32(r)); if (open) { ask(p, ASK_SELECT, from, from, 0, 0); want_paste(false); } return at_yes(b, open); }
    return 0;
}

static const char* at_answer(const dmsg* m, dbuf* b) {
    const char *face = m->face, *member = m->member; dread* r = (dread*)&m->body; const part* p = 0;
    if (!strcmp(face, "org.freedesktop.DBus.Peer")) { if (M("Ping")) return ""; return 0; }
    if (!strcmp(face, "org.freedesktop.DBus.Introspectable")) { put_str(b, "<node/>"); return "s"; }
    // Every program that reads asks for the objects one by one when it gets none here.
    if (!strcmp(m->path, "/org/a11y/atspi/cache")) { if (!M("GetItems")) return 0; size_t a = put_array(b, 8); end_array(b, a, 8); return "a((so)(so)(so)iiassusau)"; }
    if (strncmp(m->path, AT_PART, sizeof AT_PART - 1)) return 0;
    if (strcmp(m->path, AT_ROOT)) { p = part_of(strtoull(m->path + sizeof AT_PART - 1, 0, 10)); if (!p) return 0; }
    if (!strcmp(face, PROPERTIES)) {
        const char *of = get_str(r), *name;
        if (M("Get")) { name = get_str(r); return at_property(p, of, name, b) ? "v" : 0; }
        if (M("Set")) {
            name = get_str(r); const char* sig = get_sig(r);
            if (!p && !strcmp(name, "Id") && *sig == 'i') { s_app_id = (int32_t)get_u32(r); return ""; }
            if (p && p->role == R_SLIDER && !strcmp(name, "CurrentValue") && *sig == 'd') { double v = get_f64(r); if (!r->bad) ask_set(p, v); return ""; }
            return 0;
        }
        if (M("GetAll")) {
            static const char* names[] = { "Name", "Description", "HelpText", "Locale", "AccessibleId", "ChildCount", "Parent", "ToolkitName", "Version", "ToolkitVersion", "AtspiVersion", "InterfaceVersion", "Id", "NActions", "CharacterCount", "CaretOffset", "MinimumValue", "MaximumValue", "MinimumIncrement", "CurrentValue", "Text" };
            size_t a = put_array(b, 8);
            for (size_t i = 0; i < sizeof names / sizeof *names; i++) { size_t was = b->n; put_align(b, 8); put_str(b, names[i]); if (!at_property(p, of, names[i], b)) b->n = was; }
            end_array(b, a, 8); return "a{sv}";
        }
        return 0;
    }
    if (strncmp(face, AT, sizeof AT - 1)) return 0;
    face += sizeof AT - 1;
    if (!strcmp(face, "Accessible")) return at_accessible(p, member, r, b);
    if (!p) { if (M("GetLocale")) { const char* l = getenv("LANG"); put_str(b, l ? l : ""); return "s"; } if (M("GetApplicationBusAddress")) { put_str(b, ""); return "s"; } return 0; }
    if (!strcmp(face, "Component")) return at_component(p, member, r, b);
    if (!strcmp(face, "Action") && (p->state & P_PRESSABLE)) return at_action(p, member, b);
    if (!strcmp(face, "Text") && has_text(p)) return at_text(p, member, r, b);
    if (!strcmp(face, "EditableText") && is_field(p)) return at_editable(p, member, r, b);
    return 0;
#undef M
}
static void at_message(dbus* d, dmsg* m) {
    if (m->type != DBUS_CALL) return;
    dbuf b = { 0 }; const char* sig = at_answer(m, &b);
    if (sig) dbus_send(d, DBUS_ANSWER, m->serial, m->sender, 0, 0, 0, sig, &b);
    else { b.n = 0; put_str(&b, "there is no such thing here"); dbus_send(d, DBUS_ERROR, m->serial, m->sender, 0, 0, "org.freedesktop.DBus.Error.UnknownMethod", "s", &b); }
    free(b.p);
}

// ---- beginning and end ----

static void at_stop(void) { dbus_close(&s_reader); }
static void at_start(void) {
    dmsg m; size_t n; dbuf b = { 0 }; char address[1024];
    if (s_reader.fd >= 0) return;
    n = dbus_call(&s_session, "org.a11y.Bus", "/org/a11y/bus", "org.a11y.Bus", "GetAddress", 0, 0, 2000, &m, 0);
    if (!n) return;
    snprintf(address, sizeof address, "%s", get_str(&m.body)); dbus_drop(&s_session, n);
    if (!dbus_open(&s_reader, address)) return;
    at_program(&b);
    n = dbus_call(&s_reader, AT "Registry", AT_ROOT, AT "Socket", "Embed", "(so)", &b, 2000, &m, at_message); free(b.p);
    if (!n) { at_stop(); return; }
    get_align(&m.body, 8); snprintf(s_desktop[0], sizeof s_desktop[0], "%s", get_str(&m.body)); snprintf(s_desktop[1], sizeof s_desktop[1], "%s", get_str(&m.body)); dbus_drop(&s_reader, n);
    push((event){ .kind = EV_THEME }); // draws again, and so tells what there is
}
static uint32_t s_at_asked[2];
// Only asks: on a desktop without assistive programs nothing starts because of this.
static void at_enabled(void) {
    s_session.flags = 2;
    for (int i = 0; i < 2; i++) { dbuf b = { 0 }; put_str(&b, "org.a11y.Status"); put_str(&b, i ? "ScreenReaderEnabled" : "IsEnabled"); s_at_asked[i] = dbus_send(&s_session, DBUS_CALL, 0, "org.a11y.Bus", "/org/a11y/bus", PROPERTIES, "Get", "ss", &b); free(b.p); }
    s_session.flags = 0;
}
static void at_session_message(dbus* d, dmsg* m) {
    (void)d;
    bool on = false, off = false;
    if (m->type == DBUS_ANSWER && m->answers && (m->answers == s_at_asked[0] || m->answers == s_at_asked[1])) { const char* sig = get_sig(&m->body); on = *sig == 'b' && get_u32(&m->body); }
    else if (m->type == DBUS_SIGNAL && !strcmp(m->path, "/org/a11y/bus") && !strcmp(m->member, "PropertiesChanged")) {
        get_str(&m->body); size_t len = get_u32(&m->body); get_align(&m->body, 8); size_t end = m->body.at + len;
        while (!m->body.bad && m->body.at < end) {
            get_align(&m->body, 8); const char *name = get_str(&m->body), *sig = get_sig(&m->body);
            if (*sig != 'b') { get_past(&m->body, &sig, 0); continue; }
            bool v = get_u32(&m->body) != 0;
            if (!strcmp(name, "ScreenReaderEnabled") || !strcmp(name, "IsEnabled")) { on |= v; off |= !v && !strcmp(name, "IsEnabled"); }
        }
    }
    else if (m->type == DBUS_SIGNAL && !strcmp(m->member, "NameOwnerChanged")) { get_str(&m->body); get_str(&m->body); if (*get_str(&m->body)) at_enabled(); }
    if (on) s_at_asked[0] = s_at_asked[1] = (uint32_t)-1; // starts once the message is dealt with
    else if (off) at_stop();
}
static void at_arrived(dbus* d, void (*use)(dbus*, dmsg*)) {
    dmsg m; size_t n;
    dbus_fill(d);
    while ((n = dbus_take(d, &m))) { use(d, &m); dbus_drop(d, n); }
    if (s_at_asked[0] == (uint32_t)-1) { s_at_asked[0] = s_at_asked[1] = 0; at_start(); }
}
static void at_open(void) {
    const char *given = getenv("DBUS_SESSION_BUS_ADDRESS"), *run = getenv("XDG_RUNTIME_DIR"), *no = getenv("NO_AT_BRIDGE"); char address[1024];
    if (no && *no == '1') return;
    if (given && *given) snprintf(address, sizeof address, "%s", given); else if (run && *run) snprintf(address, sizeof address, "unix:path=%s/bus", run); else return;
    if (!dbus_open(&s_session, address)) return;
    static const char* rules[] = { "type='signal',path='/org/a11y/bus',interface='" PROPERTIES "'", "type='signal',sender='org.freedesktop.DBus',member='NameOwnerChanged',arg0='org.a11y.Bus'" };
    for (int i = 0; i < 2; i++) { dbuf b = { 0 }; put_str(&b, rules[i]); dbus_send(&s_session, DBUS_CALL, 0, "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "AddMatch", "s", &b); free(b.p); }
    at_enabled();
}
static void at_close(void) { dbus_close(&s_reader); dbus_close(&s_session); }
static bool sys_is_read(void) { return s_reader.fd >= 0; }
