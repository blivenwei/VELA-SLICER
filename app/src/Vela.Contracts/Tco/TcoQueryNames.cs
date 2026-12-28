namespace Vela.Contracts.Tco;

/// <summary>Query names accepted by tco_get_json. The native side owns the list; the host passes names through and lets native
/// reject unknown ones with TCO_E_ARG. HEATER_PLAN, PURGE_PLAN and REGION_EXPOSURE stay known names, but SlicerNet no longer produces
/// them (nothing in the app reads them) and answers TCO_E_INTERNAL.</summary>
public static class TcoQueryNames
{
    public const string PrintSummary = "PRINT_SUMMARY";
    public const string ToolchangeEvents = "TOOLCHANGE_EVENTS";
    public const string TimeBreakdown = "TIME_BREAKDOWN";
    public const string HeaterPlan = "HEATER_PLAN";
    public const string PurgePlan = "PURGE_PLAN";
    public const string RegionExposure = "REGION_EXPOSURE";
    public const string LaneInput = "LANE_INPUT";
    public const string LanePlan = "LANE_PLAN";

    public static IReadOnlyList<string> All { get; } =
        [PrintSummary, ToolchangeEvents, TimeBreakdown, HeaterPlan, PurgePlan, RegionExposure, LaneInput, LanePlan];

    /// <summary>The schema id each query must answer with.</summary>
    public static string? SchemaFor(string query) => query switch
    {
        PrintSummary => "tco.print_summary/1",
        ToolchangeEvents => "tco.toolchange_events/1",
        TimeBreakdown => "tco.time_breakdown/1",
        HeaterPlan => "tco.heater_plan/1",
        PurgePlan => "tco.purge_plan/1",
        RegionExposure => "tco.region_exposure/1",
        LaneInput => "tco.lane_input/1",
        LanePlan => "tco.lane_plan/1",
        _ => null,
    };
}
