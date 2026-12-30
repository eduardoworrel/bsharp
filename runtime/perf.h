// What generated code calls in perf.c. The driver includes it when a program measures itself.
#pragma once
#include <stdbool.h>
#include <stdint.h>
int64_t bs_perf_now(void);
int32_t bs_perf_samples(void);
int64_t bs_perf_sample_time(void);
void bs_perf_count(bool on);
void bs_perf_sample(int32_t index, int64_t iterations, int64_t time);
void bs_perf_allocations(int32_t index, int64_t iterations);
bool bs_perf_chosen(int32_t index);
void bs_perf_keep(void* p);
