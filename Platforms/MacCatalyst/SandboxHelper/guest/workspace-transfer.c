#include <sys/socket.h>
#include <linux/vm_sockets.h>
#include <sys/time.h>
#include <sys/stat.h>
#include <fcntl.h>
#include <unistd.h>
#include <errno.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <signal.h>

// Diagnostic import into a fresh guest-only directory. No tar extraction, no
// command execution, no host paths. Every component is opened with NOFOLLOW.
static int exact(int fd, void *bytes, size_t length, int writing) {
    size_t offset = 0;
    while (offset < length) {
        ssize_t count = writing ? write(fd, (char *)bytes + offset, length - offset)
                                : read(fd, (char *)bytes + offset, length - offset);
        if (count < 0 && errno == EINTR) continue;
        if (count <= 0) return -1;
        offset += (size_t)count;
    }
    return 0;
}

static int number(int fd, uint32_t *value) {
    uint8_t bytes[4];
    if (exact(fd, bytes, sizeof(bytes), 0)) return -1;
    *value = (uint32_t)bytes[0] | (uint32_t)bytes[1] << 8 | (uint32_t)bytes[2] << 16 | (uint32_t)bytes[3] << 24;
    return 0;
}

static int send_number(int fd, uint32_t value) {
    uint8_t bytes[4] = { value, value >> 8, value >> 16, value >> 24 };
    return exact(fd, bytes, sizeof(bytes), 1);
}

static int create_file(int root, char *path) {
    // Deliberately conservative ASCII paths for the first transfer milestone.
    if (!*path || *path == '/' || strlen(path) > 1024) return -1;
    for (char *p = path; *p; p++)
        if (!((*p >= 'a' && *p <= 'z') || (*p >= 'A' && *p <= 'Z') ||
              (*p >= '0' && *p <= '9') || strchr("/._-", *p))) return -1;
    int current = dup(root);
    if (current < 0) return -1;
    char *component = path;
    for (unsigned depth = 0; depth < 21; depth++) {
        char *separator = strchr(component, '/');
        if (separator) *separator = 0;
        if (!*component || !strcmp(component, ".") || !strcmp(component, "..") || strlen(component) > 255) break;
        if (!separator) {
            int fd = openat(current, component, O_RDWR | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC, 0600);
            close(current);
            return fd;
        }
        if (mkdirat(current, component, 0700) && errno != EEXIST) break;
        int next = openat(current, component, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
        if (next < 0) break;
        close(current);
        current = next;
        component = separator + 1;
    }
    close(current);
    return -1;
}

static int receive_workspace(int socket, int root) {
    char magic[8];
    uint32_t count, file_limit, total_limit;
    if (exact(socket, magic, 8, 0) || memcmp(magic, "CBWS0001", 8) || number(socket, &count) ||
        number(socket, &file_limit) || number(socket, &total_limit) || !count || count > 10000 ||
        !file_limit || file_limit > 512u * 1024 * 1024 || !total_limit || total_limit > 2048u * 1024 * 1024) return -1;
    uint64_t total = 0;
    // Host-selected manifest outside the agent workspace. Never rediscover
    // output paths from the guest tree; capture uses this exact selection order.
    int manifest = open("/codebadger/workspace.manifest", O_RDWR | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC, 0600);
    if (manifest < 0 || send_number(manifest, count) || send_number(manifest, file_limit) || send_number(manifest, total_limit)) return -1;
    char buffer[65536];
    for (uint32_t index = 0; index < count; index++) {
        uint32_t path_length, length;
        char path[1025];
        if (number(socket, &path_length) || !path_length || path_length > 1024 ||
            exact(socket, path, path_length, 0) || memchr(path, 0, path_length) || number(socket, &length)) return -1;
        path[path_length] = 0;
        if (send_number(manifest, path_length) || exact(manifest, path, path_length, 1)) return -1;
        total += length;
        if (length > file_limit || total > total_limit) return -1;
        int fd = create_file(root, path);
        if (fd < 0) return -1;
        uint32_t remaining = length;
        while (remaining) {
            size_t chunk = remaining > sizeof(buffer) ? sizeof(buffer) : remaining;
            if (exact(socket, buffer, chunk, 0) || exact(fd, buffer, chunk, 1)) { close(fd); return -1; }
            remaining -= chunk;
        }
        if (fsync(fd) || lseek(fd, 0, SEEK_SET) < 0 || send_number(socket, length)) { close(fd); return -1; }
        // Return bytes read from the created file, not an echo of socket buffers.
        // The trusted host checks content and hash before accepting the transfer.
        remaining = length;
        while (remaining) {
            size_t chunk = remaining > sizeof(buffer) ? sizeof(buffer) : remaining;
            if (exact(fd, buffer, chunk, 0) || exact(socket, buffer, chunk, 1)) { close(fd); return -1; }
            remaining -= chunk;
        }
        close(fd);
    }
    char end[8];
    if (fsync(manifest) || fchmod(manifest, 0400) || close(manifest)) return -1;
    if (exact(socket, end, 8, 0) || memcmp(end, "CBWSDONE", 8) || exact(socket, end, 8, 1)) return -1;
    char trailing;
    ssize_t received;
    do { received = read(socket, &trailing, 1); } while (received < 0 && errno == EINTR);
    return received == 0 ? 0 : -1;
}

int main(void) {
    signal(SIGPIPE, SIG_IGN);
    int fd = socket(AF_VSOCK, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) return 2;
    struct timeval timeout = { .tv_sec = 10 };
    if (setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) ||
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof(timeout))) return 2;
    struct sockaddr_vm host = { .svm_family = AF_VSOCK, .svm_port = 4051, .svm_cid = VMADDR_CID_HOST };
    if (connect(fd, (struct sockaddr *)&host, sizeof(host)) || mkdir("/workspace", 0700)) return 2;
    int root = open("/workspace", O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
    if (root < 0) return 2;
    int result = receive_workspace(fd, root);
    close(root);
    shutdown(fd, SHUT_WR);
    close(fd);
    return result ? 2 : 0;
}
