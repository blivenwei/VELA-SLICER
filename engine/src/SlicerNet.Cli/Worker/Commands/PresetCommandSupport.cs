using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using SlicerNet.Core.Config;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>Shared plumbing of the preset commands: the process-wide <see cref="PresetLibrary"/> over
/// <c>&lt;resources&gt;/profiles</c>, payload checks, the 4 Mi-character frame budget and running the work off the reader
/// thread.</summary>
internal static class PresetCommandSupport
{
    /// <summary>The original Worker's control-frame budget in characters.</summary>
    public const int FrameBudget = 4 * 1024 * 1024;

    public const string NoResources = "Preset resources are not available: the worker was started without --resources.";

    private static readonly object Gate = new();
    private static PresetLibrary? library;

    /// <summary>The library for this Worker's resources root; null when the Worker has no <c>--resources</c>.</summary>
    public static PresetLibrary? Library(WorkerCommandContext context)
    {
        if (context.ResourcesRoot is not { } root)
        {
            return null;
        }

        string profiles = Path.Combine(root, "profiles");
        lock (Gate)
        {
            if (library is null || library.ProfilesRoot != profiles)
            {
                library = new PresetLibrary(profiles);
            }

            return library;
        }
    }

    /// <summary>A required string field: null with <paramref name="error"/> set when the payload is not an object, the field is
    /// missing, is an explicit JSON null, is not a string, or is empty.</summary>
    public static string? RequiredString(WorkerRequest request, string name, out string? error)
    {
        error = null;
        if (request.Payload.ValueKind != JsonValueKind.Object)
        {
            error = "The request payload must be an object.";
            return null;
        }

        if (!request.Payload.TryGetProperty(name, out JsonElement e) || e.ValueKind != JsonValueKind.String || e.GetString() is not { Length: > 0 } value)
        {
            error = "The " + name + " field must be a non-empty string.";
            return null;
        }

        return value;
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the thread pool and replies with its frame; a frame over the budget becomes the original's
    /// <c>Unsupported</c>, an unexpected exception <c>InternalError</c>.
    /// </summary>
    public static void RunAndReply(WorkerRequest request, WorkerCommandContext context, Func<string?> work)
    {
        _ = Task.Run(() =>
        {
            string frame;
            try
            {
                // null: the work found a case it does not handle; the request goes to the original as if TryHandle had returned false.
                if (work() is not { } done)
                {
                    context.Forward(request);
                    return;
                }

                frame = done;
                if (frame.Length > FrameBudget)
                {
                    frame = WorkerFrames.Response(request.RequestId, "result", "Unsupported", "Response exceeds control frame budget.");
                }
            }
            catch (Exception e)
            {
                // 内存不够也要有应答（负责人 2026-12-18：不得卡死），回 "Unsupported" + MemoryCheck 句。
                frame = WorkerFrames.Response(request.RequestId, "result", SlicerNet.Core.MemoryCheck.Code(e, "InternalError"),
                    SlicerNet.Core.MemoryCheck.Text(e, "Worker error: " + e.GetType().Name + "."));
            }

            context.Reply(frame);
        });
    }
}
