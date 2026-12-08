namespace SlicerNet.Core.Pipeline.Warnings;

/// <summary>
/// CLI 发出的警告码：StageId 为 <see cref="WarningCode.CliEmitter"/>，记录的单元键为 0，warnings.json 中省略 stage。
/// CLI 自己写标准错误的同时按相同顺序交给后端（<see cref="CliWarning"/>），由后端并入预载警告，warnings.json 只有后端一个写出方。
/// W-CLI-001 由 P1 适配（<see cref="M4Inputs"/>）发出。
/// </summary>
public static class CliWarnings
{
    /// <summary>W-CLI-001：<c>--config</c> 文件中没有任何键。</summary>
    public static readonly WarningCode NoKeys = new("W-CLI-001", WarningCode.CliEmitter, "S-CLI-001 3.2.2");

    /// <summary>W-CLI-002：<c>--no-preview</c> / <c>--no-estimate</c> / <c>--no-validate</c> 过渡开关生效。</summary>
    public static readonly WarningCode TransitionSwitch = new("W-CLI-002", WarningCode.CliEmitter, "S-CLI-001 3.3.3");

    /// <summary>W-CLI-004：给了非英文的 <c>--language</c>；本库不做翻译，按英文继续。</summary>
    public static readonly WarningCode LanguageNotTranslated = new("W-CLI-004", WarningCode.CliEmitter, "S-CLI-001 3.2.9");

    /// <summary>本模块全部警告码（登记次序）。</summary>
    public static readonly WarningCode[] All = [NoKeys, TransitionSwitch, LanguageNotTranslated];
}

/// <summary>CLI 交给后端的一条警告：码与消息（与写到标准错误的同一条，次序相同）。</summary>
public sealed record CliWarning(WarningCode Code, Messages.MessageText Message);
