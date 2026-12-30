// Reads and works tests/window/form.bs as a screen reader of macOS does, by asking its window and the parts in it what VoiceOver asks.
// Linked into the program by eng/run-cocoa.py, on a Mac or with GNUstep.
#import <Cocoa/Cocoa.h>
#include <pthread.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

static int s_bad;
#define check(ok, what) do { if (!(ok)) { printf("FAIL line %d: %s\n", __LINE__, what); fflush(stdout); s_bad = 1; } } while (0)
#define same(got, want) do { NSString* g = (got); if (![g isEqual:(want)]) { printf("FAIL line %d: wanted '%s', got '%s'\n", __LINE__, [(want) UTF8String], g ? [g UTF8String] : "nothing"); fflush(stdout); s_bad = 1; } } while (0)
static NSWindow* window(void) { for (NSWindow* w in [NSApp windows]) if ([[w contentView] isKindOfClass:NSClassFromString(@"BSharpView")]) return w; return nil; }
static NSString* title(void) { return [window() title]; }

@interface Reader : NSObject { @public void (*step)(void); NSString* want; bool found; }
@end
@implementation Reader
- (void)run { step(); }
- (void)look { found = window() && [title() rangeOfString:want].location != NSNotFound; }
@end
static Reader* s_reader;
static void on_main(void (*f)(void)) { s_reader->step = f; [s_reader performSelectorOnMainThread:@selector(run) withObject:nil waitUntilDone:YES]; }
static void until_at(NSString* want, int line) {
    s_reader->want = want;
    for (int i = 0; i < 800; i++) { [s_reader performSelectorOnMainThread:@selector(look) withObject:nil waitUntilDone:YES]; if (s_reader->found) return; usleep(25000); }
    printf("FAIL line %d: wanted %s, the window says %s\n", line, [want UTF8String], [title() UTF8String]); fflush(stdout); s_bad = 1;
}
#define until(want) until_at(want, __LINE__)

static NSString* name_of(id e) { NSString* n = [e accessibilityLabel]; return n ? n : [e accessibilityValue]; }
static NSAccessibilityElement* seek(NSArray* in, NSString* role, NSString* name) {
    for (NSAccessibilityElement* e in in) { if ([[e accessibilityRole] isEqual:role] && [name_of(e) isEqual:name]) return e; NSAccessibilityElement* o = seek([e accessibilityChildren], role, name); if (o) return o; }
    return nil;
}
static NSAccessibilityElement* part_at_line(NSString* role, NSString* name, int line) { NSAccessibilityElement* e = seek([[window() contentView] accessibilityChildren], role, name); if (!e) { printf("FAIL line %d: there is no %s '%s'\n", line, [role UTF8String], [name UTF8String]); s_bad = 1; } return e; }
#define part(role, name) part_at_line(role, name, __LINE__)

static int s_count;
static void look(void) { s_count = (int)[[[window() contentView] accessibilityChildren] count]; }
static void walk(NSArray* in, id parent, int deep) {
    for (NSAccessibilityElement* e in in) {
        NSRect r = [e accessibilityFrame];
        printf("%*s%s '%s'%s%s%s%s\n", deep * 2, "", [[e accessibilityRole] UTF8String], name_of(e) ? [name_of(e) UTF8String] : "", [e accessibilitySubrole] ? [[@" " stringByAppendingString:[e accessibilitySubrole]] UTF8String] : "",
            [e isAccessibilityEnabled] ? "" : " disabled", [e isAccessibilityFocused] ? " focused" : "", r.size.width > 0 && r.size.height > 0 ? "" : " nowhere");
        check([e accessibilityParent] == parent, "the parent of a part"); check([e isAccessibilityElement], "a part is an element");
        walk([e accessibilityChildren], e, deep + 1);
    }
}
static void show_all(void) { id view = [window() contentView]; walk([view accessibilityChildren], view, 0); fflush(stdout); }
static void where(void) {
    id view = [window() contentView]; NSAccessibilityElement *more = part(NSAccessibilityButtonRole, @"More"), *head = part(@"AXHeading", @"A form");
    NSRect r = [more accessibilityFrame], h = [head accessibilityFrame], w = [window() frame];
    check(NSContainsRect(w, r), "a part is inside of its window"); check(h.origin.y > r.origin.y, "the first part is above");
    check([view accessibilityHitTest:NSMakePoint(NSMidX(r), NSMidY(r))] == more, "the part at a point"); check(part(NSAccessibilityButtonRole, @"More") == more, "a part keeps its object");
    same(name_of([view accessibilityFocusedUIElement]), @"Your name");
    check(![more isAccessibilitySelectorAllowed:@selector(accessibilityStringForRange:)], "a button has no text"); check(![part(NSAccessibilityButtonRole, @"Never") isAccessibilitySelectorAllowed:@selector(accessibilityPerformPress)], "what is disabled is not pressed");
}
static void read_note(void) {
    NSAccessibilityElement* n = part(NSAccessibilityTextAreaRole, @"note"); if (!n) return;
    same([n accessibilityValue], @"first line\nsecond line"); check([n accessibilityNumberOfCharacters] == 22, "the letters of the note");
    same([n accessibilityStringForRange:NSMakeRange(6, 4)], @"line"); same([n accessibilityStringForRange:[n accessibilityRangeForLine:1]], @"second line"); same([n accessibilityStringForRange:[n accessibilityRangeForLine:0]], @"first line\n");
    check([n accessibilityLineForIndex:3] == 0 && [n accessibilityLineForIndex:15] == 1, "the lines of letters");
    NSRect a = [n accessibilityFrameForRange:NSMakeRange(0, 5)], b = [n accessibilityFrameForRange:NSMakeRange(11, 6)], all = [n accessibilityFrameForRange:NSMakeRange(0, 22)];
    check(a.size.width > 10 && a.origin.y > b.origin.y && a.origin.x == b.origin.x && all.size.height > a.size.height * 1.5, "one line below the other");
    check([n accessibilityRangeForPosition:NSMakePoint(NSMinX(b) + 1, NSMidY(b))].location == 11, "the letter at a point");
    NSAccessibilityElement* t = part(NSAccessibilityStaticTextRole, @"It has one of each. Não é grande."); NSRange r = [@"It has one of each. Não é grande." rangeOfString:@"é"];
    same([t accessibilityStringForRange:r], @"é"); check([t accessibilityRangeForIndex:(NSInteger)r.location].length == 1, "one letter");
}
static void agree(void) { NSAccessibilityElement* e = part(NSAccessibilityCheckBoxRole, @"I agree"); check([[e accessibilityValue] intValue] == 0, "not agreed"); check([e accessibilityPerformPress], "press"); }
static void agreed(void) { check([[part(NSAccessibilityCheckBoxRole, @"I agree") accessibilityValue] intValue] == 1, "agreed"); }
static void dark(void) { NSAccessibilityElement* e = part(NSAccessibilityCheckBoxRole, @"Dark"); same([e accessibilitySubrole], NSAccessibilitySwitchSubrole); [e accessibilityPerformPress]; }
static void two(void) { [part(NSAccessibilityRadioButtonRole, @"Two") accessibilityPerformPress]; }
static void row(void) { check([part(NSAccessibilityButtonRole, @"Row 1") isAccessibilitySelected], "Row 1 is picked"); [part(NSAccessibilityButtonRole, @"Row 2") accessibilityPerformPress]; }
static void louder(void) { NSAccessibilityElement* e = part(NSAccessibilitySliderRole, @"volume"); check([[e accessibilityMaxValue] doubleValue] == 100, "the loudest"); check([e accessibilityPerformIncrement], "louder"); }
static void loudest(void) { [part(NSAccessibilitySliderRole, @"volume") setAccessibilityValue:[NSNumber numberWithDouble:1000]]; }
static void name(void) { NSAccessibilityElement* e = part(NSAccessibilityTextFieldRole, @"Your name"); same([e accessibilityValue], @"Ana"); [e setAccessibilityValue:@"Zoë 😀 你好"]; }
static void select_name(void) { NSAccessibilityElement* e = part(NSAccessibilityTextFieldRole, @"Your name"); [e setAccessibilitySelectedTextRange:[@"Zoë 😀 你好" rangeOfString:@"😀"]]; }
static void selected(void) { NSAccessibilityElement* e = part(NSAccessibilityTextFieldRole, @"Your name"); same([e accessibilitySelectedText], @"😀"); [e setAccessibilitySelectedText:@"!"]; }
static void more(void) { [part(NSAccessibilityButtonRole, @"More") accessibilityPerformPress]; }
static void focus(void) { [part(NSAccessibilityButtonRole, @"Ask") setAccessibilityFocused:YES]; }
static void focused(void) { same(name_of([[window() contentView] accessibilityFocusedUIElement]), @"Ask"); [part(NSAccessibilityButtonRole, @"Ask") accessibilityPerformPress]; }
static NSAccessibilityElement* s_yes;
static void yes(void) { s_yes = [part(NSAccessibilityButtonRole, @"Yes") retain]; same([[s_yes accessibilityParent] accessibilitySubrole], NSAccessibilityDialogSubrole); [s_yes accessibilityPerformPress]; }
static void gone(void) { [[window() contentView] accessibilityChildren]; check(![s_yes isAccessibilityElement] && ![s_yes accessibilityPerformPress], "what is gone does nothing"); }

static void* read_all(void* x) {
    (void)x; NSAutoreleasePool* pool = [[NSAutoreleasePool alloc] init]; [NSThread currentThread]; s_reader = [[Reader alloc] init];
    while (!NSApp || !window()) usleep(50000);
    until(@"form ["); on_main(look); for (int i = 0; i < 400 && !s_count; i++) { usleep(25000); on_main(look); }
    on_main(show_all); on_main(where); on_main(read_note);
    on_main(agree); until(@"agree=true"); usleep(200000); on_main(agreed);
    on_main(dark); until(@"dark=false"); on_main(two); until(@"pick=1"); on_main(row); until(@"row=2");
    on_main(louder); until(@"volume=35"); on_main(loudest); until(@"volume=100");
    on_main(name); until(@"[Zoë 😀 你好]"); on_main(select_name); usleep(300000); on_main(selected); until(@"[Zoë ! 你好]");
    on_main(more); until(@"more=1"); on_main(focus); usleep(300000); on_main(focused); until(@"asking=true"); usleep(300000); on_main(yes); until(@"asking=false"); usleep(300000); on_main(gone);
    puts(s_bad ? "bad" : "good"); fflush(stdout); [pool drain]; _exit(s_bad);
}
__attribute__((constructor)) static void start(void) { pthread_t t; pthread_create(&t, 0, read_all, 0); }
