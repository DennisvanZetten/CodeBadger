#import <Foundation/Foundation.h>
#import <xpc/xpc.h>
#import "XpcIdentity.h"
#include <string.h>
#include <sys/event.h>
#include <unistd.h>
#include <sys/socket.h>
#include <sys/un.h>
extern int codebadger_endpoint_identity(NSData *data, int reportedPid);

// Called on a host worker, never main/UI thread. Each probe uses a fresh
// connection, one request, bounded wait and exact service-code identity.
__attribute__((visibility("default")))
int codebadger_xpc_probe(const char *bundle, int mode, int snapshotFd, int reviewFd, int providerFd, int controlFd, int *servicePid) {
    @autoreleasepool {
        if (bundle == NULL || servicePid == NULL || mode < 0 || mode > 21) return 1;
        *servicePid = 0;
        NSString *requirement = CBRequirement([NSString stringWithUTF8String:bundle]);
        if (requirement == nil) return 2;
        if (mode == 1) requirement = @"identifier \"com.local.codebadger.wrong-peer\"";
        if (mode == 4) requirement = @"identifier \"com.local.codebadger.sandbox-xpc-probe\" and certificate leaf = H\"0000000000000000000000000000000000000000\"";
        dispatch_queue_t queue = dispatch_queue_create("codebadger.xpc-probe", DISPATCH_QUEUE_SERIAL);
        xpc_connection_t peer = xpc_connection_create("com.local.codebadger.sandbox-xpc-probe", queue);
        if (peer == NULL) return 3;
        if (xpc_connection_set_peer_code_signing_requirement(peer, requirement.UTF8String) != 0) { xpc_connection_cancel(peer); return 4; }
        xpc_connection_set_event_handler(peer, ^(xpc_object_t event) { (void)event; });
        xpc_connection_resume(peer);
        int ownedMonitor = -1;
        int ownedSocket = -1;
        pid_t ownedPid = 0;
        if (mode == 18) {
            dispatch_semaphore_t bootstrapDone = dispatch_semaphore_create(0);
            __block int socket = -1;
            __block pid_t bootstrapPid = 0;
            xpc_object_t bootstrap = xpc_dictionary_create(NULL, NULL, 0);
            xpc_dictionary_set_data(bootstrap, "payload", "owned", 5);
            xpc_dictionary_set_uint64(bootstrap, "sequence", 1);
            xpc_dictionary_set_string(bootstrap, "operation", "supervisor-socket-identity");
            xpc_connection_send_message_with_reply(peer, bootstrap, queue, ^(xpc_object_t reply) {
                if (xpc_get_type(reply) == XPC_TYPE_DICTIONARY) {
                    __block size_t fields = 0;
                    xpc_dictionary_apply(reply, ^bool(const char *key, xpc_object_t value) { (void)key; (void)value; fields++; return true; });
                    size_t length = 0;
                    const void *data = xpc_dictionary_get_data(reply, "payload", &length);
                    uint64_t reported = xpc_dictionary_get_uint64(reply, "pid");
                    if (fields == 4 && data != NULL && length == 5 && memcmp(data, "owned", 5) == 0 &&
                        xpc_dictionary_get_uint64(reply, "sequence") == 1 && reported > 0 && reported <= INT_MAX) {
                        socket = xpc_dictionary_dup_fd(reply, "identitySocket");
                        bootstrapPid = (pid_t)reported;
                    }
                }
                dispatch_semaphore_signal(bootstrapDone);
            });
            if (dispatch_semaphore_wait(bootstrapDone, dispatch_time(DISPATCH_TIME_NOW, 15 * NSEC_PER_SEC)) != 0) {
                xpc_connection_cancel(peer); return 80;
            }
            dispatch_sync(queue, ^{});
            ownedSocket = socket;
            socklen_t size = sizeof(ownedPid);
            if (ownedSocket < 0 || getsockopt(ownedSocket, SOL_LOCAL, LOCAL_PEERPID, &ownedPid, &size) != 0 || ownedPid <= 0 ||
                ownedPid != bootstrapPid || size != sizeof(ownedPid)) {
                if (ownedSocket >= 0) close(ownedSocket);
                xpc_connection_cancel(peer); return 81;
            }
            ownedMonitor = kqueue();
            struct kevent watch;
            EV_SET(&watch, (uintptr_t)ownedPid, EVFILT_PROC, EV_ADD | EV_ENABLE | EV_ONESHOT, NOTE_EXIT, 0, NULL);
            if (ownedMonitor < 0 || kevent(ownedMonitor, &watch, 1, NULL, 0, NULL) != 0) {
                if (ownedMonitor >= 0) close(ownedMonitor);
                close(ownedSocket); xpc_connection_cancel(peer); return 82;
            }
        }
        xpc_object_t request = xpc_dictionary_create(NULL, NULL, 0);
        const char *payload = "codebadger bounded fixture";
        xpc_dictionary_set_data(request, "payload", payload, strlen(payload));
        xpc_dictionary_set_uint64(request, "sequence", mode == 18 ? 2 : mode == 2 ? 9 : 1);
        xpc_dictionary_set_string(request, "operation", mode == 21 ? "supervisor-socket-identity" : mode == 20 ? "supervisor-endpoint" : mode == 19 ? "watch-supervisor" : mode == 18 ? "worker-control" : mode == 17 ? "worker-provider" : mode == 16 ? "worker-review" : mode == 15 ? "worker-workspace" : mode == 14 ? "worker-vm-eof" : mode == 13 ? "worker-vm" : mode == 12 ? "supervisor-crash" : mode == 11 ? "worker-lifecycle" : mode == 10 ? "worker-disconnect" : mode == 9 ? "worker" : mode == 8 ? "supervise" : mode == 3 ? "stop" : "echo");
        if (mode >= 15 && mode <= 18) {
            if (snapshotFd < 0) { xpc_connection_cancel(peer); return 1; }
            xpc_dictionary_set_fd(request, "snapshot", snapshotFd);
            if (mode >= 16) {
                if (reviewFd < 0) { xpc_connection_cancel(peer); return 1; }
                xpc_dictionary_set_fd(request, "review", reviewFd);
                if (mode >= 17) {
                    if (providerFd < 0) { xpc_connection_cancel(peer); return 1; }
                    xpc_dictionary_set_fd(request, "provider", providerFd);
                    if (mode == 18) {
                        if (controlFd < 0) { xpc_connection_cancel(peer); return 1; }
                        xpc_dictionary_set_fd(request, "control", controlFd);
                    }
                }
            }
        }
        if (mode == 5) xpc_dictionary_set_bool(request, "unexpected", true);
        if (mode == 6) {
            NSMutableData *oversized = [NSMutableData dataWithLength:65537];
            xpc_dictionary_set_data(request, "payload", oversized.bytes, oversized.length);
        }
        dispatch_semaphore_t done = dispatch_semaphore_create(0);
        __block int result = 5;
        __block int pid = 0;
        __block int supervisorWatch = -1;
        __block NSData *endpointBytes = nil;
        __block int identitySocket = -1;
        xpc_connection_send_message_with_reply(peer, request, queue, ^(xpc_object_t reply) {
            if (reply == XPC_ERROR_PEER_CODE_SIGNING_REQUIREMENT) result = 10;
            else if (xpc_get_type(reply) == XPC_TYPE_ERROR) result = 11;
            else if (xpc_get_type(reply) == XPC_TYPE_DICTIONARY) {
                __block size_t fields = 0;
                xpc_dictionary_apply(reply, ^bool(const char *key, xpc_object_t value) { (void)key; (void)value; fields++; return true; });
                size_t length = 0;
                const void *bytes = xpc_dictionary_get_data(reply, "payload", &length);
                // Public peer-PID accessor is unavailable on Catalyst. This
                // self-reported PID is diagnostic text only, never authority
                // to signal a process or claim confirmed termination.
                uint64_t reported = xpc_dictionary_get_uint64(reply, "pid");
                pid = reported > 0 && reported <= INT_MAX ? (int)reported : 0;
                if ((fields == (mode == 19 ? 5 : mode >= 8 ? 4 : 3) || (mode == 19 && fields == 4)) && bytes != NULL && length == strlen(payload) && memcmp(bytes, payload, length) == 0 &&
                    xpc_get_type(xpc_dictionary_get_value(reply, "sequence")) == XPC_TYPE_UINT64 &&
                    xpc_get_type(xpc_dictionary_get_value(reply, "pid")) == XPC_TYPE_UINT64 &&
                    xpc_dictionary_get_uint64(reply, "sequence") == (mode == 18 ? 2 : 1) && pid > 0 &&
                    xpc_dictionary_get_uint64(reply, "pid") == (uint64_t)pid) {
                    result = 0;
                    if (mode == 21) {
                        identitySocket = xpc_dictionary_dup_fd(reply, "identitySocket");
                        result = identitySocket >= 0 ? 0 : 76;
                    } else if (mode == 20) {
                        size_t size = 0;
                        const void *data = xpc_dictionary_get_data(reply, "endpoint", &size);
                        if (xpc_dictionary_get_uint64(reply, "endpointFailure") == 75) result = 75;
                        else if (data == NULL || size == 0 || size > 16384) result = 70;
                        else endpointBytes = [NSData dataWithBytes:data length:size];
                    } else if (mode == 19) {
                        if (xpc_dictionary_get_uint64(reply, "watchResult") != 0) result = 60;
                        else {
                            supervisorWatch = xpc_dictionary_dup_fd(reply, "watch");
                            result = supervisorWatch >= 0 ? 0 : 62;
                        }
                    } else if (mode >= 8) {
                        xpc_object_t supervision = xpc_dictionary_get_value(reply, "supervision");
                        result = supervision != NULL && xpc_get_type(supervision) == XPC_TYPE_UINT64
                            ? (int)xpc_dictionary_get_uint64(reply, "supervision") : 5;
                    }
                }
            }
            dispatch_semaphore_signal(done);
        });
        if (dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, (mode == 11 || mode >= 16 ? 95 : mode >= 8 ? 70 : 10) * NSEC_PER_SEC)) != 0) {
            if (ownedMonitor >= 0) close(ownedMonitor);
            if (ownedSocket >= 0) close(ownedSocket);
            xpc_connection_cancel(peer);
            return 12;
        }
        // Synchronize with the callback before reading its results.
        dispatch_sync(queue, ^{});
        *servicePid = pid;
        if (mode == 18) {
            if ((result == 0 || result == 55) && pid == ownedPid) {
                xpc_object_t finish = xpc_dictionary_create(NULL, NULL, 0);
                xpc_dictionary_set_data(finish, "payload", payload, strlen(payload));
                xpc_dictionary_set_uint64(finish, "sequence", 3);
                xpc_dictionary_set_string(finish, "operation", "exit-supervisor");
                xpc_connection_send_message(peer, finish);
                struct timespec timeout = {5, 0};
                struct kevent event;
                int count = kevent(ownedMonitor, NULL, 0, &event, 1, &timeout);
                if (!(count == 1 && event.ident == (uintptr_t)ownedPid && event.filter == EVFILT_PROC &&
                    (event.fflags & NOTE_EXIT) != 0 && (event.flags & EV_ERROR) == 0)) result = 83;
            } else if (result == 0 || result == 55) result = 84;
            close(ownedMonitor); close(ownedSocket);
        }
        if (mode == 21 && result == 0) {
            pid_t kernelPid = 0;
            socklen_t size = sizeof(kernelPid);
            if (getsockopt(identitySocket, SOL_LOCAL, LOCAL_PEERPID, &kernelPid, &size) != 0 || size != sizeof(kernelPid) || kernelPid <= 0 || kernelPid != pid) result = 77;
            else {
                int monitor = kqueue();
                struct kevent watch;
                EV_SET(&watch, (uintptr_t)kernelPid, EVFILT_PROC, EV_ADD | EV_ENABLE | EV_ONESHOT, NOTE_EXIT, 0, NULL);
                if (monitor < 0 || kevent(monitor, &watch, 1, NULL, 0, NULL) != 0) result = 78;
                else {
                    xpc_object_t stop = xpc_dictionary_create(NULL, NULL, 0);
                    xpc_dictionary_set_data(stop, "payload", payload, strlen(payload));
                    xpc_dictionary_set_uint64(stop, "sequence", 2);
                    xpc_dictionary_set_string(stop, "operation", "exit-supervisor");
                    xpc_connection_send_message(peer, stop);
                    struct timespec timeout = {5, 0};
                    struct kevent event;
                    int count = kevent(monitor, NULL, 0, &event, 1, &timeout);
                    result = count == 1 && event.ident == (uintptr_t)kernelPid && event.filter == EVFILT_PROC &&
                        (event.fflags & NOTE_EXIT) != 0 && (event.flags & EV_ERROR) == 0 ? 0 : 79;
                }
                if (monitor >= 0) close(monitor);
            }
        }
        if (identitySocket >= 0) close(identitySocket);
        if (mode == 20 && result == 0) result = codebadger_endpoint_identity(endpointBytes, pid);
        if (mode == 19 && result == 0) {
            xpc_object_t stop = xpc_dictionary_create(NULL, NULL, 0);
            xpc_dictionary_set_data(stop, "payload", payload, strlen(payload));
            xpc_dictionary_set_uint64(stop, "sequence", 2);
            xpc_dictionary_set_string(stop, "operation", "exit-supervisor");
            xpc_connection_send_message(peer, stop);
            struct timespec timeout = {5, 0};
            struct kevent event;
            int count = kevent(supervisorWatch, NULL, 0, &event, 1, &timeout);
            result = count == 1 && event.ident == (uintptr_t)pid && event.filter == EVFILT_PROC &&
                (event.fflags & NOTE_EXIT) != 0 && (event.flags & EV_ERROR) == 0 ? 0 : 63;
        }
        if (supervisorWatch >= 0) close(supervisorWatch);
        if (mode == 7 && result == 0) {
            // Observe only; never signal a self-reported PID. This registration
            // probes API support, NOT binding to the authenticated XPC peer.
            int monitor = kqueue();
            if (monitor < 0) { xpc_connection_cancel(peer); return 20; }
            struct kevent watch;
            EV_SET(&watch, (uintptr_t)pid, EVFILT_PROC, EV_ADD | EV_ENABLE | EV_ONESHOT, NOTE_EXIT, 0, NULL);
            if (kevent(monitor, &watch, 1, NULL, 0, NULL) != 0) {
                int failure = errno;
                close(monitor); xpc_connection_cancel(peer);
                NSLog(@"CB_XPC_EXIT_WATCH_REFUSED errno=%d", failure);
                return 21;
            }
            // SecCodeCopyGuestWithAttributes is absent from the public Catalyst
            // SDK. Therefore PID-to-authenticated-peer binding cannot be
            // validated here. Never act on this PID or downgrade the barrier.
            close(monitor); xpc_connection_cancel(peer); return 22;
        }
        xpc_connection_cancel(peer);
        return result;
    }
}
