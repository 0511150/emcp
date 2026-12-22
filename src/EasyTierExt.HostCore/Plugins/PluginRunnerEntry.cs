using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Plugins;

/// <summary>
/// 共享 .NET 运行时插件入口：主程序可执行文件以 <c>--run-plugin &lt;plugin.dll&gt; [-- &lt;args...&gt;]</c> 启动时，
/// 不初始化界面、不抢占单实例锁、不触发主程序 UAC，在独立子进程中用 <see cref="AssemblyLoadContext"/> 加载插件程序集并执行其入口点。
/// 插件自有依赖（NuGet 包、原生库等）从插件目录按 <c>*.deps.json</c> 解析，.NET BCL 与运行时直接复用主程序自带的 .NET 运行时。
/// </summary>
public static class PluginRunnerEntry
{
    public const string RunPluginArg = PluginRuntimes.RunPluginArg;

    public static bool IsRunnerInvocation(string[] args) =>
        args.Length > 0 && string.Equals(args[0], RunPluginArg, StringComparison.Ordinal);

    public static int Run(string[] args)
    {
        if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
        {
            Console.Error.WriteLine(Tr("缺少插件入口路径参数。", "Missing plugin entry path argument."));
            return 2;
        }

        var pluginDllPath = Path.GetFullPath(args[1]);
        if (!File.Exists(pluginDllPath))
        {
            Console.Error.WriteLine(Tr($"找不到插件入口程序集：{pluginDllPath}", $"Plugin entry assembly not found: {pluginDllPath}"));
            return 2;
        }

        int argStart = args.Length > 2 && string.Equals(args[2], "--", StringComparison.Ordinal) ? 3 : 2;
        var pluginArgs = argStart < args.Length ? args[argStart..] : [];

        Environment.SetEnvironmentVariable(PluginRuntimes.HostPluginDllEnvVar, pluginDllPath);

        try
        {
            var loadContext = new PluginAssemblyLoadContext(pluginDllPath);
            var assembly = loadContext.LoadFromAssemblyPath(pluginDllPath);
            var entryPoint = assembly.EntryPoint
                ?? throw new InvalidOperationException(Tr($"程序集没有入口点：{pluginDllPath}", $"Assembly has no entry point: {pluginDllPath}"));

            var parameters = entryPoint.GetParameters();
            object?[]? invokeArgs = parameters.Length switch
            {
                0 => null,
                1 => [pluginArgs],
                _ => throw new InvalidOperationException(Tr($"不支持的入口点签名：{entryPoint}", $"Unsupported entry point signature: {entryPoint}"))
            };

            var result = InvokeEntryPoint(entryPoint, invokeArgs);
            return result switch
            {
                int exitCode => exitCode,
                Task<int> taskInt => taskInt.GetAwaiter().GetResult(),
                Task task => WaitVoidTask(task),
                _ => 0
            };
        }
        catch (TargetInvocationException tie) when (tie.InnerException is { } inner)
        {
            Console.Error.WriteLine(inner.ToString());
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            return 1;
        }
    }

    internal static bool ShouldRunOnMtaThread(MethodInfo entryPoint, bool isWindows, ApartmentState currentApartment) =>
        isWindows && currentApartment == ApartmentState.STA && entryPoint.GetCustomAttribute<STAThreadAttribute>() is null;

    /// <summary>
    /// 主程序入口带有 <see cref="STAThreadAttribute"/>；但普通插件入口默认在 MTA 线程运行。
    /// 若直接在阻塞等待 <see cref="Task"/> 且不泵消息的 STA 线程调用插件入口，入口首个 await 之前初始化的 COM / WinRT 对象会绑定到该阻塞 STA，
    /// 后续线程池线程访问时可能死锁或报 RPC_E_CHANGED_MODE。因此未标注 [STAThread] 的插件在 Windows 上切到专用 MTA 线程执行入口点。
    /// </summary>
    private static object? InvokeEntryPoint(MethodInfo entryPoint, object?[]? invokeArgs)
    {
        if (OperatingSystem.IsWindows() && ShouldRunOnMtaThread(entryPoint, true, Thread.CurrentThread.GetApartmentState()))
        {
            object? result = null;
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    result = entryPoint.Invoke(null, invokeArgs);
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            })
            {
                IsBackground = false,
                Name = "PluginEntryMta"
            };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            thread.Join();
            if (error is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            }
            return result;
        }

        return entryPoint.Invoke(null, invokeArgs);
    }

    private static int WaitVoidTask(Task task)
    {
        task.GetAwaiter().GetResult();
        return 0;
    }

    private sealed class PluginAssemblyLoadContext(string pluginPath) : AssemblyLoadContext(isCollectible: false)
    {
        private readonly AssemblyDependencyResolver _resolver = new(pluginPath);
        private readonly string _pluginDirectory = Path.GetDirectoryName(pluginPath) ?? string.Empty;

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var assemblyPath = _resolver.ResolveAssemblyToPath(assemblyName);
            if (!string.IsNullOrEmpty(assemblyPath) && File.Exists(assemblyPath))
            {
                return LoadFromAssemblyPath(assemblyPath);
            }
            // 兜底：deps.json 未命中时检查插件目录同级 DLL（如额外附带的原生封装或投影程序集）
            if (!string.IsNullOrEmpty(assemblyName.Name) && !string.IsNullOrEmpty(_pluginDirectory))
            {
                var candidate = Path.Combine(_pluginDirectory, assemblyName.Name + ".dll");
                if (File.Exists(candidate))
                {
                    return LoadFromAssemblyPath(candidate);
                }
            }
            // 未在插件目录找到的程序集（如 System.* 等 BCL）交由 Default ALC 从主程序自带的 .NET 运行时加载
            return null;
        }

        protected override nint LoadUnmanagedDll(string unmanagedDllName)
        {
            var libraryPath = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            if (!string.IsNullOrEmpty(libraryPath) && File.Exists(libraryPath))
            {
                return LoadUnmanagedDllFromPath(libraryPath);
            }
            if (!string.IsNullOrEmpty(unmanagedDllName) && !string.IsNullOrEmpty(_pluginDirectory))
            {
                foreach (var dir in CandidateNativeDirectories(_pluginDirectory))
                {
                    foreach (var fileName in CandidateNativeFileNames(unmanagedDllName))
                    {
                        var candidate = Path.Combine(dir, fileName);
                        if (File.Exists(candidate))
                        {
                            return LoadUnmanagedDllFromPath(candidate);
                        }
                    }
                }
            }
            return nint.Zero;
        }

        private static IEnumerable<string> CandidateNativeDirectories(string pluginDir)
        {
            yield return pluginDir;
            var ridNative = Path.Combine(pluginDir, "runtimes", RuntimeInformation.RuntimeIdentifier, "native");
            if (Directory.Exists(ridNative)) yield return ridNative;
        }

        private static IEnumerable<string> CandidateNativeFileNames(string name)
        {
            yield return name;
            if (OperatingSystem.IsWindows())
            {
                if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) yield return name + ".dll";
            }
            else if (OperatingSystem.IsMacOS())
            {
                if (!name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase))
                {
                    yield return name + ".dylib";
                    if (!name.StartsWith("lib", StringComparison.Ordinal)) yield return "lib" + name + ".dylib";
                }
            }
            else
            {
                if (!name.Contains(".so", StringComparison.OrdinalIgnoreCase))
                {
                    yield return name + ".so";
                    if (!name.StartsWith("lib", StringComparison.Ordinal)) yield return "lib" + name + ".so";
                }
            }
        }
    }
}
