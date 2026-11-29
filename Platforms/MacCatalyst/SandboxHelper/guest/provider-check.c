#include <sys/socket.h>
#include <linux/vm_sockets.h>
#include <sys/time.h>
#include <unistd.h>
#include <errno.h>
#include <stdint.h>
#include <string.h>
#include <signal.h>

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

static int exchange(int fd) {
    char request[] = "{\"operation\":\"complete\",\"body\":{\"model\":\"fixture-model\",\"messages\":[{\"role\":\"user\",\"content\":\"synthetic provider diagnostic\"}],\"stream\":false}}";
    uint8_t header[4] = { sizeof(request) - 1, 0, 0, 0 };
    if (exact(fd, header, 4, 1) || exact(fd, request, sizeof(request) - 1, 1) || exact(fd, header, 4, 0)) return -1;
    uint32_t length = (uint32_t)header[0] | (uint32_t)header[1] << 8 | (uint32_t)header[2] << 16 | (uint32_t)header[3] << 24;
    // This diagnostic expects one exact, bounded synthetic response. It does
    // not accept provider credentials, endpoint settings or arbitrary content.
    char expected[] = "{\"response\":{\"choices\":[{\"message\":{\"content\":\"synthetic provider reply\"}}]}}";
    char reply[sizeof(expected) - 1];
    if (length != sizeof(reply) || exact(fd, reply, sizeof(reply), 0) || memcmp(reply, expected, sizeof(reply))) return -1;
    char ack[] = "provider-verified";
    header[0] = sizeof(ack) - 1; header[1] = 0; header[2] = 0; header[3] = 0;
    return exact(fd, header, 4, 1) || exact(fd, ack, sizeof(ack) - 1, 1) ? -1 : 0;
}

int main(void) {
    signal(SIGPIPE, SIG_IGN);
    int fd = socket(AF_VSOCK, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) return 2;
    struct timeval timeout = { .tv_sec = 10 };
    if (setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) ||
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof(timeout))) { close(fd); return 2; }
    struct sockaddr_vm host = { .svm_family = AF_VSOCK, .svm_port = 4052, .svm_cid = VMADDR_CID_HOST };
    if (connect(fd, (struct sockaddr *)&host, sizeof(host))) { close(fd); return 2; }
    int result = exchange(fd);
    shutdown(fd, SHUT_WR);
    close(fd);
    return result ? 2 : 0;
}
