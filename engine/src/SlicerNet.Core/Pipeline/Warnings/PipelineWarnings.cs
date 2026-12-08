namespace SlicerNet.Core.Pipeline.Warnings;

/// <summary>流水线编排自身的警告码。目前没有；新增时以 <c>public static readonly WarningCode</c> 字段声明并加入 <see cref="All"/>。</summary>
public static class PipelineWarnings
{
    /// <summary>本模块全部警告码（登记顺序）。</summary>
    public static readonly WarningCode[] All = [];
}
