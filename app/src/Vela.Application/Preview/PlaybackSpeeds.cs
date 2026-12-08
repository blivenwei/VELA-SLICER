namespace Vela.Application.Preview;

/// <summary>The toolhead player's speeds: always 1x, 10x and 50x (the default), plus up to two from the slice's total time T: B plays
/// the print in about a minute (T / 60), A in about 20 s (T / 20), each rounded to the nearest multiple of 10 (half up) and offered
/// only above 50x and when not already listed. Ascending: 1, 10, 50, B, A.</summary>
public static class PlaybackSpeeds
{
    public const double Default = 50;
    private static readonly double[] Fixed = [1, 10, Default];

    public static double[] For(double totalSeconds)
    {
        var list = new List<double>(Fixed);
        if (double.IsFinite(totalSeconds) && totalSeconds > 0)
            foreach (var target in new[] { 60d, 20d })
            {
                var factor = RoundToTen(totalSeconds / target);
                if (factor > Default && !list.Contains(factor)) list.Add(factor);
            }
        list.Sort();
        return [.. list];
    }

    public static double RoundToTen(double value) => Math.Floor(value / 10 + 0.5) * 10;
}
