#include <sys/socket.h>
#include <linux/vm_sockets.h>
#include <sys/time.h>
#include <sys/stat.h>
#include <fcntl.h>
#include <unistd.h>
#include <stdint.h>
#include <errno.h>
#include <signal.h>
#include <string.h>

// Capture only the host-selected manifest in import order, after SDK exit.
// All ancestors are descriptor-relative and NOFOLLOW; no directory discovery.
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
static int number(int fd, uint32_t *value) {
    uint8_t bytes[4];
    if (exact(fd, bytes, 4, 0)) return -1;
    *value = (uint32_t)bytes[0] | (uint32_t)bytes[1] << 8 | (uint32_t)bytes[2] << 16 | (uint32_t)bytes[3] << 24;
    return 0;
}
static int send_number(int fd, uint32_t value) {
    uint8_t bytes[4] = { value, value >> 8, value >> 16, value >> 24 };
    return exact(fd, bytes, 4, 1);
}
static int selected_file(int root, char *path) {
    int parent = dup(root);
    if (parent < 0) return -1;
    char *part = path;
    for (unsigned depth = 0; depth < 21; depth++) {
        char *separator = strchr(part, '/');
        if (separator) *separator = 0;
        if (!*part || !strcmp(part, ".") || !strcmp(part, "..") || strlen(part) > 255) { errno = EINVAL; break; }
        if (!separator) {
            int file = openat(parent, part, O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC);
            int error = errno;
            close(parent); errno = error; return file;
        }
        int next = openat(parent, part, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
        if (next < 0) break;
        close(parent); parent = next; part = separator + 1;
    }
    int error = errno; close(parent); errno = error ? error : EINVAL; return -1;
}
int main(void) {
    signal(SIGPIPE, SIG_IGN);
    alarm(15);
    int root = open("/workspace", O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
    if (root < 0) return 2;
    int manifest = open("/codebadger/workspace.manifest", O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC);
    struct stat manifest_info;
    uint32_t count, file_limit, total_limit;
    if (manifest < 0 || fstat(manifest, &manifest_info) || !S_ISREG(manifest_info.st_mode) || manifest_info.st_nlink != 1 ||
        manifest_info.st_size > 10280012 || number(manifest, &count) || number(manifest, &file_limit) || number(manifest, &total_limit) ||
        !count || count > 10000 || !file_limit || file_limit > 512u * 1024 * 1024 || !total_limit || total_limit > 2048u * 1024 * 1024) return 2;
    int fd = socket(AF_VSOCK, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) return 2;
    struct sockaddr_vm host = { .svm_family = AF_VSOCK, .svm_port = 4054, .svm_cid = VMADDR_CID_HOST };
    if (connect(fd, (struct sockaddr *)&host, sizeof(host))) return 2;
    if (exact(fd, "CBRV0002", 8, 1) || send_number(fd, count) || send_number(fd, file_limit) || send_number(fd, total_limit)) return 2;
    uint64_t total = 0;
    uint64_t manifest_bytes = 12;
    char buffer[8192];
    for (uint32_t index = 0; index < count; index++) {
    uint32_t path_length;
    char path[1025];
    if (number(manifest, &path_length) || !path_length || path_length > 1024 || exact(manifest, path, path_length, 0) ||
        memchr(path, 0, path_length) || path[0] == '/') return 2;
    manifest_bytes += 4 + path_length;
    if (manifest_bytes > (uint64_t)count * 1028 + 12) return 2;
    path[path_length] = 0;
    int file = selected_file(root, path);
    if (file < 0) {
        if (errno != ENOENT || send_number(fd, UINT32_MAX)) return 2;
        continue;
    }
    struct stat st;
    if (fstat(file, &st) || !S_ISREG(st.st_mode) || st.st_nlink != 1 || st.st_size < 0 || st.st_size > file_limit) return 2;
    total += (uint64_t)st.st_size;
    if (total > total_limit) return 2;
    uint32_t size = (uint32_t)st.st_size;
    if (send_number(fd, size)) return 2;
    while (size) {
        size_t n = size > sizeof(buffer) ? sizeof(buffer) : size;
        if (exact(file, buffer, n, 0) || exact(fd, buffer, n, 1)) return 2;
        size -= n;
    }
    char byte;
    if (read(file, &byte, 1) != 0) return 2;
    close(file);
    }
    char byte;
    if (read(manifest, &byte, 1) != 0) return 2;
    char end[] = "CBRVDONE";
    if (exact(fd, end, 8, 1)) return 2;
    shutdown(fd, SHUT_WR);
    if (read(fd, &byte, 1) != 1 || byte != 'K') return 2;
    close(manifest); close(root); close(fd);
    return 0;
}
