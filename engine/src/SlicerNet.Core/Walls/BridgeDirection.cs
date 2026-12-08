using System;
using System.Globalization;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Walls;

internal enum BridgeDirectionMode
{
    Auto,
    Fixed,

    FixedAligned,
    Relative,
    Unreadable,
}

internal static class BridgeDirection
{
    internal static readonly string[] DirectionKeys = ["bridge_angle", "relative_bridge_angle", "align_infill_direction_to_model"];

    internal static (BridgeDirectionMode Mode, double AngleRad) ReadMode(ConfigView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        ConfigRead<string> a = view.GetText(DirectionKeys[0]);
        if (!a.IsOk || !double.TryParse(a.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double deg) || !double.IsFinite(deg))
        {
            return (BridgeDirectionMode.Unreadable, 0);
        }

        if (deg <= 0)
        {
            return (BridgeDirectionMode.Auto, 0);
        }

        bool? relative = Bool(view.GetText(DirectionKeys[1]));
        bool? align = Bool(view.GetText(DirectionKeys[2]));
        if (relative is null || align is null)
        {
            return (BridgeDirectionMode.Unreadable, 0);
        }

        if (relative.Value)
        {
            return (BridgeDirectionMode.Relative, deg * Math.PI / 180);
        }

        return (align.Value ? BridgeDirectionMode.FixedAligned : BridgeDirectionMode.Fixed, deg * Math.PI / 180);
    }

    private static bool? Bool(ConfigRead<string> r) => !r.IsOk ? null : r.Value.Trim() switch { "0" => false, "1" => true, _ => null };
}
