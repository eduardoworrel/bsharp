// Windows.
#include <windowsx.h>
#include <shellapi.h>
#include <imm.h>

static HWND s_hwnd;
static HCURSOR s_cursor;
static WCHAR s_high; // first half of a character outside the basic plane
static int s_buttons;
static bool s_tracking;

static bool s_typing, s_composing; static area s_caret; static HIMC s_context;

static WCHAR* wide(const char* t, int n) { int k = MultiByteToWideChar(CP_UTF8, 0, t, n, 0, 0); WCHAR* w = calloc((size_t)k + 1, sizeof *w); MultiByteToWideChar(CP_UTF8, 0, t, n, w, k); return w; }
static int32_t mods_now(void) {
    return (GetKeyState(VK_SHIFT) < 0 ? M_SHIFT : 0) | (GetKeyState(VK_CONTROL) < 0 ? M_CTRL : 0) | (GetKeyState(VK_MENU) < 0 ? M_ALT : 0) | (GetKeyState(VK_LWIN) < 0 || GetKeyState(VK_RWIN) < 0 ? M_SUPER : 0);
}

static void paste(void) {
    if (!OpenClipboard(s_hwnd)) return;
    HANDLE h = GetClipboardData(CF_UNICODETEXT); WCHAR* w = h ? GlobalLock(h) : 0;
    if (w) {
        int n = WideCharToMultiByte(CP_UTF8, 0, w, -1, 0, 0, 0, 0) - 1, k = 0; char* t = malloc((size_t)n + 1);
        WideCharToMultiByte(CP_UTF8, 0, w, -1, t, n + 1, 0, 0);
        for (int i = 0; i < n; i++) if (t[i] != '\r') t[k++] = t[i];
        if (k) push_text(EV_PASTE, t, k);
        free(t); GlobalUnlock(h);
    }
    CloseClipboard();
}
static void sys_copy(const char* t, int32_t n) {
    char* lines = malloc((size_t)n * 2 + 1); int k = 0;
    for (int32_t i = 0; i < n; i++) { if (t[i] == '\n') lines[k++] = '\r'; lines[k++] = t[i]; }
    WCHAR* w = wide(lines, k); size_t size = (wcslen(w) + 1) * sizeof *w; HGLOBAL h = GlobalAlloc(GMEM_MOVEABLE, size);
    if (h && OpenClipboard(s_hwnd)) { memcpy(GlobalLock(h), w, size); GlobalUnlock(h); EmptyClipboard(); if (!SetClipboardData(CF_UNICODETEXT, h)) GlobalFree(h); CloseClipboard(); }
    else if (h) GlobalFree(h);
    free(w); free(lines);
}

static void draw(HDC dc, int32_t x, int32_t y, int32_t w, int32_t h) {
    if (!s_shown) return;
    BITMAPINFO b = { .bmiHeader = { .biSize = sizeof(BITMAPINFOHEADER), .biWidth = s_shown_w, .biHeight = -h, .biPlanes = 1, .biBitCount = 32, .biCompression = BI_RGB } };
    // The rows that matter are given as a picture of their own, so no coordinate counts from the bottom.
    SetDIBitsToDevice(dc, x, y, (DWORD)w, (DWORD)h, x, 0, 0, (UINT)h, s_shown + (size_t)y * (size_t)s_shown_w, &b, DIB_RGB_COLORS);
}
static void sys_show(int32_t x, int32_t y, int32_t w, int32_t h) { HDC dc = GetDC(s_hwnd); draw(dc, x, y, w, h); ReleaseDC(s_hwnd, dc); }

static bool on_key(WPARAM k, int32_t mods) {
    int32_t key = -1;
    switch (k) {
        case VK_RETURN: key = K_ENTER; break;
        case VK_TAB: key = K_TAB; break;
        case VK_BACK: key = K_BACKSPACE; break;
        case VK_DELETE: key = K_DELETE; break;
        case VK_INSERT: key = K_INSERT; break;
        case VK_ESCAPE: key = K_ESCAPE; break;
        case VK_UP: key = K_UP; break;
        case VK_DOWN: key = K_DOWN; break;
        case VK_LEFT: key = K_LEFT; break;
        case VK_RIGHT: key = K_RIGHT; break;
        case VK_HOME: key = K_HOME; break;
        case VK_END: key = K_END; break;
        case VK_PRIOR: key = K_PAGE_UP; break;
        case VK_NEXT: key = K_PAGE_DOWN; break;
        default: if (k >= VK_F1 && k <= VK_F12) key = K_F1 + (int32_t)(k - VK_F1); break;
    }
    if (key == K_INSERT && mods == M_SHIFT) { paste(); return true; }
    if (key >= 0) { push((event){ .kind = EV_KEY, .code = key, .mods = mods }); return true; }
    // AltGr arrives as Ctrl+Alt and types characters: those come as WM_CHAR.
    if (!(mods & (M_CTRL | M_ALT)) || (mods & (M_CTRL | M_ALT)) == (M_CTRL | M_ALT)) return false;
    uint32_t c = MapVirtualKeyW((UINT)k, MAPVK_VK_TO_CHAR) & 0x7fffffff;
    if (c < 32) return false;
    if (c >= 'A' && c <= 'Z') c += 32;
    else if (mods & M_SHIFT) {
        // The character printed above: ask the layout, without disturbing a dead key that waits.
        BYTE state[256] = { 0 }; WCHAR out[4]; state[VK_SHIFT] = 0x80;
        if (ToUnicode((UINT)k, 0, state, out, 4, 4) == 1) { c = out[0]; mods &= ~M_SHIFT; }
    }
    if (mods == M_CTRL && c == 'v') { paste(); return true; }
    push((event){ .kind = EV_KEY, .c = (int32_t)c, .mods = mods });
    return true;
}

// ---- input methods: how people write Chinese, Japanese, Korean and others ----

static HIMC(WINAPI* ime_get)(HWND); static BOOL(WINAPI* ime_release)(HWND, HIMC); static HIMC(WINAPI* ime_associate)(HWND, HIMC);
static LONG(WINAPI* ime_string)(HIMC, DWORD, void*, DWORD); static BOOL(WINAPI* ime_notify)(HIMC, DWORD, DWORD, DWORD);
static BOOL(WINAPI* ime_candidates)(HIMC, CANDIDATEFORM*); static BOOL(WINAPI* ime_window)(HIMC, COMPOSITIONFORM*);
static void ime_load(void) {
    HMODULE m = LoadLibraryW(L"imm32.dll");
    if (!m) return;
#define FIND(to, name) to = (void*)GetProcAddress(m, name)
    FIND(ime_get, "ImmGetContext"); FIND(ime_release, "ImmReleaseContext"); FIND(ime_associate, "ImmAssociateContext"); FIND(ime_string, "ImmGetCompositionStringW");
    FIND(ime_notify, "ImmNotifyIME"); FIND(ime_candidates, "ImmSetCandidateWindow"); FIND(ime_window, "ImmSetCompositionWindow");
#undef FIND
}
static void ime_compose(const WCHAR* w, int n, int caret, int from, int to) {
    if (!n && !s_composing) return;
    s_composing = n > 0;
#define BYTES(chars) ((chars) > 0 ? WideCharToMultiByte(CP_UTF8, 0, w, chars, 0, 0, 0, 0) : 0)
    int len = BYTES(n); char* t = malloc((size_t)len + 1);
    if (n) WideCharToMultiByte(CP_UTF8, 0, w, n, t, len, 0, 0);
    push_text(EV_COMPOSE, t, len); free(t);
    event* e = &s_queue[s_last - 1]; e->code = BYTES(caret); e->x = BYTES(from); e->y = BYTES(to);
#undef BYTES
}
static void ime_place(HIMC c) {
    POINT at = { s_caret.x, s_caret.y };
    CANDIDATEFORM f = { 0, CFS_EXCLUDE, at, { s_caret.x, s_caret.y, s_caret.x + s_caret.w, s_caret.y + s_caret.h } }; ime_candidates(c, &f);
    COMPOSITIONFORM p = { CFS_POINT, at, { 0, 0, 0, 0 } }; ime_window(c, &p);
}
static void ime_changed(HWND w, LPARAM what) {
    HIMC c = ime_get(w);
    if (!c) return;
    if (what & GCS_RESULTSTR) {
        int n = (int)(ime_string(c, GCS_RESULTSTR, 0, 0) / 2); WCHAR* t = calloc((size_t)(n > 0 ? n : 0) + 1, 2);
        if (n > 0) ime_string(c, GCS_RESULTSTR, t, (DWORD)n * 2);
        for (int i = 0; i < n; i++) {
            uint32_t k = t[i];
            if (k >= 0xd800 && k < 0xdc00 && i + 1 < n) k = 0x10000 + ((k - 0xd800) << 10) + (t[++i] - 0xdc00u);
            if (k >= 32 && k != 127) push((event){ .kind = EV_KEY, .c = (int32_t)k });
        }
        free(t);
    }
    if (what & GCS_COMPSTR) {
        int n = (int)(ime_string(c, GCS_COMPSTR, 0, 0) / 2), from = 0, to = 0; WCHAR* t = calloc((size_t)(n > 0 ? n : 0) + 1, 2);
        if (n > 0) ime_string(c, GCS_COMPSTR, t, (DWORD)n * 2); else n = 0;
        int caret = (int)(ime_string(c, GCS_CURSORPOS, 0, 0) & 0xffff); BYTE* look = calloc((size_t)n + 1, 1);
        ime_string(c, GCS_COMPATTR, look, (DWORD)n);
        // The part being converted.
        while (from < n && look[from] != ATTR_TARGET_CONVERTED && look[from] != ATTR_TARGET_NOTCONVERTED) from++;
        for (to = from; to < n && (look[to] == ATTR_TARGET_CONVERTED || look[to] == ATTR_TARGET_NOTCONVERTED);) to++;
        ime_compose(t, n, caret > n ? n : caret, from, to);
        free(look); free(t);
    }
    else if (what & GCS_RESULTSTR || !what) ime_compose(L"", 0, 0, 0, 0);
    ime_place(c);
    ime_release(w, c);
}
static void ime_finish(HWND w, DWORD how) {
    HIMC c = s_composing && ime_get ? ime_get(w) : 0;
    if (c) { ime_notify(c, NI_COMPOSITIONSTR, how, 0); ime_release(w, c); }
}
static void sys_caret(const area* a) {
    if (!ime_get || !s_hwnd) return;
    if (!a) ime_finish(s_hwnd, CPS_CANCEL);
    // Without a field the keys are commands: no input method takes them.
    if (!a && s_typing) s_context = ime_associate(s_hwnd, 0);
    if (a && !s_typing && s_context) ime_associate(s_hwnd, s_context);
    s_typing = a != 0;
    if (!a) return;
    s_caret = *a;
    HIMC c = ime_get(s_hwnd);
    if (c) { ime_place(c); ime_release(s_hwnd, c); }
}

static LRESULT CALLBACK on_message(HWND w, UINT m, WPARAM a, LPARAM b) {
    switch (m) {
        case WM_CLOSE: push((event){ .kind = EV_CLOSE }); return 0;
        case WM_ERASEBKGND: return 1;
        case WM_PAINT: { PAINTSTRUCT p; HDC dc = BeginPaint(w, &p); draw(dc, 0, 0, s_shown_w, s_shown_h); EndPaint(w, &p); return 0; }
        case WM_SIZE:
            if (a != SIZE_MINIMIZED && (LOWORD(b) != s_w || HIWORD(b) != s_h)) { s_w = LOWORD(b); s_h = HIWORD(b); push((event){ .kind = EV_RESIZED }); }
            return 0;
        case 0x02E0: { // WM_DPICHANGED: the window moved to a screen with another density
            RECT* r = (RECT*)b; s_scale = LOWORD(a) / 96.0;
            SetWindowPos(w, 0, r->left, r->top, r->right - r->left, r->bottom - r->top, SWP_NOZORDER | SWP_NOACTIVATE);
            push((event){ .kind = EV_RESIZED });
            return 0;
        }
        case WM_SETTINGCHANGE: if (b && !wcscmp((WCHAR*)b, L"ImmersiveColorSet")) push((event){ .kind = EV_THEME }); return 0;
        case WM_KEYDOWN: case WM_SYSKEYDOWN:
            if (m == WM_SYSKEYDOWN && (a == VK_F4 || a == VK_SPACE)) break;
            if (on_key(a, mods_now())) { MSG skip; while (PeekMessageW(&skip, w, m == WM_KEYDOWN ? WM_CHAR : WM_SYSCHAR, m == WM_KEYDOWN ? WM_DEADCHAR : WM_SYSDEADCHAR, PM_REMOVE)) { } }
            return 0;
        case WM_SYSCHAR: return 0;
        // The text being composed is shown in its field, not in a window of the system.
        case WM_IME_SETCONTEXT: b &= ~(LPARAM)ISC_SHOWUICOMPOSITIONWINDOW; break;
        case WM_IME_STARTCOMPOSITION: if (ime_get) return 0; break;
        case WM_IME_COMPOSITION: if (ime_get) { ime_changed(w, b); return 0; } break;
        case WM_IME_ENDCOMPOSITION: if (ime_get) { ime_compose(L"", 0, 0, 0, 0); return 0; } break;
        case WM_KILLFOCUS: ime_finish(w, CPS_COMPLETE); break;
        case WM_CHAR: {
            uint32_t c = (uint32_t)a;
            if (c >= 0xd800 && c < 0xdc00) { s_high = (WCHAR)c; return 0; }
            if (c >= 0xdc00 && c < 0xe000) c = 0x10000 + ((uint32_t)(s_high - 0xd800) << 10) + (c - 0xdc00);
            if (c >= 32 && c != 127) push((event){ .kind = EV_KEY, .c = (int32_t)c });
            return 0;
        }
        case WM_LBUTTONDOWN: case WM_MBUTTONDOWN: case WM_RBUTTONDOWN: case WM_LBUTTONUP: case WM_MBUTTONUP: case WM_RBUTTONUP: {
            bool down = m == WM_LBUTTONDOWN || m == WM_MBUTTONDOWN || m == WM_RBUTTONDOWN;
            int which = m == WM_LBUTTONDOWN || m == WM_LBUTTONUP ? 1 : m == WM_MBUTTONDOWN || m == WM_MBUTTONUP ? 2 : 3;
            if (down) ime_finish(w, CPS_COMPLETE);
            // Dragging goes on outside the window.
            if (down) { if (!s_buttons++) SetCapture(w); } else if (s_buttons && !--s_buttons) ReleaseCapture();
            push((event){ .kind = down ? EV_DOWN : EV_UP, .code = which, .mods = mods_now(), .x = GET_X_LPARAM(b), .y = GET_Y_LPARAM(b) });
            return 0;
        }
        case WM_MOUSEMOVE:
            if (!s_tracking) { TRACKMOUSEEVENT t = { sizeof t, TME_LEAVE, w, 0 }; s_tracking = TrackMouseEvent(&t); }
            push((event){ .kind = EV_MOVE, .mods = mods_now(), .x = GET_X_LPARAM(b), .y = GET_Y_LPARAM(b) });
            return 0;
        case WM_MOUSELEAVE: s_tracking = false; push((event){ .kind = EV_MOVE, .x = -1, .y = -1 }); return 0;
        case WM_MOUSEWHEEL: case WM_MOUSEHWHEEL: {
            static int rest[2]; int h = m == WM_MOUSEHWHEEL;
            rest[h] += GET_WHEEL_DELTA_WPARAM(a) * (h ? 1 : -1);
            int n = rest[h] / WHEEL_DELTA; rest[h] -= n * WHEEL_DELTA;
            POINT p = { GET_X_LPARAM(b), GET_Y_LPARAM(b) }; ScreenToClient(w, &p);
            if (n) push((event){ .kind = EV_WHEEL, .code = (p.x & 0xffff) | (int32_t)((uint32_t)p.y << 16), .mods = mods_now(), .x = h ? n : 0, .y = h ? 0 : n });
            return 0;
        }
        case WM_SETCURSOR: if (LOWORD(b) == HTCLIENT) { SetCursor(s_cursor); return TRUE; } break;
        default: break;
    }
    return DefWindowProcW(w, m, a, b);
}

static void sys_wait(int32_t ms) {
    MSG m;
    if (ms) MsgWaitForMultipleObjects(0, 0, FALSE, ms < 0 ? INFINITE : (DWORD)ms, QS_ALLINPUT);
    while (PeekMessageW(&m, 0, 0, 0, PM_REMOVE)) { if (m.message == WM_QUIT) push((event){ .kind = EV_CLOSE }); TranslateMessage(&m); DispatchMessageW(&m); }
}
static bool sys_dark(void) {
    DWORD light = 1, size = sizeof light;
    RegGetValueW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize", L"AppsUseLightTheme", RRF_RT_REG_DWORD, 0, &light, &size);
    return !light;
}
static void sys_title(const char* t) { WCHAR* w = wide(t, -1); SetWindowTextW(s_hwnd, w); free(w); }
static void sys_browse(const char* t) { WCHAR* w = wide(t, -1); ShellExecuteW(s_hwnd, L"open", w, 0, 0, SW_SHOWNORMAL); free(w); }
static void sys_cursor(int32_t kind) { s_cursor = LoadCursorW(0, kind == CURSOR_TEXT ? (LPCWSTR)IDC_IBEAM : kind == CURSOR_HAND ? (LPCWSTR)IDC_HAND : (LPCWSTR)IDC_ARROW); SetCursor(s_cursor); }

static bool sys_is_read(void) { return false; }
static void sys_news(int what, const part* now, const part* was, int32_t from, int32_t gone, int32_t come) { (void)what; (void)now; (void)was; (void)from; (void)gone; (void)come; }
static bool sys_open(const char* title, int32_t w, int32_t h) {
    // Newer functions are looked up, so that older versions of Windows can still run the program.
    HMODULE user = GetModuleHandleW(L"user32.dll");
    BOOL(WINAPI* aware)(HANDLE) = (BOOL(WINAPI*)(HANDLE))(void*)GetProcAddress(user, "SetProcessDpiAwarenessContext");
    if (!aware || !aware((HANDLE)-4)) SetProcessDPIAware();
    UINT(WINAPI* dpi)(void) = (UINT(WINAPI*)(void))(void*)GetProcAddress(user, "GetDpiForSystem");
    HDC screen = GetDC(0); s_scale = (dpi ? (int)dpi() : GetDeviceCaps(screen, LOGPIXELSX)) / 96.0; ReleaseDC(0, screen);
    HINSTANCE me = GetModuleHandleW(0);
    s_cursor = LoadCursorW(0, (LPCWSTR)IDC_ARROW);
    WNDCLASSEXW c = { .cbSize = sizeof c, .lpfnWndProc = on_message, .hInstance = me, .hIcon = LoadIconW(0, (LPCWSTR)IDI_APPLICATION), .hCursor = s_cursor, .lpszClassName = L"BSharpWindow" };
    RegisterClassExW(&c);
    RECT r = { 0, 0, (LONG)(w * s_scale), (LONG)(h * s_scale) };
    AdjustWindowRectEx(&r, WS_OVERLAPPEDWINDOW, FALSE, 0);
    WCHAR* t = wide(title, -1);
    s_hwnd = CreateWindowExW(0, L"BSharpWindow", t, WS_OVERLAPPEDWINDOW, CW_USEDEFAULT, CW_USEDEFAULT, r.right - r.left, r.bottom - r.top, 0, 0, me, 0);
    free(t);
    if (!s_hwnd) return false;
    ime_load();
    if (ime_get) s_context = ime_associate(s_hwnd, 0);
    BOOL dark = sys_dark(); HMODULE dwm = LoadLibraryW(L"dwmapi.dll");
    HRESULT(WINAPI* set)(HWND, DWORD, const void*, DWORD) = dwm ? (HRESULT(WINAPI*)(HWND, DWORD, const void*, DWORD))(void*)GetProcAddress(dwm, "DwmSetWindowAttribute") : 0;
    if (set) set(s_hwnd, 20, &dark, sizeof dark); // the title bar follows the theme
    GetClientRect(s_hwnd, &r); s_w = r.right; s_h = r.bottom;
    ShowWindow(s_hwnd, SW_SHOWDEFAULT);
    return true;
}
static void sys_close(void) { if (s_hwnd) { if (s_context) ime_associate(s_hwnd, s_context); DestroyWindow(s_hwnd); } s_hwnd = 0; s_context = 0; s_typing = s_composing = false; }
