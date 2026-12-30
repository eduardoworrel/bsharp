// Screen readers of macOS, such as VoiceOver: NSAccessibility. Each part of the window has an object that lives as long as the part,
// keeps only its number, and answers from what the program told last. Cocoa counts text in UTF-16, the program in bytes.

@interface BSharpPart : NSAccessibilityElement { @public uint64_t part_id; }
@end
static NSMutableDictionary* s_voices; // of the parts somebody asked for
static bool s_voice_asked;            // somebody looked at the window

static NSUInteger units_before(const part* p, int32_t at) { NSUInteger n = 0; for (int32_t i = 0; i < at && i < p->len; i++) { uint8_t c = (uint8_t)p->text[i]; n += (c & 0xc0) == 0x80 ? 0 : c >= 0xf0 ? 2 : 1; } return n; }
static int32_t byte_at_unit(const part* p, NSUInteger units) {
    int32_t i = 0;
    while (i < p->len && units > 0) { NSUInteger k = (uint8_t)p->text[i] >= 0xf0 ? 2 : 1; if (k > units) break; units -= k; i++; while (i < p->len && ((uint8_t)p->text[i] & 0xc0) == 0x80) i++; }
    return i;
}
static NSString* piece(const part* p, int32_t from, int32_t to) { NSString* s = [[[NSString alloc] initWithBytes:p->text + from length:(NSUInteger)(to - from) encoding:NSUTF8StringEncoding] autorelease]; return s ? s : @""; }
static NSRange range_of(const part* p, int32_t from, int32_t to) { NSUInteger a = units_before(p, from); return NSMakeRange(a, units_before(p, to) - a); }
static void bytes_of_range(const part* p, NSRange r, int32_t* from, int32_t* to) { *from = byte_at_unit(p, r.location); *to = byte_at_unit(p, r.location + r.length); }

static BSharpPart* voice_of(const part* p) {
    if (!p || p->role == R_WINDOW) return nil;
    NSNumber* key = [NSNumber numberWithUnsignedLongLong:p->id]; BSharpPart* e = [s_voices objectForKey:key];
    if (e) return e;
    if (!s_voices) s_voices = [[NSMutableDictionary alloc] init];
    e = [[[BSharpPart alloc] init] autorelease]; e->part_id = p->id; [s_voices setObject:e forKey:key];
    return e;
}
static NSArray* voices_in(const part* p) { NSMutableArray* a = [NSMutableArray array]; for (int32_t i = p ? (int32_t)(p - s_parts.p) + 1 : s_parts.n; i < s_parts.n; i++) if (s_parts.p + s_parts.p[i].parent == p) [a addObject:voice_of(s_parts.p + i)]; return a; }
static NSRect screen_place(area a) { return [[s_view window] convertRectToScreen:[s_view convertRect:NSMakeRect(a.x / s_scale, a.y / s_scale, a.w / s_scale, a.h / s_scale) toView:nil]]; }
static NSPoint window_point(NSPoint at) { NSPoint p = [s_view convertPoint:[[s_view window] convertRectFromScreen:NSMakeRect(at.x, at.y, 0, 0)].origin fromView:nil]; return NSMakePoint(p.x * s_scale, p.y * s_scale); }
static bool pressable(const part* p) { return !(p->state & P_DISABLED) && (p->role == R_BUTTON || p->role == R_LINK || p->role == R_ITEM || has_check(p)); }
// The loop of the window waits for an event of the system, and a question of a reader is none.
static void wake(void) { [NSApp postEvent:[NSEvent otherEventWithType:NSEventTypeApplicationDefined location:NSZeroPoint modifierFlags:0 timestamp:0 windowNumber:0 context:nil subtype:0 data1:0 data2:0] atStart:NO]; }
static void voice_ask(const part* p, int32_t what, int32_t from, int32_t to, const char* text) { ask(p, what, from, to, text, text ? strlen(text) : 0); wake(); }
static void voice_set(const part* p, double v) { ask_set(p, v < p->min ? p->min : v > p->max ? p->max : v); wake(); }
static NSArray* voice_window(void) {
    // What there is gets told with the next picture.
    if (!s_voice_asked) { s_voice_asked = true; push((event){ .kind = EV_THEME }); wake(); }
    return voices_in(s_parts.n ? s_parts.p : 0);
}

#define PART(otherwise) const part* p = part_of(part_id); if (!p) return otherwise
@implementation BSharpPart
- (BOOL)isAccessibilityElement { return part_of(part_id) != 0; }
- (NSString*)accessibilityRole {
    PART(NSAccessibilityUnknownRole);
    switch (p->role) {
        case R_LIST: return NSAccessibilityListRole;
        case R_SCROLL: return NSAccessibilityScrollAreaRole;
        case R_TEXT: return NSAccessibilityStaticTextRole;
        case R_HEADING: return @"AXHeading";
        case R_BUTTON: return NSAccessibilityButtonRole;
        case R_FIELD: case R_PASSWORD: return NSAccessibilityTextFieldRole;
        case R_AREA: return NSAccessibilityTextAreaRole;
        case R_CHECKBOX: case R_SWITCH: return NSAccessibilityCheckBoxRole;
        case R_RADIO: return NSAccessibilityRadioButtonRole;
        case R_SLIDER: return NSAccessibilitySliderRole;
        case R_PROGRESS: return NSAccessibilityProgressIndicatorRole;
        case R_ITEM: return NSAccessibilityButtonRole;
        case R_LINK: return NSAccessibilityLinkRole;
        case R_IMAGE: return NSAccessibilityImageRole;
        default: return NSAccessibilityGroupRole;
    }
}
- (NSString*)accessibilitySubrole { PART(nil); return p->role == R_PASSWORD ? NSAccessibilitySecureTextFieldSubrole : p->role == R_SWITCH ? NSAccessibilitySwitchSubrole : p->role == R_DIALOG ? NSAccessibilityDialogSubrole : nil; }
- (NSString*)accessibilityRoleDescription { return NSAccessibilityRoleDescription([self accessibilityRole], [self accessibilitySubrole]); }
- (NSString*)accessibilityIdentifier { return [NSString stringWithFormat:@"%llu", (unsigned long long)part_id]; }
- (NSString*)accessibilityLabel { PART(nil); return p->role == R_TEXT ? nil : string_of(p->name); }
- (id)accessibilityValue {
    PART(nil);
    if (p->role == R_HEADING) return [NSNumber numberWithInt:1]; // its level
    if (has_check(p)) return [NSNumber numberWithInt:(p->state & P_CHECKED) != 0];
    if (has_value(p)) return [NSNumber numberWithDouble:p->value];
    return p->role == R_TEXT || is_field(p) ? piece(p, 0, p->len) : nil;
}
- (void)setAccessibilityValue:(id)v {
    PART(); if (p->state & P_DISABLED) return;
    if (is_field(p)) voice_ask(p, ASK_WRITE, 0, 0, [[v description] UTF8String]);
    else if (p->role == R_SLIDER && [v respondsToSelector:@selector(doubleValue)]) voice_set(p, [v doubleValue]);
}
- (id)accessibilityMinValue { PART(nil); return has_value(p) ? [NSNumber numberWithDouble:p->min] : nil; }
- (id)accessibilityMaxValue { PART(nil); return has_value(p) ? [NSNumber numberWithDouble:p->max] : nil; }
- (NSString*)accessibilityPlaceholderValue { return nil; }
- (BOOL)isAccessibilityEnabled { PART(NO); return !(p->state & P_DISABLED); }
- (BOOL)isAccessibilitySelected { PART(NO); return p->role == R_ITEM && (p->state & P_CHECKED); }
- (BOOL)isAccessibilityModal { PART(NO); return p->role == R_DIALOG; }
- (BOOL)isAccessibilityHidden { PART(YES); return !(p->state & P_VISIBLE); }
- (BOOL)isAccessibilityFocused { PART(NO); return (p->state & P_FOCUSED) && [[s_view window] isKeyWindow]; }
- (void)setAccessibilityFocused:(BOOL)on { PART(); if (on && (p->state & P_FOCUSABLE)) voice_ask(p, ASK_FOCUS, 0, 0, 0); }
- (id)accessibilityParent { PART(nil); const part* up = parent_of(p); return !up || up->role == R_WINDOW ? (id)s_view : (id)voice_of(up); }
- (NSArray*)accessibilityChildren { return voices_in(part_of(part_id)); }
- (id)accessibilityWindow { return [s_view window]; }
- (id)accessibilityTopLevelUIElement { return [s_view window]; }
- (NSRect)accessibilityFrame { PART(NSZeroRect); return screen_place(p->at); }
- (id)accessibilityHitTest:(NSPoint)at { NSPoint o = window_point(at); id e = voice_of(part_at((int32_t)o.x, (int32_t)o.y)); return e ? e : self; }
- (BOOL)accessibilityPerformPress { PART(NO); if (!pressable(p)) return NO; voice_ask(p, ASK_PRESS, 0, 0, 0); return YES; }
- (BOOL)step:(double)way { PART(NO); if (p->role != R_SLIDER || (p->state & P_DISABLED)) return NO; voice_set(p, p->value + way * (p->step > 0 ? p->step : (p->max - p->min) / 20)); return YES; }
- (BOOL)accessibilityPerformIncrement { return [self step:1]; }
- (BOOL)accessibilityPerformDecrement { return [self step:-1]; }

- (NSInteger)accessibilityNumberOfCharacters { PART(0); return (NSInteger)units_before(p, p->len); }
- (NSRange)accessibilityVisibleCharacterRange { PART(NSMakeRange(0, 0)); return range_of(p, 0, p->len); }
- (NSRange)accessibilitySelectedTextRange { PART(NSMakeRange(0, 0)); return p->anchor < p->caret ? range_of(p, p->anchor, p->caret) : range_of(p, p->caret, p->anchor); }
- (void)setAccessibilitySelectedTextRange:(NSRange)r { PART(); int32_t a, b; if (!is_field(p)) return; bytes_of_range(p, r, &a, &b); voice_ask(p, ASK_SELECT, a, b, 0); }
- (NSString*)accessibilitySelectedText { PART(nil); return p->anchor < p->caret ? piece(p, p->anchor, p->caret) : piece(p, p->caret, p->anchor); }
// Written in place of what is selected.
- (void)setAccessibilitySelectedText:(NSString*)s {
    PART(); if (!is_field(p) || (p->state & P_DISABLED)) return;
    int32_t a = p->anchor < p->caret ? p->anchor : p->caret, b = p->anchor < p->caret ? p->caret : p->anchor;
    voice_ask(p, ASK_WRITE, 0, 0, [[NSString stringWithFormat:@"%@%@%@", piece(p, 0, a), s, piece(p, b, p->len)] UTF8String]);
}
- (NSString*)accessibilityStringForRange:(NSRange)r { PART(nil); int32_t a, b; bytes_of_range(p, r, &a, &b); return piece(p, a, b); }
- (NSAttributedString*)accessibilityAttributedStringForRange:(NSRange)r { NSString* s = [self accessibilityStringForRange:r]; return s ? [[[NSAttributedString alloc] initWithString:s] autorelease] : nil; }
- (NSInteger)accessibilityLineForIndex:(NSInteger)i { PART(0); return p->line_count ? line_at(p, byte_at_unit(p, i < 0 ? 0 : (NSUInteger)i)) - p->lines : 0; }
- (NSInteger)accessibilityInsertionPointLineNumber { PART(0); return p->line_count ? line_at(p, p->caret) - p->lines : 0; }
- (NSRange)accessibilityRangeForLine:(NSInteger)n { PART(NSMakeRange(0, 0)); int32_t a, b; if (n < 0 || n >= p->line_count) return NSMakeRange(NSNotFound, 0); unit_at(p, p->lines[n].start, U_LINE, &a, &b); return range_of(p, a, b); }
- (NSRange)accessibilityRangeForIndex:(NSInteger)i { PART(NSMakeRange(0, 0)); int32_t a, b; unit_at(p, byte_at_unit(p, i < 0 ? 0 : (NSUInteger)i), U_CHAR, &a, &b); return range_of(p, a, b); }
- (NSRange)accessibilityStyleRangeForIndex:(NSInteger)i { (void)i; return [self accessibilityVisibleCharacterRange]; }
- (NSRange)accessibilityRangeForPosition:(NSPoint)at { PART(NSMakeRange(0, 0)); int32_t a, b; NSPoint o = window_point(at); unit_at(p, text_at(p, (int32_t)o.x, (int32_t)o.y), U_CHAR, &a, &b); return range_of(p, a, b); }
- (NSRect)accessibilityFrameForRange:(NSRange)r {
    PART(NSZeroRect); int32_t a, b; bytes_of_range(p, r, &a, &b); area all = text_place(p, a, b);
    for (int32_t i = 1; i < p->line_count; i++) if (p->lines[i].start > a && p->lines[i].start < b) {
        area l = text_place(p, p->lines[i].start, b); int32_t right = all.x + all.w > l.x + l.w ? all.x + all.w : l.x + l.w, low = l.y + l.h;
        if (l.x < all.x) all.x = l.x;
        all.w = right - all.x; all.h = low - all.y;
    }
    return screen_place(all);
}
// What each kind of part answers; the rest does not exist for the reader.
- (BOOL)isAccessibilitySelectorAllowed:(SEL)s {
    PART(NO); NSString* n = NSStringFromSelector(s);
    if (s == @selector(accessibilityPerformPress)) return pressable(p);
    if (s == @selector(accessibilityPerformIncrement) || s == @selector(accessibilityPerformDecrement)) return p->role == R_SLIDER && !(p->state & P_DISABLED);
    if (s == @selector(setAccessibilityValue:)) return (is_field(p) || p->role == R_SLIDER) && !(p->state & P_DISABLED);
    if (s == @selector(setAccessibilityFocused:)) return (p->state & P_FOCUSABLE) != 0;
    if (s == @selector(setAccessibilitySelectedTextRange:) || s == @selector(setAccessibilitySelectedText:) || s == @selector(accessibilitySelectedText) || s == @selector(accessibilitySelectedTextRange) || s == @selector(accessibilityInsertionPointLineNumber)) return is_field(p);
    if (s == @selector(accessibilityMinValue) || s == @selector(accessibilityMaxValue)) return has_value(p);
    if ([n hasPrefix:@"accessibilityNumberOf"] || [n hasPrefix:@"accessibilityVisibleCharacter"] || [n hasPrefix:@"accessibilityLineFor"] || [n hasPrefix:@"accessibilityRangeFor"] || [n hasPrefix:@"accessibilityStringFor"] || [n hasPrefix:@"accessibilityAttributedStringFor"] || [n hasPrefix:@"accessibilityFrameFor"] || [n hasPrefix:@"accessibilityStyleRangeFor"]) return has_text(p);
    if ([n hasPrefix:@"accessibilityPerform"]) return NO;
    return [super isAccessibilitySelectorAllowed:s];
}
@end
#undef PART

static bool sys_is_read(void) { return s_voice_asked; }
static void voice_tell(id e, NSString* what) { if (e) NSAccessibilityPostNotification(e, what); }
static void sys_news(int what, const part* p, const part* o, int32_t from, int32_t gone, int32_t come) {
    (void)from; (void)gone; (void)come;
    @autoreleasepool {
        BSharpPart* e; NSNumber* key;
        switch (what) {
            case N_ADDED: if (p->parent < 0) voice_tell(s_window, NSAccessibilityLayoutChangedNotification); else voice_tell(voice_of(p), NSAccessibilityCreatedNotification); break;
            case N_REMOVED: key = [NSNumber numberWithUnsignedLongLong:o->id]; voice_tell([s_voices objectForKey:key], NSAccessibilityUIElementDestroyedNotification); break;
            case N_NAME: if (p->role != R_WINDOW) voice_tell(voice_of(p), NSAccessibilityTitleChangedNotification); break;
            case N_TEXT: case N_VALUE: voice_tell(voice_of(p), NSAccessibilityValueChangedNotification); break;
            case N_CARET: voice_tell(voice_of(p), NSAccessibilitySelectedTextChangedNotification); break;
            case N_CHECKED:
                e = voice_of(p); voice_tell(e, NSAccessibilityValueChangedNotification);
                if (p->role == R_ITEM) voice_tell([e accessibilityParent], NSAccessibilitySelectedChildrenChangedNotification);
                break;
            case N_DISABLED: case N_VISIBLE: voice_tell(s_window, NSAccessibilityLayoutChangedNotification); break;
            case N_FOCUS: voice_tell(voice_of(p), NSAccessibilityFocusedUIElementChangedNotification); break;
        }
    }
}
/// Lets go of the objects of parts that are gone, those inside of a removed one too.
static void voice_forget(void) { for (NSNumber* key in [s_voices allKeys]) if (!part_of([key unsignedLongLongValue])) [s_voices removeObjectForKey:key]; }
