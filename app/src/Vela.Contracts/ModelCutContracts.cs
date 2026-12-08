using System.Text;
using System.Text.Json;
namespace Vela.Contracts;

/// <summary>A world-space cut plane: row-major rigid 4x4, rotation determinant +1. Native preserves painting.
/// The selected object must have exactly one instance; a cut always targets that entire object.</summary>
public sealed record ModelCutInput(int Object, int Instance, IReadOnlyList<double> PlaneTransform,
    bool KeepUpper, bool KeepLower, bool PlaceUpperOnCut, bool PlaceLowerOnCut, string OwnedPath);
public sealed record ProjectCutInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, ulong ObjectId, ulong InstanceId, JsonElement Cut);
public sealed record ProjectTransformsInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, JsonElement Transforms);
public sealed record ProjectInstanceTransform(ulong ObjectId, ulong InstanceId, IReadOnlyList<double> Transform);

/// <summary>cut-model reply: {sceneValidation}. Project cut/transforms reply: ProjectWorkerConfigured.
/// Project payloads carry the existing authority/CAS envelope; only Cut/Transforms is passed as native JSON.</summary>
public static class ModelCutProtocol
{
    public const int MaximumCutBytes = 32768, MaximumProjectTransformBytes = 1024 * 1024, MaximumProjectTransforms = 4096;
    public const double MaximumMatrixMagnitude = 1e6;
    public const string Command = "cut-model", ProjectCutCommand = "project-cut", ProjectTransformCommand = "project-transforms";
    public static readonly string[] CutFields = ["planeTransform", "keepUpper", "keepLower", "placeUpperOnCut", "placeLowerOnCut"];
    public static readonly string[] ModelFields = ["object", "instance", "planeTransform", "keepUpper", "keepLower", "placeUpperOnCut", "placeLowerOnCut", "ownedPath"];
    public static readonly string[] ProjectCutFields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "objectId", "instanceId", "cut"];
    public static readonly string[] ProjectTransformFields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "transforms"];
    public static bool ExactFields(JsonElement value, IReadOnlyList<string> fields)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(p => fields.Contains(p.Name, StringComparer.Ordinal) && seen.Add(p.Name)) && seen.Count == fields.Count;
    }
    public static bool ValidBinding(Guid session, Guid authority, ulong nativeRevision, long sceneRevision, long publishedRevision) =>
        session != Guid.Empty && authority != Guid.Empty && nativeRevision != ulong.MaxValue
        && sceneRevision >= 0 && sceneRevision < long.MaxValue && publishedRevision == sceneRevision + 1;
    public static bool ValidModel(JsonElement value) => ExactFields(value, ModelFields)
        && Encoding.UTF8.GetByteCount(value.GetRawText()) <= MaximumCutBytes
        && value.GetProperty("object").ValueKind == JsonValueKind.Number && value.GetProperty("object").TryGetInt32(out var obj) && obj >= 0
        && value.GetProperty("instance").ValueKind == JsonValueKind.Number && value.GetProperty("instance").TryGetInt32(out var instance) && instance >= 0
        && value.GetProperty("ownedPath").ValueKind == JsonValueKind.String
        && ValidCutValues(value);
    public static bool ValidCut(JsonElement value) => ExactFields(value, CutFields)
        && Encoding.UTF8.GetByteCount(value.GetRawText()) <= MaximumCutBytes && ValidCutValues(value);
    private static bool ValidCutValues(JsonElement value) =>
        CutFields.Skip(1).All(k => value.GetProperty(k).ValueKind is JsonValueKind.True or JsonValueKind.False)
        && (value.GetProperty("keepUpper").GetBoolean() || value.GetProperty("keepLower").GetBoolean())
        && ValidMatrix(value.GetProperty("planeTransform"), rigid: true);
    public static bool ValidProjectTransforms(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        // An optional "assemble" flag (the assembly view's move / rotate change the assembly matrices only).
        var hasAssemble = value.TryGetProperty("assemble", out var assemble);
        if (hasAssemble && assemble.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        string[] fields = value.TryGetProperty("volumes", out var volumes) ? ["instances", "volumes", "drop"] : ["instances", "drop"];
        if (!ExactFields(value, hasAssemble ? [.. fields, "assemble"] : fields)
            || Encoding.UTF8.GetByteCount(value.GetRawText()) > MaximumProjectTransformBytes || value.GetProperty("drop").ValueKind != JsonValueKind.String
            || value.GetProperty("drop").GetString() is not ("rotate" or "move" or "none") || value.GetProperty("instances").ValueKind != JsonValueKind.Array) return false;
        var seen = new HashSet<(ulong Object, ulong Instance)>();
        var entries = value.GetProperty("instances");
        if (entries.GetArrayLength() > MaximumProjectTransforms
            || !entries.EnumerateArray().All(entry => ExactFields(entry, ["objectId", "instanceId", "transform"])
            && entry.GetProperty("objectId").ValueKind == JsonValueKind.Number && entry.GetProperty("objectId").TryGetUInt64(out var obj) && obj != 0
            && entry.GetProperty("instanceId").ValueKind == JsonValueKind.Number && entry.GetProperty("instanceId").TryGetUInt64(out var instance) && instance != 0
            && seen.Add((obj, instance)) && ValidMatrix(entry.GetProperty("transform"), rigid: false))) return false;
        if (volumes.ValueKind == JsonValueKind.Undefined) return entries.GetArrayLength() > 0;
        if (volumes.ValueKind != JsonValueKind.Array || entries.GetArrayLength() + volumes.GetArrayLength() is < 1 or > MaximumProjectTransforms) return false;
        var instanceObjects = seen.Select(x => x.Object).ToHashSet();
        var parts = new HashSet<(ulong Object, ulong Volume)>();
        return volumes.EnumerateArray().All(entry => ExactFields(entry, ["objectId", "volumeId", "transform"])
            && entry.GetProperty("objectId").ValueKind == JsonValueKind.Number && entry.GetProperty("objectId").TryGetUInt64(out var obj) && obj != 0
            && entry.GetProperty("volumeId").ValueKind == JsonValueKind.Number && entry.GetProperty("volumeId").TryGetUInt64(out var volume) && volume != 0
            && !instanceObjects.Contains(obj) && parts.Add((obj, volume)) && ValidMatrix(entry.GetProperty("transform"), rigid: false));
    }
    public static bool ValidMatrix(JsonElement value, bool rigid)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 16) return false;
        var matrix = new double[16]; var i = 0;
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out var number) || !double.IsFinite(number) || Math.Abs(number) > MaximumMatrixMagnitude) return false;
            matrix[i++] = number;
        }
        const double epsilon = 1e-6;
        if (matrix[12] != 0 || matrix[13] != 0 || matrix[14] != 0 || matrix[15] != 1) return false;
        var det = matrix[0] * (matrix[5] * matrix[10] - matrix[6] * matrix[9])
            - matrix[1] * (matrix[4] * matrix[10] - matrix[6] * matrix[8]) + matrix[2] * (matrix[4] * matrix[9] - matrix[5] * matrix[8]);
        if (!double.IsFinite(det) || Math.Abs(det) <= 1e-12) return false;
        if (!rigid) return true; // mirrors need an invertible affine matrix, negative determinant included
        if (Math.Abs(det - 1) > epsilon) return false;
        // As Eigen::isApprox(R^T R, I, 1e-6): squared Frobenius distance relative to the smaller norm.
        double difference = 0, norm = 0;
        for (var a = 0; a < 3; a++)
            for (var b = 0; b < 3; b++)
            {
                var dot = Enumerable.Range(0, 3).Sum(r => matrix[r * 4 + a] * matrix[r * 4 + b]);
                var delta = dot - (a == b ? 1 : 0); difference += delta * delta; norm += dot * dot;
            }
        if (difference > epsilon * epsilon * Math.Min(norm, 3)) return false;
        return true;
    }
}
