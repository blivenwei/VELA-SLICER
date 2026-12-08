using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>Typed validation of a document's known keys. Number, int, bool and point errors are E-CFG-PARSE in strict mode and
/// W-CFG-UNPARSED on import; unknown enum values are W-CFG-UNPARSED in both modes.</summary>
public static class ConfigValidation
{
    public static void Validate(ConfigDocument document, ParseMode mode, string scope, ConfigDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(diagnostics);
        foreach (KeyValuePair<string, ConfigValue> kv in document.Entries)
        {
            if (FirstInvalid(kv.Key, kv.Value, out int slot, out ConfigTypes.Failure failure, out string text))
            {
                // 原版读入时替换的布尔值与照 C++ 流读数的冷却键严格模式也只告警，随后由读入替换〔Lix Config.cpp〕。
                bool strict = mode == ParseMode.Strict
                    && !(failure == ConfigTypes.Failure.BoolValue && LixDefaults.SubstitutesBool(kv.Key, kv.Value))
                    && !(failure is ConfigTypes.Failure.IntSyntax or ConfigTypes.Failure.NumberSyntax && LixDefaults.SubstitutesNumber(kv.Key, kv.Value));
                string clause = failure == ConfigTypes.Failure.UnknownEnumValue ? "S-CFG-001 3.8.4(d)" : "S-CFG-001 3.2.8";
                string id = failure switch
                {
                    ConfigTypes.Failure.NumberSyntax => strict ? "E-CFG-PARSE.number_syntax" : "W-CFG-UNPARSED.number_syntax",
                    ConfigTypes.Failure.IntSyntax => strict ? "E-CFG-PARSE.int_syntax" : "W-CFG-UNPARSED.int_syntax",
                    ConfigTypes.Failure.BoolValue => strict ? "E-CFG-PARSE.bool_value" : "W-CFG-UNPARSED.bool_value",
                    ConfigTypes.Failure.PointSyntax => strict ? "E-CFG-PARSE.point_syntax" : "W-CFG-UNPARSED.point_syntax",
                    ConfigTypes.Failure.UnknownEnumValue => "W-CFG-UNPARSED.unknown_enum_value",
                    _ => throw new InvalidOperationException("internal error: typed validation failure " + failure + " has no message (S-MSG-001)"),
                };
                diagnostics.AddMessage(id, clause, kv.Key, scope, slot, text, new Messages.MessageArg("text", text));
            }
        }
    }

    /// <summary>First element of a known key whose text does not parse for the key's type.</summary>
    public static bool FirstInvalid(string key, ConfigValue value, out int slot, out ConfigTypes.Failure failure, out string text)
    {
        ArgumentNullException.ThrowIfNull(value);
        slot = -1;
        failure = ConfigTypes.Failure.None;
        text = string.Empty;
        KeyDefinition? def = KeyRegistry.Find(key);
        if (def is null || value.Shape == ValueShape.Raw || value.ShapeUnparsed)
        {
            return false;
        }

        if (value.Shape == ValueShape.Scalar)
        {
            if (!ConfigTypes.TryParseElement(def, value.Text, false, out _, out failure))
            {
                text = value.Text;
                return true;
            }

            return false;
        }

        IReadOnlyList<string> el = value.Elements;
        for (int i = 0; i < el.Count; i++)
        {
            if (!ConfigTypes.TryParseElement(def, el[i], true, out _, out failure))
            {
                slot = i;
                text = el[i];
                return true;
            }
        }

        return false;
    }
}
