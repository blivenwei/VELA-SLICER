using Vela.Contracts.TcoTyped;
using System.Text;
using System.Text.Json;
namespace Vela.Contracts.TcoTypedOwned;
/// <summary>Owned managed projection of one report snapshot; carries no native authority.</summary>
public sealed class TcoTypedSdkJobOwnedView
{
 public TcoSdk24JobReport Raw { get; }
 public TcoPrintSummaryDto PrintSummary { get; }
 public TcoToolchangeEventsDto ToolchangeEvents { get; }
 public TcoTimeBreakdownDto TimeBreakdown { get; }
 public TcoHeaterPlanDto HeaterPlan { get; }
 public TcoPurgePlanDto PurgePlan { get; }
 public TcoRegionExposureDto RegionExposure { get; }
 private TcoTypedSdkJobOwnedView(TcoSdk24JobReport raw,TcoPrintSummaryDto summary,TcoToolchangeEventsDto events,
  TcoTimeBreakdownDto time,TcoHeaterPlanDto heaters,TcoPurgePlanDto purge,TcoRegionExposureDto regions)
 {Raw=raw;PrintSummary=summary;ToolchangeEvents=events;TimeBreakdown=time;HeaterPlan=heaters;PurgePlan=purge;RegionExposure=regions;}
 public static KernelResult<TcoTypedSdkJobOwnedView> Create(TcoSdk24JobReport? raw)
 {
  if(raw is null)return new(ErrorCode.InvalidArgument,null,"Owned report is required.");
  var summary=Decode<TcoPrintSummaryDto>(raw.PrintSummary);
  if(!summary.IsSuccess)return new(summary.ErrorCode,null,summary.Message);
  var events=Decode<TcoToolchangeEventsDto>(raw.ToolchangeEvents);
  if(!events.IsSuccess)return new(events.ErrorCode,null,events.Message);
  var time=Decode<TcoTimeBreakdownDto>(raw.TimeBreakdown);
  if(!time.IsSuccess)return new(time.ErrorCode,null,time.Message);
  var heaters=Decode<TcoHeaterPlanDto>(raw.HeaterPlan);
  if(!heaters.IsSuccess)return new(heaters.ErrorCode,null,heaters.Message);
  var purge=Decode<TcoPurgePlanDto>(raw.PurgePlan);
  if(!purge.IsSuccess)return new(purge.ErrorCode,null,purge.Message);
  var regions=Decode<TcoRegionExposureDto>(raw.RegionExposure);
  if(!regions.IsSuccess)return new(regions.ErrorCode,null,regions.Message);
  var typedRows=time.Value!.TimeTable;
  if(typedRows.Length!=raw.TimeRows.Count)return new(ErrorCode.ProtocolMismatch,null,"Owned JSON/ABI row counts differ.");
  for(int i=0;i<typedRows.Length;i++)
  {
   var typed=typedRows[i];var abi=raw.TimeRows[i];
   if(!double.IsFinite(abi.ModelTimeSeconds)||abi.ModelTimeSeconds<0||abi.ByteOffset<0||abi.Layer<0||abi.ToolchangeIndex<0
    ||typed.ByteOffset!=abi.ByteOffset||typed.Layer!=abi.Layer||typed.ToolchangeIndex!=abi.ToolchangeIndex
    // Native JSON seconds have three decimal places. Preserve both values; this precision comparison is intentionally not bit equality.
    ||Math.Abs(typed.ModelTimeSeconds-abi.ModelTimeSeconds)>0.001)
    return new(ErrorCode.ProtocolMismatch,null,"Owned JSON/ABI time row differs at index "+i+".");
  }
  return new(ErrorCode.Success,new(raw,summary.Value!,events.Value!,time.Value!,heaters.Value!,purge.Value!,regions.Value!));
 }
 private static KernelResult<T> Decode<T>(JsonElement raw)where T:class
 {
  try{return TcoTypedDecoder.Decode<T>(Encoding.UTF8.GetBytes(raw.GetRawText()));}
  catch(InvalidOperationException ex){return new(ErrorCode.ProtocolMismatch,null,ex.Message);}
 }
}
