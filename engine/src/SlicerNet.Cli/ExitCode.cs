namespace SlicerNet.Cli;

/// <summary>CLI 退出码。前置 Worker 和验收脚本依赖这些取值。</summary>
internal static class ExitCode
{
    /// <summary>成功。</summary>
    public const int Success = 0;

    /// <summary>命令行用法错误（未知命令、缺参数、参数非法）。</summary>
    public const int Usage = 2;

    /// <summary>请求在当前引擎的支持范围之外（回退候选）。</summary>
    public const int Unsupported = 3;

    /// <summary>输入文件不存在、不可读，或不能作为模型导入（导入错误 E-*）。</summary>
    public const int InputError = 4;

    /// <summary>前置条件不满足：输入可读，但场景、模型或任务输入的校验未通过（例如 E-MESH-PLACEMENT-*）。</summary>
    public const int Precondition = 5;

    /// <summary>输出已写出，但未通过 U1 校验器（validation.json 中 pass 为 false）。</summary>
    public const int ValidationFailed = 6;

    /// <summary>引擎内部错误（未预期的异常）。</summary>
    public const int Internal = 70;

    /// <summary>被取消。</summary>
    public const int Cancelled = 130;
}
