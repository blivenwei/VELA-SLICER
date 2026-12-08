using System.Runtime.CompilerServices;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary><c>project-mixed-filament-preview</c>：在工程混色配方的副本上预演一次编辑，只读、不加修订号。处理与 describe 共用 <see
/// cref="ProjectMixedFilamentQueryCommand"/>（载荷多一个 <c>edit</c>）。</summary>
internal static class ProjectMixedFilamentPreviewCommand
{
    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectMixedFilamentQueryCommand("project-mixed-filament-preview", true));
}
