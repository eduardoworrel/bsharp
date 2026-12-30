// Runs a program and prints, after its output, the nanoseconds it took and its peak memory in KiB on descriptor 3.
// It exists because a child starts with the peak memory of the process that spawned it: a small parent keeps that out of the numbers.
#include <spawn.h>
#include <stdio.h>
#include <sys/resource.h>
#include <sys/wait.h>
#include <time.h>
extern char **environ;
int main(int argc, char **argv)
{
    struct timespec a, b; struct rusage use; int status; pid_t pid;
    if (argc < 2) return 125;
    clock_gettime(CLOCK_MONOTONIC, &a);
    if (posix_spawn(&pid, argv[1], NULL, NULL, argv + 1, environ)) return 126;
    wait4(pid, &status, 0, &use);
    clock_gettime(CLOCK_MONOTONIC, &b);
#ifdef __APPLE__
    use.ru_maxrss /= 1024;
#endif
    dprintf(3, "%lld %ld", (b.tv_sec - a.tv_sec) * 1000000000LL + b.tv_nsec - a.tv_nsec, use.ru_maxrss);
    return WIFEXITED(status) ? WEXITSTATUS(status) : 124;
}
