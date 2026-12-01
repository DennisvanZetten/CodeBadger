#include <fcntl.h>
#include <unistd.h>
#include <sys/socket.h>
#include <netinet/in.h>
#include <errno.h>

// Opening a host directory does not read/create any host file. A local TCP attempt sends
// no application data and must be denied by the sandbox, not merely refused
// because no service is listening. This also catches inherited host privileges.
int codebadger_verify_isolation(void) {
    int directory = open("/Users/Shared", O_RDONLY | O_DIRECTORY | O_CLOEXEC);
    int files_denied = directory == -1 && (errno == EPERM || errno == EACCES);
    if (directory >= 0) close(directory);
    if (!files_denied) return 0;
    int fd = socket(AF_INET, SOCK_STREAM, 0);
    if (fd < 0) return 0;
    struct sockaddr_in address = {0};
    address.sin_len = sizeof(address);
    address.sin_family = AF_INET;
    address.sin_port = htons(9);
    address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    int result = connect(fd, (struct sockaddr *)&address, sizeof(address));
    int denied = result == -1 && (errno == EPERM || errno == EACCES);
    close(fd);
    return denied;
}
