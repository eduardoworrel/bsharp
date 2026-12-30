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
#endif
