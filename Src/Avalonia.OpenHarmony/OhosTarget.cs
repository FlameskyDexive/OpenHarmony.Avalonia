using System.Runtime.InteropServices;

namespace Avalonia.OpenHarmony;

/// <summary>
///     运行时目标探测：模拟器镜像为 x86/x64（DGLES GPU 半虚拟化），真机为 arm64（GPU 直通）。
///     渲染路径的分流必须走这里（见 AvaloniaXComponent.UseSoftRenderer），不要用按 RID 条件的编译期宏——
///     `dotnet publish -r` 会把 RuntimeIdentifier 从 ProjectReference 的全局属性里剥掉，后端实际是无 RID 构建的。
/// </summary>
public static class OhosTarget
{
    /// <summary>x86/x64 视为模拟器（DGLES GPU 半虚拟化环境）。</summary>
    public static bool IsEmulator =>
        RuntimeInformation.ProcessArchitecture is Architecture.X86 or Architecture.X64;

    /// <summary>Arm64 视为真机（GPU 直通）。</summary>
    public static bool IsDevice =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
}
