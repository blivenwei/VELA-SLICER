using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Vela.Desktop.Web.Mac;

/// <summary>
/// The Objective-C runtime calls <see cref="WkWebViewHost"/> needs (macOS only): classes, selectors, messages with the exact argument
/// types of each method (arm64 passes them in registers by type), Foundation strings, and blocks for completion handlers.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class ObjC
{
    private const string Lib = "/usr/lib/libobjc.A.dylib";

    [DllImport(Lib, EntryPoint = "objc_getClass")] private static extern IntPtr GetClassRaw(IntPtr name);
    [DllImport(Lib, EntryPoint = "objc_getProtocol")] private static extern IntPtr GetProtocolRaw(IntPtr name);
    [DllImport(Lib, EntryPoint = "sel_registerName")] private static extern IntPtr SelRaw(IntPtr name);
    [DllImport(Lib, EntryPoint = "objc_allocateClassPair")] private static extern IntPtr AllocateClassPairRaw(IntPtr super, IntPtr name, IntPtr extra);
    [DllImport(Lib, EntryPoint = "objc_registerClassPair")] internal static extern void RegisterClassPair(IntPtr cls);
    [DllImport(Lib, EntryPoint = "class_addMethod")] [return: MarshalAs(UnmanagedType.I1)] private static extern bool AddMethodRaw(IntPtr cls, IntPtr sel, IntPtr imp, IntPtr types);
    [DllImport(Lib, EntryPoint = "class_addProtocol")] [return: MarshalAs(UnmanagedType.I1)] internal static extern bool AddProtocol(IntPtr cls, IntPtr protocol);

    // objc_msgSend with the signatures used (receiver, selector, arguments).
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern IntPtr Send(IntPtr r, IntPtr s);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern IntPtr Send(IntPtr r, IntPtr s, IntPtr a);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern IntPtr Send(IntPtr r, IntPtr s, IntPtr a, IntPtr b);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern IntPtr Send(IntPtr r, IntPtr s, IntPtr a, IntPtr b, IntPtr c);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern IntPtr Send(IntPtr r, IntPtr s, IntPtr a, IntPtr b, IntPtr c, IntPtr d);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern IntPtr Send(IntPtr r, IntPtr s, IntPtr a, long b);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern IntPtr Send(IntPtr r, IntPtr s, long a, IntPtr b);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern IntPtr Send(IntPtr r, IntPtr s, IntPtr a, long b, IntPtr c);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern IntPtr Send(IntPtr r, IntPtr s, IntPtr a, long b, IntPtr c, IntPtr d);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern IntPtr Send(IntPtr r, IntPtr s, ulong a);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern IntPtr Send(IntPtr r, IntPtr s, IntPtr a, long b, [MarshalAs(UnmanagedType.I1)] bool c);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern IntPtr Send(IntPtr r, IntPtr s, Rect frame, IntPtr a);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern void SendVoid(IntPtr r, IntPtr s, [MarshalAs(UnmanagedType.I1)] bool a);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern long SendLong(IntPtr r, IntPtr s);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] internal static extern bool SendBool(IntPtr r, IntPtr s);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] internal static extern bool SendBool(IntPtr r, IntPtr s, IntPtr a);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern double SendDouble(IntPtr r, IntPtr s);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern void SendVoid(IntPtr r, IntPtr s, double a);
    // An NSRect result (four doubles, a homogeneous aggregate) comes back in registers on arm64: plain objc_msgSend, no _stret.
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern Rect SendRect(IntPtr r, IntPtr s);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] internal static extern void SendVoid(IntPtr r, IntPtr s, Rect a);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect(double x, double y, double w, double h)
    {
        public double X = x, Y = y, W = w, H = h;
    }

    private static readonly Dictionary<string, IntPtr> Selectors = new(StringComparer.Ordinal);

    internal static IntPtr Sel(string name)
    {
        lock (Selectors)
        {
            if (Selectors.TryGetValue(name, out var s)) return s;
            var p = Marshal.StringToCoTaskMemUTF8(name);
            try { s = SelRaw(p); } finally { Marshal.FreeCoTaskMem(p); }
            Selectors[name] = s;
            return s;
        }
    }

    internal static IntPtr Class(string name) => WithUtf8(name, GetClassRaw);

    internal static IntPtr Protocol(string name) => WithUtf8(name, GetProtocolRaw);

    internal static IntPtr AllocateClassPair(IntPtr super, string name) => WithUtf8(name, n => AllocateClassPairRaw(super, n, IntPtr.Zero));

    /// <summary>Adds a method implemented by <paramref name="imp"/> (kept alive by the caller) with the type encoding <paramref name="types"/>.</summary>
    internal static void AddMethod(IntPtr cls, string selector, Delegate imp, string types)
    {
        var t = Marshal.StringToCoTaskMemUTF8(types); // stays allocated: the runtime keeps the pointer
        if (!AddMethodRaw(cls, Sel(selector), Marshal.GetFunctionPointerForDelegate(imp), t)) throw new InvalidOperationException("class_addMethod " + selector);
    }

    private static IntPtr WithUtf8(string text, Func<IntPtr, IntPtr> call)
    {
        var p = Marshal.StringToCoTaskMemUTF8(text);
        try { return call(p); } finally { Marshal.FreeCoTaskMem(p); }
    }

    // ---- Foundation ----

    /// <summary>An autoreleased NSString.</summary>
    internal static IntPtr NSString(string text) => WithUtf8(text, p => Send(Class("NSString"), Sel("stringWithUTF8String:"), p));

    internal static string? String(IntPtr nsString)
    {
        if (nsString == IntPtr.Zero) return null;
        var p = Send(nsString, Sel("UTF8String"));
        return p == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(p);
    }

    /// <summary>An autoreleased NSURL from an absolute address, or IntPtr.Zero when Foundation does not take it.</summary>
    internal static IntPtr NSUrl(string address) => Send(Class("NSURL"), Sel("URLWithString:"), NSString(address));

    internal static string? UrlString(IntPtr nsUrl) => nsUrl == IntPtr.Zero ? null : String(Send(nsUrl, Sel("absoluteString")));

    internal static IntPtr Retain(IntPtr o) => o == IntPtr.Zero ? o : Send(o, Sel("retain"));

    internal static void Release(IntPtr o) { if (o != IntPtr.Zero) Send(o, Sel("release")); }

    /// <summary>A value as JSON text (NSJSONSerialization, fragments allowed), "null" for nil or a value JSON cannot hold.</summary>
    internal static string Json(IntPtr value)
    {
        if (value == IntPtr.Zero) return "null";
        var serial = Class("NSJSONSerialization");
        if (!SendBool(serial, Sel("isValidJSONObject:"), value) && !IsFragment(value)) return "null";
        var data = Send(serial, Sel("dataWithJSONObject:options:error:"), value, 4L /* NSJSONWritingFragmentsAllowed */, IntPtr.Zero);
        if (data == IntPtr.Zero) return "null";
        var length = (int)SendLong(data, Sel("length"));
        var bytes = new byte[length];
        Marshal.Copy(Send(data, Sel("bytes")), bytes, 0, length);
        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    private static bool IsFragment(IntPtr value) =>
        SendBool(value, Sel("isKindOfClass:"), Class("NSString")) || SendBool(value, Sel("isKindOfClass:"), Class("NSNumber"))
        || SendBool(value, Sel("isKindOfClass:"), Class("NSNull"));

    internal static IntPtr NSData(byte[] bytes)
    {
        var h = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try { return Send(Class("NSData"), Sel("dataWithBytes:length:"), h.AddrOfPinnedObject(), (long)bytes.Length); }
        finally { h.Free(); }
    }

    // ---- blocks ----

    // Block layout (clang ABI): isa, flags, reserved, invoke, descriptor; this app adds a GCHandle after it for the callback.
    private const int BlockIsGlobal = 1 << 28, BlockHasSignature = 1 << 30;
    private static IntPtr globalBlockClass;
    private static readonly Dictionary<string, IntPtr> Descriptors = new(StringComparer.Ordinal);

    /// <summary>
    /// A block that calls <paramref name="invoke"/> (its first argument is the block itself: pass it to <see cref="BlockTarget"/>).
    /// Made as a global block, so the callee's Block_copy keeps this memory; it is freed by <see cref="FreeBlock"/> once called.
    /// </summary>
    internal static IntPtr MakeBlock(Delegate invoke, string signature, object state)
    {
        if (globalBlockClass == IntPtr.Zero) globalBlockClass = NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.B.dylib"), "_NSConcreteGlobalBlock");
        IntPtr descriptor;
        lock (Descriptors)
        {
            if (!Descriptors.TryGetValue(signature, out descriptor))
            {
                descriptor = Marshal.AllocHGlobal(32);
                Marshal.WriteInt64(descriptor, 0, 0);
                Marshal.WriteInt64(descriptor, 8, 40);
                Marshal.WriteIntPtr(descriptor, 16, Marshal.StringToCoTaskMemUTF8(signature));
                Marshal.WriteIntPtr(descriptor, 24, IntPtr.Zero);
                Descriptors[signature] = descriptor;
            }
        }
        var block = Marshal.AllocHGlobal(40);
        Marshal.WriteIntPtr(block, 0, globalBlockClass);
        Marshal.WriteInt32(block, 8, BlockIsGlobal | BlockHasSignature);
        Marshal.WriteInt32(block, 12, 0);
        Marshal.WriteIntPtr(block, 16, Marshal.GetFunctionPointerForDelegate(invoke));
        Marshal.WriteIntPtr(block, 24, descriptor);
        Marshal.WriteIntPtr(block, 32, GCHandle.ToIntPtr(GCHandle.Alloc(state)));
        return block;
    }

    internal static object? BlockTarget(IntPtr block) => Marshal.ReadIntPtr(block, 32) is var h && h != IntPtr.Zero ? GCHandle.FromIntPtr(h).Target : null;

    /// <summary>After the block has run: its state goes at once, its memory a minute later, because the caller still releases its
    /// copy after the call returns (WebKit's completion wrapper does objc_release on it; a global block survives that, freed memory
    /// does not).</summary>
    internal static void FreeBlock(IntPtr block)
    {
        var state = Marshal.ReadIntPtr(block, 32);
        Marshal.WriteIntPtr(block, 32, IntPtr.Zero);
        if (state != IntPtr.Zero) GCHandle.FromIntPtr(state).Free();
        _ = Task.Delay(TimeSpan.FromMinutes(1)).ContinueWith(_ => Marshal.FreeHGlobal(block), TaskScheduler.Default);
    }

    /// <summary>The function a block given to this app (a WebKit completion handler) runs.</summary>
    internal static IntPtr BlockInvoke(IntPtr block) => Marshal.ReadIntPtr(block, 16);
}
