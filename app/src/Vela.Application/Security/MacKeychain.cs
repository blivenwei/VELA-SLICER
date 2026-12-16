using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Vela.Contracts;

namespace Vela.Application.Security;

/// <summary>
/// The user's login keychain on macOS: generic-password items (<c>kSecClassGenericPassword</c>) of the service
/// <see cref="Service"/>, one per <c>account</c> name, through Security.framework (<c>SecItemCopyMatching</c>, <c>SecItemAdd</c>,
/// <c>SecItemUpdate</c>, <c>SecItemDelete</c>). The item's access list is the app that created it: a differently signed build (every
/// ad-hoc signed build) makes macOS ask the user once whether it may read the item. Calls can block on that prompt; do not call on
/// the UI thread when it can be avoided. Every call returns a <see cref="KernelResult"/>; nothing throws for a keychain status.
/// </summary>
[SupportedOSPlatform("macos")]
public static class MacKeychain
{
    public const string Service = "Vela Slicer.NET";
    private const string SecurityFramework = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundationFramework = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const int Success = 0, ItemNotFound = -25300, DuplicateItem = -25299, InteractionNotAllowed = -25308, UserCanceled = -128,
        AuthFailed = -25293;
    private const uint Utf8Encoding = 0x08000100;

    /// <summary>The secret stored under <paramref name="account"/>: Success with null when there is no such item; Unsupported when
    /// the keychain cannot be used now (locked without a user session, access refused), IoError for any other status.</summary>
    public static KernelResult<byte[]?> Read(string account)
    {
        ArgumentException.ThrowIfNullOrEmpty(account);
        using var scope = new CfScope();
        var query = Query(scope, account, (Native.ReturnData, Native.True), (Native.MatchLimit, Native.MatchLimitOne));
        var status = SecItemCopyMatching(query, out var data);
        if (status == ItemNotFound) return new(ErrorCode.Success, null);
        if (status != Success) return new(Map(status), null, Describe("read", status));
        try
        {
            var length = checked((int)CFDataGetLength(data));
            var bytes = new byte[length];
            if (length > 0) Marshal.Copy(CFDataGetBytePtr(data), bytes, 0, length);
            return new(ErrorCode.Success, bytes);
        }
        finally { if (data != 0) CFRelease(data); }
    }

    /// <summary>Stores <paramref name="secret"/> under <paramref name="account"/>, replacing an existing item's data; with
    /// <paramref name="replace"/> false an existing item is kept and the result is Busy.</summary>
    public static KernelResult Write(string account, ReadOnlySpan<byte> secret, bool replace = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(account);
        using var scope = new CfScope();
        var value = scope.Data(secret);
        var add = Query(scope, account, (Native.ValueData, value));
        var status = SecItemAdd(add, 0);
        if (status == DuplicateItem && !replace) return new(ErrorCode.Busy, "Keychain item already exists.");
        if (status == DuplicateItem)
        {
            var match = Query(scope, account);
            var change = scope.Dictionary((Native.ValueData, value));
            status = SecItemUpdate(match, change);
        }
        return status == Success ? new(ErrorCode.Success) : new(Map(status), Describe("write", status));
    }

    /// <summary>Removes the item; Success when there was none.</summary>
    public static KernelResult Delete(string account)
    {
        ArgumentException.ThrowIfNullOrEmpty(account);
        using var scope = new CfScope();
        var status = SecItemDelete(Query(scope, account));
        return status is Success or ItemNotFound ? new(ErrorCode.Success) : new(Map(status), Describe("delete", status));
    }

    private static IntPtr Query(CfScope scope, string account, params (IntPtr Key, IntPtr Value)[] extra)
    {
        var pairs = new List<(IntPtr, IntPtr)>
        {
            (Native.Class, Native.GenericPassword),
            (Native.AttrService, scope.String(Service)),
            (Native.AttrAccount, scope.String(account)),
        };
        pairs.AddRange(extra);
        return scope.Dictionary([.. pairs]);
    }

    private static ErrorCode Map(int status) => status is InteractionNotAllowed or UserCanceled or AuthFailed ? ErrorCode.Unsupported : ErrorCode.IoError;
    private static string Describe(string what, int status) => "Keychain " + what + " failed (OSStatus " + status + ").";

    /// <summary>CoreFoundation objects made for one call, released together.</summary>
    private sealed class CfScope : IDisposable
    {
        private readonly List<IntPtr> owned = [];
        private IntPtr Keep(IntPtr value)
        {
            if (value == 0) throw new OutOfMemoryException("CoreFoundation object not created.");
            owned.Add(value);
            return value;
        }
        internal IntPtr String(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            return Keep(CFStringCreateWithBytes(0, bytes, bytes.Length, Utf8Encoding, 0));
        }
        internal IntPtr Data(ReadOnlySpan<byte> bytes)
        {
            var copy = bytes.ToArray();
            try { return Keep(CFDataCreate(0, copy, copy.Length)); }
            finally { Array.Clear(copy); }
        }
        internal IntPtr Dictionary(params (IntPtr Key, IntPtr Value)[] pairs)
        {
            var keys = pairs.Select(p => p.Key).ToArray();
            var values = pairs.Select(p => p.Value).ToArray();
            return Keep(CFDictionaryCreate(0, keys, values, keys.Length, Native.KeyCallBacks, Native.ValueCallBacks));
        }
        public void Dispose() { foreach (var item in owned) CFRelease(item); owned.Clear(); }
    }

    /// <summary>The framework constants (exported CFStringRef / CFBooleanRef globals and callback structs).</summary>
    private static class Native
    {
        private static readonly IntPtr Security = NativeLibrary.Load(SecurityFramework);
        private static readonly IntPtr CoreFoundation = NativeLibrary.Load(CoreFoundationFramework);
        internal static readonly IntPtr Class = Global(Security, "kSecClass");
        internal static readonly IntPtr GenericPassword = Global(Security, "kSecClassGenericPassword");
        internal static readonly IntPtr AttrService = Global(Security, "kSecAttrService");
        internal static readonly IntPtr AttrAccount = Global(Security, "kSecAttrAccount");
        internal static readonly IntPtr ValueData = Global(Security, "kSecValueData");
        internal static readonly IntPtr ReturnData = Global(Security, "kSecReturnData");
        internal static readonly IntPtr MatchLimit = Global(Security, "kSecMatchLimit");
        internal static readonly IntPtr MatchLimitOne = Global(Security, "kSecMatchLimitOne");
        internal static readonly IntPtr True = Global(CoreFoundation, "kCFBooleanTrue");
        internal static readonly IntPtr KeyCallBacks = NativeLibrary.GetExport(CoreFoundation, "kCFTypeDictionaryKeyCallBacks");
        internal static readonly IntPtr ValueCallBacks = NativeLibrary.GetExport(CoreFoundation, "kCFTypeDictionaryValueCallBacks");
        private static IntPtr Global(IntPtr library, string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(library, name));
    }

    [DllImport(SecurityFramework)] private static extern int SecItemCopyMatching(IntPtr query, out IntPtr result);
    [DllImport(SecurityFramework)] private static extern int SecItemAdd(IntPtr attributes, IntPtr result);
    [DllImport(SecurityFramework)] private static extern int SecItemUpdate(IntPtr query, IntPtr attributesToUpdate);
    [DllImport(SecurityFramework)] private static extern int SecItemDelete(IntPtr query);
    [DllImport(CoreFoundationFramework)] private static extern IntPtr CFStringCreateWithBytes(IntPtr allocator, byte[] bytes, nint length, uint encoding, byte external);
    [DllImport(CoreFoundationFramework)] private static extern IntPtr CFDataCreate(IntPtr allocator, byte[] bytes, nint length);
    [DllImport(CoreFoundationFramework)] private static extern IntPtr CFDataGetBytePtr(IntPtr data);
    [DllImport(CoreFoundationFramework)] private static extern nint CFDataGetLength(IntPtr data);
    [DllImport(CoreFoundationFramework)] private static extern IntPtr CFDictionaryCreate(IntPtr allocator, IntPtr[] keys, IntPtr[] values, nint count, IntPtr keyCallBacks, IntPtr valueCallBacks);
    [DllImport(CoreFoundationFramework)] private static extern void CFRelease(IntPtr value);
}
