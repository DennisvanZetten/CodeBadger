#import <Foundation/Foundation.h>
#import <xpc/xpc.h>
#include <unistd.h>
#include <stdatomic.h>
#include <sys/stat.h>
#include <sys/socket.h>
#include <fcntl.h>
extern int codebadger_worker_limits(void);
extern void codebadger_worker_provider_start(int fd, int output, int provider, void (*callback)(int, void *), void *context);
extern void codebadger_worker_control_start(int fd, int output, int provider, int control, void (*callback)(int, void *), void *context);
extern void codebadger_worker_workspace_start(int fd, void (*callback)(int, void *), void *context);
extern void codebadger_worker_review_start(int fd, int output, void (*callback)(int, void *), void *context);
static int snapshotFd = -1;
static int reviewFd = -1;
static int providerFd = -1;
static int controlFd = -1;
extern int codebadger_verify_isolation(void);
extern void codebadger_worker_vm_start(void (*callback)(int, void *), void *context);
extern void codebadger_worker_vm_stop(void);
extern void codebadger_worker_vm_prepare_stop(void (*callback)(int, void *), void *context);
static atomic_bool vmStopped;
static void vmReady(int result, void *context) {
    if (snapshotFd >= 0) { close(snapshotFd); snapshotFd = -1; }
    xpc_object_t reply = (__bridge_transfer xpc_object_t)context;
    xpc_dictionary_set_uint64(reply, "vm", (uint64_t)result);
    xpc_connection_send_message(xpc_dictionary_get_remote_connection(reply), reply);
}
static void vmStopReady(int result, void *context) {
    xpc_object_t reply = (__bridge_transfer xpc_object_t)context;
    vmStopped = result == 0;
    if (reviewFd >= 0) { close(reviewFd); reviewFd = -1; }
    if (providerFd >= 0) { close(providerFd); providerFd = -1; }
    if (controlFd >= 0) { close(controlFd); controlFd = -1; }
    xpc_dictionary_set_uint64(reply, "stopped", (uint64_t)result);
    xpc_connection_send_message(xpc_dictionary_get_remote_connection(reply), reply);
}
static NSString *expected;
static NSLock *ownership;
static void acceptWorkerPeer(xpc_connection_t peer) {
    if (xpc_connection_set_peer_code_signing_requirement(peer, expected.UTF8String) != 0) { xpc_connection_cancel(peer); return; }
    __block BOOL ready = NO;
    __block BOOL intentionalDisconnect = NO;
    __block NSString *session = nil;
    __block BOOL vmActive = NO;
    xpc_connection_set_event_handler(peer, ^(xpc_object_t message) {
        if (xpc_get_type(message) == XPC_TYPE_ERROR) {
            // Supervisor loss cancels the worker; the fault-injection disconnect
            // deliberately remains alive to test false termination detection.
            if (ready && !intentionalDisconnect) {
                if (vmActive) codebadger_worker_vm_stop(); else exit(2);
            }
            return;
        }
        if (xpc_get_type(message) != XPC_TYPE_DICTIONARY) { xpc_connection_cancel(peer); return; }
        __block size_t fields = 0;
        xpc_dictionary_apply(message, ^bool(const char *key, xpc_object_t value) { (void)key; (void)value; fields++; return true; });
        const char *operation = xpc_dictionary_get_string(message, "operation");
        const char *requested = xpc_dictionary_get_string(message, "session");
        NSString *binding = requested == NULL ? nil : [NSString stringWithUTF8String:requested];
        BOOL controlling = operation != NULL && strcmp(operation, "control-start") == 0;
        BOOL providing = controlling || (operation != NULL && strcmp(operation, "provider-start") == 0);
        BOOL reviewing = providing || (operation != NULL && strcmp(operation, "review-start") == 0);
        BOOL importing = reviewing || (operation != NULL && strcmp(operation, "workspace-start") == 0);
        if (fields != (controlling ? 6 : providing ? 5 : reviewing ? 4 : importing ? 3 : 2) || operation == NULL || binding.length != 36 || [[NSUUID alloc] initWithUUIDString:binding] == nil ||
            (session != nil && ![binding isEqualToString:session])) { xpc_connection_cancel(peer); return; }
        if (!ready && strcmp(operation, "die-before-ready") == 0) {
            exit(2);
        } else if (!ready && strcmp(operation, "ready") == 0) {
            if (![ownership tryLock]) { xpc_connection_cancel(peer); return; }
            session = binding;
            ready = YES;
            xpc_object_t reply = xpc_dictionary_create_reply(message);
            if (reply == NULL) { xpc_connection_cancel(peer); return; }
            xpc_dictionary_set_bool(reply, "ready", true);
            xpc_dictionary_set_string(reply, "session", session.UTF8String);
            xpc_connection_send_message(peer, reply);
        } else if (ready && !vmActive && (strcmp(operation, "vm-start") == 0 || importing)) {
            xpc_object_t reply = xpc_dictionary_create_reply(message);
            if (reply == NULL) { xpc_connection_cancel(peer); return; }
            vmActive = YES;
            if (importing) {
                snapshotFd = xpc_dictionary_dup_fd(message, "snapshot");
                struct stat info;
                if (snapshotFd < 0 || fstat(snapshotFd, &info) != 0 || !S_ISREG(info.st_mode) || info.st_nlink != 0 ||
                    info.st_size <= 0 ||
                    (fcntl(snapshotFd, F_GETFL) & O_ACCMODE) != O_RDONLY || lseek(snapshotFd, 0, SEEK_SET) != 0) {
                    if (snapshotFd >= 0) close(snapshotFd);
                    snapshotFd = -1; xpc_connection_cancel(peer); return;
                }
                uint8_t header[20];
                uint32_t count = 0, fileLimit = 0, totalLimit = 0;
                if (pread(snapshotFd, header, sizeof(header), 0) != sizeof(header) ||
                    memcmp(header, "CBWS0001", 8) != 0) { close(snapshotFd); snapshotFd = -1; xpc_connection_cancel(peer); return; }
                for (int i = 0; i < 4; i++) {
                    count |= (uint32_t)header[8 + i] << (8 * i);
                    fileLimit |= (uint32_t)header[12 + i] << (8 * i);
                    totalLimit |= (uint32_t)header[16 + i] << (8 * i);
                }
                int64_t maximum = (int64_t)totalLimit + 28 + (int64_t)count * 1032;
                if (!count || count > 10000 || !fileLimit || fileLimit > 512u * 1024 * 1024 ||
                    !totalLimit || totalLimit > 2048u * 1024 * 1024 || info.st_size > maximum) {
                    close(snapshotFd); snapshotFd = -1; xpc_connection_cancel(peer); return;
                }
                if (reviewing) {
                    reviewFd = xpc_dictionary_dup_fd(message, "review");
                    if (reviewFd < 0 || fstat(reviewFd, &info) != 0 || !S_ISREG(info.st_mode) || info.st_nlink != 0 || info.st_size != 0) {
                        if (reviewFd >= 0) close(reviewFd);
                        reviewFd = -1; xpc_connection_cancel(peer); return;
                    }
                    if (providing) {
                        providerFd = xpc_dictionary_dup_fd(message, "provider");
                        if (providerFd < 0 || fstat(providerFd, &info) != 0 || !S_ISSOCK(info.st_mode)) {
                            if (providerFd >= 0) close(providerFd);
                            providerFd = -1; xpc_connection_cancel(peer); return;
                        }
                        if (controlling) {
                            controlFd = xpc_dictionary_dup_fd(message, "control");
                            if (controlFd < 0 || fstat(controlFd, &info) != 0 || !S_ISSOCK(info.st_mode)) {
                                if (controlFd >= 0) close(controlFd);
                                controlFd = -1; xpc_connection_cancel(peer); return;
                            }
                            codebadger_worker_control_start(snapshotFd, reviewFd, providerFd, controlFd, vmReady, (__bridge_retained void *)reply);
                        } else codebadger_worker_provider_start(snapshotFd, reviewFd, providerFd, vmReady, (__bridge_retained void *)reply);
                    } else codebadger_worker_review_start(snapshotFd, reviewFd, vmReady, (__bridge_retained void *)reply);
                } else codebadger_worker_workspace_start(snapshotFd, vmReady, (__bridge_retained void *)reply);
            } else codebadger_worker_vm_start(vmReady, (__bridge_retained void *)reply);
        } else if (ready && vmActive && strcmp(operation, "vm-stop") == 0) {
            xpc_object_t reply = xpc_dictionary_create_reply(message);
            if (reply == NULL) { xpc_connection_cancel(peer); return; }
            codebadger_worker_vm_prepare_stop(vmStopReady, (__bridge_retained void *)reply);
        } else if (ready && strcmp(operation, "exit") == 0) {
            // No exit reply: supervisor must observe kernel NOTE_EXIT.
            if (vmActive && !vmStopped) codebadger_worker_vm_stop(); else exit(0);
        } else if (ready && strcmp(operation, "disconnect") == 0) {
            // Adversarial fixture: transport disappears while process remains.
            // A kernel exit barrier must NOT accept this as termination.
            intentionalDisconnect = YES;
            xpc_connection_cancel(peer);
        } else xpc_connection_cancel(peer);
    });
    xpc_connection_resume(peer);
}
int main(void) {
    @autoreleasepool {
        if (codebadger_verify_isolation() != 1) return 2;
        if (codebadger_worker_limits() != 1) return 2;
        ownership = [NSLock new];
        NSString *pin = [[NSBundle mainBundle] objectForInfoDictionaryKey:@"CodeBadgerXpcCertificateSha1"];
        if (pin.length != 40 || [pin rangeOfCharacterFromSet:[[NSCharacterSet characterSetWithCharactersInString:@"0123456789abcdef"] invertedSet]].location != NSNotFound) return 2;
        expected = [NSString stringWithFormat:@"identifier \"com.local.codebadger.sandbox-xpc-probe\" and certificate leaf = H\"%@\"", pin];
        // Fixed diagnostic cleanup deadline only, not host-confirmed revocation.
        dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 60 * NSEC_PER_SEC), dispatch_get_global_queue(QOS_CLASS_UTILITY, 0), ^{ codebadger_worker_vm_stop(); });
        xpc_main(acceptWorkerPeer);
    }
}
