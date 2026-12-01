#include <sys/socket.h>
#include <linux/vm_sockets.h>
#include <sys/time.h>
#include <unistd.h>
#include <errno.h>
#include <stdint.h>
#include <string.h>
#include <stdio.h>

// Fixed diagnostic only: no paths, commands, URLs or credentials in this protocol.
static int transfer(int fd, void *bytes, size_t length, int writing) {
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

int main(void) {
    int fd = socket(AF_VSOCK, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) { perror("vsock socket"); return 2; }
    struct timeval timeout = { .tv_sec = 5 };
    if (setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) ||
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof(timeout))) return 2;
    struct sockaddr_vm host = { .svm_family = AF_VSOCK, .svm_port = 4050, .svm_cid = VMADDR_CID_HOST };
    if (connect(fd, (struct sockaddr *)&host, sizeof(host))) { perror("vsock connect"); close(fd); return 2; }
    // Four-byte little-endian length followed by a fixed versioned payload.
    char request[] = "codebadger-vsock-check-v1";
    uint8_t header[4] = { sizeof(request) - 1, 0, 0, 0 };
    char response[sizeof(request) - 1];
    if (transfer(fd, header, 4, 1) || transfer(fd, request, sizeof(request) - 1, 1) ||
        transfer(fd, header, 4, 0) || header[0] != sizeof(response) || header[1] || header[2] || header[3] ||
        transfer(fd, response, sizeof(response), 0) || memcmp(response, request, sizeof(response))) {
        close(fd); return 2;
    }
    char ack[] = "verified";
    header[0] = sizeof(ack) - 1;
    if (transfer(fd, header, 4, 1) || transfer(fd, ack, sizeof(ack) - 1, 1)) { close(fd); return 2; }
    shutdown(fd, SHUT_WR);
    close(fd);
    puts("CB_VSOCK_VERIFIED");
    return 0;
}
