#include <sys/socket.h>
#include <linux/vm_sockets.h>
#include <unistd.h>
#include <stdlib.h>
#include <signal.h>
#include <poll.h>
#include <sys/wait.h>
#include <errno.h>

// Fixed diagnostic executable and vsock port; no executable/path from caller.
int main(void) {
    signal(SIGPIPE, SIG_IGN);
    alarm(60);
    int fd = socket(AF_VSOCK, SOCK_STREAM, 0);
    if (fd < 0) return 2;
    struct sockaddr_vm host = { .svm_family = AF_VSOCK, .svm_port = 4055, .svm_cid = VMADDR_CID_HOST };
    if (connect(fd, (struct sockaddr *)&host, sizeof(host))) return 2;
    // libuv does not recognize AF_VSOCK as a supported Node stdio socket.
    // Use ordinary pipes for Node, with this native parent relaying bytes.
    int input[2], output[2];
    if (pipe(input) || pipe(output)) return 2;
    pid_t child = fork();
    if (child < 0) return 2;
    if (!child) {
        close(fd); close(input[1]); close(output[0]);
        if (dup2(input[0], STDIN_FILENO) < 0 || dup2(output[1], STDOUT_FILENO) < 0) _exit(2);
        close(input[0]); close(output[1]);
        #ifdef CODEBADGER_GENERAL_RUNNER
        if (chdir("/workspace")) _exit(2);
        execl("/codebadger/node", "node", "/codebadger/sdk-runner.mjs",
              "--session-config", "/codebadger/session-config.mjs",
              "--session-control", "/codebadger/session-control.mjs", (char *)0);
        #else
        if (setenv("CODEBADGER_SDK_CONTROL_CHECK", "1", 1)) _exit(2);
        execl("/codebadger/node", "node", "/codebadger/sdk-smoke.mjs", (char *)0);
        #endif
        _exit(2);
    }
    close(input[0]); close(output[1]);
    struct pollfd ready[2] = { { .fd = fd, .events = POLLIN }, { .fd = output[0], .events = POLLIN } };
    char buffer[8192];
    int result = 0;
    while (1) {
        if (poll(ready, 2, 60000) <= 0) { result = 2; break; }
        for (int i = 0; i < 2; i++) {
            if (!(ready[i].revents & (POLLIN | POLLHUP | POLLERR))) continue;
            ssize_t count = read(ready[i].fd, buffer, sizeof(buffer));
            if (count < 0 && errno == EINTR) continue;
            if (count <= 0) {
                if (!i) { close(input[1]); input[1] = -1; ready[0].fd = -1; }
                else goto finished;
                continue;
            }
            int target = i ? fd : input[1];
            ssize_t offset = 0;
            while (offset < count) {
                ssize_t n = write(target, buffer + offset, (size_t)(count - offset));
                if (n < 0 && errno == EINTR) continue;
                if (n <= 0) { result = 2; goto finished; }
                offset += n;
            }
        }
    }
finished:
    if (input[1] >= 0) close(input[1]);
    close(output[0]); close(fd);
    if (result) kill(child, SIGKILL);
    int status;
    if (waitpid(child, &status, 0) != child || !WIFEXITED(status) || WEXITSTATUS(status)) return 2;
    return result;
}
