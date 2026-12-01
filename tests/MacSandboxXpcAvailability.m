#import <Foundation/Foundation.h>
#import <xpc/xpc.h>

// Compile-only public API availability probe for the Catalyst target.
void codebadger_xpc_availability(void) {
#ifdef CODEBADGER_PROBE_NSXPC
    NSXPCConnection *connection = [[NSXPCConnection alloc] initWithServiceName:@"com.local.codebadger.sandbox-xpc-probe"];
    [connection invalidate];
#endif
    xpc_connection_t raw = xpc_connection_create("com.local.codebadger.sandbox-xpc-probe", NULL);
    int result = xpc_connection_set_peer_code_signing_requirement(raw, "identifier \"com.local.codebadger.sandbox-helper\"");
    (void)result;
    xpc_connection_cancel(raw);
}
