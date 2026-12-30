// Cocoa for a machine that is not a Mac: GNUstep, with what it lacks of the newer names. Enough to compile runtime/win/cocoa.h, open a
// window with it and work its parts; not to draw.
#import <AppKit/AppKit.h>
typedef void *CGColorSpaceRef, *CGDataProviderRef;
enum { kCGBitmapByteOrder32Little, kCGImageAlphaNoneSkipFirst, kCGRenderingIntentDefault, kCGInterpolationNone };
#define CGColorSpaceCreateDeviceRGB() ((void*)0)
#define CGDataProviderCreateWithData(a, b, c, d) ((void*)0)
#define CGImageCreate(w, h, a, b, c, d, e, f, g, i, j) ((void)(d), (void)(f), (void*)0)
#define CGContextSaveGState(c) ((void)(c))
#define CGContextRestoreGState(c) ((void)(c))
#define CGContextTranslateCTM(c, x, y) ((void)(x), (void)(y))
#define CGContextScaleCTM(c, x, y) ((void)(c))
#define CGContextSetInterpolationQuality(c, q) ((void)(c))
#define CGContextDrawImage(c, r, i) ((void)(r))
#define CGImageRelease(i) ((void)(i))
#define CGDataProviderRelease(i) ((void)(i))
#define CGColorSpaceRelease(i) ((void)(i))
#define CGRectMake NSMakeRect
#define NSEventModifierFlags NSUInteger
#define NSEventModifierFlagShift NSShiftKeyMask
#define NSEventModifierFlagOption NSAlternateKeyMask
#define NSEventModifierFlagCommand NSCommandKeyMask
#define NSEventModifierFlagControl NSControlKeyMask
#define NSEventTypeApplicationDefined NSApplicationDefined
#define NSEventMaskAny NSAnyEventMask
#pragma clang diagnostic ignored "-Wincomplete-implementation"
@interface NSGraphicsContext (Newer)
- (CGContextRef)CGContext;
@end
@implementation NSGraphicsContext (Newer)
- (CGContextRef)CGContext { return 0; }
@end
@interface NSView (Newer)
- (void)viewDidChangeBackingProperties;
- (NSTextInputContext*)inputContext;
- (void)updateTrackingAreas;
- (NSArray*)trackingAreas;
- (void)removeTrackingArea:(id)a;
- (void)addTrackingArea:(id)a;
@end
@implementation NSView (Newer)
- (void)viewDidChangeBackingProperties { }
- (NSTextInputContext*)inputContext { return nil; }
- (void)updateTrackingAreas { }
- (NSArray*)trackingAreas { return [NSArray array]; }
- (void)removeTrackingArea:(id)a { (void)a; }
- (void)addTrackingArea:(id)a { (void)a; }
@end
@interface NSEvent (Newer)
- (BOOL)hasPreciseScrollingDeltas;
- (CGFloat)scrollingDeltaX;
- (CGFloat)scrollingDeltaY;
@end
@implementation NSEvent (Newer)
- (BOOL)hasPreciseScrollingDeltas { return NO; }
- (CGFloat)scrollingDeltaX { return [self deltaX]; }
- (CGFloat)scrollingDeltaY { return [self deltaY]; }
@end
@interface NSPasteboard (Newer)
- (void)clearContents;
@end
@implementation NSPasteboard (Newer)
- (void)clearContents { [self declareTypes:[NSArray arrayWithObject:NSPasteboardTypeString] owner:nil]; }
@end
@interface NSApplication (Newer)
- (BOOL)setActivationPolicy:(NSInteger)p;
@end
@implementation NSApplication (Newer)
- (BOOL)setActivationPolicy:(NSInteger)p { (void)p; return YES; }
@end
@interface NSAccessibilityElement (Newer)
- (BOOL)isAccessibilitySelectorAllowed:(SEL)s;
@end
@implementation NSAccessibilityElement (Newer)
- (BOOL)isAccessibilitySelectorAllowed:(SEL)s { (void)s; return YES; }
@end
// What parts answer, so that callers know the types.
@interface NSObject (Newer)
- (BOOL)isAccessibilityElement;
- (BOOL)isAccessibilityEnabled;
- (BOOL)isAccessibilityFocused;
- (BOOL)isAccessibilitySelected;
- (BOOL)accessibilityPerformPress;
- (BOOL)accessibilityPerformIncrement;
- (NSString*)accessibilityRole;
- (NSString*)accessibilitySubrole;
- (NSString*)accessibilityLabel;
- (id)accessibilityValue;
- (id)accessibilityMaxValue;
- (id)accessibilityParent;
- (NSArray*)accessibilityChildren;
- (id)accessibilityFocusedUIElement;
- (id)accessibilityHitTest:(NSPoint)p;
- (NSRect)accessibilityFrame;
- (NSRect)accessibilityFrameForRange:(NSRange)r;
- (NSRange)accessibilityRangeForIndex:(NSInteger)i;
- (NSRange)accessibilityRangeForLine:(NSInteger)i;
- (NSRange)accessibilityRangeForPosition:(NSPoint)p;
- (NSInteger)accessibilityLineForIndex:(NSInteger)i;
- (NSInteger)accessibilityNumberOfCharacters;
- (NSString*)accessibilityStringForRange:(NSRange)r;
- (NSString*)accessibilitySelectedText;
- (void)setAccessibilityFocused:(BOOL)on;
- (void)setAccessibilityValue:(id)v;
- (void)setAccessibilitySelectedText:(NSString*)s;
- (void)setAccessibilitySelectedTextRange:(NSRange)r;
@end
