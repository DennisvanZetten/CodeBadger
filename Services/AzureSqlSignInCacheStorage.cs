using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Maui.Storage;

namespace CodeBadger.Services;

internal static class AzureSqlSignInCacheStorage
{
    public static Task<string?> GetAsync(string key)
    {
#if MACCATALYST
        return Task.Run(() => ReadMacKeychain(key));
#else
        return SecureStorage.Default.GetAsync(key);
#endif
    }

    public static Task SetAsync(string key, string value)
    {
#if MACCATALYST
        return Task.Run(() => WriteMacKeychain(key, value));
#else
        return SecureStorage.Default.SetAsync(key, value);
#endif
    }

#if MACCATALYST
    // macOS's desktop Keychain API uses the login keychain's item ACL rather
    // than the iOS-style access groups required by MAUI SecureStorage. Never
    // pass tokens through process arguments or store them in a plain file.
    private const string SecurityFramework = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const int ItemNotFound = -25300;
    private const int DuplicateItem = -25299;
    private static readonly byte[] Service = Encoding.UTF8.GetBytes("CodeBadger Azure SQL sign-in");

    private static string? ReadMacKeychain(string key)
    {
        var account = Encoding.UTF8.GetBytes(key);
        var status = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)Service.Length, Service,
            (uint)account.Length, account, out var length, out var data, out var item);
        try
        {
            if (status == ItemNotFound) return null;
            CheckStatus(status);
            return Marshal.PtrToStringUTF8(data, checked((int)length));
        }
        finally
        {
            if (data != IntPtr.Zero) SecKeychainItemFreeContent(IntPtr.Zero, data);
            if (item != IntPtr.Zero) CFRelease(item);
        }
    }

    private static void WriteMacKeychain(string key, string value)
    {
        var account = Encoding.UTF8.GetBytes(key);
        var secret = Encoding.UTF8.GetBytes(value);
        IntPtr item = IntPtr.Zero;
        try
        {
            var status = SecKeychainAddGenericPassword(IntPtr.Zero, (uint)Service.Length, Service,
                (uint)account.Length, account, (uint)secret.Length, secret, out item);
            if (status == DuplicateItem)
            {
                if (item != IntPtr.Zero) { CFRelease(item); item = IntPtr.Zero; }
                status = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)Service.Length, Service,
                    (uint)account.Length, account, out _, out var existingData, out item);
                if (existingData != IntPtr.Zero) SecKeychainItemFreeContent(IntPtr.Zero, existingData);
                CheckStatus(status);
                status = SecKeychainItemModifyAttributesAndData(item, IntPtr.Zero, (uint)secret.Length, secret);
            }
            CheckStatus(status);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(secret);
            if (item != IntPtr.Zero) CFRelease(item);
        }
    }

    private static void CheckStatus(int status)
    {
        if (status != 0) throw new InvalidOperationException($"macOS login Keychain returned status {status}.");
    }

    [DllImport(SecurityFramework)]
    private static extern int SecKeychainFindGenericPassword(IntPtr keychain, uint serviceLength, byte[] service,
        uint accountLength, byte[] account, out uint passwordLength, out IntPtr passwordData, out IntPtr item);
    [DllImport(SecurityFramework)]
    private static extern int SecKeychainAddGenericPassword(IntPtr keychain, uint serviceLength, byte[] service,
        uint accountLength, byte[] account, uint passwordLength, byte[] passwordData, out IntPtr item);
    [DllImport(SecurityFramework)]
    private static extern int SecKeychainItemModifyAttributesAndData(IntPtr item, IntPtr attributes, uint length, byte[] data);
    [DllImport(SecurityFramework)]
    private static extern int SecKeychainItemFreeContent(IntPtr attributes, IntPtr data);
    [DllImport(CoreFoundation)]
    private static extern void CFRelease(IntPtr value);
#endif
}
