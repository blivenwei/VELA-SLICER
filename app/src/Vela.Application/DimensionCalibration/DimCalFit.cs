using System.Globalization;

namespace Vela.Application.DimensionCalibration;

/// <summary>The fit of one preset's points: one shared s over every nozzle diameter, each diameter n its own c_n (outer) and h_n
/// (hole), e_n the mean of its elephant foot points' (W − A)/2 + s·p_e. Outer and hole nominals are already normalised to k = 1 and
/// zero compensation, so the fit never looks at k. Valid per diameter: 0.95 ≤ s ≤ 1.05, |c_n|, |h_n| ≤ 0.5, −0.5 ≤ e_n ≤ 0.5,
/// residual ≤ 0.15 (all with 1e-9).</summary>
public static class DimCalFit
{
    public const string Outer = "outer", Hole = "hole", Foot = "foot";

    /// <summary>The general piece's seven values.</summary>
    public static readonly (string Feature, string Kind, double Nominal)[] GeneralFeatures =
    [
        ("armX", Outer, 80), ("armY", Outer, 50), ("square10", Outer, 10), ("square20", Outer, 20),
        ("hole6", Hole, 6), ("hole10", Hole, 10), ("foot20", Foot, 20),
    ];

    /// <summary>s can be solved: some diameter has outer points of at least two nominal sizes spanning at least 30 mm.</summary>
    public static bool Solvable(IEnumerable<DimCalNozzleRecord> nozzles) => nozzles.Any(n =>
    {
        var nominals = n.Points.Where(p => p.Kind == Outer).Select(p => (decimal)p.Nominal).Distinct().ToArray();
        return nominals.Length >= 2 && (double)(nominals.Max() - nominals.Min()) >= 30 - DimCalNumbers.Tolerance;
    });

    /// <summary>The joint least squares fit (closed form). Null when s cannot be solved; a diameter missing a kind is invalid.</summary>
    public static DimCalPresetResult? Fit(IReadOnlyList<DimCalNozzleRecord> nozzles)
    {
        if (!Solvable(nozzles)) return null;
        double sxx = 0, sxy = 0;
        foreach (var n in nozzles)
            foreach (var kind in new[] { Outer, Hole })
            {
                var group = n.Points.Where(p => p.Kind == kind).ToArray();
                if (group.Length == 0) continue;
                double l = group.Average(p => p.Nominal), m = group.Average(p => p.Measured);
                sxx += group.Sum(p => (p.Nominal - l) * (p.Nominal - l));
                sxy += group.Sum(p => (p.Nominal - l) * (p.Measured - m));
            }
        var s = sxy / sxx;
        var sValid = s >= 0.95 - DimCalNumbers.Tolerance && s <= 1.05 + DimCalNumbers.Tolerance;
        var results = new List<DimCalNozzleResult>();
        double residualMax = 0;
        foreach (var n in nozzles)
        {
            var outer = n.Points.Where(p => p.Kind == Outer).ToArray();
            var hole = n.Points.Where(p => p.Kind == Hole).ToArray();
            var foot = n.Points.Where(p => p.Kind == Foot).ToArray();
            var complete = outer.Length > 0 && hole.Length > 0 && foot.Length > 0;
            double c = outer.Length > 0 ? (outer.Average(p => p.Measured) - s * outer.Average(p => p.Nominal)) / 2 : 0;
            double h = hole.Length > 0 ? (s * hole.Average(p => p.Nominal) - hole.Average(p => p.Measured)) / 2 : 0;
            double e = foot.Length > 0 ? foot.Average(p => FootValue(p, s)) : 0;
            double residual = 0;
            foreach (var p in outer) residual = Math.Max(residual, Math.Abs(p.Measured - s * p.Nominal - 2 * c));
            foreach (var p in hole) residual = Math.Max(residual, Math.Abs(p.Measured - s * p.Nominal + 2 * h));
            foreach (var p in foot) residual = Math.Max(residual, Math.Abs(FootValue(p, s) - e));
            residualMax = Math.Max(residualMax, residual);
            var valid = complete && sValid && double.IsFinite(c) && double.IsFinite(h) && double.IsFinite(e)
                && Math.Abs(c) <= 0.5 + DimCalNumbers.Tolerance && Math.Abs(h) <= 0.5 + DimCalNumbers.Tolerance
                && e >= -0.5 - DimCalNumbers.Tolerance && e <= 0.5 + DimCalNumbers.Tolerance
                && residual <= 0.15 + DimCalNumbers.Tolerance;
            results.Add(new(n.Diameter, c, h, e, n.Points.Length, valid));
        }
        return new(s, residualMax, results.ToArray());
    }

    /// <summary>The out-of-range items of a fit, for the refusal message ("s=1.06", "0.4: c=0.61", "residual=0.2").</summary>
    public static IEnumerable<string> Problems(IReadOnlyList<DimCalNozzleRecord> nozzles, DimCalPresetResult? r)
    {
        var inv = CultureInfo.InvariantCulture;
        if (r is null) { yield return "s cannot be fitted"; yield break; }
        if (r.S < 0.95 - DimCalNumbers.Tolerance || r.S > 1.05 + DimCalNumbers.Tolerance) yield return "s=" + r.S.ToString("0.#####", inv);
        foreach (var n in r.Nozzles)
        {
            var prefix = n.Diameter + " mm: ";
            if (Math.Abs(n.C) > 0.5 + DimCalNumbers.Tolerance) yield return prefix + "c=" + n.C.ToString("0.###", inv);
            if (Math.Abs(n.H) > 0.5 + DimCalNumbers.Tolerance) yield return prefix + "h=" + n.H.ToString("0.###", inv);
            if (n.E < -0.5 - DimCalNumbers.Tolerance || n.E > 0.5 + DimCalNumbers.Tolerance) yield return prefix + "e=" + n.E.ToString("0.###", inv);
            var points = nozzles.First(x => x.Diameter == n.Diameter).Points;
            if (!points.Any(p => p.Kind == Outer) || !points.Any(p => p.Kind == Hole) || !points.Any(p => p.Kind == Foot)) yield return prefix + "missing values";
        }
        if (r.ResidualMax > 0.15 + DimCalNumbers.Tolerance) yield return "residual=" + r.ResidualMax.ToString("0.###", inv);
    }

    /// <summary>An elephant foot point at zero compensation: (W − A)/2 + s·p_e.</summary>
    internal static double FootValue(DimCalPoint p, double s) => (p.Measured - (p.Side ?? p.Nominal)) / 2 + s * (p.Compensation ?? 0);

    /// <summary>Unrounded: outer −c/s, hole h/s, elephant foot max(0, e/s).</summary>
    public static (double Contour, double Hole, double Foot) Compensations(double s, DimCalNozzleResult n) => (-n.C / s, n.H / s, Math.Max(0, n.E / s));

    /// <summary>Measured minus what the fit predicts: outer s·L + 2c, hole s·D − 2h, foot side + 2(e − s·p_e).</summary>
    public static double Residual(DimCalPoint point, double s, DimCalNozzleResult n) => point.Kind switch
    {
        Hole => point.Measured - (s * point.Nominal - 2 * n.H),
        Foot => point.Measured - ((point.Side ?? point.Nominal) + 2 * (n.E - s * (point.Compensation ?? 0))),
        _ => point.Measured - (s * point.Nominal + 2 * n.C),
    };

    /// <summary>Points whose residual exceeds this are marked red.</summary>
    public const double ResidualMark = 0.1;
}
