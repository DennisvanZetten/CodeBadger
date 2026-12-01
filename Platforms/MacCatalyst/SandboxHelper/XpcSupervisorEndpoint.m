#import <Foundation/Foundation.h>
#include <sys/event.h>
#include <unistd.h>

@protocol CBSupervisorIdentity
- (void)ping:(void (^)(void))reply;
@end

#ifndef CODEBADGER_CATALYST_ENDPOINT
@interface CBSupervisorEndpoint : NSObject <NSXPCListenerDelegate, CBSupervisorIdentity>
@property NSXPCListener *listener;
@end
@implementation CBSupervisorEndpoint
- (void)ping:(void (^)(void))reply { reply(); }
- (BOOL)listener:(NSXPCListener *)listener shouldAcceptNewConnection:(NSXPCConnection *)connection {
    (void)listener;
    NSString *pin = [[NSBundle mainBundle] objectForInfoDictionaryKey:@"CodeBadgerXpcCertificateSha1"];
    if (pin.length != 40) return NO;
    [connection setCodeSigningRequirement:[NSString stringWithFormat:@"identifier \"com.local.codebadger\" and certificate leaf = H\"%@\"", pin]];
    connection.exportedInterface = [NSXPCInterface interfaceWithProtocol:@protocol(CBSupervisorIdentity)];
    connection.exportedObject = self;
    [connection resume];
    return YES;
}
@end

NSData *codebadger_supervisor_endpoint(void) {
    static CBSupervisorEndpoint *owner;
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        owner = [CBSupervisorEndpoint new];
        owner.listener = [NSXPCListener anonymousListener];
        owner.listener.delegate = owner;
        [owner.listener resume];
    });
    @try {
        NSError *error = nil;
        NSData *data = [NSKeyedArchiver archivedDataWithRootObject:owner.listener.endpoint requiringSecureCoding:YES error:&error];
        if (error != nil) NSLog(@"CB_ENDPOINT_ARCHIVE_ERROR domain=%@ code=%ld", error.domain, (long)error.code);
        return data;
    } @catch (NSException *exception) {
        NSLog(@"CB_ENDPOINT_ARCHIVE_REFUSED %@", exception.name);
        return nil;
    }
}
#else
// Bootstrap bytes arrive only on the certificate-authenticated C-XPC channel.
// Secure endpoint decoding then yields a public OS peer processIdentifier.
int codebadger_endpoint_identity(NSData *data, int reportedPid) {
    if (data.length == 0 || data.length > 16384) return 70;
    NSXPCListenerEndpoint *endpoint = [NSKeyedUnarchiver unarchivedObjectOfClass:[NSXPCListenerEndpoint class] fromData:data error:NULL];
    if (endpoint == nil) return 71;
    NSXPCConnection *connection = [[NSXPCConnection alloc] initWithListenerEndpoint:endpoint];
    connection.remoteObjectInterface = [NSXPCInterface interfaceWithProtocol:@protocol(CBSupervisorIdentity)];
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    __block BOOL replied = NO;
    [connection resume];
    id<CBSupervisorIdentity> proxy = [connection remoteObjectProxyWithErrorHandler:^(NSError *error) { (void)error; dispatch_semaphore_signal(done); }];
    [proxy ping:^{ replied = YES; dispatch_semaphore_signal(done); }];
    if (dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, 5 * NSEC_PER_SEC)) != 0 || !replied) {
        [connection invalidate]; return 72;
    }
    pid_t pid = connection.processIdentifier;
    int monitor = kqueue();
    if (pid <= 0 || pid != reportedPid || monitor < 0) { if (monitor >= 0) close(monitor); [connection invalidate]; return 73; }
    struct kevent watch;
    EV_SET(&watch, (uintptr_t)pid, EVFILT_PROC, EV_ADD | EV_ENABLE | EV_ONESHOT, NOTE_EXIT, 0, NULL);
    int result = kevent(monitor, &watch, 1, NULL, 0, NULL) == 0 ? 0 : 74;
    close(monitor);
    [connection invalidate];
    return result; // Identity/watch registration only, NOT supervisor exit.
}
#endif
