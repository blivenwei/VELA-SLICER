using System.Runtime.CompilerServices;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary><c>project-paint-commit</c>：发布应用的整份涂色为工程权威的新修订（+1）。处理与预览共用 <see cref="ProjectPaintAnnotationCommand"/>（<c>stroke</c> 为
/// null、<c>publishedSceneRevision</c> = 期望 + 1）。</summary>
internal static class ProjectPaintCommitCommand
{
    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectPaintAnnotationCommand("project-paint-commit", true));
}
