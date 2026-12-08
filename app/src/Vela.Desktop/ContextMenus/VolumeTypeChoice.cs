namespace Vela.Desktop.ContextMenus;

/// <summary>The rules of the original change_part_type before its dialog opens, free of Avalonia so they are unit tested. The engine
/// applies the same rules again (VolumeEdit "type").</summary>
public static class VolumeTypeChoice
{
    public const string LastSolidPartText = "The type of the last solid object part is not to be changed.";
    public const string Caption = "Choose part type", Message = "Type:";

    /// <summary>The choices in ModelVolumeType order: Part, Negative Part, Modifier, and for volumes that are neither text nor SVG also
    /// Support Blocker and Support Enforcer. The index of a choice is its type.</summary>
    public static IReadOnlyList<string> Choices(bool textOrSvg) => textOrSvg
        ? ["Part", "Negative Part", "Modifier"]
        : ["Part", "Negative Part", "Modifier", "Support Blocker", "Support Enforcer"];

    /// <summary>The selected volume is a model part (type 0) and the only model part of its object.</summary>
    /// <param name="types">The ModelVolumeType of every volume of the object, in order.</param>
    public static bool IsLastSolidPart(IReadOnlyList<int> types, int volumeIndex)
    {
        ArgumentNullException.ThrowIfNull(types);
        return volumeIndex >= 0 && volumeIndex < types.Count && types[volumeIndex] == 0 && types.Count(t => t == 0) == 1;
    }

    public static int Initial(int currentType, bool textOrSvg) => currentType >= 0 && currentType < Choices(textOrSvg).Count ? currentType : -1;

    public static int? Outcome(int currentType, int? chosen) => chosen is { } c && c >= 0 && c != currentType ? c : null;
}
