#include <sys/socket.h>
#include <linux/vm_sockets.h>
#include <sys/time.h>
#include <sys/wait.h>
#include <unistd.h>
#include <stdint.h>
#include <errno.h>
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

int main(void) {
    signal(SIGPIPE, SIG_IGN);
    alarm(20);
    int output[2];
    if (pipe(output)) return 2;
    pid_t child = fork();
    if (child < 0) return 2;
    if (child == 0) {
        close(output[0]);
        if (dup2(output[1], STDOUT_FILENO) < 0 || dup2(output[1], STDERR_FILENO) < 0) _exit(2);
        close(output[1]);
        execl("/codebadger/opencode", "opencode", "--version", (char *)0);
        _exit(2);
    }
    close(output[1]);
    char version[4096] = {0};
    size_t used = 0;
    while (used < sizeof(version) - 1) {
        ssize_t count = read(output[0], version + used, sizeof(version) - 1 - used);
        if (count < 0 && errno == EINTR) continue;
        if (count < 0) return 2;
        if (!count) break;
        used += (size_t)count;
    }
    close(output[0]);
    int status;
    if (used == sizeof(version) - 1 || waitpid(child, &status, 0) != child ||
        !WIFEXITED(status) || WEXITSTATUS(status) != 0 || !strstr(version, "2.4.2")) return 2;
    int fd = socket(AF_VSOCK, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) return 2;
    struct timeval timeout = { .tv_sec = 5 };
    if (setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) ||
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof(timeout))) return 2;
    struct sockaddr_vm host = { .svm_family = AF_VSOCK, .svm_port = 4050, .svm_cid = VMADDR_CID_HOST };
    if (connect(fd, (struct sockaddr *)&host, sizeof(host))) return 2;
    char request[] = "codebadger-runtime-check-2.4.2";
    uint8_t header[4] = { sizeof(request) - 1, 0, 0, 0 };
    char response[sizeof(request) - 1];
    if (exact(fd, header, 4, 1) || exact(fd, request, sizeof(request) - 1, 1) ||
        exact(fd, header, 4, 0) || header[0] != sizeof(response) || header[1] || header[2] || header[3] ||
        exact(fd, response, sizeof(response), 0) || memcmp(response, request, sizeof(response))) return 2;
    char ack[] = "verified";
    header[0] = sizeof(ack) - 1;
    if (exact(fd, header, 4, 1) || exact(fd, ack, sizeof(ack) - 1, 1)) return 2;
    shutdown(fd, SHUT_WR);
    close(fd);
    return 0;
}
