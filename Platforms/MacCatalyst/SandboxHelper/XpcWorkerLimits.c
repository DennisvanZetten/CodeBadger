#include <sys/resource.h>
#include <signal.h>

// Kernel-enforced hard cap for worker-owned files. Covers the 2 GiB aggregate
// review plus bounded JSON/manifest overhead; guest protocol quota is stricter.
int codebadger_worker_limits(void) {
    struct rlimit file = {3ull * 1024 * 1024 * 1024, 3ull * 1024 * 1024 * 1024};
    struct rlimit core = {0, 0};
    if (setrlimit(RLIMIT_FSIZE, &file) || setrlimit(RLIMIT_CORE, &core)) return 0;
    if (signal(SIGXFSZ, SIG_IGN) == SIG_ERR) return 0;
    struct rlimit actual;
    return getrlimit(RLIMIT_FSIZE, &actual) == 0 && actual.rlim_cur == file.rlim_cur && actual.rlim_max == file.rlim_max;
}
