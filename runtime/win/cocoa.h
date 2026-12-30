// macOS, through Cocoa. win.c is compiled as Objective-C there.
#import <Cocoa/Cocoa.h>

static NSWindow* s_window;
static NSView* s_view;
static NSCursor* s_cursor;

static NSString* string_of(const char* t) { NSString* s = [NSString stringWithUTF8String:t]; return s ? s : @""; }

// The Command key plays the part that Ctrl has elsewhere, so that Key.Ctrl('s') is what people expect on each system.
static int32_t mods_of(NSEventModifierFlags f) {
    return (f & NSEventModifierFlagShift ? M_SHIFT : 0) | (f & NSEventModifierFlagOption ? M_ALT : 0) | (f & NSEventModifierFlagCommand ? M_CTRL : 0) | (f & NSEventModifierFlagControl ? M_SUPER : 0);
}
static void paste(void) {
    NSString* s = [[NSPasteboard generalPasteboard] stringForType:NSPasteboardTypeString];
    if ([s length]) { const char* t = [s UTF8String]; push_text(EV_PASTE, t, (int32_t)strlen(t)); }
}

// Input methods: how people write Chinese, Japanese, Korean and others.
static BOOL marked; static bool s_typing; static area s_caret;
static NSString* s_marked;
static int32_t bytes_of(NSString* s, NSUInteger chars) { return (int32_t)strlen([[s substringToIndex:chars < [s length] ? chars : [s length]] UTF8String]); }
static void compose(NSString* s, NSRange part) {
    bool was = [s_marked length] > 0;
    [s_marked release]; s_marked = [s copy]; marked = [s length] > 0;
    if (!marked && !was) return;
    const char* t = [s UTF8String];
    push_text(EV_COMPOSE, t, (int32_t)strlen(t));
    event* e = &s_queue[s_last - 1]; NSUInteger end = part.location == NSNotFound ? [s length] : NSMaxRange(part);
    // Without a part chosen, the range is only where the cursor stands.
    e->code = bytes_of(s, end); e->x = part.length ? bytes_of(s, part.location) : 0; e->y = part.length ? e->code : 0;
}
#include "voiceover.h"

@interface BSharpView : NSView <NSTextInputClient, NSWindowDelegate>
@end
@implementation BSharpView
- (BOOL)isFlipped { return YES; }
- (BOOL)acceptsFirstResponder { return YES; }
- (BOOL)isOpaque { return YES; }
- (BOOL)acceptsFirstMouse:(NSEvent*)e { (void)e; return YES; }
- (void)drawRect:(NSRect)dirty {
    (void)dirty;
    if (!s_shown) return;
    CGColorSpaceRef colors = CGColorSpaceCreateDeviceRGB();
    CGDataProviderRef data = CGDataProviderCreateWithData(NULL, s_shown, (size_t)s_shown_w * (size_t)s_shown_h * 4, NULL);
    CGImageRef image = CGImageCreate((size_t)s_shown_w, (size_t)s_shown_h, 8, 32, (size_t)s_shown_w * 4, colors, kCGBitmapByteOrder32Little | kCGImageAlphaNoneSkipFirst, data, NULL, false, kCGRenderingIntentDefault);
    CGContextRef c = [[NSGraphicsContext currentContext] CGContext];
    double w = s_shown_w / s_scale, h = s_shown_h / s_scale;
    CGContextSaveGState(c);
    CGContextTranslateCTM(c, 0, h); CGContextScaleCTM(c, 1, -1);
    CGContextSetInterpolationQuality(c, kCGInterpolationNone);
    CGContextDrawImage(c, CGRectMake(0, 0, w, h), image);
    CGContextRestoreGState(c);
    CGImageRelease(image); CGDataProviderRelease(data); CGColorSpaceRelease(colors);
}
- (void)measure {
    NSSize s = [self bounds].size; double scale = [[self window] backingScaleFactor];
    int32_t w = (int32_t)(s.width * scale), h = (int32_t)(s.height * scale);
    if (w == s_w && h == s_h && scale == s_scale) return;
    s_w = w; s_h = h; s_scale = scale;
    push((event){ .kind = EV_RESIZED });
}
- (void)setFrameSize:(NSSize)size { [super setFrameSize:size]; if ([self window]) [self measure]; }
- (void)viewDidChangeBackingProperties { [super viewDidChangeBackingProperties]; if ([self window]) [self measure]; }
- (void)viewDidChangeEffectiveAppearance { push((event){ .kind = EV_THEME }); }
- (BOOL)windowShouldClose:(NSWindow*)w { (void)w; push((event){ .kind = EV_CLOSE }); return NO; }

- (void)keyDown:(NSEvent*)e {
    int32_t mods = mods_of([e modifierFlags]), key = -1;
    NSString* plain = [e charactersIgnoringModifiers];
    uint32_t c = [plain length] ? [plain characterAtIndex:0] : 0;
    switch (c) {
        case '\r': case 3: key = K_ENTER; break;
        case '\t': case 25: key = K_TAB; break;
        case 127: key = K_BACKSPACE; break;
        case 27: key = K_ESCAPE; break;
        case NSDeleteFunctionKey: key = K_DELETE; break;
        case NSInsertFunctionKey: key = K_INSERT; break;
        case NSUpArrowFunctionKey: key = K_UP; break;
        case NSDownArrowFunctionKey: key = K_DOWN; break;
        case NSLeftArrowFunctionKey: key = K_LEFT; break;
        case NSRightArrowFunctionKey: key = K_RIGHT; break;
        case NSHomeFunctionKey: key = K_HOME; break;
        case NSEndFunctionKey: key = K_END; break;
        case NSPageUpFunctionKey: key = K_PAGE_UP; break;
        case NSPageDownFunctionKey: key = K_PAGE_DOWN; break;
        default: if (c >= NSF1FunctionKey && c <= NSF12FunctionKey) key = K_F1 + (int32_t)(c - NSF1FunctionKey); break;
    }
    // While an input method composes a character, these keys belong to it.
    if (key >= 0 && ![self hasMarkedText]) { push((event){ .kind = EV_KEY, .code = key, .mods = mods }); return; }
    if (mods & (M_CTRL | M_SUPER)) {
        if (c >= 'A' && c <= 'Z') c += 32; else if (c < 'a' || c > 'z') mods &= ~M_SHIFT;
        if (mods == M_CTRL && c == 'v') paste(); else if (c >= 32) push((event){ .kind = EV_KEY, .c = (int32_t)c, .mods = mods });
        return;
    }
    [self interpretKeyEvents:[NSArray arrayWithObject:e]]; // dead keys, Option characters and input methods
}
- (BOOL)performKeyEquivalent:(NSEvent*)e {
    if (!([e modifierFlags] & NSEventModifierFlagCommand)) return NO;
    [self keyDown:e];
    return YES;
}
- (void)insertText:(id)text replacementRange:(NSRange)r {
    (void)r;
    NSString* s = [text isKindOfClass:[NSAttributedString class]] ? [text string] : text;
    compose(@"", NSMakeRange(0, 0));
    for (NSUInteger i = 0; i < [s length]; i++) {
        uint32_t c = [s characterAtIndex:i];
        if (c >= 0xd800 && c < 0xdc00 && i + 1 < [s length]) c = 0x10000 + ((c - 0xd800) << 10) + ([s characterAtIndex:++i] - 0xdc00u);
        if (c >= 32) push((event){ .kind = EV_KEY, .c = (int32_t)c });
    }
}
- (void)doCommandBySelector:(SEL)s { (void)s; }
- (void)setMarkedText:(id)text selectedRange:(NSRange)a replacementRange:(NSRange)b { (void)b; compose([text isKindOfClass:[NSAttributedString class]] ? [text string] : text, a); }
- (void)unmarkText { [self finish]; }
- (void)finish {
    if (!marked) return;
    NSString* s = [s_marked copy];
    [self insertText:s replacementRange:NSMakeRange(NSNotFound, 0)];
    [s release];
    [[self inputContext] discardMarkedText];
}
// Without a field the keys are commands: no input method takes them.
- (NSTextInputContext*)inputContext { return s_typing ? [super inputContext] : nil; }
- (void)windowDidResignKey:(NSNotification*)n { (void)n; [self finish]; }
- (BOOL)hasMarkedText { return marked; }
- (NSRange)markedRange { return marked ? NSMakeRange(0, [s_marked length]) : NSMakeRange(NSNotFound, 0); }
- (NSRange)selectedRange { return NSMakeRange(NSNotFound, 0); }
- (NSArray*)validAttributesForMarkedText { return [NSArray array]; }
- (NSAttributedString*)attributedSubstringForProposedRange:(NSRange)r actualRange:(NSRangePointer)a { (void)r; (void)a; return nil; }
- (NSUInteger)characterIndexForPoint:(NSPoint)p { (void)p; return 0; }
- (NSRect)firstRectForCharacterRange:(NSRange)r actualRange:(NSRangePointer)a { (void)r; (void)a; return [[self window] convertRectToScreen:[self convertRect:NSMakeRect(s_caret.x / s_scale, s_caret.y / s_scale, s_caret.w / s_scale, s_caret.h / s_scale) toView:nil]]; }

// The view itself is nothing to a reader: its parts stand in the window.
- (BOOL)isAccessibilityElement { return NO; }
- (NSArray*)accessibilityChildren { voice_forget(); return voice_window(); }
- (id)accessibilityHitTest:(NSPoint)at { voice_window(); NSPoint o = window_point(at); id e = voice_of(part_at((int32_t)o.x, (int32_t)o.y)); return e ? e : self; }
- (id)accessibilityFocusedUIElement { voice_window(); id e = voice_of(focused_part()); return e ? e : self; }

- (void)pointer:(NSEvent*)e kind:(int32_t)kind button:(int32_t)button {
    if (kind == EV_DOWN) [self finish];
    NSPoint p = [self convertPoint:[e locationInWindow] fromView:nil];
    push((event){ .kind = kind, .code = button, .mods = mods_of([e modifierFlags]), .x = (int32_t)(p.x * s_scale), .y = (int32_t)(p.y * s_scale) });
}
- (void)mouseDown:(NSEvent*)e { [self pointer:e kind:EV_DOWN button:1]; }
- (void)mouseUp:(NSEvent*)e { [self pointer:e kind:EV_UP button:1]; }
- (void)rightMouseDown:(NSEvent*)e { [self pointer:e kind:EV_DOWN button:3]; }
- (void)rightMouseUp:(NSEvent*)e { [self pointer:e kind:EV_UP button:3]; }
- (void)otherMouseDown:(NSEvent*)e { [self pointer:e kind:EV_DOWN button:2]; }
- (void)otherMouseUp:(NSEvent*)e { [self pointer:e kind:EV_UP button:2]; }
- (void)mouseMoved:(NSEvent*)e { [self pointer:e kind:EV_MOVE button:0]; }
- (void)mouseDragged:(NSEvent*)e { [self pointer:e kind:EV_MOVE button:0]; }
- (void)mouseExited:(NSEvent*)e { (void)e; push((event){ .kind = EV_MOVE, .x = -1, .y = -1 }); }
- (void)updateTrackingAreas {
    [super updateTrackingAreas];
    while ([[self trackingAreas] count]) [self removeTrackingArea:[[self trackingAreas] objectAtIndex:0]];
    [self addTrackingArea:[[[NSTrackingArea alloc] initWithRect:NSZeroRect options:NSTrackingMouseEnteredAndExited | NSTrackingMouseMoved | NSTrackingCursorUpdate | NSTrackingActiveInKeyWindow | NSTrackingInVisibleRect owner:self userInfo:nil] autorelease]];
}
- (void)cursorUpdate:(NSEvent*)e { (void)e; [s_cursor ? s_cursor : [NSCursor arrowCursor] set]; }
- (void)scrollWheel:(NSEvent*)e {
    static double rest[2];
    // Trackpads count points; wheels count notches.
    double k = [e hasPreciseScrollingDeltas] ? 24 : 1;
    rest[0] -= [e scrollingDeltaX] / k; rest[1] -= [e scrollingDeltaY] / k;
    int32_t x = (int32_t)rest[0], y = (int32_t)rest[1];
    rest[0] -= x; rest[1] -= y;
    if (!x && !y) return;
    NSPoint p = [self convertPoint:[e locationInWindow] fromView:nil];
    push((event){ .kind = EV_WHEEL, .code = ((int32_t)(p.x * s_scale) & 0xffff) | (int32_t)((uint32_t)(p.y * s_scale) << 16), .mods = mods_of([e modifierFlags]), .x = x, .y = y });
}
@end

static void sys_caret(const area* a) {
    @autoreleasepool {
        if (!a && marked) { [[s_view inputContext] discardMarkedText]; compose(@"", NSMakeRange(0, 0)); }
        s_typing = a != 0;
        if (a) { s_caret = *a; [[s_view inputContext] invalidateCharacterCoordinates]; }
    }
}
static void sys_wait(int32_t ms) {
    @autoreleasepool {
        NSDate* until = ms < 0 ? [NSDate distantFuture] : ms == 0 ? [NSDate distantPast] : [NSDate dateWithTimeIntervalSinceNow:ms / 1000.0];
        for (NSEvent* e; (e = [NSApp nextEventMatchingMask:NSEventMaskAny untilDate:until inMode:NSDefaultRunLoopMode dequeue:YES]); until = [NSDate distantPast]) [NSApp sendEvent:e];
    }
}
static void sys_show(int32_t x, int32_t y, int32_t w, int32_t h) { @autoreleasepool { [s_view setNeedsDisplayInRect:NSMakeRect(x / s_scale, y / s_scale, w / s_scale, h / s_scale)]; } }
static void sys_title(const char* t) { @autoreleasepool { [s_window setTitle:string_of(t)]; } }
static void sys_copy(const char* t, int32_t n) {
    @autoreleasepool {
        NSString* s = [[[NSString alloc] initWithBytes:t length:(NSUInteger)n encoding:NSUTF8StringEncoding] autorelease];
        [[NSPasteboard generalPasteboard] clearContents];
        if (s) [[NSPasteboard generalPasteboard] setString:s forType:NSPasteboardTypeString];
    }
}
static void sys_browse(const char* t) { @autoreleasepool { NSURL* u = [NSURL URLWithString:string_of(t)]; if (u) [[NSWorkspace sharedWorkspace] openURL:u]; } }
static void sys_cursor(int32_t kind) { @autoreleasepool { s_cursor = kind == CURSOR_TEXT ? [NSCursor IBeamCursor] : kind == CURSOR_HAND ? [NSCursor pointingHandCursor] : [NSCursor arrowCursor]; [s_cursor set]; } }
static bool sys_dark(void) { @autoreleasepool { return [[[NSUserDefaults standardUserDefaults] stringForKey:@"AppleInterfaceStyle"] isEqualToString:@"Dark"]; } }

static bool sys_open(const char* title, int32_t w, int32_t h) {
    @autoreleasepool {
        [NSApplication sharedApplication];
        if (![NSScreen mainScreen]) return false;
        [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
        [NSApp finishLaunching];
        s_window = [[NSWindow alloc] initWithContentRect:NSMakeRect(0, 0, w, h) styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskClosable | NSWindowStyleMaskMiniaturizable | NSWindowStyleMaskResizable backing:NSBackingStoreBuffered defer:NO];
        BSharpView* view = [[BSharpView alloc] initWithFrame:NSMakeRect(0, 0, w, h)];
        s_view = view;
        [s_window setReleasedWhenClosed:NO];
        [s_window setContentView:view];
        [s_window setDelegate:view];
        [s_window setTitle:string_of(title)];
        [s_window setAcceptsMouseMovedEvents:YES];
        [s_window makeFirstResponder:view];
        [s_window center];
        [s_window makeKeyAndOrderFront:nil];
        [NSApp activateIgnoringOtherApps:YES];
        [view measure];
    }
    return true;
}
static void sys_close(void) { @autoreleasepool { if (s_window) { [s_window setDelegate:nil]; [s_window close]; [s_view release]; [s_window release]; [s_voices release]; s_window = nil; s_view = nil; s_voices = nil; s_voice_asked = false; } } }
