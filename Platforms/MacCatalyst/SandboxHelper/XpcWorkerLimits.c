#include <sys/resource.h>
#include <signal.h>

// Kernel-enforced per-file growth bound, including inherited review descriptors.
// This is not an aggregate filesystem quota; worker container totals still need
// a separate production policy. No entitlement or host pathname required.
int codebadger_worker_limits(void) {
    struct rlimit file = {16u * 1024 * 1024, 16u * 1024 * 1024};
    struct rlimit core = {0, 0};
    if (setrlimit(RLIMIT_FSIZE, &file) || setrlimit(RLIMIT_CORE, &core)) return 0;
    if (signal(SIGXFSZ, SIG_IGN) == SIG_ERR) return 0;
    struct rlimit actual;
    return getrlimit(RLIMIT_FSIZE, &actual) == 0 && actual.rlim_cur == file.rlim_cur && actual.rlim_max == file.rlim_max;
}
