#define _GNU_SOURCE
#include <sys/socket.h>
#include <sys/un.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <linux/vm_sockets.h>
#include <unistd.h>
#include <stdint.h>
#include <errno.h>
#include <signal.h>
#include <string.h>
#include <stdlib.h>

// Guest-only Unix -> vsock relay, one bounded request per connection. Does not
// resolve DNS, accept URLs or provide any TCP transport. SDK is the local client.
static int exact(int fd, void *bytes, size_t length, int writing) {
    size_t offset = 0;
    while (offset < length) {
        ssize_t count = writing ? send(fd, (char *)bytes + offset, length - offset, MSG_NOSIGNAL)
                                : recv(fd, (char *)bytes + offset, length - offset, 0);
        if (count < 0 && errno == EINTR) continue;
        if (count <= 0) return -1;
        offset += (size_t)count;
    }
    return 0;
}

static int frame(int source, int target, uint32_t maximum) {
    uint8_t header[4];
    if (exact(source, header, 4, 0)) return -1;
    uint32_t length = (uint32_t)header[0] | (uint32_t)header[1] << 8 | (uint32_t)header[2] << 16 | (uint32_t)header[3] << 24;
    if (!length || length > maximum) return -1;
    // Buffer one bounded frame so invalid/trailing local data is never sent to
    // the host. Provider credentials are not part of this stream.
    char *bytes = malloc(length);
    if (!bytes) return -1;
    int result = exact(source, bytes, length, 0);
    if (!result) {
        char trailing;
        ssize_t end;
        do { end = recv(source, &trailing, 1, 0); } while (end < 0 && errno == EINTR);
        if (end != 0) result = -1;
    }
    if (!result) result = exact(target, header, 4, 1) || exact(target, bytes, length, 1);
    free(bytes);
    return result ? -1 : 0;
}

static int timeout(int fd) {
    struct timeval value = { .tv_sec = 660 };
    return setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &value, sizeof(value)) ||
           setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &value, sizeof(value));
}

int main(void) {
    signal(SIGPIPE, SIG_IGN);
    umask(0077);
    // The lifecycle owner must create /run/codebadger for the SDK user. Never
    // follow or replace a pre-existing socket entry.
    int listener = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (listener < 0) return 2;
    struct sockaddr_un local = { .sun_family = AF_UNIX };
    strcpy(local.sun_path, "/run/codebadger/provider.sock");
    if (bind(listener, (struct sockaddr *)&local, sizeof(local)) || listen(listener, 1)) return 2;
    for (unsigned requests = 0; requests < 100; requests++) {
        int client = accept4(listener, 0, 0, SOCK_CLOEXEC);
        if (client < 0 && errno == EINTR) { requests--; continue; }
        if (client < 0 || timeout(client)) return 2;
        alarm(660); // Whole-request bound, including slow byte-by-byte clients.
        int host = socket(AF_VSOCK, SOCK_STREAM | SOCK_CLOEXEC, 0);
        if (host < 0 || timeout(host)) return 2;
        struct sockaddr_vm destination = { .svm_family = AF_VSOCK, .svm_port = 4053, .svm_cid = VMADDR_CID_HOST };
        if (connect(host, (struct sockaddr *)&destination, sizeof(destination)) || frame(client, host, 4 * 1024 * 1024)) return 2;
        char trailing;
        ssize_t end;
        do { end = recv(client, &trailing, 1, 0); } while (end < 0 && errno == EINTR);
        if (end != 0) return 2;
        shutdown(host, SHUT_WR);
        if (frame(host, client, 1024 * 1024)) return 2;
        do { end = recv(host, &trailing, 1, 0); } while (end < 0 && errno == EINTR);
        if (end != 0) return 2;
        shutdown(client, SHUT_WR);
        close(host);
        close(client);
        alarm(0);
    }
    close(listener);
    return 2; // Quota exhaustion is a session failure, never a silent reconnect.
}
