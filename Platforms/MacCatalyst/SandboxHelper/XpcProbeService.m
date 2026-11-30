#import <Foundation/Foundation.h>
#import <xpc/xpc.h>
#include <unistd.h>
#include <sys/event.h>
#include <sys/socket.h>
extern int codebadger_verify_isolation(void);
extern void codebadger_supervisor_probe(void (^completion)(int));
extern int codebadger_worker_supervision(int fault, int snapshotFd, int reviewFd, int providerFd, int controlFd);

static NSString *requirement;
static NSLock *workerGate;
extern NSData *codebadger_supervisor_endpoint(void);
static void acceptPeer(xpc_connection_t peer) {
            NSLog(@"CB_XPC_ACCEPT");
            if (xpc_connection_set_peer_code_signing_requirement(peer, requirement.UTF8String) != 0) { xpc_connection_cancel(peer); return; }
            __block uint64_t next = 1;
            __block BOOL stopped = NO;
            __block int selfWatch = -1;
            __block int identitySocket = -1;
            __block BOOL ownedSession = NO;
            __block BOOL workerEnded = NO;
            xpc_connection_set_event_handler(peer, ^(xpc_object_t message) {
                if (xpc_get_type(message) == XPC_TYPE_ERROR) {
                    if (selfWatch >= 0) { close(selfWatch); selfWatch = -1; }
                    if (identitySocket >= 0) { close(identitySocket); identitySocket = -1; }
                    return;
                }
                if (xpc_get_type(message) != XPC_TYPE_DICTIONARY) { xpc_connection_cancel(peer); return; }
                size_t length = 0;
                const void *payload = xpc_dictionary_get_data(message, "payload", &length);
                uint64_t sequence = xpc_dictionary_get_uint64(message, "sequence");
                const char *operation = xpc_dictionary_get_string(message, "operation");
                __block size_t fields = 0;
                xpc_dictionary_apply(message, ^bool(const char *key, xpc_object_t value) { (void)key; (void)value; fields++; return true; });
                BOOL stop = operation != NULL && strcmp(operation, "stop") == 0;
                BOOL supervise = operation != NULL && strcmp(operation, "supervise") == 0;
                BOOL worker = operation != NULL && strcmp(operation, "worker") == 0;
                BOOL workerDisconnect = operation != NULL && strcmp(operation, "worker-disconnect") == 0;
                BOOL lifecycle = operation != NULL && strcmp(operation, "worker-lifecycle") == 0;
                BOOL crash = operation != NULL && strcmp(operation, "supervisor-crash") == 0;
                BOOL vm = operation != NULL && strcmp(operation, "worker-vm") == 0;
                BOOL vmEof = operation != NULL && strcmp(operation, "worker-vm-eof") == 0;
                BOOL controlling = operation != NULL && strcmp(operation, "worker-control") == 0;
                BOOL providing = controlling || (operation != NULL && strcmp(operation, "worker-provider") == 0);
                BOOL review = providing || (operation != NULL && strcmp(operation, "worker-review") == 0);
                BOOL workspace = review || (operation != NULL && strcmp(operation, "worker-workspace") == 0);
                BOOL watchSelf = operation != NULL && strcmp(operation, "watch-supervisor") == 0;
                BOOL exitSelf = operation != NULL && strcmp(operation, "exit-supervisor") == 0;
                BOOL endpointRequest = operation != NULL && strcmp(operation, "supervisor-endpoint") == 0;
                BOOL socketIdentity = operation != NULL && strcmp(operation, "supervisor-socket-identity") == 0;
                if (stopped && !(exitSelf && ownedSession && workerEnded)) { xpc_connection_cancel(peer); return; }
                if (fields != (controlling ? 7 : providing ? 6 : review ? 5 : workspace ? 4 : 3) || xpc_get_type(xpc_dictionary_get_value(message, "sequence")) != XPC_TYPE_UINT64 ||
                    sequence != next || next > 8 || payload == NULL || length > 65536 ||
                    operation == NULL || (!socketIdentity && !endpointRequest && !watchSelf && !exitSelf && !stop && !supervise && !worker && !workerDisconnect && !lifecycle && !crash && !vm && !vmEof && !workspace && strcmp(operation, "echo") != 0)) { xpc_connection_cancel(peer); return; }
                next++;
                if (exitSelf) {
                    if (ownedSession) {
                        BOOL ended;
                        @synchronized(workerGate) { ended = workerEnded; }
                        if (!ended) { xpc_connection_cancel(peer); return; }
                    } else if ((selfWatch < 0 && identitySocket < 0) || ![workerGate tryLock]) { xpc_connection_cancel(peer); return; }
                    // Dedicated probe only; no worker session may be active.
                    exit(0);
                }
                xpc_object_t reply = xpc_dictionary_create_reply(message);
                if (reply == NULL) { xpc_connection_cancel(peer); return; }
                xpc_dictionary_set_data(reply, "payload", payload, length);
                xpc_dictionary_set_uint64(reply, "sequence", sequence);
                xpc_dictionary_set_uint64(reply, "pid", (uint64_t)getpid());
                if (socketIdentity) {
                    int pair[2];
                    // Fixed owned-session bootstrap acquires the service gate
                    // before the host registers its OS-bound process watch.
                    ownedSession = length == 5 && memcmp(payload, "owned", 5) == 0;
                    if (ownedSession && ![workerGate tryLock]) { xpc_connection_cancel(peer); return; }
                    if (identitySocket >= 0 || socketpair(AF_UNIX, SOCK_STREAM, 0, pair) != 0) { xpc_connection_cancel(peer); return; }
                    identitySocket = pair[0];
                    xpc_dictionary_set_fd(reply, "identitySocket", pair[1]);
                    xpc_connection_send_message(peer, reply);
                    close(pair[1]);
                    return;
                }
                if (endpointRequest) {
                    NSData *endpoint = codebadger_supervisor_endpoint();
                    if (endpoint.length == 0 || endpoint.length > 16384) {
                        xpc_dictionary_set_uint64(reply, "endpointFailure", 75);
                        xpc_connection_send_message(peer, reply);
                        return;
                    }
                    xpc_dictionary_set_data(reply, "endpoint", endpoint.bytes, endpoint.length);
                    xpc_connection_send_message(peer, reply);
                    return;
                }
                if (watchSelf) {
                    if (selfWatch >= 0) { xpc_connection_cancel(peer); return; }
                    selfWatch = kqueue();
                    struct kevent event;
                    EV_SET(&event, (uintptr_t)getpid(), EVFILT_PROC, EV_ADD | EV_ENABLE | EV_ONESHOT, NOTE_EXIT, 0, NULL);
                    int result = selfWatch < 0 ? 60 : kevent(selfWatch, &event, 1, NULL, 0, NULL) != 0 ? 61 : 0;
                    xpc_dictionary_set_uint64(reply, "watchResult", (uint64_t)result);
                    if (result == 0) xpc_dictionary_set_fd(reply, "watch", selfWatch);
                    xpc_connection_send_message(peer, reply);
                    return;
                }
                if (worker || workerDisconnect || lifecycle || crash || vm || vmEof || workspace) {
                    stopped = YES;
                    dispatch_async(dispatch_get_global_queue(QOS_CLASS_UTILITY, 0), ^{
                        if (!ownedSession && ![workerGate tryLock]) {
                            xpc_dictionary_set_uint64(reply, "supervision", 50);
                            xpc_connection_send_message(peer, reply);
                            return;
                        }
                        int result;
                        if (lifecycle) {
                            result = 0;
                            // No retries of a failed start. Separate synthetic
                            // calls must each have the exact expected outcome.
                            int beforeReady = codebadger_worker_supervision(2, -1, -1, -1, -1);
                            int beforeWatch = beforeReady == 44 ? codebadger_worker_supervision(3, -1, -1, -1, -1) : -1;
                            int first = beforeWatch == 48 ? codebadger_worker_supervision(0, -1, -1, -1, -1) : -1;
                            int eof = first == 0 ? codebadger_worker_supervision(4, -1, -1, -1, -1) : -1;
                            int restart = eof == 0 ? codebadger_worker_supervision(0, -1, -1, -1, -1) : -1;
                            NSLog(@"CB_WORKER_LIFECYCLE beforeReady=%d beforeWatch=%d first=%d eof=%d restart=%d", beforeReady, beforeWatch, first, eof, restart);
                            if (beforeReady != 44 || beforeWatch != 48 || first != 0 || eof != 0 || restart != 0) result = 49;
                        } else {
                            int fd = workspace ? xpc_dictionary_dup_fd(message, "snapshot") : -1;
                            int output = review ? xpc_dictionary_dup_fd(message, "review") : -1;
                            int provider = providing ? xpc_dictionary_dup_fd(message, "provider") : -1;
                            int control = controlling ? xpc_dictionary_dup_fd(message, "control") : -1;
                            result = (workspace && fd < 0) || (review && output < 0) || (providing && provider < 0) || (controlling && control < 0) ? 54 : codebadger_worker_supervision(controlling ? 11 : providing ? 10 : review ? 9 : workspace ? 8 : vmEof ? 7 : vm ? 6 : crash ? 5 : workerDisconnect ? 1 : 0, fd, output, provider, control);
                            if (fd >= 0) close(fd);
                            if (output >= 0) close(output);
                            if (provider >= 0) close(provider);
                            if (control >= 0) close(control);
                        }
                        // Keep the fence for this service lifetime if cleanup
                        // is unknown. Never allow a racing restart after failure.
                        // Intentional lifecycle faults are experimental only;
                        // production may not exempt unknown early death.
                        if (ownedSession) { @synchronized(workerGate) { workerEnded = result == 0 || result == 55; } }
                        else if (result == 0) [workerGate unlock];
                        xpc_dictionary_set_uint64(reply, "supervision", (uint64_t)result);
                        xpc_connection_send_message(peer, reply);
                    });
                    return;
                }
                if (supervise) {
                    // Synthetic probe owns no general session. Prevent overlap
                    // on this connection; do not count reply as supervisor exit.
                    stopped = YES;
                    dispatch_async(dispatch_get_main_queue(), ^{
                        codebadger_supervisor_probe(^(int result) {
                            xpc_dictionary_set_uint64(reply, "supervision", (uint64_t)result);
                            xpc_connection_send_message(peer, reply);
                        });
                    });
                    return;
                }
                xpc_connection_send_message(peer, reply);
                if (stop) {
                    stopped = YES;
                    // Protocol stop only: no VM exists. A future owner must
                    // separately prove exit after VM stop.
                    // Do not exit at send-barrier: XPC may still be validating
                    // the service identity before accepting the queued reply.
                    // This probe proves stop protocol refusal, NOT process exit.
                }
            });
            xpc_connection_resume(peer);
}

// Synthetic, bounded runtime probe only. No VM, paths, model or key operations.
int main(void) {
    @autoreleasepool {
        if (codebadger_verify_isolation() != 1) return 2;
        workerGate = [NSLock new];
        NSString *hash = [[NSBundle mainBundle] objectForInfoDictionaryKey:@"CodeBadgerXpcCertificateSha1"];
        if (hash.length != 40 || [hash rangeOfCharacterFromSet:[[NSCharacterSet characterSetWithCharactersInString:@"0123456789abcdef"] invertedSet]].location != NSNotFound) {
            NSLog(@"CB_XPC_PARENT_TRUST_UNAVAILABLE");
            return 2;
        }
        requirement = [NSString stringWithFormat:@"identifier \"com.local.codebadger\" and certificate leaf = H\"%@\"", hash];
        if (requirement == nil) return 2;
        NSLog(@"CB_XPC_READY");
        xpc_main(acceptPeer);
    }
}
