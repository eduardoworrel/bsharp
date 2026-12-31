// Sockets, for every system that has them.
#ifndef __wasm__
#ifndef _WIN32
#define _GNU_SOURCE
#define _DARWIN_C_SOURCE
#endif
#include "bsio_inner.h"

#ifdef _WIN32
#define LAST WSAGetLastError()
#define CODE(e) WSA##e
#define INTERRUPTED(e) ((e) == WSAEINTR)
#define WOULD_BLOCK(e) ((e) == WSAEWOULDBLOCK)
#define FD(s) ((SOCKET)(s))
#define CLOSE(s) closesocket(FD(s))
#define OPT(p) ((const char*)(p))
#define COUNT(n) ((n) > INT32_MAX ? INT32_MAX : (int)(n))
#define SHUT_WR SD_SEND
static int64_t nonblocking(int64_t s) { u_long on = 1; return ioctlsocket(FD(s), FIONBIO, &on) ? bsio_failure(LAST) : 0; }
#else
#include <arpa/inet.h>
#include <fcntl.h>
#include <net/if.h>
#include <netdb.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <sys/socket.h>
#include <unistd.h>
#define LAST errno
#define CODE(e) e
#define INTERRUPTED(e) ((e) == EINTR)
#define WOULD_BLOCK(e) ((e) == EAGAIN || (e) == EWOULDBLOCK)
#define FD(s) ((int)(s))
#define CLOSE(s) close(FD(s))
#define OPT(p) (p)
#define COUNT(n) ((size_t)(n))
static int64_t nonblocking(int64_t fd) {
    int f = fcntl(FD(fd), F_GETFL);
    return f < 0 || fcntl(FD(fd), F_SETFL, f | O_NONBLOCK) || fcntl(FD(fd), F_SETFD, FD_CLOEXEC) ? bsio_failure(LAST) : 0;
}
#endif
static int64_t last(void) { return bsio_failure(LAST); }


static socklen_t to_sys(const bsio_addr* a, int32_t port, struct sockaddr_storage* s) {
    memset(s, 0, sizeof *s);
    if (!a->v6) {
        struct sockaddr_in* v = (struct sockaddr_in*)s;
        v->sin_family = AF_INET;
        v->sin_port = htons((uint16_t)port);
        memcpy(&v->sin_addr, a->bytes, 4);
        return sizeof *v;
    }
    struct sockaddr_in6* v = (struct sockaddr_in6*)s;
    v->sin6_family = AF_INET6;
    v->sin6_port = htons((uint16_t)port);
    v->sin6_scope_id = a->scope;
    memcpy(&v->sin6_addr, a->bytes, 16);
    return sizeof *v;
}
static void from_sys(const struct sockaddr_storage* s, bsio_addr* a, int32_t* port) {
    memset(a, 0, sizeof *a);
    if (s->ss_family == AF_INET6) {
        const struct sockaddr_in6* v = (const struct sockaddr_in6*)s;
        a->v6 = true;
        a->scope = v->sin6_scope_id;
        memcpy(a->bytes, &v->sin6_addr, 16);
        *port = ntohs(v->sin6_port);
    } else {
        const struct sockaddr_in* v = (const struct sockaddr_in*)s;
        memcpy(a->bytes, &v->sin_addr, 4);
        *port = ntohs(v->sin_port);
    }
}
// Fills records of 17 bytes: 4 or 6, then the address.
int64_t bsio_resolve(bs_str host, bsio_bytes* out) {
    CSTR(h, host);
#ifdef _WIN32
    bs_net_start();
#endif
    struct addrinfo hint = { .ai_socktype = SOCK_STREAM, .ai_flags = AI_ADDRCONFIG }, *list = 0;
    bs_block_enter();
    int e = getaddrinfo(h, 0, &hint, &list);
    if (e == EAI_NONAME) { hint.ai_flags = 0; e = getaddrinfo(h, 0, &hint, &list); } // a machine with only loopback
    bs_block_exit();
    CFREE(h);
#ifdef EAI_SYSTEM
    if (e == EAI_SYSTEM) return last();
#endif
    if (e) return IO_FAIL(e == EAI_AGAIN ? IO_UNREACHABLE : IO_HOST, 0);
    int64_t n = 0;
    for (struct addrinfo* i = list; i && (n + 1) * 17 <= out->len; i = i->ai_next) {
        if (i->ai_family != AF_INET && i->ai_family != AF_INET6) continue;
        bsio_addr a;
        int32_t port;
        from_sys((struct sockaddr_storage*)i->ai_addr, &a, &port);
        out->p[n * 17] = a.v6 ? 6 : 4;
        memcpy(out->p + n * 17 + 1, a.bytes, 16);
        n++;
    }
    freeaddrinfo(list);
    return n;
}
static int64_t new_socket(bool v6, int type) {
#ifdef _WIN32
    bs_net_start();
    SOCKET s = WSASocketW(v6 ? AF_INET6 : AF_INET, type, 0, 0, 0, WSA_FLAG_OVERLAPPED | WSA_FLAG_NO_HANDLE_INHERIT);
    if (s == INVALID_SOCKET) return last();
    int64_t fd = (int64_t)s;
    // Without this, a datagram to a closed port makes a later receive fail.
    BOOL off = FALSE;
    DWORD none;
    if (type == SOCK_DGRAM) WSAIoctl(s, _WSAIOW(IOC_VENDOR, 12), &off, sizeof off, 0, 0, &none, 0, 0);
#else
    int fd = socket(v6 ? AF_INET6 : AF_INET, type, 0);
    if (fd < 0) return last();
#endif
    int64_t r = nonblocking(fd);
    if (r) { CLOSE(fd); return r; }
    // An IPv6 socket that listens on every address takes IPv4 too, on every system.
    int only6 = 0;
    if (v6) setsockopt(FD(fd), IPPROTO_IPV6, IPV6_V6ONLY, OPT(&only6), sizeof only6);
#ifdef SO_NOSIGPIPE
    int on = 1;
    setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &on, sizeof on);
#endif
    return fd;
}
static int64_t closing(int64_t fd, int64_t result) { CLOSE(fd); return result; }

int64_t bsio_connect(bsio_addr* a, int32_t port, int64_t deadline) {
    int64_t fd = new_socket(a->v6, SOCK_STREAM);
    if (fd < 0) return fd;
    struct sockaddr_storage s;
    socklen_t n = to_sys(a, port, &s);
    if (connect(FD(fd), (struct sockaddr*)&s, n) == 0) return fd;
    if (LAST != CODE(EINPROGRESS) && !WOULD_BLOCK(LAST) && !INTERRUPTED(LAST)) return closing(fd, last());
    int64_t w = bsio_wait(fd, WAIT_WRITE, deadline);
    if (w) return closing(fd, w);
    int e = 0;
    socklen_t len = sizeof e;
    if (getsockopt(FD(fd), SOL_SOCKET, SO_ERROR, (void*)&e, &len)) return closing(fd, last());
    return e ? closing(fd, bsio_failure(e)) : fd;
}
int64_t bsio_listen(bsio_addr* a, int32_t port, int32_t backlog) {
    int64_t fd = new_socket(a->v6, SOCK_STREAM);
    if (fd < 0) return fd;
    int on = 1;
    #ifdef _WIN32
    // There SO_REUSEADDR would let two programs share the port; this is the usual behaviour of the others.
    setsockopt(FD(fd), SOL_SOCKET, SO_EXCLUSIVEADDRUSE, OPT(&on), sizeof on);
#else
    setsockopt(FD(fd), SOL_SOCKET, SO_REUSEADDR, &on, sizeof on);
#endif
    struct sockaddr_storage s;
    socklen_t n = to_sys(a, port, &s);
    if (bind(FD(fd), (struct sockaddr*)&s, n) || listen(FD(fd), backlog)) return closing(fd, last());
    return fd;
}
int64_t bsio_accept(int64_t fd, int64_t deadline) {
    for (;;) {
#ifdef __linux__
        int c = accept4(FD(fd), 0, 0, SOCK_NONBLOCK | SOCK_CLOEXEC);
        if (c >= 0) return c;
#elif defined _WIN32
        SOCKET c = accept(FD(fd), 0, 0);
        if (c != INVALID_SOCKET) {
            SetHandleInformation((HANDLE)c, HANDLE_FLAG_INHERIT, 0);
            int64_t r = nonblocking((int64_t)c);
            return r ? closing((int64_t)c, r) : (int64_t)c;
        }
#else
        int c = accept(FD(fd), 0, 0);
        if (c >= 0) {
            int on = 1;
            setsockopt(c, SOL_SOCKET, SO_NOSIGPIPE, &on, sizeof on);
            int64_t r = nonblocking(c);
            return r ? closing(c, r) : c;
        }
#endif
        if (INTERRUPTED(LAST) || LAST == CODE(ECONNABORTED)) continue;
        if (!WOULD_BLOCK(LAST)) return last();
        int64_t w = bsio_wait(fd, WAIT_READ, deadline);
        if (w) return w;
    }
}
int64_t bsio_socket_name(int64_t fd, bool peer, bsio_addr* a, int32_t* port) {
    struct sockaddr_storage s;
    socklen_t n = sizeof s;
    if (peer ? getpeername(FD(fd), (struct sockaddr*)&s, &n) : getsockname(FD(fd), (struct sockaddr*)&s, &n)) return last();
    from_sys(&s, a, port);
    return 0;
}
int64_t bsio_recv(int64_t fd, bsio_bytes* b, int64_t off, int64_t n, int64_t deadline) {
    SLICE(*b, off, n);
    for (;;) {
        int64_t r = recv(FD(fd), (void*)(b->p + off), COUNT(n), 0);
        if (r >= 0) return r;
        if (INTERRUPTED(LAST)) continue;
        if (!WOULD_BLOCK(LAST)) return last();
        int64_t w = bsio_wait(fd, WAIT_READ, deadline);
        if (w) return w;
    }
}
#ifndef MSG_NOSIGNAL
#define MSG_NOSIGNAL 0
#endif
int64_t bsio_send(int64_t fd, bsio_bytes b, int64_t off, int64_t n, int64_t deadline) {
    SLICE(b, off, n);
    int64_t done = 0;
    while (done < n) {
        int64_t r = send(FD(fd), (void*)(b.p + off + done), COUNT(n - done), MSG_NOSIGNAL);
        if (r >= 0) { done += r; continue; }
        if (INTERRUPTED(LAST)) continue;
        if (!WOULD_BLOCK(LAST)) return last();
        int64_t w = bsio_wait(fd, WAIT_WRITE, deadline);
        if (w) return w;
    }
    return done;
}
int64_t bsio_shutdown_write(int64_t fd) { return shutdown(FD(fd), SHUT_WR) ? last() : 0; }
// 0 send without delay, 1 keep alive, 2 broadcast
int64_t bsio_set_option(int64_t fd, int32_t option, int32_t value) {
    int level = option == 0 ? IPPROTO_TCP : SOL_SOCKET, name = option == 0 ? TCP_NODELAY : option == 1 ? SO_KEEPALIVE : SO_BROADCAST;
    return setsockopt(FD(fd), level, name, OPT(&value), sizeof value) ? last() : 0;
}
int64_t bsio_udp(bsio_addr* a, int32_t port) {
    int64_t fd = new_socket(a->v6, SOCK_DGRAM);
    if (fd < 0) return fd;
    struct sockaddr_storage s;
    socklen_t n = to_sys(a, port, &s);
    return bind(FD(fd), (struct sockaddr*)&s, n) ? closing(fd, last()) : fd;
}
int64_t bsio_send_to(int64_t fd, bsio_bytes b, bsio_addr* a, int32_t port, int64_t deadline) {
    struct sockaddr_storage s;
    socklen_t len = to_sys(a, port, &s);
    for (;;) {
        int64_t r = sendto(FD(fd), (void*)b.p, COUNT(b.len), MSG_NOSIGNAL, (struct sockaddr*)&s, len);
        if (r >= 0) return r;
        if (INTERRUPTED(LAST)) continue;
        if (!WOULD_BLOCK(LAST)) return last();
        int64_t w = bsio_wait(fd, WAIT_WRITE, deadline);
        if (w) return w;
    }
}
int64_t bsio_recv_from(int64_t fd, bsio_bytes* b, bsio_addr* a, int32_t* port, int64_t deadline) {
    for (;;) {
        struct sockaddr_storage s;
        socklen_t len = sizeof s;
        int64_t r = recvfrom(FD(fd), (void*)b->p, COUNT(b->len), 0, (struct sockaddr*)&s, &len);
#ifdef _WIN32
        if (r < 0 && LAST == WSAEMSGSIZE) r = b->len; // the rest of the datagram is lost, as elsewhere
#endif
        if (r >= 0) { from_sys(&s, a, port); return r; }
        if (INTERRUPTED(LAST)) continue;
        if (!WOULD_BLOCK(LAST)) return last();
        int64_t w = bsio_wait(fd, WAIT_READ, deadline);
        if (w) return w;
    }
}
// Without waiting: how many bytes moved, or -1 when none can now. Reading 0 bytes is the end; failures are lower than -1.
int64_t bsio_recv_now(int64_t fd, bsio_bytes* b, int64_t off, int64_t n) {
    SLICE(*b, off, n);
    for (;;) {
        int64_t r = recv(FD(fd), (void*)(b->p + off), COUNT(n), 0);
        if (r >= 0) return r;
        if (!INTERRUPTED(LAST)) return WOULD_BLOCK(LAST) ? -1 : last();
    }
}
int64_t bsio_send_now(int64_t fd, bsio_bytes b, int64_t off, int64_t n) {
    SLICE(b, off, n);
    for (;;) {
        int64_t r = send(FD(fd), (void*)(b.p + off), COUNT(n), MSG_NOSIGNAL);
        if (r >= 0) return r;
        if (!INTERRUPTED(LAST)) return WOULD_BLOCK(LAST) ? -1 : last();
    }
}

// ---- waiting for many sockets ----
// Each one has a key. `bsio_selector_wait` fills an array with key * 4 + what is possible (WAIT_READ, WAIT_WRITE).

typedef struct { int64_t* p; int64_t len; } bsio_longs;
#define WAKE_KEY (-1)

#ifdef _WIN32
// A list for WSAPoll. The first entry is a socket connected to itself, which ends the wait.
// `asked` has what other threads want to be told once: the thread that waits takes it into the list.
typedef struct { SOCKET fd; int64_t key; } asked_once;
typedef struct { WSAPOLLFD* fds; int64_t* keys; ULONG count, room; SOCKET wake; SRWLOCK lock; asked_once* asked; int64_t asked_count, asked_room; } selector;
#define ONCE 4      // in `events`, and as a bit above the key in `keys`
#define ONCE_KEY (INT64_C(1) << 62)
int64_t bsio_selector_new(void) {
    bs_net_start();
    SOCKET s = WSASocketW(AF_INET, SOCK_DGRAM, 0, 0, 0, WSA_FLAG_OVERLAPPED | WSA_FLAG_NO_HANDLE_INHERIT);
    if (s == INVALID_SOCKET) return last();
    struct sockaddr_in a = { .sin_family = AF_INET, .sin_addr.s_addr = htonl(INADDR_LOOPBACK) };
    int n = sizeof a;
    u_long on = 1;
    if (bind(s, (struct sockaddr*)&a, n) || getsockname(s, (struct sockaddr*)&a, &n) || connect(s, (struct sockaddr*)&a, n) || ioctlsocket(s, FIONBIO, &on)) return closing((int64_t)s, last());
    selector* q = bs_alloc(sizeof *q);
    q->wake = s;
    q->room = 16;
    q->fds = bs_alloc_raw((int64_t)(q->room * sizeof *q->fds));
    q->keys = bs_alloc_raw((int64_t)(q->room * sizeof *q->keys));
    q->fds[0] = (WSAPOLLFD){ s, POLLRDNORM, 0 };
    q->keys[0] = WAKE_KEY;
    q->count = 1;
    return (int64_t)(intptr_t)q;
}
void bsio_selector_free(int64_t h) { selector* q = (selector*)(intptr_t)h; closesocket(q->wake); bs_free(q->fds); bs_free(q->keys); bs_free(q->asked); bs_free(q); }
void bsio_selector_wake(int64_t h) { char b = 0; send(((selector*)(intptr_t)h)->wake, &b, 1, 0); }
// `events` 0 stops watching.
int64_t bsio_selector_watch(int64_t h, int64_t fd, int64_t key, int32_t events) {
    selector* q = (selector*)(intptr_t)h;
    ULONG i = 1;
    while (i < q->count && q->fds[i].fd != FD(fd)) i++;
    if (!events) {
        if (i < q->count) { q->count--; q->fds[i] = q->fds[q->count]; q->keys[i] = q->keys[q->count]; }
        return 0;
    }
    if (i == q->room) {
        WSAPOLLFD* fds = bs_alloc_raw((int64_t)(q->room * 2 * sizeof *fds));
        int64_t* keys = bs_alloc_raw((int64_t)(q->room * 2 * sizeof *keys));
        memcpy(fds, q->fds, q->count * sizeof *fds);
        memcpy(keys, q->keys, q->count * sizeof *keys);
        bs_free(q->fds); bs_free(q->keys);
        q->fds = fds; q->keys = keys; q->room *= 2;
    }
    q->fds[i] = (WSAPOLLFD){ FD(fd), (SHORT)((events & WAIT_READ ? POLLRDNORM : 0) | (events & WAIT_WRITE ? POLLWRNORM : 0)), 0 };
    q->keys[i] = events & ONCE ? key | ONCE_KEY : key;
    if (i == q->count) q->count++;
    return 0;
}
int64_t bsio_selector_once(int64_t h, int64_t fd, int64_t key) {
    selector* q = (selector*)(intptr_t)h;
    AcquireSRWLockExclusive(&q->lock);
    if (q->asked_count == q->asked_room) {
        int64_t room = q->asked_room ? q->asked_room * 2 : 16;
        asked_once* all = bs_alloc_raw(room * (int64_t)sizeof *all);
        if (q->asked_count) memcpy(all, q->asked, (size_t)q->asked_count * sizeof *all);
        bs_free(q->asked);
        q->asked = all; q->asked_room = room;
    }
    q->asked[q->asked_count++] = (asked_once){ FD(fd), key };
    bool first = q->asked_count == 1;
    ReleaseSRWLockExclusive(&q->lock);
    if (first) bsio_selector_wake(h);
    return 0;
}
static void take_asked(selector* q) {
    AcquireSRWLockExclusive(&q->lock);
    for (int64_t i = 0; i < q->asked_count; i++) bsio_selector_watch((int64_t)(intptr_t)q, (int64_t)q->asked[i].fd, q->asked[i].key, WAIT_READ | ONCE);
    q->asked_count = 0;
    ReleaseSRWLockExclusive(&q->lock);
}
int64_t bsio_selector_wait(int64_t h, bsio_longs* found, int64_t deadline) {
    selector* q = (selector*)(intptr_t)h;
    for (;;) {
        if (bs_cancelled()) return IO_FAIL(IO_CANCELLED, 0);
        // In turns, to notice when the task is cancelled.
        int64_t left = deadline == INT64_MAX ? INT64_MAX : deadline - bs_now();
        int ms = left <= 0 ? 0 : left > 50000000 ? 50 : (int)((left + 999999) / 1000000);
        take_asked(q);
        bs_block_enter();
        int got = WSAPoll(q->fds, q->count, ms);
        bs_block_exit();
        if (got == SOCKET_ERROR) return last();
        if (!got) { if (left <= 0) return 0; continue; }
        int64_t n = 0;
        for (ULONG i = 1; i < q->count && n < found->len; ) {
            SHORT r = q->fds[i].revents;
            int can = (r & (POLLRDNORM | POLLHUP | POLLERR | POLLNVAL) ? WAIT_READ : 0) | (r & POLLWRNORM ? WAIT_WRITE : 0);
            if (can) found->p[n++] = (q->keys[i] & ~ONCE_KEY) * 4 + can;
            // The last one takes the place of one that leaves, and is looked at next.
            if (can && q->keys[i] & ONCE_KEY) { q->count--; q->fds[i] = q->fds[q->count]; q->keys[i] = q->keys[q->count]; }
            else i++;
        }
        char b[64];
        if (q->fds[0].revents) while (recv(q->wake, b, sizeof b, 0) > 0) { }
        return n;
    }
}
#else
// A queue of the system, which is itself something to wait for: `bs_wait_fd` on it gives cancellation and time limits.
#define ONCE 4      // in `events`: tell only once
#ifdef __linux__
#include <sys/epoll.h>
#include <sys/eventfd.h>
typedef struct { int queue, wake; } selector;
typedef struct epoll_event found_event;
static int watch(selector* q, int fd, int64_t key, int32_t events) {
    struct epoll_event e = { .events = (events & WAIT_READ ? EPOLLIN : 0) | (events & WAIT_WRITE ? EPOLLOUT : 0) | (events & ONCE ? EPOLLONESHOT : 0), .data.u64 = (uint64_t)key };
    if (!events) return epoll_ctl(q->queue, EPOLL_CTL_DEL, fd, &e) && errno != ENOENT ? -1 : 0;
    int r = epoll_ctl(q->queue, EPOLL_CTL_MOD, fd, &e);
    return r && errno == ENOENT ? epoll_ctl(q->queue, EPOLL_CTL_ADD, fd, &e) : r;
}
static int start(selector* q) { q->queue = epoll_create1(EPOLL_CLOEXEC); q->wake = eventfd(0, EFD_NONBLOCK | EFD_CLOEXEC); return q->queue < 0 || q->wake < 0 ? -1 : watch(q, q->wake, WAKE_KEY, WAIT_READ); }
static int take(selector* q, found_event* e, int n) { return epoll_wait(q->queue, e, n, 0); }
static int64_t key_of(found_event* e) { return (int64_t)e->data.u64; }
static int can(found_event* e) { return (e->events & (EPOLLIN | EPOLLHUP | EPOLLERR) ? WAIT_READ : 0) | (e->events & EPOLLOUT ? WAIT_WRITE : 0); }
static void woken(selector* q) { uint64_t v; if (read(q->wake, &v, 8) < 0) { } }
void bsio_selector_wake(int64_t h) { uint64_t v = 1; if (write(((selector*)(intptr_t)h)->wake, &v, 8) < 0) { } }
#else
#include <sys/event.h>
typedef struct { int queue, wake; } selector;
typedef struct kevent found_event;
static int watch(selector* q, int fd, int64_t key, int32_t events) {
    struct kevent e;
    int r = 0;
    // Each direction is an entry of its own, and removing one that is not there is no failure.
    EV_SET(&e, fd, EVFILT_READ, events & WAIT_READ ? EV_ADD | (events & ONCE ? EV_ONESHOT : 0) : EV_DELETE, 0, 0, (void*)(intptr_t)key);
    if (kevent(q->queue, &e, 1, 0, 0, 0) < 0 && errno != ENOENT) r = -1;
    EV_SET(&e, fd, EVFILT_WRITE, events & WAIT_WRITE ? EV_ADD : EV_DELETE, 0, 0, (void*)(intptr_t)key);
    if (kevent(q->queue, &e, 1, 0, 0, 0) < 0 && errno != ENOENT) r = -1;
    return r;
}
static int start(selector* q) {
    struct kevent e;
    EV_SET(&e, 0, EVFILT_USER, EV_ADD | EV_CLEAR, 0, 0, (void*)(intptr_t)WAKE_KEY);
    q->wake = -1;
    q->queue = kqueue();
    return q->queue < 0 || fcntl(q->queue, F_SETFD, FD_CLOEXEC) ? -1 : kevent(q->queue, &e, 1, 0, 0, 0);
}
static int take(selector* q, found_event* e, int n) { struct timespec now = {0}; return kevent(q->queue, 0, 0, e, n, &now); }
static int64_t key_of(found_event* e) { return (int64_t)(intptr_t)e->udata; }
static int can(found_event* e) { return e->filter == EVFILT_WRITE ? WAIT_WRITE : WAIT_READ; }
static void woken(selector* q) { (void)q; }
void bsio_selector_wake(int64_t h) { struct kevent e; EV_SET(&e, 0, EVFILT_USER, 0, NOTE_TRIGGER, 0, 0); kevent(((selector*)(intptr_t)h)->queue, &e, 1, 0, 0, 0); }
#endif
int64_t bsio_selector_new(void) {
    selector* q = bs_alloc(sizeof *q);
    if (start(q)) {
        int64_t r = last();
        if (q->queue >= 0) close(q->queue);
        if (q->wake >= 0) close(q->wake);
        bs_free(q);
        return r;
    }
    return (int64_t)(intptr_t)q;
}
void bsio_selector_free(int64_t h) { selector* q = (selector*)(intptr_t)h; close(q->queue); if (q->wake >= 0) close(q->wake); bs_free(q); }
// `events` 0 stops watching.
int64_t bsio_selector_watch(int64_t h, int64_t fd, int64_t key, int32_t events) { return watch((selector*)(intptr_t)h, FD(fd), key, events) ? last() : 0; }
// The system takes this while another thread waits.
int64_t bsio_selector_once(int64_t h, int64_t fd, int64_t key) { return bsio_selector_watch(h, fd, key, WAIT_READ | ONCE); }
int64_t bsio_selector_wait(int64_t h, bsio_longs* found, int64_t deadline) {
    selector* q = (selector*)(intptr_t)h;
    found_event e[256];
    int room = found->len < 256 ? (int)found->len : 256;
    // A server that is never idle would otherwise never see that it was asked to stop.
    if (bs_cancelled()) return IO_FAIL(IO_CANCELLED, ECANCELED);
    for (;;) {
        int got = take(q, e, room);
        if (got < 0 && !INTERRUPTED(errno)) return last();
        if (got > 0) {
            int64_t n = 0;
            for (int i = 0; i < got; i++) if (key_of(&e[i]) == WAKE_KEY) woken(q); else found->p[n++] = key_of(&e[i]) * 4 + can(&e[i]);
            return n;
        }
        int64_t w = bsio_wait(q->queue, WAIT_READ, deadline);
        if (w) return w >> 32 == IO_FAIL(IO_TIMEOUT, ETIMEDOUT) >> 32 ? 0 : w;
    }
}
#endif
#endif
