// Reads and works tests/window/form.bs as a screen reader of Windows does. Compiled as a program, it is another program that finds the
// parts through UI Automation. Compiled as a library (-DCORE), it stands in for uiautomationcore.dll in the process of the form, and so
// reaches every pattern, every range of text and every piece of news, also where Wine has no UI Automation for them. eng/run-window.py
// starts both.
#define COBJMACROS
#include <initguid.h>
#include <windows.h>
#include <oleauto.h>
#include <uiautomationcore.h>
#include <uiautomationcoreapi.h>
#include <uiautomationclient.h>
#include <stdarg.h>
#include <stdbool.h>
#include <stdio.h>

static HWND s_window; static int s_bad; static FILE* s_log;
static void say(const char* f, ...) { va_list a; va_start(a, f); vfprintf(s_log, f, a); va_end(a); fputc('\n', s_log); fflush(s_log); }
#define check(ok, what) do { if (!(ok)) { say("FAIL line %d: %s", __LINE__, what); s_bad = 1; } } while (0)
static const char* utf8(const WCHAR* w) { static char u[4][2048]; static int k; k = (k + 1) % 4; u[k][0] = 0; if (w) WideCharToMultiByte(CP_UTF8, 0, w, -1, u[k], sizeof u[k], 0, 0); return u[k]; }
static const char* title(void) { WCHAR w[1024]; GetWindowTextW(s_window, w, 1024); return utf8(w); }
static bool until_window(void) { for (int i = 0; i < 800 && !s_window; i++) { s_window = FindWindowW(L"BSharpWindow", 0); Sleep(25); } return s_window != 0; }

#ifndef CORE

int main(void) {
    IUIAutomation* uia = 0; IUIAutomationElement* root = 0; IUIAutomationElementArray* all = 0; IUIAutomationCondition* any = 0; int n = 0;
    s_log = stdout; CoInitializeEx(0, COINIT_MULTITHREADED);
    if (FAILED(CoCreateInstance(&CLSID_CUIAutomation, 0, CLSCTX_INPROC_SERVER, &IID_IUIAutomation, (void**)&uia))) { say("there is no UI Automation"); return 2; }
    if (!until_window()) { say("there is no window"); return 1; }
    IUIAutomation_CreateTrueCondition(uia, &any);
    for (int turn = 0; turn < 200 && n < 10; turn++) {
        root = 0; all = 0; IUIAutomation_ElementFromHandle(uia, s_window, &root);
        if (root) IUIAutomationElement_FindAll(root, TreeScope_SubTree, any, &all);
        if (all) IUIAutomationElementArray_get_Length(all, &n);
        Sleep(50);
    }
    for (int i = 0; i < n; i++) {
        IUIAutomationElement* e = 0; BSTR name = 0; CONTROLTYPEID kind = 0; RECT r = { 0 };
        IUIAutomationElementArray_GetElement(all, i, &e);
        IUIAutomationElement_get_CurrentName(e, &name); IUIAutomationElement_get_CurrentControlType(e, &kind); IUIAutomationElement_get_CurrentBoundingRectangle(e, &r);
        say("%d '%s' %s", kind, utf8(name), r.right > r.left && r.bottom > r.top ? "seen" : "nowhere");
    }
    return s_bad;
}

#else

// ---- in the place of the system ----

static IRawElementProviderSimple* s_root; static WNDPROC s_proc; static char s_news[1 << 16]; static size_t s_news_len;
static const char* name_of(IRawElementProviderSimple* p) { VARIANT v; VariantInit(&v); if (FAILED(IRawElementProviderSimple_GetPropertyValue(p, 30005, &v)) || V_VT(&v) != VT_BSTR) return "?"; const char* n = utf8(V_BSTR(&v)); VariantClear(&v); return n; }
static void news(const char* f, ...) { va_list a; va_start(a, f); s_news_len += (size_t)vsnprintf(s_news + s_news_len, sizeof s_news - s_news_len, f, a); va_end(a); if (s_news_len > sizeof s_news - 4096) s_news_len = 0; }
__declspec(dllexport) LRESULT WINAPI UiaReturnRawElementProvider(HWND w, WPARAM a, LPARAM b, IRawElementProviderSimple* p) { (void)w; (void)a; (void)b; if (s_root) IRawElementProviderSimple_Release(s_root); s_root = p; if (p) IRawElementProviderSimple_AddRef(p); return 1; }
__declspec(dllexport) HRESULT WINAPI UiaHostProviderFromHwnd(HWND w, IRawElementProviderSimple** out) { (void)w; *out = 0; return S_OK; }
__declspec(dllexport) BOOL WINAPI UiaClientsAreListening(void) { return s_root != 0; }
__declspec(dllexport) HRESULT WINAPI UiaGetReservedNotSupportedValue(IUnknown** out) { *out = (IUnknown*)s_root; IUnknown_AddRef(*out); return S_OK; }
__declspec(dllexport) HRESULT WINAPI UiaRaiseAutomationEvent(IRawElementProviderSimple* p, EVENTID id) { news("[%d %s]", id, name_of(p)); return S_OK; }
__declspec(dllexport) HRESULT WINAPI UiaRaiseStructureChangedEvent(IRawElementProviderSimple* p, enum StructureChangeType what, int* id, int n) { (void)id; (void)n; news("[tree%d %s]", what, name_of(p)); return S_OK; }
__declspec(dllexport) HRESULT WINAPI UiaRaiseAutomationPropertyChangedEvent(IRawElementProviderSimple* p, PROPERTYID id, VARIANT was, VARIANT now) {
    (void)was; char v[2048] = "?";
    if (V_VT(&now) == VT_BSTR) snprintf(v, sizeof v, "%s", utf8(V_BSTR(&now))); else if (V_VT(&now) == VT_I4) snprintf(v, sizeof v, "%d", (int)V_I4(&now));
    else if (V_VT(&now) == VT_BOOL) snprintf(v, sizeof v, "%s", V_BOOL(&now) ? "yes" : "no"); else if (V_VT(&now) == VT_R8) snprintf(v, sizeof v, "%g", V_R8(&now));
    news("[%d %s=%s]", id, name_of(p), v); return S_OK;
}

// ---- the reader: every step runs in the thread of the window, as COM would have it ----

#define ON_UI (WM_APP + 99)
static LRESULT CALLBACK between(HWND w, UINT m, WPARAM a, LPARAM b) { if (m == ON_UI) { ((void (*)(void))(void*)b)(); return 0; } return CallWindowProcW(s_proc, w, m, a, b); }
static void on_ui(void (*f)(void)) { SendMessageW(s_window, ON_UI, 0, (LPARAM)(void*)f); }
static void until(const char* want, int line) { for (int i = 0; i < 800; i++) { if (strstr(title(), want)) return; Sleep(25); } say("FAIL line %d: wanted %s, the window says %s", line, want, title()); s_bad = 1; }
#define until(want) until(want, __LINE__)
static const char* s_want; static bool s_heard;
static void look_for(void) { s_heard = strstr(s_news, s_want) != 0; }
static void hear(const char* want, int line) { s_want = want; for (int i = 0; i < 800; i++) { on_ui(look_for); if (s_heard) return; Sleep(25); } say("FAIL line %d: never heard %s in %s", line, want, s_news); s_bad = 1; }
#define hear(want) hear(want, __LINE__)
static void forget(void) { s_news[s_news_len = 0] = 0; }

static IRawElementProviderFragment* fragment(void* p) { IRawElementProviderFragment* f = 0; if (p) IUnknown_QueryInterface((IUnknown*)p, &IID_IRawElementProviderFragment, (void**)&f); return f; }
static IRawElementProviderSimple* simple(void* p) { IRawElementProviderSimple* f = 0; if (p) IUnknown_QueryInterface((IUnknown*)p, &IID_IRawElementProviderSimple, (void**)&f); return f; }
static IRawElementProviderFragment* go(IRawElementProviderFragment* f, enum NavigateDirection way) { IRawElementProviderFragment* o = 0; if (f) check(IRawElementProviderFragment_Navigate(f, way, &o) == S_OK, "navigate"); return o; }
static VARIANT property(void* p, int id) { VARIANT v; VariantInit(&v); IRawElementProviderSimple* s = simple(p); if (s) IRawElementProviderSimple_GetPropertyValue(s, id, &v); return v; }
static int number(void* p, int id) { VARIANT v = property(p, id); return V_VT(&v) == VT_I4 ? V_I4(&v) : V_VT(&v) == VT_BOOL ? V_BOOL(&v) != 0 : -1; }
// The part of a kind and a name, looked for by walking the tree.
static IRawElementProviderFragment* seek(IRawElementProviderFragment* f, int kind, const char* name) {
    if (!f || (number(f, 30003) == kind && !strcmp(name_of(simple(f)), name))) return f;
    for (IRawElementProviderFragment* k = go(f, NavigateDirection_FirstChild); k; k = go(k, NavigateDirection_NextSibling)) { IRawElementProviderFragment* o = seek(k, kind, name); if (o) return o; }
    return 0;
}
static IRawElementProviderFragment* part(int kind, const char* name) { IRawElementProviderFragment* f = seek(fragment(s_root), kind, name); if (!f) { say("FAIL there is no %d '%s'", kind, name); s_bad = 1; } return f; }
static void* pattern(void* p, int id, const IID* iid) { IUnknown* u = 0; void* o = 0; IRawElementProviderSimple* s = simple(p); if (s) IRawElementProviderSimple_GetPatternProvider(s, id, &u); if (u) IUnknown_QueryInterface(u, iid, &o); return o; }
#define PATTERN(T, id, kind, name) ((T*)pattern(part(kind, name), id, &IID_##T))

static void walk(IRawElementProviderFragment* f, int deep) {
    struct UiaRect r; IRawElementProviderFragment_get_BoundingRectangle(f, &r); VARIANT help = property(f, 30013); (void)help;
    say("%*s%d '%s'%s%s%s%s%s", deep * 2, "", number(f, 30003), name_of(simple(f)), number(f, 30010) == 1 ? "" : " disabled", number(f, 30009) == 1 ? " focusable" : "", number(f, 30008) == 1 ? " focused" : "", number(f, 30019) == 1 ? " password" : "", r.width > 0 && r.height > 0 ? "" : " nowhere");
    IRawElementProviderFragment *k = go(f, NavigateDirection_FirstChild), *last = 0;
    for (; k; last = k, k = go(k, NavigateDirection_NextSibling)) {
        IRawElementProviderFragment* back = go(k, NavigateDirection_PreviousSibling), *up = go(k, NavigateDirection_Parent);
        check(up && number(up, 30003) == number(f, 30003), "the parent of a child"); check(!back == !last, "the one before"); walk(k, deep + 1);
    }
    check(!last == !go(f, NavigateDirection_LastChild), "the last child");
}
static void show_all(void) { walk(fragment(s_root), 0); }

static void where(void) {
    IRawElementProviderFragment* b = part(50000, "More"); IRawElementProviderFragmentRoot* root = 0; IRawElementProviderFragment* hit = 0; struct UiaRect r;
    IRawElementProviderFragment_get_BoundingRectangle(b, &r); IRawElementProviderFragment_get_FragmentRoot(b, &root); check(root, "the root of a part"); if (!root) return;
    IRawElementProviderFragmentRoot_ElementProviderFromPoint(root, r.left + r.width / 2, r.top + r.height / 2, &hit); check(hit && !strcmp(name_of(simple(hit)), "More"), "the part at a point");
    hit = 0; IRawElementProviderFragmentRoot_GetFocus(root, &hit); check(hit && !strcmp(name_of(simple(hit)), "Your name"), "the part with the focus");
    SAFEARRAY *a = 0, *c = 0; IRawElementProviderFragment_GetRuntimeId(b, &a); IRawElementProviderFragment_GetRuntimeId(part(50000, "Ask"), &c); int *x, *y; check(a && c, "the id"); if (!a || !c) return;
    SafeArrayAccessData(a, (void**)&x); SafeArrayAccessData(c, (void**)&y); check(x[0] == 3 && memcmp(x, y, 12), "ids differ");
}
static void agree(void) { IToggleProvider* t = PATTERN(IToggleProvider, 10015, 50002, "I agree"); enum ToggleState s = 9; if (!t) return; IToggleProvider_get_ToggleState(t, &s); check(s == ToggleState_Off, "not agreed"); IToggleProvider_Toggle(t); }
static void agreed(void) { IToggleProvider* t = PATTERN(IToggleProvider, 10015, 50002, "I agree"); enum ToggleState s = 9; if (!t) return; IToggleProvider_get_ToggleState(t, &s); check(s == ToggleState_On, "agreed"); }
static void dark(void) { IToggleProvider* t = PATTERN(IToggleProvider, 10015, 50000, "Dark"); if (t) IToggleProvider_Toggle(t); check(!pattern(part(50000, "Dark"), 10000, &IID_IInvokeProvider), "a switch is not invoked"); }
static void two(void) { ISelectionItemProvider* t = PATTERN(ISelectionItemProvider, 10010, 50013, "Two"); BOOL on = TRUE; if (!t) return; ISelectionItemProvider_get_IsSelected(t, &on); check(!on, "Two was not picked"); ISelectionItemProvider_Select(t); }
static void row(void) { ISelectionItemProvider* t = PATTERN(ISelectionItemProvider, 10010, 50007, "Row 1"); BOOL on = FALSE; if (!t) return; ISelectionItemProvider_get_IsSelected(t, &on); check(on, "Row 1 is picked"); t = PATTERN(ISelectionItemProvider, 10010, 50007, "Row 2"); if (t) ISelectionItemProvider_Select(t); }
static void volume(void) {
    IRangeValueProvider* t = PATTERN(IRangeValueProvider, 10003, 50015, "volume"); double v = 0, lo = 1, hi = 0, step = 0; if (!t) return;
    IRangeValueProvider_get_Value(t, &v); IRangeValueProvider_get_Minimum(t, &lo); IRangeValueProvider_get_Maximum(t, &hi); IRangeValueProvider_get_SmallChange(t, &step); check(v == 30 && lo == 0 && hi == 100 && step == 5, "the numbers of a slider");
    check(IRangeValueProvider_SetValue(t, 101) == E_INVALIDARG, "too loud"); check(IRangeValueProvider_SetValue(t, 60) == S_OK, "set the volume");
    BOOL fixed = FALSE; t = PATTERN(IRangeValueProvider, 10003, 50012, ""); if (t) IRangeValueProvider_get_IsReadOnly(t, &fixed); check(fixed, "progress is only read");
}
static void name(void) { IValueProvider* t = PATTERN(IValueProvider, 10002, 50004, "Your name"); BSTR v = 0; if (!t) return; IValueProvider_get_Value(t, &v); check(!strcmp(utf8(v), "Ana"), "the name"); check(IValueProvider_SetValue(t, L"Zoë 你好") == S_OK, "write the name"); }
static void more(void) { IInvokeProvider* t = PATTERN(IInvokeProvider, 10000, 50000, "More"); if (t) IInvokeProvider_Invoke(t); t = PATTERN(IInvokeProvider, 10000, 50000, "Never"); check(t && FAILED(IInvokeProvider_Invoke(t)), "what is disabled is not pressed"); }
static void more_again(void) { IInvokeProvider* t = PATTERN(IInvokeProvider, 10000, 50000, "More"); if (t) IInvokeProvider_Invoke(t); }
static void focus(void) { IRawElementProviderFragment_SetFocus(part(50000, "Ask")); }
static void open_dialog(void) { IInvokeProvider* t = PATTERN(IInvokeProvider, 10000, 50000, "Ask"); if (t) IInvokeProvider_Invoke(t); }
static IRawElementProviderFragment* s_yes;
static void yes(void) { s_yes = part(50000, "Yes"); IInvokeProvider* t = PATTERN(IInvokeProvider, 10000, 50000, "Yes"); if (t) IInvokeProvider_Invoke(t); }
static void gone(void) { VARIANT v; check(IRawElementProviderSimple_GetPropertyValue(simple(s_yes), 30005, &v) == (HRESULT)0x80040201, "what is gone says so"); }

// ---- text ----

static ITextRangeProvider* s_range;
static const char* words(ITextRangeProvider* r) { BSTR b = 0; ITextRangeProvider_GetText(r, -1, &b); return utf8(b); }
#define is(r, want) do { const char* got = words(r); if (strcmp(got, want)) { say("FAIL line %d: wanted '%s', got '%s'", __LINE__, want, got); s_bad = 1; } } while (0)
static void read_note(void) {
    ITextProvider* t = PATTERN(ITextProvider, 10014, 50004, "note"); ITextRangeProvider *all = 0, *r = 0, *f = 0; int moved = 0, order = 0; if (!t) return;
    ITextProvider_get_DocumentRange(t, &all); is(all, "first line\nsecond line");
    ITextRangeProvider_Clone(all, &r); ITextRangeProvider_ExpandToEnclosingUnit(r, TextUnit_Character); is(r, "f");
    ITextRangeProvider_ExpandToEnclosingUnit(r, TextUnit_Word); is(r, "first ");
    ITextRangeProvider_Move(r, TextUnit_Word, 1, &moved); is(r, "line\n"); check(moved == 1, "one word on");
    ITextRangeProvider_ExpandToEnclosingUnit(r, TextUnit_Line); is(r, "first line\n");
    ITextRangeProvider_Move(r, TextUnit_Line, 1, &moved); is(r, "second line"); check(moved == 1, "one line on");
    ITextRangeProvider_Move(r, TextUnit_Line, 1, &moved); is(r, "second line"); check(moved == 0, "there is no third line");
    ITextRangeProvider_CompareEndpoints(r, TextPatternRangeEndpoint_Start, all, TextPatternRangeEndpoint_Start, &order); check(order > 0, "after the start");
    ITextRangeProvider_Move(r, TextUnit_Paragraph, -5, &moved); is(r, "first line\n"); check(moved == -1, "one paragraph back");
    ITextRangeProvider_MoveEndpointByUnit(r, TextPatternRangeEndpoint_End, TextUnit_Word, 1, &moved); is(r, "first line\nsecond ");
    ITextRangeProvider_MoveEndpointByRange(r, TextPatternRangeEndpoint_Start, all, TextPatternRangeEndpoint_End); is(r, "");
    // Letter by letter, there and back.
    ITextRangeProvider_Clone(all, &r); ITextRangeProvider_ExpandToEnclosingUnit(r, TextUnit_Character); int n = 1; do { ITextRangeProvider_Move(r, TextUnit_Character, 1, &moved); n += moved; } while (moved); check(n == 22, "the letters of the note"); is(r, "e");
    ITextRangeProvider_FindText(all, SysAllocString(L"SECOND"), FALSE, TRUE, &f); check(f, "find without regard to case"); if (f) is(f, "second");
    ITextRangeProvider* none = 0; ITextRangeProvider_FindText(all, SysAllocString(L"SECOND"), FALSE, FALSE, &none); check(!none, "find with regard to case");
    none = 0; ITextRangeProvider_FindText(all, SysAllocString(L"line"), TRUE, FALSE, &none); check(none, "find from the end"); if (none) { ITextRangeProvider_CompareEndpoints(none, TextPatternRangeEndpoint_End, all, TextPatternRangeEndpoint_End, &order); check(order == 0, "the last one is found first"); }
    SAFEARRAY* a = 0; LONG top = -1; ITextRangeProvider_GetBoundingRectangles(all, &a); if (a) SafeArrayGetUBound(a, 1, &top); check(top == 7, "two lines have two places");
    if (top == 7) { double* d; SafeArrayAccessData(a, (void**)&d); check(d[2] > 20 && d[3] > 5 && d[5] > d[1] && d[0] == d[4], "one below the other"); struct UiaPoint at = { d[4] + 1, d[5] + d[7] / 2 }; ITextRangeProvider* p = 0; ITextProvider_RangeFromPoint(t, at, &p); check(p, "a point in the text"); if (p) { ITextRangeProvider_ExpandToEnclosingUnit(p, TextUnit_Word); is(p, "second "); } }
    VARIANT v; ITextRangeProvider_GetAttributeValue(all, 40006, &v); check(V_VT(&v) == VT_R8 && V_R8(&v) > 6 && V_R8(&v) < 30, "the size of the letters"); ITextRangeProvider_GetAttributeValue(all, 40015, &v); check(V_VT(&v) == VT_BOOL && !V_BOOL(&v), "the note can be written");
    IRawElementProviderSimple* holder = 0; ITextRangeProvider_GetEnclosingElement(all, &holder); check(holder && !strcmp(name_of(holder), "note"), "the part of a range");
    t = PATTERN(ITextProvider, 10014, 50020, "It has one of each. Não é grande."); if (t) { ITextProvider_get_DocumentRange(t, &all); ITextRangeProvider_FindText(all, SysAllocString(L"é"), FALSE, FALSE, &f); is(f, "é"); ITextRangeProvider_Move(f, TextUnit_Word, 1, &moved); is(f, "grande."); }
    t = PATTERN(ITextProvider, 10014, 50004, "secret"); if (t) { ITextProvider_get_DocumentRange(t, &all); is(all, ""); }
}
static void select_note(void) { ITextProvider* t = PATTERN(ITextProvider, 10014, 50004, "note"); ITextRangeProvider* all = 0; if (!t) return; ITextProvider_get_DocumentRange(t, &all); ITextRangeProvider_FindText(all, SysAllocString(L"second"), FALSE, FALSE, &s_range); if (s_range) ITextRangeProvider_Select(s_range); }
static void selected(void) {
    ITextProvider* t = PATTERN(ITextProvider, 10014, 50004, "note"); SAFEARRAY* a = 0; LONG at = 0; ITextRangeProvider* r = 0; BOOL same = FALSE; if (!t) return;
    ITextProvider_GetSelection(t, &a); if (a) SafeArrayGetElement(a, &at, &r); check(r, "a selection"); if (!r) return;
    is(r, "second"); ITextRangeProvider_Compare(r, s_range, &same); check(same, "the same range");
}

static DWORD WINAPI reader(void* x) {
    (void)x; s_log = fopen("uia.log", "w");
    if (!until_window()) { say("there is no window"); ExitProcess(1); }
    s_proc = (WNDPROC)SetWindowLongPtrW(s_window, GWLP_WNDPROC, (LONG_PTR)between);
    // The first answer says there is a window; the parts come with the next picture.
    SendMessageW(s_window, WM_GETOBJECT, 0, -25);
    hear("[tree"); on_ui(show_all); on_ui(where); on_ui(read_note);
    on_ui(forget); on_ui(agree); until("agree=true"); hear("[30086 I agree=1]"); on_ui(agreed);
    on_ui(dark); until("dark=false"); hear("[30086 Dark=0]");
    on_ui(two); until("pick=1"); hear("[30079 Two=yes]"); hear("[20012 Two]"); hear("[30079 One=no]");
    on_ui(row); until("row=2");
    on_ui(volume); until("volume=60"); hear("[30047 volume=60]");
    on_ui(name); until("[Zoë 你好]"); hear("[30045 Your name=Zoë 你好]"); hear("[20015 Your name]");
    on_ui(select_note); hear("[20014 note]"); on_ui(selected);
    on_ui(more); until("more=1"); on_ui(more_again); until("more=2"); hear("[tree");
    on_ui(focus); hear("[20005 Ask]");
    on_ui(open_dialog); until("asking=true"); hear("[tree"); on_ui(yes); until("asking=false"); Sleep(300); on_ui(gone);
    say(s_bad ? "bad" : "good"); PostMessageW(s_window, WM_CLOSE, 0, 0); return 0;
}
BOOL WINAPI DllMain(HINSTANCE h, DWORD why, void* x) { (void)h; (void)x; if (why == DLL_PROCESS_ATTACH) CloseHandle(CreateThread(0, 0, reader, 0, 0, 0)); return TRUE; }

#endif
