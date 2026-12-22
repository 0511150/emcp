// =====================================================================================
// Objective-C 运行时的最小 P/Invoke 封装，各插件的 macOS 实现共用（只在 macOS 上调用；Windows / Linux 上不会加载 libobjc）。
//
// objc_msgSend 是按被调方法真实签名跳转的蹦床：在 Apple arm64 上必须按方法的确切（非变参）原型调用，
// 因此每种“参数 + 返回类型”组合单独声明一个入口（EntryPoint 都是 objc_msgSend）。这里只放参数与返回值为
// 指针（id / SEL / 指针）、NSInteger / NSUInteger（nint / nuint）与 BOOL 的通用入口；返回结构体等特殊签名由用到的插件自己声明。
// BOOL：arm64 为 bool、x86_64 为 signed char，都是 1 字节，按 byte 接收。
//
// 内存管理：alloc / init / copy / retain 得到的对象需要 release；其余方法返回的对象是 autorelease 的，
// 只在当前自动释放池内有效。.NET 线程默认没有自动释放池，每次访问都包在 AutoreleasePool 中。
// 插件不是 Cocoa 程序：Foundation / AppKit 需要先加载（LoadFramework）。
// =====================================================================================

using System.Runtime.InteropServices;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.PluginKit.MacOS;

public static class ObjC
{
    public const string LibObjC = "/usr/lib/libobjc.A.dylib";
    public const string FoundationPath = "/System/Library/Frameworks/Foundation.framework/Foundation";
    public const string AppKitPath = "/System/Library/Frameworks/AppKit.framework/AppKit";

    /// <summary>NSUTF8StringEncoding。</summary>
    public const nuint NSUTF8StringEncoding = 4;

    [DllImport(LibObjC, EntryPoint = "objc_getClass")]
    public static extern IntPtr GetClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(LibObjC, EntryPoint = "sel_registerName")]
    public static extern IntPtr RegisterSelector([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    /// <summary>Class object_getClass(id)：对类对象取得元类（用于检查类方法）。</summary>
    [DllImport(LibObjC, EntryPoint = "object_getClass")]
    public static extern IntPtr GetObjectClass(IntPtr obj);

    /// <summary>BOOL class_respondsToSelector(Class, SEL)。</summary>
    [DllImport(LibObjC, EntryPoint = "class_respondsToSelector")]
    public static extern byte ClassRespondsToSelector(IntPtr cls, IntPtr selector);

    [DllImport(LibObjC, EntryPoint = "objc_autoreleasePoolPush")]
    public static extern IntPtr AutoreleasePoolPush();

    [DllImport(LibObjC, EntryPoint = "objc_autoreleasePoolPop")]
    public static extern void AutoreleasePoolPop(IntPtr pool);

    /// <summary>id f(id, SEL)</summary>
    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    public static extern IntPtr SendPtr(IntPtr receiver, IntPtr selector);

    /// <summary>id f(id, SEL, id)</summary>
    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    public static extern IntPtr SendPtrPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);

    /// <summary>id f(id, SEL, NSUInteger)：objectAtIndex:、dataUsingEncoding:</summary>
    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    public static extern IntPtr SendPtrUInt(IntPtr receiver, IntPtr selector, nuint arg1);

    /// <summary>id f(id, SEL, const void*, NSUInteger)：dataWithBytes:length:</summary>
    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    public static extern IntPtr SendPtrBytes(IntPtr receiver, IntPtr selector, IntPtr bytes, nuint length);

    /// <summary>id f(id, SEL, const void*, NSUInteger, NSUInteger)：initWithBytes:length:encoding:</summary>
    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    public static extern IntPtr SendPtrBytesUInt(IntPtr receiver, IntPtr selector, IntPtr bytes, nuint length, nuint arg3);

    /// <summary>id f(id, SEL, NSUInteger, id)：representationUsingType:properties:</summary>
    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    public static extern IntPtr SendPtrUIntPtr(IntPtr receiver, IntPtr selector, nuint arg1, IntPtr arg2);

    /// <summary>NSInteger f(id, SEL)：changeCount、clearContents</summary>
    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    public static extern nint SendInt(IntPtr receiver, IntPtr selector);

    /// <summary>NSUInteger f(id, SEL)：count、length</summary>
    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    public static extern nuint SendUInt(IntPtr receiver, IntPtr selector);

    /// <summary>BOOL f(id, SEL, id, id)：setString:forType:、setData:forType:</summary>
    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern byte SendBytePtrPtr(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2);

    /// <inheritdoc cref="SendBytePtrPtr"/>
    public static bool SendBoolPtrPtr(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2) =>
        SendBytePtrPtr(receiver, selector, arg1, arg2) != 0;

    /// <summary>类（或元类）是否实现了选择器；向对象发送它不认识的消息会抛 Objective-C 异常并终止进程，调用前用它确认。</summary>
    public static bool RespondsTo(IntPtr cls, IntPtr selector) =>
        cls != IntPtr.Zero && selector != IntPtr.Zero && ClassRespondsToSelector(cls, selector) != 0;

    /// <summary>取类；不存在时抛 <see cref="EntryPointNotFoundException"/>。</summary>
    public static IntPtr RequireClass(string name)
    {
        var cls = GetClass(name);
        return cls != IntPtr.Zero ? cls : throw new EntryPointNotFoundException(Tr($"找不到 Objective-C 类 {name}", $"Objective-C class {name} not found"));
    }

    /// <summary>加载系统框架（如 <see cref="FoundationPath"/>、<see cref="AppKitPath"/>）；失败时抛 <see cref="DllNotFoundException"/>。</summary>
    public static void LoadFramework(string path)
    {
        if (!NativeLibrary.TryLoad(path, out _)) throw new DllNotFoundException(Tr($"无法加载 {Path.GetFileName(path)} 框架", $"Can't load the {Path.GetFileName(path)} framework"));
    }

    /// <summary>尝试加载系统框架，返回是否成功。</summary>
    public static bool TryLoadFramework(string path) => NativeLibrary.TryLoad(path, out _);
}

/// <summary>自动释放池：using 块内 autorelease 的对象在离开时释放。</summary>
public readonly struct AutoreleasePool : IDisposable
{
    private readonly IntPtr _pool;

    private AutoreleasePool(IntPtr pool) => _pool = pool;

    public static AutoreleasePool Push() => new(ObjC.AutoreleasePoolPush());

    public void Dispose()
    {
        if (_pool != IntPtr.Zero) ObjC.AutoreleasePoolPop(_pool);
    }
}
