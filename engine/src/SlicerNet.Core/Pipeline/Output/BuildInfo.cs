using System;

namespace SlicerNet.Core.Pipeline.Output;

/// <summary>构建信息。全部值由 CLI 入口一次性收集后传入（时间只在入口读取一次），引擎核心不读环境。本文件易变，不参与任何确定性比对。</summary>
/// <param name="Build"><c>aot</c>（NativeAOT 发布构建）或 <c>jit</c>。</param>
/// <param name="Commit"><c>--version</c> 中 <c>+</c> 之后的提交号。</param>
/// <param name="GeneratedUtc">生成时刻，必须为 <see cref="DateTimeKind.Utc"/>；写出精确到秒，秒以下截去。</param>
/// <param name="Platform">运行时标识，如 <c>osx-arm64</c>、<c>win-x64</c>。</param>
/// <param name="Product">产品名（与 G-code 生成信息行相同）。</param>
/// <param name="Runtime">运行时描述文本（写出时去掉首尾空白）。</param>
/// <param name="Threads">实际使用的并行度（<c>auto</c> 解析后的整数，≥ 1）。</param>
/// <param name="Version">版本文本（与 G-code 生成信息行相同）。</param>
/// <param name="InterimAssembly">G-code 由阶段 90 的过渡装配定稿；为真时写 <c>"interim_assembly":true</c>，为假时省略。</param>
public sealed record BuildInfo(
    string Build,
    string Commit,
    DateTime GeneratedUtc,
    string Platform,
    string Product,
    string Runtime,
    int Threads,
    string Version,
    bool InterimAssembly = false);
