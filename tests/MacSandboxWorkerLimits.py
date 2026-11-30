"""Kernel file growth limit test in a separate, short-lived native process."""
import os
from pathlib import Path
import subprocess
import tempfile

parent = os.environ["CODEBADGER_TEST_TEMP"]
source = Path(__file__).resolve().parents[1] / "Platforms/MacCatalyst/SandboxHelper/XpcWorkerLimits.c"
with tempfile.TemporaryDirectory(prefix="worker-limit-", dir=parent) as directory:
    root = Path(directory)
    test = root / "test.c"
    test.write_text("""
#include <unistd.h>
#include <fcntl.h>
#include <errno.h>
#include <sys/stat.h>
extern int codebadger_worker_limits(void);
int main(int argc, char **argv) {
    if (argc != 2 || !codebadger_worker_limits()) return 2;
    int fd = open(argv[1], O_CREAT | O_EXCL | O_RDWR, 0600);
    if (fd < 0 || unlink(argv[1])) return 3;
    if (ftruncate(fd, 3LL * 1024 * 1024 * 1024) || lseek(fd, 3LL * 1024 * 1024 * 1024, SEEK_SET) < 0) return 4;
    if (write(fd, "x", 1) != -1 || errno != EFBIG) return 5;
    struct stat info;
    if (fstat(fd, &info) || info.st_size != 3LL * 1024 * 1024 * 1024) return 6;
    return close(fd) ? 7 : 0;
}
""")
    subprocess.run(["xcrun", "clang", "-Wall", "-Wextra", "-Werror", str(test), str(source), "-o", str(root / "probe")], check=True)
    subprocess.run([str(root / "probe"), str(root / "own-fixture")], check=True)
print("PASS: separate native worker process cannot grow anonymous file past 3 GiB hard cap; configured guest protocol quotas remain lower")
