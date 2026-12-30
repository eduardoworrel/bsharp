// What the window holds, for screen readers and other assistive programs. The program tells it after each picture; here it is
// kept, compared with what it was, and turned into the news and the answers of each system.

// The numbers of the roles are those of PartRole in lib/System/UI/Parts.bs.
enum { R_WINDOW, R_DIALOG, R_GROUP, R_LIST, R_SCROLL, R_TEXT, R_HEADING, R_BUTTON, R_FIELD, R_AREA, R_PASSWORD, R_CHECKBOX, R_SWITCH, R_RADIO, R_SLIDER, R_PROGRESS, R_ITEM, R_LINK, R_IMAGE };
enum { P_VISIBLE = 1, P_FOCUSABLE = 2, P_FOCUSED = 4, P_DISABLED = 8, P_CHECKED = 16, P_PRESSABLE = 32 };
enum { ASK_PRESS, ASK_FOCUS, ASK_WRITE, ASK_SET, ASK_SELECT };
enum { U_CHAR, U_WORD, U_LINE, U_SENTENCE, U_PARAGRAPH, U_ALL };

typedef struct { int32_t start, len, x, y, h, look; double size; } part_line;
typedef struct {
    uint64_t id; int32_t parent, role, state; char *name, *text; int32_t len, caret, anchor; area at;
    double value, min, max, step; part_line* lines; int32_t line_count, line_room;
} part;
typedef struct { part* p; int32_t n, room; } part_list;
static part_list s_parts, s_was;

static void parts_free(part_list* l) { for (int32_t i = 0; i < l->n; i++) { free(l->p[i].name); free(l->p[i].text); free(l->p[i].lines); } free(l->p); *l = (part_list){ 0 }; }
static part* find_part(const part_list* l, uint64_t id, int32_t guess) {
    if (guess < l->n && l->p[guess].id == id) return l->p + guess;
    for (int32_t i = 0; i < l->n; i++) if (l->p[i].id == id) return l->p + i;
    return 0;
}
static inline part* part_of(uint64_t id) { return find_part(&s_parts, id, 0); }
static inline part* parent_of(const part* p) { return p->parent < 0 ? 0 : s_parts.p + p->parent; }
static inline int32_t index_in(const part_list* l, const part* p) { int32_t n = 0; for (const part* k = l->p; k < p; k++) n += k->parent == p->parent; return n; }
static inline int32_t kid_count(const part* p) { int32_t n = 0, me = (int32_t)(p - s_parts.p); for (int32_t i = me + 1; i < s_parts.n; i++) n += s_parts.p[i].parent == me; return n; }
static inline part* kid_at(const part* p, int32_t at) { int32_t me = (int32_t)(p - s_parts.p); for (int32_t i = me + 1; i < s_parts.n; i++) if (s_parts.p[i].parent == me && at-- == 0) return s_parts.p + i; return 0; }
static inline part* focused_part(void) { for (int32_t i = s_parts.n; i-- > 0;) if (s_parts.p[i].state & P_FOCUSED) return s_parts.p + i; return 0; }
static inline bool is_field(const part* p) { return p->role == R_FIELD || p->role == R_AREA || p->role == R_PASSWORD; }
static inline bool has_text(const part* p) { return p->line_count > 0; }
static inline bool has_value(const part* p) { return p->role == R_SLIDER || p->role == R_PROGRESS; }
static inline bool has_check(const part* p) { return p->role == R_CHECKBOX || p->role == R_SWITCH || p->role == R_RADIO; }
/// The deepest part at a point of the window.
static inline part* part_at(int32_t x, int32_t y) {
    for (int32_t i = s_parts.n; i-- > 0;) { const area* a = &s_parts.p[i].at; if ((s_parts.p[i].state & P_VISIBLE) && x >= a->x && y >= a->y && x < a->x + a->w && y < a->y + a->h) return s_parts.p + i; }
    return 0;
}

static void ask(const part* p, int32_t what, int32_t from, int32_t to, const char* text, size_t n) {
    push((event){ .kind = EV_ASK, .code = what, .c = from, .mods = to, .x = (int32_t)(uint32_t)p->id, .y = (int32_t)(p->id >> 32) });
    if (text) { event* e = &s_queue[s_last - 1]; e->text = malloc(n + 1); memcpy(e->text, text, n); e->text[n] = 0; e->len = (int32_t)n; }
}
static inline void ask_set(const part* p, double value) { char t[40]; ask(p, ASK_SET, 0, 0, t, (size_t)snprintf(t, sizeof t, "%.15g", value)); }

// ---- text ----

static inline bs_str text_of(const part* p) { return (bs_str){ p->text, p->len, 0 }; }
static inline const part_line* line_at(const part* p, int32_t at) { const part_line* l = p->lines; for (int32_t i = 1; i < p->line_count; i++) if (p->lines[i].start <= at) l = p->lines + i; return l; }
static inline bool in_word(const part* p, int32_t at) { uint8_t c = (uint8_t)p->text[at]; return c >= 128 || c == '_' || (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'); }
/// The character, word (with the room after it), line or sentence that holds an offset.
static void unit_at(const part* p, int32_t at, int unit, int32_t* from, int32_t* to) {
    int32_t w, a = at < 0 ? 0 : at > p->len ? p->len : at;
    while (a > 0 && a < p->len && ((uint8_t)p->text[a] & 0xc0) == 0x80) a--;
    *from = *to = a;
    if (unit == U_ALL) { *from = 0; *to = p->len; }
    else if (unit == U_CHAR) *to = bs_text_cluster(text_of(p), a, &w);
    else if (unit == U_LINE && p->line_count) { const part_line* l = line_at(p, a); *from = l->start; *to = l + 1 < p->lines + p->line_count ? l[1].start : p->len; }
    else if (unit == U_WORD) {
        while (*from > 0 && !(*from < p->len && in_word(p, *from) && !in_word(p, *from - 1))) --*from;
        while (*to < p->len && in_word(p, *to)) ++*to;
        while (*to < p->len && !in_word(p, *to)) ++*to;
    }
    else if (unit == U_PARAGRAPH) { while (*from > 0 && p->text[*from - 1] != '\n') --*from; while (*to < p->len && p->text[(*to)++] != '\n') { } }
    else if (unit == U_SENTENCE) {
#define ENDS(k) (p->text[(k) - 1] == '\n' || ((k) > 1 && p->text[(k) - 1] == ' ' && strchr(".!?", p->text[(k) - 2])))
        while (*from > 0 && !ENDS(*from)) --*from;
        if (*to < p->len) ++*to;
        while (*to < p->len && !ENDS(*to)) ++*to;
#undef ENDS
    }
}
/// Where a piece of text is in the window: the part of it on its first line. An empty one is where the cursor would stand.
static area text_place(const part* p, int32_t from, int32_t to) {
    if (!p->line_count) return p->at;
    const part_line* l = line_at(p, from); bs_str s = { p->text + l->start, l->len, 0 }; double a = 0, b = 0, left = 1e9, right = -1e9;
    int32_t f = from - l->start, t = to - l->start;
    if (f > l->len) f = l->len;
    if (t > l->len) t = l->len;
    if (t > f) for (int32_t k = 0; bs_gfx_text_span(s, l->size, l->look, f, t, k, &a, &b); k++) { if (a < left) left = a; if (b > right) right = b; }
    if (right < left) { left = right = bs_gfx_text_caret(s, l->size, l->look, f); right++; }
    return (area){ l->x + (int32_t)left, l->y, (int32_t)(right - left + 0.99), l->h };
}
static int32_t text_at(const part* p, int32_t x, int32_t y) {
    const part_line* l = p->lines;
    if (!l) return 0;
    for (int32_t i = 1; i < p->line_count && p->lines[i].y <= y; i++) l = p->lines + i;
    return l->start + bs_gfx_text_at((bs_str){ p->text + l->start, l->len, 0 }, l->size, l->look, x - l->x);
}
// Other programs count characters, here text is counted in bytes.
static inline int32_t chars_before(const part* p, int32_t at) { int32_t n = 0; for (int32_t i = 0; i < at && i < p->len; i++) n += ((uint8_t)p->text[i] & 0xc0) != 0x80; return n; }
static inline int32_t byte_at(const part* p, int32_t chars) { int32_t i = 0; if (chars < 0) return p->len; while (i < p->len && chars-- > 0) { i++; while (i < p->len && ((uint8_t)p->text[i] & 0xc0) == 0x80) i++; } return i; }

// ---- news ----

enum { N_ADDED, N_REMOVED, N_NAME, N_TEXT, N_CARET, N_VALUE, N_CHECKED, N_DISABLED, N_VISIBLE, N_FOCUS };
/// Each system tells its listeners. `now` is null for what is gone, `was` for what is new. A text changed from `from` on: `gone` bytes of the old one became `come` bytes.
static void sys_news(int what, const part* now, const part* was, int32_t from, int32_t gone, int32_t come);

static void parts_compare(void) {
    const part* focus = 0; const part* before = 0;
    for (int32_t i = 0; i < s_was.n; i++) if (s_was.p[i].state & P_FOCUSED) before = s_was.p + i;
    for (int32_t i = s_was.n; i-- > 0;) {
        const part* o = s_was.p + i;
        // What goes with the part that held it needs no news of its own.
        if (!find_part(&s_parts, o->id, i) && o->parent >= 0 && find_part(&s_parts, s_was.p[o->parent].id, o->parent)) sys_news(N_REMOVED, 0, o, 0, 0, 0);
    }
    for (int32_t i = 0; i < s_parts.n; i++) {
        const part *p = s_parts.p + i, *o = find_part(&s_was, p->id, i); int32_t differ = o ? p->state ^ o->state : 0;
        if (p->state & P_FOCUSED) focus = p;
        if (!o) { if (p->parent >= 0 && find_part(&s_was, s_parts.p[p->parent].id, p->parent)) sys_news(N_ADDED, p, 0, 0, 0, 0); else if (p->parent < 0) sys_news(N_ADDED, p, 0, 0, 0, 0); continue; }
        if (strcmp(p->name, o->name)) sys_news(N_NAME, p, o, 0, 0, 0);
        if (p->len != o->len || memcmp(p->text, o->text, (size_t)p->len)) {
            int32_t a = 0, b = 0, least = p->len < o->len ? p->len : o->len;
            while (a < least && p->text[a] == o->text[a]) a++;
            while (a > 0 && a < p->len + (p->len == least ? 1 : 0) && ((uint8_t)p->text[a] & 0xc0) == 0x80) a--;
            while (a > 0 && a < o->len && ((uint8_t)o->text[a] & 0xc0) == 0x80) a--;
            while (b < least - a && p->text[p->len - 1 - b] == o->text[o->len - 1 - b]) b++;
            while (b > 0 && ((uint8_t)p->text[p->len - b] & 0xc0) == 0x80) b--;
            sys_news(N_TEXT, p, o, a, o->len - a - b, p->len - a - b);
        }
        if (is_field(p) && (p->caret != o->caret || p->anchor != o->anchor)) sys_news(N_CARET, p, o, 0, 0, 0);
        if (has_value(p) && p->value != o->value) sys_news(N_VALUE, p, o, 0, 0, 0);
        if (differ & P_CHECKED) sys_news(N_CHECKED, p, o, 0, 0, 0);
        if (differ & P_DISABLED) sys_news(N_DISABLED, p, o, 0, 0, 0);
        if (differ & P_VISIBLE) sys_news(N_VISIBLE, p, o, 0, 0, 0);
    }
    if (focus && (!before || before->id != focus->id)) sys_news(N_FOCUS, focus, before, 0, 0, 0);
}

void bs_win_tell_start(void) { parts_free(&s_was); s_was = s_parts; s_parts = (part_list){ 0 }; }
void bs_win_tell(uint64_t id, int32_t parent, int32_t role, int32_t state, bs_str name, bs_str text, int32_t caret, int32_t anchor) {
    if (s_parts.n == s_parts.room) { s_parts.room = s_parts.room * 2 + 64; s_parts.p = realloc(s_parts.p, (size_t)s_parts.room * sizeof(part)); }
    part* p = s_parts.p + s_parts.n++;
    *p = (part){ .id = id, .parent = parent, .role = role, .state = state, .len = text.len, .caret = caret, .anchor = anchor };
    p->name = malloc((size_t)name.len + 1); if (name.len) memcpy(p->name, name.p, (size_t)name.len); p->name[name.len] = 0;
    p->text = malloc((size_t)text.len + 1); if (text.len) memcpy(p->text, text.p, (size_t)text.len); p->text[text.len] = 0;
}
void bs_win_tell_place(int32_t x, int32_t y, int32_t w, int32_t h) { s_parts.p[s_parts.n - 1].at = (area){ x, y, w, h }; }
void bs_win_tell_value(double value, double min, double max, double step) { part* p = s_parts.p + s_parts.n - 1; p->value = value; p->min = min; p->max = max; p->step = step; }
void bs_win_tell_line(int32_t start, int32_t len, int32_t x, int32_t y, int32_t h, double size, int32_t look) {
    part* p = s_parts.p + s_parts.n - 1;
    if (p->line_count == p->line_room) { p->line_room = p->line_room * 2 + 1; p->lines = realloc(p->lines, (size_t)p->line_room * sizeof(part_line)); }
    p->lines[p->line_count++] = (part_line){ start, len, x, y, h, look, size };
}
void bs_win_tell_end(void) { parts_compare(); parts_free(&s_was); }
