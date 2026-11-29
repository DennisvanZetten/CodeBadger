#import <AppKit/AppKit.h>
#import <Security/Security.h>
#import <os/log.h>
#include <sys/event.h>
#include <unistd.h>

// Fixed boot helper only; no caller-selected executable, PID or repository.
// Completion 0 means kernel-observed exit of an OS-launched, identity-checked
// helper. It says nothing about successful guest execution or revocation yet.
void codebadger_supervisor_probe(void (^completion)(int)) {
    NSString *container = [[NSBundle mainBundle] bundlePath];
    for (int i = 0; i < 3; i++) container = [container stringByDeletingLastPathComponent];
    NSURL *helper = [NSURL fileURLWithPath:[container stringByAppendingPathComponent:@"Contents/Helpers/CodeBadgerSandboxHelper.app"]];
    NSWorkspaceOpenConfiguration *configuration = [NSWorkspaceOpenConfiguration configuration];
    configuration.createsNewApplicationInstance = YES;
    configuration.activates = NO;
    configuration.arguments = @[@"--boot-check"];
    [[NSWorkspace sharedWorkspace] openApplicationAtURL:helper configuration:configuration
        completionHandler:^(NSRunningApplication *application, NSError *error) {
        if (error != nil || application == nil) { completion(30); return; }
        pid_t pid = application.processIdentifier;
        if (pid <= 0 || ![application.bundleURL.path.stringByStandardizingPath isEqualToString:helper.path.stringByStandardizingPath]) {
            os_log(OS_LOG_DEFAULT, "CB_SUPERVISOR_APPLICATION pid=%d requested=%{public}@ returned=%{public}@", pid, helper.path, application.bundleURL.path);
            completion(31); return;
        }
        dispatch_async(dispatch_get_global_queue(QOS_CLASS_UTILITY, 0), ^{
            int monitor = kqueue();
            if (monitor < 0) { completion(32); return; }
            struct kevent watch;
            EV_SET(&watch, (uintptr_t)pid, EVFILT_PROC, EV_ADD | EV_ENABLE | EV_ONESHOT, NOTE_EXIT, 0, NULL);
            if (kevent(monitor, &watch, 1, NULL, 0, NULL) != 0) { close(monitor); completion(33); return; }
            // Register first. Refuse if process died/replaced before dynamic
            // identity validation; never infer exit from a reused PID.
            SecCodeRef code = NULL;
            NSDictionary *attributes = @{(__bridge NSString *)kSecGuestAttributePid: @(pid)};
            OSStatus status = SecCodeCopyGuestWithAttributes(NULL, (__bridge CFDictionaryRef)attributes, kSecCSDefaultFlags, &code);
            SecRequirementRef expected = NULL;
            // Fixed helper is presently ad-hoc signed; bind to its static
            // designated requirement (includes its exact CDHash), not ID only.
            SecStaticCodeRef bundled = NULL;
            if (status == errSecSuccess) status = SecStaticCodeCreateWithPath((__bridge CFURLRef)helper, kSecCSDefaultFlags, &bundled);
            if (status == errSecSuccess) status = SecStaticCodeCheckValidity(bundled, kSecCSStrictValidate, NULL);
            if (status == errSecSuccess) status = SecCodeCopyDesignatedRequirement(bundled, kSecCSDefaultFlags, &expected);
            if (status == errSecSuccess) status = SecCodeCheckValidity(code, kSecCSDefaultFlags, expected);
            if (code != NULL) CFRelease(code);
            if (bundled != NULL) CFRelease(bundled);
            if (expected != NULL) CFRelease(expected);
            if (status != errSecSuccess || application.terminated) {
                NSLog(@"CB_SUPERVISOR_IDENTITY_REFUSED status=%d", (int)status);
                close(monitor); completion(34); return;
            }
            struct timespec timeout = {60, 0};
            struct kevent observed;
            int count = kevent(monitor, NULL, 0, &observed, 1, &timeout);
            BOOL exited = count == 1 && observed.ident == (uintptr_t)pid && observed.filter == EVFILT_PROC &&
                (observed.fflags & NOTE_EXIT) != 0 && (observed.flags & EV_ERROR) == 0;
            close(monitor);
            completion(exited ? 0 : 35);
        });
    }];
}
