// Screen readers of Windows, such as Narrator and NVDA: UI Automation. Each part of the window is an object made when somebody asks
// for it; it keeps only the number of its part, and answers from what the program told last.
#define COBJMACROS
#include <initguid.h>
#include <oleauto.h>
#include <uiautomationcore.h>
#include <uiautomationcoreapi.h>

static LRESULT(WINAPI* uia_return)(HWND, WPARAM, LPARAM, IRawElementProviderSimple*); static HRESULT(WINAPI* uia_host)(HWND, IRawElementProviderSimple**);
static BOOL(WINAPI* uia_listening)(void); static HRESULT(WINAPI* uia_event)(IRawElementProviderSimple*, EVENTID); static HRESULT(WINAPI* uia_none)(IUnknown**);
static HRESULT(WINAPI* uia_property)(IRawElementProviderSimple*, PROPERTYID, VARIANT, VARIANT); static HRESULT(WINAPI* uia_structure)(IRawElementProviderSimple*, enum StructureChangeType, int*, int);
static bool s_uia_asked; // somebody looked at the window
#define GONE ((HRESULT)0x80040201) // UIA_E_ELEMENTNOTAVAILABLE

enum { F_SIMPLE, F_FRAGMENT, F_ROOT, F_INVOKE, F_TOGGLE, F_ITEM, F_VALUE, F_RANGE, F_TEXT, F_COUNT };
typedef struct { const void* face[F_COUNT]; LONG refs; uint64_t id; } uia_part;
typedef struct { const ITextRangeProviderVtbl* face; LONG refs; uint64_t id; int32_t end[2]; } uia_range;
static uia_part* uia_new(const part* p);
static uia_range* uia_new_range(const part* p, int32_t from, int32_t to);

static BSTR uia_text(const char* t, int n) { int k = n ? MultiByteToWideChar(CP_UTF8, 0, t, n, 0, 0) : 0; BSTR b = SysAllocStringLen(0, (UINT)k); if (k) MultiByteToWideChar(CP_UTF8, 0, t, n, b, k); return b; }
static SAFEARRAY* uia_array(VARTYPE type, const void* items, int n) {
    SAFEARRAY* a = SafeArrayCreateVector(type, 0, (ULONG)n); void* p;
    if (a && n && SUCCEEDED(SafeArrayAccessData(a, &p))) { memcpy(p, items, (size_t)n * SafeArrayGetElemsize(a)); SafeArrayUnaccessData(a); }
    return a;
}

// ---- what each kind of part can do ----

static bool uia_can(const part* p, int face) {
    switch (face) {
        case F_SIMPLE: case F_FRAGMENT: return true;
        case F_ROOT: return p->role == R_WINDOW;
        case F_INVOKE: return p->role == R_BUTTON || p->role == R_LINK;
        case F_TOGGLE: return p->role == R_CHECKBOX || p->role == R_SWITCH;
        case F_ITEM: return p->role == R_RADIO || p->role == R_ITEM;
        case F_VALUE: return is_field(p);
        case F_RANGE: return has_value(p);
        default: return has_text(p);
    }
}
static HRESULT uia_query(uia_part* u, REFIID id, void** out) {
    static const IID* ids[] = { &IID_IRawElementProviderSimple, &IID_IRawElementProviderFragment, &IID_IRawElementProviderFragmentRoot, &IID_IInvokeProvider, &IID_IToggleProvider, &IID_ISelectionItemProvider, &IID_IValueProvider, &IID_IRangeValueProvider, &IID_ITextProvider };
    const part* p = part_of(u->id); int k = IsEqualIID(id, &IID_IUnknown) ? 0 : -1;
    for (int i = 0; i < F_COUNT && k < 0; i++) if (IsEqualIID(id, ids[i]) && (p ? uia_can(p, i) : i < 2 || (i == F_ROOT && u->id == 1))) k = i;
    if (k < 0) { *out = 0; return E_NOINTERFACE; }
    InterlockedIncrement(&u->refs); *out = &u->face[k]; return S_OK;
}
#define FACE(T, name, at) \
    static inline uia_part* name##_self(T* t) { return (uia_part*)(void*)((char*)t - (at) * sizeof(void*)); } \
    static HRESULT STDMETHODCALLTYPE name##_query(T* t, REFIID id, void** out) { return uia_query(name##_self(t), id, out); } \
    static ULONG STDMETHODCALLTYPE name##_add(T* t) { return (ULONG)InterlockedIncrement(&name##_self(t)->refs); } \
    static ULONG STDMETHODCALLTYPE name##_release(T* t) { uia_part* u = name##_self(t); LONG n = InterlockedDecrement(&u->refs); if (!n) free(u); return (ULONG)n; }
#define COMMON(name) name##_query, name##_add, name##_release
FACE(IRawElementProviderSimple, simple, F_SIMPLE) FACE(IRawElementProviderFragment, fragment, F_FRAGMENT) FACE(IRawElementProviderFragmentRoot, rootf, F_ROOT) FACE(IInvokeProvider, invoke, F_INVOKE)
FACE(IToggleProvider, toggle, F_TOGGLE) FACE(ISelectionItemProvider, item, F_ITEM) FACE(IValueProvider, value, F_VALUE) FACE(IRangeValueProvider, range, F_RANGE) FACE(ITextProvider, text, F_TEXT)
// The part behind an object, or an answer that it is gone.
#define PART(name) const part* p = part_of(name##_self(t)->id); if (!p) return GONE
#define METHOD(name) static HRESULT STDMETHODCALLTYPE name

METHOD(simple_options)(IRawElementProviderSimple* t, enum ProviderOptions* out) { (void)t; *out = ProviderOptions_ServerSideProvider | ProviderOptions_UseComThreading; return S_OK; }
METHOD(simple_pattern)(IRawElementProviderSimple* t, PATTERNID id, IUnknown** out) {
    static const int ids[] = { 10000, 10015, 10010, 10002, 10003, 10014 };
    *out = 0; PART(simple);
    for (int i = 0; i < 6; i++) if (ids[i] == id && uia_can(p, F_INVOKE + i)) { uia_part* u = simple_self(t); InterlockedIncrement(&u->refs); *out = (IUnknown*)&u->face[F_INVOKE + i]; }
    return S_OK;
}
static int uia_kind(const part* p) {
    static const int kinds[] = { 50032, 50032, 50026, 50008, 50033, 50020, 50020, 50000, 50004, 50004, 50004, 50002, 50000, 50013, 50015, 50012, 50007, 50005, 50006 };
    return kinds[p->role];
}
METHOD(simple_property)(IRawElementProviderSimple* t, PROPERTYID id, VARIANT* out) {
    VariantInit(out); PART(simple);
    int yes = -1, number = -1;
    switch (id) {
        case 30003: number = uia_kind(p); break;
        case 30005: V_VT(out) = VT_BSTR; V_BSTR(out) = uia_text(p->name, (int)strlen(p->name)); break;
        case 30008: yes = (p->state & P_FOCUSED) != 0 && GetFocus() == s_hwnd; break;
        case 30009: yes = (p->state & P_FOCUSABLE) != 0; break;
        case 30010: yes = !(p->state & P_DISABLED); break;
        case 30016: case 30017: yes = 1; break;
        case 30019: yes = p->role == R_PASSWORD; break;
        case 30022: yes = !(p->state & P_VISIBLE); break;
        case 30011: V_VT(out) = VT_BSTR; { char n[24]; V_BSTR(out) = uia_text(n, snprintf(n, sizeof n, "%llu", (unsigned long long)p->id)); } break;
        case 30024: V_VT(out) = VT_BSTR; V_BSTR(out) = SysAllocString(L"B#"); break;
        case 30173: if (p->role == R_HEADING) number = 80051; break;
        case 30174: if (p->role == R_DIALOG) yes = 1; break;
        case 30013: break;
        default: break;
    }
    if (yes >= 0) { V_VT(out) = VT_BOOL; V_BOOL(out) = yes ? VARIANT_TRUE : VARIANT_FALSE; }
    if (number >= 0) { V_VT(out) = VT_I4; V_I4(out) = number; }
    return S_OK;
}
METHOD(simple_host)(IRawElementProviderSimple* t, IRawElementProviderSimple** out) { *out = 0; PART(simple); return p->role == R_WINDOW ? uia_host(s_hwnd, out) : S_OK; }
static const IRawElementProviderSimpleVtbl uia_simple = { COMMON(simple), simple_options, simple_pattern, simple_property, simple_host };

static HRESULT uia_give(const part* p, int face, void** out) { *out = p ? &uia_new(p)->face[face] : 0; return S_OK; }
METHOD(fragment_navigate)(IRawElementProviderFragment* t, enum NavigateDirection way, IRawElementProviderFragment** out) {
    *out = 0; PART(fragment); const part *up = parent_of(p), *to = 0; int32_t at = up ? index_in(&s_parts, p) : 0;
    switch (way) {
        case NavigateDirection_Parent: to = up; break;
        case NavigateDirection_NextSibling: to = up ? kid_at(up, at + 1) : 0; break;
        case NavigateDirection_PreviousSibling: to = up && at ? kid_at(up, at - 1) : 0; break;
        case NavigateDirection_FirstChild: to = kid_at(p, 0); break;
        case NavigateDirection_LastChild: at = kid_count(p); to = at ? kid_at(p, at - 1) : 0; break;
    }
    return uia_give(to, F_FRAGMENT, (void**)out);
}
METHOD(fragment_id)(IRawElementProviderFragment* t, SAFEARRAY** out) {
    uint64_t id = fragment_self(t)->id; int32_t n[3] = { 3 /* UiaAppendRuntimeId */, (int32_t)(uint32_t)id, (int32_t)(id >> 32) };
    *out = id == 1 ? 0 : uia_array(VT_I4, n, 3); return S_OK;
}
static struct UiaRect uia_place(area a) { POINT o = { a.x, a.y }; ClientToScreen(s_hwnd, &o); return (struct UiaRect){ o.x, o.y, a.w, a.h }; }
METHOD(fragment_place)(IRawElementProviderFragment* t, struct UiaRect* out) { *out = (struct UiaRect){ 0 }; PART(fragment); *out = uia_place(p->at); return S_OK; }
METHOD(fragment_roots)(IRawElementProviderFragment* t, SAFEARRAY** out) { (void)t; *out = 0; return S_OK; }
METHOD(fragment_focus)(IRawElementProviderFragment* t) { PART(fragment); if (p->state & P_FOCUSABLE) ask(p, ASK_FOCUS, 0, 0, 0, 0); return S_OK; }
METHOD(fragment_root)(IRawElementProviderFragment* t, IRawElementProviderFragmentRoot** out) { (void)t; return uia_give(s_parts.n ? s_parts.p : 0, F_ROOT, (void**)out); }
static const IRawElementProviderFragmentVtbl uia_fragment = { COMMON(fragment), fragment_navigate, fragment_id, fragment_place, fragment_roots, fragment_focus, fragment_root };

METHOD(rootf_at)(IRawElementProviderFragmentRoot* t, double x, double y, IRawElementProviderFragment** out) { (void)t; POINT o = { (LONG)x, (LONG)y }; ScreenToClient(s_hwnd, &o); return uia_give(part_at(o.x, o.y), F_FRAGMENT, (void**)out); }
METHOD(rootf_focus)(IRawElementProviderFragmentRoot* t, IRawElementProviderFragment** out) { (void)t; return uia_give(focused_part(), F_FRAGMENT, (void**)out); }
static const IRawElementProviderFragmentRootVtbl uia_root = { COMMON(rootf), rootf_at, rootf_focus };

// ---- patterns ----

#define NOT_ENABLED ((HRESULT)0x80040200)
static HRESULT uia_press(const part* p) { if (p->state & P_DISABLED) return NOT_ENABLED; ask(p, ASK_PRESS, 0, 0, 0, 0); return S_OK; }
METHOD(invoke_do)(IInvokeProvider* t) { PART(invoke); return uia_press(p); }
static const IInvokeProviderVtbl uia_invoke = { COMMON(invoke), invoke_do };
METHOD(toggle_do)(IToggleProvider* t) { PART(toggle); return uia_press(p); }
METHOD(toggle_state)(IToggleProvider* t, enum ToggleState* out) { PART(toggle); *out = p->state & P_CHECKED ? ToggleState_On : ToggleState_Off; return S_OK; }
static const IToggleProviderVtbl uia_toggle = { COMMON(toggle), toggle_do, toggle_state };
METHOD(item_select)(ISelectionItemProvider* t) { PART(item); return uia_press(p); }
METHOD(item_remove)(ISelectionItemProvider* t) { (void)t; return (HRESULT)0x80131509; /* UIA_E_INVALIDOPERATION */ }
METHOD(item_state)(ISelectionItemProvider* t, BOOL* out) { PART(item); *out = (p->state & P_CHECKED) != 0; return S_OK; }
METHOD(item_holder)(ISelectionItemProvider* t, IRawElementProviderSimple** out) { (void)t; *out = 0; return S_OK; }
static const ISelectionItemProviderVtbl uia_item = { COMMON(item), item_select, item_select, item_remove, item_state, item_holder };
METHOD(value_set)(IValueProvider* t, LPCWSTR v) {
    PART(value); if (p->state & P_DISABLED) return NOT_ENABLED;
    int n = WideCharToMultiByte(CP_UTF8, 0, v, -1, 0, 0, 0, 0), k = 0; char* u = malloc((size_t)n + 1); WideCharToMultiByte(CP_UTF8, 0, v, -1, u, n, 0, 0);
    for (int i = 0; i < n - 1; i++) if (u[i] != '\r') u[k++] = u[i];
    ask(p, ASK_WRITE, 0, 0, u, (size_t)k); free(u); return S_OK;
}
METHOD(value_get)(IValueProvider* t, BSTR* out) { *out = 0; PART(value); *out = uia_text(p->text, p->len); return S_OK; }
METHOD(value_fixed)(IValueProvider* t, BOOL* out) { PART(value); *out = (p->state & P_DISABLED) != 0; return S_OK; }
static const IValueProviderVtbl uia_value = { COMMON(value), value_set, value_get, value_fixed };
METHOD(range_set)(IRangeValueProvider* t, double v) { PART(range); if (p->state & P_DISABLED || p->role != R_SLIDER) return NOT_ENABLED; if (!(v >= p->min && v <= p->max)) return E_INVALIDARG; ask_set(p, v); return S_OK; }
METHOD(range_get)(IRangeValueProvider* t, double* out) { PART(range); *out = p->value; return S_OK; }
METHOD(range_fixed)(IRangeValueProvider* t, BOOL* out) { PART(range); *out = p->role != R_SLIDER || (p->state & P_DISABLED); return S_OK; }
METHOD(range_max)(IRangeValueProvider* t, double* out) { PART(range); *out = p->max; return S_OK; }
METHOD(range_min)(IRangeValueProvider* t, double* out) { PART(range); *out = p->min; return S_OK; }
METHOD(range_big)(IRangeValueProvider* t, double* out) { PART(range); *out = (p->max - p->min) / 10; return S_OK; }
METHOD(range_small)(IRangeValueProvider* t, double* out) { PART(range); *out = p->step > 0 ? p->step : (p->max - p->min) / 20; return S_OK; }
static const IRangeValueProviderVtbl uia_number = { COMMON(range), range_set, range_get, range_fixed, range_max, range_min, range_big, range_small };

// ---- text ----

static HRESULT uia_one_range(uia_range* r, SAFEARRAY** out) { *out = uia_array(VT_UNKNOWN, 0, 0); if (r) { *out = SafeArrayCreateVector(VT_UNKNOWN, 0, 1); LONG at = 0; SafeArrayPutElement(*out, &at, r); ITextRangeProvider_Release((ITextRangeProvider*)r); } return S_OK; }
METHOD(text_selection)(ITextProvider* t, SAFEARRAY** out) { *out = 0; PART(text); int32_t a = p->anchor < p->caret ? p->anchor : p->caret, b = p->anchor < p->caret ? p->caret : p->anchor; return uia_one_range(is_field(p) ? uia_new_range(p, a, b) : 0, out); }
METHOD(text_seen)(ITextProvider* t, SAFEARRAY** out) { *out = 0; PART(text); return uia_one_range(uia_new_range(p, 0, p->len), out); }
METHOD(text_child)(ITextProvider* t, IRawElementProviderSimple* child, ITextRangeProvider** out) { (void)t; (void)child; *out = 0; return E_INVALIDARG; }
METHOD(text_point)(ITextProvider* t, struct UiaPoint at, ITextRangeProvider** out) { *out = 0; PART(text); POINT o = { (LONG)at.x, (LONG)at.y }; ScreenToClient(s_hwnd, &o); int32_t k = text_at(p, o.x, o.y); *out = (ITextRangeProvider*)uia_new_range(p, k, k); return S_OK; }
METHOD(text_whole)(ITextProvider* t, ITextRangeProvider** out) { *out = 0; PART(text); *out = (ITextRangeProvider*)uia_new_range(p, 0, p->len); return S_OK; }
METHOD(text_choice)(ITextProvider* t, enum SupportedTextSelection* out) { PART(text); *out = is_field(p) ? SupportedTextSelection_Single : SupportedTextSelection_None; return S_OK; }
static const ITextProviderVtbl uia_texts = { COMMON(text), text_selection, text_seen, text_child, text_point, text_whole, text_choice };

#define R ((uia_range*)(void*)t)
// The text may have become shorter since the range was made.
#define RANGE const part* p = part_of(R->id); if (!p) return GONE; for (int i = 0; i < 2; i++) if (R->end[i] > p->len) R->end[i] = p->len
#define OTHER(x) ((uia_range*)(void*)(x))
static int uia_unit(enum TextUnit u) { return u == TextUnit_Character ? U_CHAR : u == TextUnit_Word ? U_WORD : u == TextUnit_Line ? U_LINE : u == TextUnit_Paragraph ? U_PARAGRAPH : U_ALL; }
static int uia_step(const part* p, int32_t* at, int unit, int count) {
    int done = 0; int32_t from, to;
    for (; count > 0 && *at < p->len; count--, done++) { unit_at(p, *at, unit, &from, &to); *at = to; }
    for (; count < 0 && *at > 0; count++, done--) { unit_at(p, *at, unit, &from, &to); if (from == *at) unit_at(p, *at - 1, unit, &from, &to); *at = from; }
    return done;
}
METHOD(words_query)(ITextRangeProvider* t, REFIID id, void** out) { if (IsEqualIID(id, &IID_IUnknown) || IsEqualIID(id, &IID_ITextRangeProvider)) { InterlockedIncrement(&R->refs); *out = t; return S_OK; } *out = 0; return E_NOINTERFACE; }
static ULONG STDMETHODCALLTYPE words_add(ITextRangeProvider* t) { return (ULONG)InterlockedIncrement(&R->refs); }
static ULONG STDMETHODCALLTYPE words_release(ITextRangeProvider* t) { LONG n = InterlockedDecrement(&R->refs); if (!n) free(R); return (ULONG)n; }
METHOD(words_clone)(ITextRangeProvider* t, ITextRangeProvider** out) { *out = 0; RANGE; *out = (ITextRangeProvider*)uia_new_range(p, R->end[0], R->end[1]); return S_OK; }
METHOD(words_same)(ITextRangeProvider* t, ITextRangeProvider* o, BOOL* out) { *out = o && OTHER(o)->id == R->id && OTHER(o)->end[0] == R->end[0] && OTHER(o)->end[1] == R->end[1]; return S_OK; }
METHOD(words_compare)(ITextRangeProvider* t, enum TextPatternRangeEndpoint a, ITextRangeProvider* o, enum TextPatternRangeEndpoint b, int* out) { if (!o || OTHER(o)->id != R->id) return E_INVALIDARG; *out = R->end[a] - OTHER(o)->end[b]; return S_OK; }
METHOD(words_expand)(ITextRangeProvider* t, enum TextUnit unit) { RANGE; int32_t at = R->end[0]; if (at == p->len && at > 0 && unit != TextUnit_Line) { int32_t f, e; unit_at(p, at - 1, U_CHAR, &f, &e); if (unit != TextUnit_Character) at = f; } unit_at(p, at, uia_unit(unit), &R->end[0], &R->end[1]); return S_OK; }
METHOD(words_look)(ITextRangeProvider* t, TEXTATTRIBUTEID id, VARIANT v, BOOL back, ITextRangeProvider** out) { (void)t; (void)id; (void)v; (void)back; *out = 0; return S_OK; }
METHOD(words_find)(ITextRangeProvider* t, BSTR text, BOOL back, BOOL any_case, ITextRangeProvider** out) {
    *out = 0; RANGE; if (!text || !*text) return E_INVALIDARG;
    // In UTF-16, where the system can compare without regard to case; the place found is counted back into bytes.
    BSTR all = uia_text(p->text + R->end[0], R->end[1] - R->end[0]); int n = (int)SysStringLen(all), k = (int)wcslen(text), found = -1;
    for (int i = back ? n - k : 0; i >= 0 && i + k <= n && found < 0; i += back ? -1 : 1) if (CompareStringOrdinal(all + i, k, text, k, any_case) == CSTR_EQUAL) found = i;
    if (found >= 0) {
        int32_t a = R->end[0] + (found ? WideCharToMultiByte(CP_UTF8, 0, all, found, 0, 0, 0, 0) : 0);
        *out = (ITextRangeProvider*)uia_new_range(p, a, a + WideCharToMultiByte(CP_UTF8, 0, all + found, k, 0, 0, 0, 0));
    }
    SysFreeString(all); return S_OK;
}
METHOD(words_attribute)(ITextRangeProvider* t, TEXTATTRIBUTEID id, VARIANT* out) {
    VariantInit(out); RANGE;
    const part_line* l = p->line_count ? p->lines : 0;
    switch (id) {
        case 40015: V_VT(out) = VT_BOOL; V_BOOL(out) = is_field(p) && !(p->state & P_DISABLED) ? VARIANT_FALSE : VARIANT_TRUE; return S_OK; // read only
        case 40007: if (l) { V_VT(out) = VT_I4; V_I4(out) = l->look & 1 ? 700 : 400; return S_OK; } break; // weight
        case 40014: if (l) { V_VT(out) = VT_BOOL; V_BOOL(out) = l->look & 2 ? VARIANT_TRUE : VARIANT_FALSE; return S_OK; } break; // italic
        case 40006: if (l) { V_VT(out) = VT_R8; V_R8(out) = l->size / s_scale * 72 / 96; return S_OK; } break; // size in points
        case 40034: if (p->role == R_HEADING) { V_VT(out) = VT_I4; V_I4(out) = 70001; return S_OK; } break; // heading 1
    }
    V_VT(out) = VT_UNKNOWN; return uia_none ? uia_none(&V_UNKNOWN(out)) : E_NOTIMPL;
}
METHOD(words_places)(ITextRangeProvider* t, SAFEARRAY** out) {
    *out = 0; RANGE; double* d = malloc(((size_t)p->line_count * 4 + 4) * sizeof *d); int n = 0;
    for (int32_t i = 0; i < p->line_count; i++) {
        const part_line* l = p->lines + i; int32_t a = R->end[0] > l->start ? R->end[0] : l->start, b = R->end[1] < l->start + l->len ? R->end[1] : l->start + l->len;
        if (a >= b) continue;
        struct UiaRect r = uia_place(text_place(p, a, b)); d[n++] = r.left; d[n++] = r.top; d[n++] = r.width; d[n++] = r.height;
    }
    *out = uia_array(VT_R8, d, n); free(d); return S_OK;
}
METHOD(words_holder)(ITextRangeProvider* t, IRawElementProviderSimple** out) { *out = 0; RANGE; return uia_give(p, F_SIMPLE, (void**)out); }
METHOD(words_text)(ITextRangeProvider* t, int most, BSTR* out) { *out = 0; RANGE; BSTR b = uia_text(p->text + R->end[0], R->end[1] - R->end[0]); if (most >= 0 && (int)SysStringLen(b) > most) { *out = SysAllocStringLen(b, (UINT)most); SysFreeString(b); } else *out = b; return S_OK; }
METHOD(words_move)(ITextRangeProvider* t, enum TextUnit unit, int count, int* out) {
    RANGE; int u = uia_unit(unit); bool empty = R->end[0] == R->end[1]; int32_t at = R->end[0], from, to;
    if (!empty) { unit_at(p, at, u, &from, &to); at = from; }
    int32_t was = at; *out = uia_step(p, &at, u, count);
    // The last step has to leave something to stand on.
    if (!empty && at == p->len && at > was) { unit_at(p, at - 1, u, &from, &to); at = from; --*out; }
    R->end[0] = R->end[1] = at;
    if (!empty) unit_at(p, at, u, &R->end[0], &R->end[1]);
    return S_OK;
}
static void uia_order(uia_range* r, int kept) { if (r->end[0] > r->end[1]) r->end[!kept] = r->end[kept]; }
METHOD(words_move_end)(ITextRangeProvider* t, enum TextPatternRangeEndpoint e, enum TextUnit unit, int count, int* out) { RANGE; *out = uia_step(p, &R->end[e], uia_unit(unit), count); uia_order(R, e); return S_OK; }
METHOD(words_move_to)(ITextRangeProvider* t, enum TextPatternRangeEndpoint e, ITextRangeProvider* o, enum TextPatternRangeEndpoint b) { if (!o || OTHER(o)->id != R->id) return E_INVALIDARG; R->end[e] = OTHER(o)->end[b]; uia_order(R, e); return S_OK; }
METHOD(words_select)(ITextRangeProvider* t) { RANGE; if (!is_field(p)) return E_FAIL; ask(p, ASK_SELECT, R->end[0], R->end[1], 0, 0); return S_OK; }
METHOD(words_no)(ITextRangeProvider* t) { (void)t; return (HRESULT)0x80131509; }
METHOD(words_show)(ITextRangeProvider* t, BOOL top) { (void)t; (void)top; return S_OK; }
METHOD(words_children)(ITextRangeProvider* t, SAFEARRAY** out) { (void)t; *out = uia_array(VT_UNKNOWN, 0, 0); return S_OK; }
static const ITextRangeProviderVtbl uia_words = { words_query, words_add, words_release, words_clone, words_same, words_compare, words_expand, words_look, words_find, words_attribute, words_places, words_holder, words_text,
    words_move, words_move_end, words_move_to, words_select, words_no, words_no, words_show, words_children };
#undef R
#undef RANGE
#undef OTHER

static uia_part* uia_new(const part* p) {
    uia_part* u = calloc(1, sizeof *u);
    *u = (uia_part){ { &uia_simple, &uia_fragment, &uia_root, &uia_invoke, &uia_toggle, &uia_item, &uia_value, &uia_number, &uia_texts }, 1, p ? p->id : 1 };
    return u;
}
static uia_range* uia_new_range(const part* p, int32_t from, int32_t to) { uia_range* r = calloc(1, sizeof *r); *r = (uia_range){ &uia_words, 1, p->id, { from, to } }; return r; }

// ---- news ----

static void uia_tell(const part* p, EVENTID event) { uia_part* u = uia_new(p); uia_event((IRawElementProviderSimple*)u, event); simple_release((IRawElementProviderSimple*)u); }
static void uia_changed(const part* p, PROPERTYID id, VARIANT now) { uia_part* u = uia_new(p); VARIANT was; VariantInit(&was); uia_property((IRawElementProviderSimple*)u, id, was, now); simple_release((IRawElementProviderSimple*)u); VariantClear(&now); }
static void uia_rebuilt(const part* p) { uia_part* u = uia_new(p); int id[3] = { 3, (int32_t)(uint32_t)p->id, (int32_t)(p->id >> 32) }; uia_structure((IRawElementProviderSimple*)u, StructureChangeType_ChildrenInvalidated, id, 3); simple_release((IRawElementProviderSimple*)u); }
static VARIANT uia_yes(bool yes) { VARIANT v; VariantInit(&v); V_VT(&v) = VT_BOOL; V_BOOL(&v) = yes ? VARIANT_TRUE : VARIANT_FALSE; return v; }
static VARIANT uia_int(int n) { VARIANT v; VariantInit(&v); V_VT(&v) = VT_I4; V_I4(&v) = n; return v; }
static VARIANT uia_string(const char* t, int n) { VARIANT v; VariantInit(&v); V_VT(&v) = VT_BSTR; V_BSTR(&v) = uia_text(t, n); return v; }
static VARIANT uia_double(double d) { VARIANT v; VariantInit(&v); V_VT(&v) = VT_R8; V_R8(&v) = d; return v; }
static void sys_news(int what, const part* p, const part* o, int32_t from, int32_t gone, int32_t come) {
    (void)from; (void)gone; (void)come;
    if (!uia_event || !uia_listening()) return;
    const part* holder;
    switch (what) {
        case N_ADDED: if (p->parent < 0) uia_rebuilt(p); else uia_rebuilt(s_parts.p + p->parent); break;
        case N_REMOVED: holder = part_of(s_was.p[o->parent].id); if (holder) uia_rebuilt(holder); break;
        case N_NAME: uia_changed(p, 30005, uia_string(p->name, (int)strlen(p->name))); break;
        case N_TEXT: uia_tell(p, 20015); if (is_field(p)) uia_changed(p, 30045, uia_string(p->text, p->len)); break;
        case N_CARET: uia_tell(p, 20014); break;
        case N_VALUE: uia_changed(p, 30047, uia_double(p->value)); break;
        case N_CHECKED:
            if (uia_can(p, F_TOGGLE)) uia_changed(p, 30086, uia_int((p->state & P_CHECKED) != 0));
            else { uia_changed(p, 30079, uia_yes(p->state & P_CHECKED)); if (p->state & P_CHECKED) uia_tell(p, 20012); }
            break;
        case N_DISABLED: uia_changed(p, 30010, uia_yes(!(p->state & P_DISABLED))); break;
        case N_VISIBLE: uia_changed(p, 30022, uia_yes(!(p->state & P_VISIBLE))); break;
        case N_FOCUS: if (GetFocus() == s_hwnd) uia_tell(p, 20005); break;
    }
}
static void uia_window_focus(void) { const part* f = focused_part(); if (f && uia_event && uia_listening()) uia_tell(f, 20005); }

static bool sys_is_read(void) { return uia_event && (s_uia_asked || uia_listening()); }
static LRESULT uia_answer(HWND w, WPARAM a, LPARAM b) {
    // What there is gets told with the next picture.
    if (!s_uia_asked) { s_uia_asked = true; push((event){ .kind = EV_THEME }); }
    uia_part* u = uia_new(s_parts.n ? s_parts.p : 0); LRESULT r = uia_return(w, a, b, (IRawElementProviderSimple*)u); simple_release((IRawElementProviderSimple*)u);
    return r;
}
static void uia_open(void) {
    HMODULE m = LoadLibraryW(L"uiautomationcore.dll");
    if (!m) return;
    CoInitializeEx(0, COINIT_APARTMENTTHREADED); // the questions of other programs wait for the thread of the window
#define FIND(to, name) to = (void*)GetProcAddress(m, name)
    FIND(uia_return, "UiaReturnRawElementProvider"); FIND(uia_host, "UiaHostProviderFromHwnd"); FIND(uia_listening, "UiaClientsAreListening"); FIND(uia_none, "UiaGetReservedNotSupportedValue");
    FIND(uia_property, "UiaRaiseAutomationPropertyChangedEvent"); FIND(uia_structure, "UiaRaiseStructureChangedEvent"); FIND(uia_event, "UiaRaiseAutomationEvent");
#undef FIND
    if (!uia_return || !uia_host || !uia_listening || !uia_property || !uia_structure) uia_event = 0;
}
static void uia_close(void) { if (uia_event) { uia_return(s_hwnd, 0, 0, 0); CoUninitialize(); } uia_event = 0; s_uia_asked = false; }
