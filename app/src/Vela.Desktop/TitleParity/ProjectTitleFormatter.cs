using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop.TitleParity;
public sealed record ProjectTitles(string CustomTitle,string WindowTitle);
public static class ProjectTitleFormatter
{
 public static KernelResult<ProjectTitles> Format(ProjectSaveState? state,string? localizedUntitled)
 {
  if(state is null || string.IsNullOrEmpty(localizedUntitled))return new(ErrorCode.InvalidArgument,null,"Title state or localized Untitled is unavailable.");
  try {
   string name;
   if(state.CurrentLocation is null)name=localizedUntitled;
   else {
    if(string.IsNullOrWhiteSpace(state.CurrentLocation) || !Path.IsPathFullyQualified(state.CurrentLocation) || Path.EndsInDirectorySeparator(state.CurrentLocation))return new(ErrorCode.InvalidArgument,null,"Committed title path must identify an absolute file.");
    name=Path.GetFileNameWithoutExtension(state.CurrentLocation);
    if(string.IsNullOrEmpty(name))return new(ErrorCode.InvalidArgument,null,"Committed title filename is empty.");
   }
   var custom=(state.IsDirty?"*":"")+name;
   return new(ErrorCode.Success,new(custom,custom+" - "+ProductBrand.DisplayName));
  }catch(ArgumentException ex){return new(ErrorCode.InvalidArgument,null,ex.Message);}
 }
}
