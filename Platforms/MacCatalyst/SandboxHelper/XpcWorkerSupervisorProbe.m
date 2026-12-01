#import <Foundation/Foundation.h>
#import <xpc/xpc.h>
#include <sys/event.h>
#include <unistd.h>
#include <signal.h>
int codebadger_worker_supervision(int fault, int snapshotFd, int reviewFd, int providerFd, int controlFd) {
    NSString *pin = [[NSBundle mainBundle] objectForInfoDictionaryKey:@"CodeBadgerXpcCertificateSha1"];
    if (pin.length != 40) return 40;
    NSString *requirement = [NSString stringWithFormat:@"identifier \"com.local.codebadger.sandbox-xpc-worker\" and certificate leaf = H\"%@\"", pin];
    dispatch_queue_t queue = dispatch_queue_create("codebadger.worker.supervision", DISPATCH_QUEUE_SERIAL);
    xpc_connection_t worker = xpc_connection_create("com.local.codebadger.sandbox-xpc-worker", queue);
    if (worker == NULL) return 41;
    if (xpc_connection_set_peer_code_signing_requirement(worker, requirement.UTF8String) != 0) { xpc_connection_cancel(worker); return 42; }
    xpc_connection_set_event_handler(worker, ^(xpc_object_t event) { (void)event; });
    xpc_connection_resume(worker);
    dispatch_semaphore_t ready = dispatch_semaphore_create(0);
    __block pid_t pid = 0;
    NSString *session = NSUUID.UUID.UUIDString;
    xpc_object_t request = xpc_dictionary_create(NULL, NULL, 0);
    xpc_dictionary_set_string(request, "operation", fault == 2 ? "die-before-ready" : "ready");
    xpc_dictionary_set_string(request, "session", session.UTF8String);
    xpc_connection_send_message_with_reply(worker, request, queue, ^(xpc_object_t reply) {
        __block size_t fields = 0;
        if (xpc_get_type(reply) == XPC_TYPE_DICTIONARY) {
            xpc_dictionary_apply(reply, ^bool(const char *key, xpc_object_t value) { (void)key; (void)value; fields++; return true; });
            xpc_object_t value = xpc_dictionary_get_value(reply, "ready");
            const char *returned = xpc_dictionary_get_string(reply, "session");
            if (fields == 2 && returned != NULL && strcmp(returned, session.UTF8String) == 0 &&
                value != NULL && xpc_get_type(value) == XPC_TYPE_BOOL && xpc_bool_get_value(value)) pid = xpc_connection_get_pid(worker);
        }
        dispatch_semaphore_signal(ready);
    });
    // launchd imposes ~10s between short-lived service launches on this host.
    // One bounded attempt only; no retry or synthetic delay masks failure.
    if (dispatch_semaphore_wait(ready, dispatch_time(DISPATCH_TIME_NOW, 15 * NSEC_PER_SEC)) != 0) { xpc_connection_cancel(worker); return 43; }
    dispatch_sync(queue, ^{});
    if (pid <= 0) { xpc_connection_cancel(worker); return 44; }
    if (fault == 5) {
        // Genuine process failure of this diagnostic supervisor, not merely
        // cancellation of the worker connection. Never signal a reported PID.
        kill(getpid(), SIGKILL);
        _exit(2);
    }
    if (fault == 3) {
        // Force death before watch registration and wait for the transport
        // error. This is deliberately NOT confirmation of process exit.
        dispatch_semaphore_t gone = dispatch_semaphore_create(0);
        xpc_object_t early = xpc_dictionary_create(NULL, NULL, 0);
        xpc_dictionary_set_string(early, "operation", "exit");
        xpc_dictionary_set_string(early, "session", session.UTF8String);
        xpc_connection_send_message_with_reply(worker, early, queue, ^(xpc_object_t reply) {
            (void)reply; dispatch_semaphore_signal(gone);
        });
        dispatch_semaphore_wait(gone, dispatch_time(DISPATCH_TIME_NOW, 5 * NSEC_PER_SEC));
        xpc_connection_cancel(worker);
        return 48; // Unknown termination, even if process actually exited.
    }
    int monitor = kqueue();
    if (monitor < 0) { xpc_connection_cancel(worker); return 45; }
    struct kevent watch;
    EV_SET(&watch, (uintptr_t)pid, EVFILT_PROC, EV_ADD | EV_ENABLE | EV_ONESHOT, NOTE_EXIT, 0, NULL);
    if (kevent(monitor, &watch, 1, NULL, 0, NULL) != 0) { close(monitor); xpc_connection_cancel(worker); return 46; }
    if (fault >= 6) {
        dispatch_semaphore_t booted = dispatch_semaphore_create(0);
        __block BOOL valid = NO;
        xpc_object_t boot = xpc_dictionary_create(NULL, NULL, 0);
        xpc_dictionary_set_string(boot, "operation", fault == 11 ? "control-start" : fault == 10 ? "provider-start" : fault == 9 ? "review-start" : fault == 8 ? "workspace-start" : "vm-start");
        xpc_dictionary_set_string(boot, "session", session.UTF8String);
        if (fault >= 8) xpc_dictionary_set_fd(boot, "snapshot", snapshotFd);
        if (fault >= 9) xpc_dictionary_set_fd(boot, "review", reviewFd);
        if (fault >= 10) xpc_dictionary_set_fd(boot, "provider", providerFd);
        if (fault == 11) xpc_dictionary_set_fd(boot, "control", controlFd);
        xpc_connection_send_message_with_reply(worker, boot, queue, ^(xpc_object_t reply) {
            xpc_object_t value = xpc_get_type(reply) == XPC_TYPE_DICTIONARY ? xpc_dictionary_get_value(reply, "vm") : NULL;
            NSLog(@"CB_WORKER_BOOT_REPLY fault=%d result=%llu", fault, value != NULL ? xpc_uint64_get_value(value) : 999ULL);
            valid = value != NULL && xpc_get_type(value) == XPC_TYPE_UINT64 && xpc_uint64_get_value(value) == 0;
            dispatch_semaphore_signal(booted);
        });
        if (dispatch_semaphore_wait(booted, dispatch_time(DISPATCH_TIME_NOW, (fault >= 9 ? 65 : 35) * NSEC_PER_SEC)) != 0) {
            close(monitor); xpc_connection_cancel(worker); return 51;
        }
        dispatch_sync(queue, ^{});
        if (!valid) {
            // No review/success after provider failure. Observe actual worker
            // exit before reporting a canceled operation as terminated.
            xpc_connection_cancel(worker);
            struct timespec timeout = {15, 0};
            struct kevent event;
            int count = kevent(monitor, NULL, 0, &event, 1, &timeout);
            BOOL ended = count == 1 && event.ident == (uintptr_t)pid && event.filter == EVFILT_PROC &&
                (event.fflags & NOTE_EXIT) != 0 && (event.flags & EV_ERROR) == 0;
            close(monitor);
            return (fault == 10 || fault == 11) && ended ? 55 : 52;
        }
    }
    // No signal by PID. Fixed cooperative worker only; not malicious-peer proof.
    xpc_object_t stop = xpc_dictionary_create(NULL, NULL, 0);
    xpc_dictionary_set_string(stop, "operation", fault >= 6 ? "vm-stop" : fault == 1 ? "disconnect" : "exit");
    xpc_dictionary_set_string(stop, "session", session.UTF8String);
    if (fault == 4 || fault == 7) xpc_connection_cancel(worker); // Supervisor-EOF path.
    else if (fault == 6 || fault >= 8) {
        dispatch_semaphore_t stopped = dispatch_semaphore_create(0);
        __block BOOL clean = NO;
        xpc_connection_send_message_with_reply(worker, stop, queue, ^(xpc_object_t reply) {
            xpc_object_t value = xpc_get_type(reply) == XPC_TYPE_DICTIONARY ? xpc_dictionary_get_value(reply, "stopped") : NULL;
            clean = value != NULL && xpc_get_type(value) == XPC_TYPE_UINT64 && xpc_uint64_get_value(value) == 0;
            dispatch_semaphore_signal(stopped);
        });
        if (dispatch_semaphore_wait(stopped, dispatch_time(DISPATCH_TIME_NOW, 12 * NSEC_PER_SEC)) != 0) {
            close(monitor); xpc_connection_cancel(worker); return 53;
        }
        dispatch_sync(queue, ^{});
        if (!clean) { close(monitor); xpc_connection_cancel(worker); return 53; }
        xpc_object_t finish = xpc_dictionary_create(NULL, NULL, 0);
        xpc_dictionary_set_string(finish, "operation", "exit");
        xpc_dictionary_set_string(finish, "session", session.UTF8String);
        xpc_connection_send_message(worker, finish);
    } else xpc_connection_send_message(worker, stop);
    struct timespec timeout = {fault >= 6 ? 15 : 5, 0};
    struct kevent event;
    int count = kevent(monitor, NULL, 0, &event, 1, &timeout);
    BOOL observed = count == 1 && event.ident == (uintptr_t)pid && event.filter == EVFILT_PROC &&
        (event.fflags & NOTE_EXIT) != 0 && (event.flags & EV_ERROR) == 0;
    close(monitor);
    xpc_connection_cancel(worker);
    return observed ? 0 : 47;
}
