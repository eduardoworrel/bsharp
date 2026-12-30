// B# runtime: the bridge to a hosted .NET runtime. Linked only into programs that use .NET libraries.
#pragma once
#include "bsrt.h"

// Written by the compiler for each program.
extern const char* const bsdn_directory; // next to the executable
extern void* bsdn_table[];
extern const int32_t bsdn_count;

_Noreturn void bsdn_not_started(void);
void bsdn_flush(void);
static inline void* bsdn_entry(int32_t i) { void* f = bsdn_table[i]; if (__builtin_expect(!f, 0)) bsdn_not_started(); return f; }
