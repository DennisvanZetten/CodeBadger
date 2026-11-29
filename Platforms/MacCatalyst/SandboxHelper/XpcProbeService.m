#import <Foundation/Foundation.h>
#import <xpc/xpc.h>
#include <unistd.h>
extern int codebadger_verify_isolation(void);
extern void codebadger_supervisor_probe(void (^completion)(int));
extern int codebadger_worker_supervision(BOOL disconnectOnly);

static NSString *requirement;
static void acceptPeer(xpc_connection_t peer) {
            NSLog(@"CB_XPC_ACCEPT");
            if (xpc_connection_set_peer_code_signing_requirement(peer, requirement.UTF8String) != 0) { xpc_connection_cancel(peer); return; }
            __block uint64_t next = 1;
            __block BOOL stopped = NO;
            xpc_connection_set_event_handler(peer, ^(xpc_object_t message) {
                if (xpc_get_type(message) != XPC_TYPE_DICTIONARY || stopped) { xpc_connection_cancel(peer); return; }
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
                if (fields != 3 || xpc_get_type(xpc_dictionary_get_value(message, "sequence")) != XPC_TYPE_UINT64 ||
                    sequence != next || next > 8 || payload == NULL || length > 65536 ||
                    operation == NULL || (!stop && !supervise && !worker && !workerDisconnect && strcmp(operation, "echo") != 0)) { xpc_connection_cancel(peer); return; }
                next++;
                xpc_object_t reply = xpc_dictionary_create_reply(message);
                if (reply == NULL) { xpc_connection_cancel(peer); return; }
                xpc_dictionary_set_data(reply, "payload", payload, length);
                xpc_dictionary_set_uint64(reply, "sequence", sequence);
                xpc_dictionary_set_uint64(reply, "pid", (uint64_t)getpid());
                if (worker || workerDisconnect) {
                    stopped = YES;
                    dispatch_async(dispatch_get_global_queue(QOS_CLASS_UTILITY, 0), ^{
                        xpc_dictionary_set_uint64(reply, "supervision", (uint64_t)codebadger_worker_supervision(workerDisconnect));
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
