using System.Text.Json;

namespace Vela.Contracts;

public readonly record struct TcoSdk24TimeRow(double ModelTimeSeconds, long ByteOffset, int Layer, int ToolchangeIndex);

/// <summary>Owned snapshots of six SDK reports and exported-job time rows; contains no native borrow.</summary>
public sealed class TcoSdk24JobReport
{
    public JsonElement PrintSummary { get; }
    public JsonElement ToolchangeEvents { get; }
    public JsonElement TimeBreakdown { get; }
    public JsonElement HeaterPlan { get; }
    public JsonElement PurgePlan { get; }
    public JsonElement RegionExposure { get; }
    public IReadOnlyList<TcoSdk24TimeRow> TimeRows { get; }
    public TcoSdk24JobReport(JsonElement printSummary, JsonElement toolchangeEvents, JsonElement timeBreakdown,
        JsonElement heaterPlan, JsonElement purgePlan, JsonElement regionExposure, IEnumerable<TcoSdk24TimeRow> timeRows)
    {
        PrintSummary = printSummary.Clone(); ToolchangeEvents = toolchangeEvents.Clone(); TimeBreakdown = timeBreakdown.Clone();
        HeaterPlan = heaterPlan.Clone(); PurgePlan = purgePlan.Clone(); RegionExposure = regionExposure.Clone();
        TimeRows = Array.AsReadOnly(timeRows.ToArray());
    }
}
