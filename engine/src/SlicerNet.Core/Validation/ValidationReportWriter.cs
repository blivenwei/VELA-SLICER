using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using SlicerNet.Core.Validation.Rules;

namespace SlicerNet.Core.Validation;

/// <summary>
/// 写出 <c>tco.validation/1</c> 第一阶段字段：<c>schema</c>、<c>pass</c>、<c>failures</c>、
/// <c>validator_version</c>、<c>rules_version</c>、<c>mode</c>。UTF-8、LF、确定性（无时间、无路径）。本写法是 CLI 自有的第一阶段格式（拦截与警告同列、带 severity、
/// rule 写子项号）；对上传闸门的 Core 合同写法见 <see cref="WriteSplit"/>。
/// </summary>
public static class ValidationReportWriter
{
    private static readonly JsonWriterOptions Options = new()
    {
        Indented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static byte[] ToUtf8(ValidationReport report)
    {
        var buffer = new ArrayBufferWriter<byte>();
        Write(report, buffer);
        return buffer.WrittenSpan.ToArray();
    }

    public static void Write(ValidationReport report, IBufferWriter<byte> output)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(output);
        using (var w = new Utf8JsonWriter(output, Options))
        {
            w.WriteStartObject();
            w.WriteString("schema", ValidationReport.Schema);
            w.WriteBoolean("pass", report.Pass);
            w.WriteStartArray("failures");
            foreach (var f in report.Failures)
            {
                w.WriteStartObject();
                w.WriteString("rule", f.Rule);
                w.WriteString("severity", f.Severity == Severity.Block ? "block" : "warn");
                w.WriteNumber("line", f.Line);
                w.WriteString("message", f.Message);
                w.WriteString("message_id", f.Text.Code);
                WriteParams(w, f.Text);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteNumber("validator_version", report.ValidatorVersion);
            w.WriteString("rules_version", report.RulesVersion);
            w.WriteString("mode", ValidationReport.ModeName(report.Mode));
            w.WriteEndObject();
        }

        output.Write("\n"u8);
    }

    /// <summary>
    /// 原版 <c>tco_validate_gcode</c> 报告的分列写法（Core <c>tco.validation.schema.json</c>）：
    /// <c>failures</c> 只放拦截项、<c>warnings</c> 放警告，另写 <c>failure_count</c> / <c>warning_count</c>、<c>mode</c> 与 <c>validator: "SliceCore"</c>；
    /// 条目为 <c>rule</c>、<c>line</c>、<c>message</c>、<c>message_id</c>、<c>params</c>（不写 <c>severity</c>）。与应用
    /// <c>SliceCoreFileValidationProvider.Normalize</c> 的产物同形。<c>pass</c> 为无拦截项。规则名写大类、每类最多列 20 项、另写 <c>rule_counts</c> 与
    /// 每项的 <c>fallback_switches</c>，照 Core 合同（<see cref="RuleFamily"/>）。
    /// </summary>
    public static void WriteSplit(ValidationReport report, Utf8JsonWriter w)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(w);
        int block = 0;
        int warn = 0;
        w.WriteStartObject();
        w.WriteString("schema", ValidationReport.Schema);
        w.WriteNumber("validator_version", report.ValidatorVersion);
        w.WriteString("rules_version", report.RulesVersion);
        w.WriteBoolean("pass", report.Pass);
        bool[] listed = RuleFamily.Listed(report.Failures);
        w.WriteStartArray("failures");
        for (int i = 0; i < report.Failures.Count; i++)
        {
            Finding f = report.Failures[i];
            if (f.Severity == Severity.Block)
            {
                block++;
                if (listed[i])
                {
                    WriteFinding(w, f);
                }
            }
        }

        w.WriteEndArray();
        w.WriteStartArray("warnings");
        for (int i = 0; i < report.Failures.Count; i++)
        {
            Finding f = report.Failures[i];
            if (f.Severity != Severity.Block)
            {
                warn++;
                if (listed[i])
                {
                    WriteFinding(w, f);
                }
            }
        }

        w.WriteEndArray();
        w.WriteNumber("failure_count", block);
        w.WriteNumber("warning_count", warn);
        w.WriteStartObject("rule_counts");
        foreach (KeyValuePair<string, int> kv in RuleFamily.Counts(report.Failures))
        {
            w.WriteNumber(kv.Key, kv.Value);
        }

        w.WriteEndObject();
        w.WriteString("mode", ValidationReport.ModeName(report.Mode));
        w.WriteString("validator", "SliceCore");
        w.WriteEndObject();
    }

    private static void WriteFinding(Utf8JsonWriter w, Finding f)
    {
        string family = RuleFamily.Of(f.Rule);
        w.WriteStartObject();
        w.WriteString("rule", family);
        w.WriteNumber("line", f.Line);
        w.WriteString("message", f.Message);
        w.WriteString("message_id", f.Text.Code);
        WriteParams(w, f.Text);
        w.WriteStartArray("fallback_switches");
        foreach (string sw in RuleFamily.FallbackSwitches(family))
        {
            w.WriteStringValue(sw);
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    /// <summary><c>params</c>：键按字节序，缺值的参数省略，没有参数时不写。</summary>
    private static void WriteParams(Utf8JsonWriter w, Messages.MessageText text)
    {
        var given = new SortedDictionary<string, Messages.MessageArg>(StringComparer.Ordinal);
        foreach (Messages.MessageArg a in text.Params)
        {
            if (a.Value is not null || a.Items is not null)
            {
                given[a.Name] = a;
            }
        }

        if (given.Count == 0)
        {
            return;
        }

        w.WriteStartObject("params");
        foreach (KeyValuePair<string, Messages.MessageArg> p in given)
        {
            if (p.Value.Items is not { } items)
            {
                w.WriteString(p.Key, p.Value.Value);
                continue;
            }

            // list 参数（组合条目）：对象数组，字段按字节序，缺值字段省略。
            w.WriteStartArray(p.Key);
            foreach (Messages.MessageArg[] item in items)
            {
                var fields = new SortedDictionary<string, string>(StringComparer.Ordinal);
                foreach (Messages.MessageArg f in item)
                {
                    if (f.Value is not null)
                    {
                        fields[f.Name] = f.Value;
                    }
                }

                w.WriteStartObject();
                foreach (KeyValuePair<string, string> f in fields)
                {
                    w.WriteString(f.Key, f.Value);
                }

                w.WriteEndObject();
            }

            w.WriteEndArray();
        }

        w.WriteEndObject();
    }
}
