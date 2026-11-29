#import <Foundation/Foundation.h>
#import <Security/Security.h>

// Local certificate probe: pin both signing identifier and the exact leaf
// certificate. Developer ID/authenticated updates are separate release work.
static NSString *CBRequirement(NSString *path) {
    SecStaticCodeRef code = NULL;
    if (SecStaticCodeCreateWithPath((__bridge CFURLRef)[NSURL fileURLWithPath:path], kSecCSDefaultFlags, &code) != errSecSuccess) return nil;
    CFDictionaryRef information = NULL;
    OSStatus status = SecStaticCodeCheckValidity(code, kSecCSStrictValidate, NULL);
    if (status == errSecSuccess) status = SecCodeCopySigningInformation(code, kSecCSSigningInformation, &information);
    CFRelease(code);
    if (status != errSecSuccess || information == NULL) return nil;
    NSDictionary *values = CFBridgingRelease(information);
    NSArray *certificates = values[(__bridge NSString *)kSecCodeInfoCertificates];
    NSString *identifier = values[(__bridge NSString *)kSecCodeInfoIdentifier];
    if (certificates.count == 0 || identifier.length == 0 || [identifier rangeOfCharacterFromSet:[[NSCharacterSet characterSetWithCharactersInString:@"abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789.-"] invertedSet]].location != NSNotFound) return nil;
    NSString *pin = [[NSBundle mainBundle] objectForInfoDictionaryKey:@"CodeBadgerXpcCertificateSha1"];
    if (pin.length != 40 || [pin rangeOfCharacterFromSet:[[NSCharacterSet characterSetWithCharactersInString:@"0123456789abcdef"] invertedSet]].location != NSNotFound) return nil;
    NSString *requirement = [NSString stringWithFormat:@"identifier \"%@\" and certificate leaf = H\"%@\"", identifier, pin];
    SecRequirementRef check = NULL;
    if (SecRequirementCreateWithString((__bridge CFStringRef)requirement, kSecCSDefaultFlags, &check) != errSecSuccess) return nil;
    SecStaticCodeRef verified = NULL;
    OSStatus verifiedStatus = SecStaticCodeCreateWithPath((__bridge CFURLRef)[NSURL fileURLWithPath:path], kSecCSDefaultFlags, &verified);
    if (verifiedStatus == errSecSuccess) verifiedStatus = SecStaticCodeCheckValidity(verified, kSecCSStrictValidate, check);
    if (verified != NULL) CFRelease(verified);
    CFRelease(check);
    return verifiedStatus == errSecSuccess ? requirement : nil;
}
