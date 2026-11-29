#include <sys/socket.h>
#include <linux/vm_sockets.h>
#include <sys/time.h>
#include <sys/stat.h>
#include <fcntl.h>
#include <unistd.h>
#include <stdint.h>
#include <errno.h>
#include <signal.h>

// Fixed selected.txt diagnostic only. The SDK process has exited before this
// starts. No paths or archive entries are accepted from the host or guest.
static int exact(int fd, void *bytes, size_t length, int writing) {
    size_t offset = 0;
    while (offset < length) {
        ssize_t n = writing ? write(fd, (char *)bytes + offset, length - offset)
                            : read(fd, (char *)bytes + offset, length - offset);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) return -1;
        offset += (size_t)n;
    }
    return 0;
}
int main(void) {
    signal(SIGPIPE, SIG_IGN);
    alarm(15);
    int root = open("/workspace", O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
    if (root < 0) return 2;
    int file = openat(root, "selected.txt", O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC);
    struct stat st;
    if (file < 0 || fstat(file, &st) || !S_ISREG(st.st_mode) || st.st_nlink != 1 || st.st_size < 0 || st.st_size > 1048576) return 2;
    int fd = socket(AF_VSOCK, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) return 2;
    struct sockaddr_vm host = { .svm_family = AF_VSOCK, .svm_port = 4054, .svm_cid = VMADDR_CID_HOST };
    if (connect(fd, (struct sockaddr *)&host, sizeof(host))) return 2;
    uint32_t size = (uint32_t)st.st_size;
    uint8_t header[4] = { size, size >> 8, size >> 16, size >> 24 };
    if (exact(fd, header, 4, 1)) return 2;
    char buffer[8192];
    while (size) {
        size_t n = size > sizeof(buffer) ? sizeof(buffer) : size;
        if (exact(file, buffer, n, 0) || exact(fd, buffer, n, 1)) return 2;
        size -= n;
    }
    char byte;
    if (read(file, &byte, 1) != 0) return 2;
    shutdown(fd, SHUT_WR);
    if (read(fd, &byte, 1) != 1 || byte != 'K') return 2;
    close(file); close(root); close(fd);
    return 0;
}
