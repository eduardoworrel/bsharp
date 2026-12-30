// The D-Bus protocol over its socket: how programs of a Linux desktop talk to each other. Only what a window needs.
// Messages are read in the byte order of this machine, which is the one that programs on it write.
typedef struct { uint8_t* p; size_t n, room; } dbuf;
typedef struct { const uint8_t* p; size_t n, at; bool bad; } dread; // offsets count from the start of the body, as alignment does
typedef struct { int fd; uint8_t flags; /* of the calls: 1 wants no answer, 2 starts no program */ uint32_t serial; dbuf in; char name[64]; } dbus;
typedef struct { uint8_t type; uint32_t serial, answers; char path[256], face[128], member[128], sender[64], sig[128]; dread body; } dmsg;
enum { DBUS_CALL = 1, DBUS_ANSWER, DBUS_ERROR, DBUS_SIGNAL };

static uint8_t* dbuf_more(dbuf* b, size_t n) {
    if (b->n + n > b->room) { b->room = (b->n + n) * 2 + 256; b->p = realloc(b->p, b->room); }
    b->n += n;
    return b->p + b->n - n;
}
static inline void put_align(dbuf* b, size_t a) { size_t n = (a - b->n % a) % a; if (n) memset(dbuf_more(b, n), 0, n); }
static inline void put_u8(dbuf* b, uint8_t v) { *dbuf_more(b, 1) = v; }
static inline void put_u32(dbuf* b, uint32_t v) { put_align(b, 4); memcpy(dbuf_more(b, 4), &v, 4); }
static inline void put_strn(dbuf* b, const char* s, size_t n) { put_u32(b, (uint32_t)n); memcpy(dbuf_more(b, n), s, n); put_u8(b, 0); }
static inline void put_str(dbuf* b, const char* s) { put_strn(b, s, strlen(s)); }
static inline void put_sig(dbuf* b, const char* s) { size_t n = strlen(s); put_u8(b, (uint8_t)n); memcpy(dbuf_more(b, n + 1), s, n + 1); }
// An array: its length goes in when it ends, and does not count the room before the first element.
static inline size_t put_array(dbuf* b, size_t align) { put_u32(b, 0); size_t at = b->n; put_align(b, align); return at; }
static inline void end_array(dbuf* b, size_t at, size_t align) { uint32_t n = (uint32_t)(b->n - (at + (align - at % align) % align)); memcpy(b->p + at - 4, &n, 4); }

static inline void get_align(dread* r, size_t a) { r->at += (a - r->at % a) % a; if (r->at > r->n) r->bad = true; }
static inline uint8_t get_u8(dread* r) { if (r->bad || r->at >= r->n) { r->bad = true; return 0; } return r->p[r->at++]; }
static inline uint32_t get_u32(dread* r) { get_align(r, 4); uint32_t v = 0; if (r->bad || r->n - r->at < 4) { r->bad = true; return 0; } memcpy(&v, r->p + r->at, 4); r->at += 4; return v; }
static inline const char* get_text(dread* r, size_t n) { if (r->bad || r->n - r->at <= n || r->p[r->at + n]) { r->bad = true; return ""; } r->at += n + 1; return (const char*)r->p + r->at - n - 1; }
static inline const char* get_str(dread* r) { return get_text(r, get_u32(r)); }
static inline const char* get_sig(dread* r) { return get_text(r, get_u8(r)); }
static inline void put_f64(dbuf* b, double v) { put_align(b, 8); memcpy(dbuf_more(b, 8), &v, 8); }
static inline double get_f64(dread* r) { double v = 0; get_align(r, 8); if (r->bad || r->n - r->at < 8) { r->bad = true; return 0; } memcpy(&v, r->p + r->at, 8); r->at += 8; return v; }
static size_t dbus_align(char c) { return strchr("xtd({", c) ? 8 : strchr("yvg", c) ? 1 : strchr("nq", c) ? 2 : 4; }
// Goes past one value of the type at `*sig`.
static void get_past(dread* r, const char** sig, int deep) {
    char c = *(*sig)++; size_t n;
    if (r->bad || deep > 32) { r->bad = true; return; }
    switch (c) {
        case 'y': get_u8(r); return;
        case 's': case 'o': get_str(r); return;
        case 'g': get_sig(r); return;
        case 'v': { const char* inner = get_sig(r); get_past(r, &inner, deep + 1); return; }
        case 'n': case 'q': n = 2; break;
        case 'b': case 'i': case 'u': case 'h': n = 4; break;
        case 'x': case 't': case 'd': n = 8; break;
        case 'a': {
            size_t len = get_u32(r); get_align(r, dbus_align(**sig));
            if (r->bad || len > r->n - r->at) { r->bad = true; return; }
            r->at += len;
            // The type of the elements ends where its parentheses do.
            while (**sig == 'a') ++*sig;
            for (int open = 0; **sig;) { char k = *(*sig)++; open += (k == '(' || k == '{') - (k == ')' || k == '}'); if (!open) break; }
            return;
        }
        case '(': case '{': get_align(r, 8); while (**sig && **sig != ')' && **sig != '}') get_past(r, sig, deep + 1); if (**sig) ++*sig; return;
        default: r->bad = true; return;
    }
    get_align(r, n);
    if (r->bad || r->n - r->at < n) r->bad = true; else r->at += n;
}

static void dbus_close(dbus* d) { if (d->fd >= 0) close(d->fd); free(d->in.p); *d = (dbus){ .fd = -1 }; }
static bool dbus_write(dbus* d, const uint8_t* p, size_t n) {
    while (n) {
        ssize_t k = send(d->fd, p, n, MSG_NOSIGNAL | MSG_DONTWAIT);
        if (k > 0) { p += k; n -= (size_t)k; continue; }
        struct pollfd f = { d->fd, POLLOUT, 0 };
        if (k < 0 && errno == EINTR) continue;
        if (k < 0 && errno == EAGAIN && poll(&f, 1, 1000) > 0) continue;
        dbus_close(d);
        return false;
    }
    return true;
}
/// Sends a message and returns its number, 0 when the connection is lost. `body` may be null; it is not freed.
static uint32_t dbus_send(dbus* d, int type, uint32_t answers, const char* to, const char* path, const char* face, const char* member, const char* sig, const dbuf* body) {
    if (d->fd < 0) return 0;
    dbuf b = { 0 }; uint16_t one = 1; uint32_t serial = ++d->serial;
    put_u8(&b, *(uint8_t*)&one ? 'l' : 'B'); put_u8(&b, (uint8_t)type); put_u8(&b, type == DBUS_CALL ? d->flags : 1); put_u8(&b, 1);
    put_u32(&b, body ? (uint32_t)body->n : 0); put_u32(&b, serial);
    size_t fields = put_array(&b, 8);
    struct { uint8_t code; const char *sig, *value; } texts[] = { { 1, "o", path }, { 2, "s", face }, { type == DBUS_ERROR ? 4 : 3, "s", member }, { 6, "s", to } };
    for (int i = 0; i < 4; i++) if (texts[i].value) { put_align(&b, 8); put_u8(&b, texts[i].code); put_sig(&b, texts[i].sig); put_str(&b, texts[i].value); }
    if (answers) { put_align(&b, 8); put_u8(&b, 5); put_sig(&b, "u"); put_u32(&b, answers); }
    if (sig && *sig) { put_align(&b, 8); put_u8(&b, 8); put_sig(&b, "g"); put_sig(&b, sig); }
    end_array(&b, fields, 8); put_align(&b, 8);
    if (body && body->n) memcpy(dbuf_more(&b, body->n), body->p, body->n);
    bool ok = dbus_write(d, b.p, b.n);
    free(b.p);
    return ok ? serial : 0;
}
// Takes one message from what arrived. Its body stays valid until dbus_drop. Returns its size, or 0 while there is none whole.
static size_t dbus_take(dbus* d, dmsg* m) {
    if (d->fd < 0 || d->in.n < 16) return 0;
    uint16_t one = 1; dread h = { d->in.p, d->in.n, 4, false };
    if (d->in.p[0] != (*(uint8_t*)&one ? 'l' : 'B')) { dbus_close(d); return 0; }
    uint32_t body = get_u32(&h); *m = (dmsg){ .type = d->in.p[1], .serial = get_u32(&h) }; uint32_t fields = get_u32(&h);
    if (body > 1 << 26 || fields > 1 << 26) { dbus_close(d); return 0; }
    size_t head = (16 + (size_t)fields + 7) / 8 * 8;
    if (d->in.n < head + body) return 0;
    h.n = 16 + fields;
    while (!h.bad && h.at < h.n) {
        get_align(&h, 8); uint8_t code = get_u8(&h); const char* sig = get_sig(&h);
        if (code == 5 && *sig == 'u') { m->answers = get_u32(&h); continue; }
        char* to[9] = { 0, m->path, m->face, m->member, 0, 0, 0, m->sender, m->sig }; size_t room[9] = { 0, sizeof m->path, sizeof m->face, sizeof m->member, 0, 0, 0, sizeof m->sender, sizeof m->sig };
        if (code < 9 && to[code] && strchr("sog", *sig)) { const char* v = *sig == 'g' ? get_sig(&h) : get_str(&h); snprintf(to[code], room[code], "%s", v); }
        else get_past(&h, &sig, 0);
    }
    m->body = (dread){ d->in.p + head, body, 0, false };
    return head + body;
}
static void dbus_drop(dbus* d, size_t n) { if (n && d->in.n >= n) { memmove(d->in.p, d->in.p + n, d->in.n - n); d->in.n -= n; } }
// Reads what arrived, without waiting.
static void dbus_fill(dbus* d) {
    while (d->fd >= 0) {
        uint8_t* p = dbuf_more(&d->in, 16384); ssize_t k = recv(d->fd, p, 16384, MSG_DONTWAIT);
        d->in.n -= 16384 - (size_t)(k > 0 ? k : 0);
        if (k == 0 || (k < 0 && errno != EAGAIN && errno != EINTR)) dbus_close(d);
        if (k < 16384) return;
    }
}
/// Calls and waits for the answer, at most `ms` milliseconds; what else arrives before it goes to `other`. The answer is dropped with dbus_drop(d, result).
static size_t dbus_call(dbus* d, const char* to, const char* path, const char* face, const char* member, const char* sig, const dbuf* body, int ms, dmsg* m, void (*other)(dbus*, dmsg*)) {
    uint32_t serial = dbus_send(d, DBUS_CALL, 0, to, path, face, member, sig, body); int64_t end = now_ms() + ms;
    while (serial && d->fd >= 0) {
        size_t n;
        while ((n = dbus_take(d, m))) {
            if (m->answers == serial && (m->type == DBUS_ANSWER || m->type == DBUS_ERROR)) { if (m->type == DBUS_ANSWER) return n; dbus_drop(d, n); return 0; }
            if (other) other(d, m);
            dbus_drop(d, n);
        }
        int64_t left = end - now_ms(); struct pollfd f = { d->fd, POLLIN, 0 };
        if (left <= 0 || d->fd < 0) return 0;
        if (poll(&f, 1, (int)left) > 0) dbus_fill(d);
    }
    return 0;
}

static bool dbus_line(int fd, char* line, size_t size) {
    size_t n = 0; int64_t end = now_ms() + 1000;
    while (n + 1 < size) {
        struct pollfd f = { fd, POLLIN, 0 }; int64_t left = end - now_ms();
        if (left <= 0 || poll(&f, 1, (int)left) <= 0 || recv(fd, line + n, 1, 0) != 1) return false;
        if (line[n++] == '\n') { line[n] = 0; return true; }
    }
    return false;
}
/// Connects to the first address that answers in a list such as "unix:path=/run/user/1000/bus,guid=..;unix:abstract=..".
static bool dbus_open(dbus* d, const char* list) {
    *d = (dbus){ .fd = -1 };
    for (const char* a = list; a && *a && d->fd < 0; a = strchr(a, ';'), a = a ? a + 1 : 0) {
        if (strncmp(a, "unix:", 5)) continue;
        struct sockaddr_un to = { .sun_family = AF_UNIX }; size_t n = 0;
        for (const char* k = a + 5; *k && *k != ';';) {
            size_t len = strcspn(k, ",;"); bool path = !strncmp(k, "path=", 5), hidden = !strncmp(k, "abstract=", 9);
            if (path || hidden) {
                n = hidden;
                for (const char* c = k + (path ? 5 : 9); c < k + len && n + 1 < sizeof to.sun_path; c++) {
                    unsigned v = (uint8_t)*c;
                    if (*c == '%' && c + 2 < k + len && sscanf(c + 1, "%2x", &v) == 1) c += 2;
                    to.sun_path[n++] = (char)v;
                }
            }
            k += len; if (*k == ',') k++;
        }
        if (!n) continue;
        int fd = socket(AF_UNIX, SOCK_STREAM, 0);
        if (fd < 0) return false;
        fcntl(fd, F_SETFD, FD_CLOEXEC);
        char hello[64] = { 0 }, id[24], line[512]; size_t k = 1; int digits = snprintf(id, sizeof id, "%u", (unsigned)getuid());
        k += (size_t)snprintf(hello + 1, sizeof hello - 1, "AUTH EXTERNAL ");
        for (int i = 0; i < digits; i++) k += (size_t)snprintf(hello + k, sizeof hello - k, "%02x", (unsigned)id[i]);
        hello[k++] = '\r'; hello[k++] = '\n';
        if (connect(fd, (struct sockaddr*)&to, (socklen_t)(offsetof(struct sockaddr_un, sun_path) + n + (to.sun_path[0] != 0))) == 0 && send(fd, hello, k, MSG_NOSIGNAL) == (ssize_t)k
            && dbus_line(fd, line, sizeof line) && !strncmp(line, "OK", 2) && send(fd, "BEGIN\r\n", 7, MSG_NOSIGNAL) == 7) d->fd = fd;
        else close(fd);
    }
    if (d->fd < 0) return false;
    dmsg m; size_t n = dbus_call(d, "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "Hello", 0, 0, 1000, &m, 0);
    if (!n) { dbus_close(d); return false; }
    snprintf(d->name, sizeof d->name, "%s", get_str(&m.body));
    dbus_drop(d, n);
    return true;
}
