using System.Text;
using System.Text.Json;

namespace SlicerNet.Core.Session;

/// <summary>
/// 装配视图分组爆炸的方案（D-UI-024 第 11 节）。引擎只保存：3MF 条目 <see cref="Name"/> 的 JSON 原文随
/// <see cref="DocumentState.ExplosionPlan"/> 走，内容由应用解读（版本号比应用认识的大也照原文留着）。这里只有条目名和收不收：
/// 一个 JSON 对象，UTF-8 不超过 <see cref="MaxBytes"/>。
/// </summary>
public static class ExplosionPlanEntry
{
    public const string Name = "Metadata/u1_explosion_plan.json";

    public const int MaxBytes = 256 * 1024;

    /// <summary>读工程时条目超过上限的提示（进导入报告的 <c>explosionPlanNotice</c>）。</summary>
    public const string TooLarge = "The explosion plan of this project (Metadata/u1_explosion_plan.json) is larger than 256 KiB and was not read.";

    /// <summary>读工程时条目不是 JSON 对象的提示。</summary>
    public const string NotAnObject = "The explosion plan of this project (Metadata/u1_explosion_plan.json) is not a JSON object and was not read.";

    /// <summary>文本可以作方案保存：一个 JSON 对象，UTF-8 不超过上限。</summary>
    public static bool Acceptable(string? text)
    {
        if (string.IsNullOrEmpty(text) || Encoding.UTF8.GetByteCount(text) > MaxBytes)
        {
            return false;
        }

        try
        {
            using JsonDocument d = JsonDocument.Parse(text);
            return d.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
