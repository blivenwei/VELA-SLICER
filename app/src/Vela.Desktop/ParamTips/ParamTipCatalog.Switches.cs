namespace Vela.Desktop.ParamTips;

// Picture cards of the three trial U1 switches: our own texts and pictures (tools/ParamTips/switch_tips.py), translated under the
// "param-tip" context. No details line: the time saved was measured on our own test print, which users do not know (owner 12-11).
internal static partial class ParamTipCatalog
{
    private static readonly Dictionary<string, ParamTip> SwitchEntries = new(StringComparer.Ordinal)
    {
        ["u1tco_skip_tower_ironing"] = new("", "u1tco_skip_tower_ironing",
            "After a head change the nozzle no longer circles on the prime tower to wipe itself; it starts purging at once.",
            "",
            "A little more stringing may reach the part. Try a small print first.", Wide: true),
        ["u1tco_short_toolchange_retract"] = new("", "u1tco_short_toolchange_retract",
            "At a head change the nozzle pulls its filament back only a short way, so the change is a little faster.",
            "",
            "A parked nozzle may drip a little. Check the part after a first print.", Wide: true),
        ["u1tco_tower_wide_fast_purge"] = new("", "u1tco_tower_wide_fast_purge",
            "The prime tower is printed with thicker lines and goes fast right after a head change, which saves time.",
            "",
            "The first one or two lines after a head change may come out thin, and the tower surface is rougher.", Wide: true),
    };
}
