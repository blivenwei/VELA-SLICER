namespace Vela.Desktop.ParamTips;

// Picture cards of the trial U1 switches: our own texts and pictures (tools/ParamTips/switch_tips.py), translated under the
// "param-tip" context. No details line: the time saved was measured on our own test print, which users do not know (owner 12-11).
internal static partial class ParamTipCatalog
{
    private static readonly Dictionary<string, ParamTip> SwitchEntries = new(StringComparer.Ordinal)
    {
        ["u1tco_skip_tower_ironing"] = new("", "u1tco_skip_tower_ironing",
            "After a head change the nozzle no longer circles on the prime tower to wipe itself; it starts purging at once.",
            "",
            "A little more stringing may reach the part. Try a small print first.", Wide: true),
    };
}
