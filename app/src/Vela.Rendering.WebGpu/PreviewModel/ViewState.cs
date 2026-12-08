using Vela.Contracts;

namespace Vela.Rendering.WebGpu.PreviewModel;

/// <summary>Port of the libvgcode view state the sliders and legend drive: Layers view range, ViewRange (full / enabled / visible
/// with their clamping), the visibility maps, and the native step list (make_steps over the enabled range) the moves slider
/// indexes.</summary>
public sealed class ViewState
{
    private readonly PathVertices v;
    private readonly uint[] layerFirstVertex;
    public int LayerCount { get; }
    public bool[] RoleVisible { get; } = Enumerable.Repeat(true, (int)LibRole.Count).ToArray();
    public bool[] OptionVisible { get; } = [false, false, false, false, true, false, false, false, false];
    public bool SpiralVase { get; init; }
    /// <summary>libvgcode top_layer_only_view_range: the moves slider steps through the top layer only, the layers below stay drawn.
    /// On, as the originals. Known difference: the layers below are not greyed while the moves slider is short of the end.</summary>
    public bool TopLayerOnly { get; init; } = true;
    public (uint Min, uint Max) LayerRange { get; private set; }
    private Range full, enabled, visible;
    public (uint Min, uint Max) Full => (full.Min, full.Max);
    public (uint Min, uint Max) Enabled => (enabled.Min, enabled.Max);
    public (uint Min, uint Max) Visible => (visible.Min, visible.Max);
    private uint[]? steps;
    private int stepCount = -1;

    private struct Range
    {
        public uint Min, Max;
        public void Set(uint min, uint max) { if (max < min) (min, max) = (max, min); Min = min; Max = max; }
        public readonly void Clamp(ref Range other) { other.Min = Math.Clamp(other.Min, Min, Max); other.Max = Math.Clamp(other.Max, Min, Max); }
    }
    private void SetFull(uint min, uint max) { full.Set(min, max); full.Clamp(ref enabled); enabled.Clamp(ref visible); }
    private void SetEnabled(uint min, uint max) { enabled.Set(min, max); enabled.Clamp(ref visible); }
    private void SetVisible(uint min, uint max) { visible.Set(min, max); enabled.Clamp(ref visible); }

    public ViewState(PathVertices vertices)
    {
        v = vertices;
        LayerCount = v.Count == 0 ? 0 : (int)v.LayerId[v.Count - 1] + 1;
        // ViewerImpl::load: first vertex of each layer, back to front so empty layers inherit the next one.
        layerFirstVertex = new uint[LayerCount];
        Array.Fill(layerFirstVertex, (uint)v.Count);
        for (var i = v.Count; i > 0; i--)
            if (v.RawLayerId[i - 1] < LayerCount) layerFirstVertex[v.RawLayerId[i - 1]] = (uint)(i - 1);   // raw ids
        for (var i = LayerCount - 1; i > 0; i--) layerFirstVertex[i - 1] = Math.Min(layerFirstVertex[i - 1], layerFirstVertex[i]);
        LayerRange = (0, (uint)Math.Max(0, LayerCount - 1));
        UpdateFullRange();
        SetVisible(enabled.Min, enabled.Max);
    }

    public bool IsVisible(int i)
    {
        var option = PathVertices.ToOption(v.Type[i]);
        return option == OptionType.Count ? v.Type[i] == PreviewMoveType.Extrude && RoleVisible[(int)v.Role[i]] : OptionVisible[(int)option];
    }

    public void SetLayerRange(uint min, uint max)
    {
        if (LayerCount == 0) return;
        LayerRange = (Math.Min(min, (uint)LayerCount - 1), Math.Min(max, (uint)LayerCount - 1));
        if (LayerRange.Max < LayerRange.Min) LayerRange = (LayerRange.Max, LayerRange.Min);
        UpdateFullRange();
        SetVisible(enabled.Min, enabled.Max);
    }

    public bool SetStepRange(uint first, uint last)
    {
        var s = Steps();
        if (first > last || last >= s.Length) return false;
        UpdateFullRange();
        SetVisible(s[Math.Min(first, (uint)s.Length - 1)] - 1, s[Math.Min(last, (uint)s.Length - 1)] - 1);
        return true;
    }

    public void SetRoleVisible(LibRole role, bool value)
    {
        if (RoleVisible[(int)role] == value) return;
        RoleVisible[(int)role] = value;
        DropSteps();
        UpdateFullRange();
    }

    public void SetOptionVisible(OptionType option, bool value)
    {
        if (OptionVisible[(int)option] == value) return;
        OptionVisible[(int)option] = value;
        DropSteps();
        var old = enabled;
        UpdateFullRange();
        if ((old.Min, old.Max) == (enabled.Min, enabled.Max)) return;
        if ((old.Min, old.Max) == (visible.Min, visible.Max)) SetVisible(enabled.Min, enabled.Max);
        else if (TopLayerOnly && enabled.Min < visible.Min) SetVisible(enabled.Min, visible.Max);
    }

    /// <summary>Make_steps over the enabled range: vertex index + 1 of the last vertex of each G-code line.</summary>
    /// <summary>Length of <see cref="Steps"/> without building the list (the summary needs only the count on every slider move; the
    /// list itself is built when the moves slider is used).</summary>
    public int StepCount()
    {
        if (steps is not null) return steps.Length;
        if (stepCount >= 0) return stepCount;
        var any = false;
        for (var i = enabled.Min; !any && i <= enabled.Max && i < v.Count; i++) any = IsVisible((int)i);
        if (!any || v.Count == 0) return stepCount = 0;
        var last = Math.Min(enabled.Max, (uint)v.Count - 1);
        var count = 0;
        uint lastGcode = 0;
        for (var i = enabled.Min; i <= last; i++)
            if (count == 0 || lastGcode != v.GcodeId[i]) { count++; lastGcode = v.GcodeId[i]; }
        return stepCount = count;
    }

    public uint[] Steps()
    {
        if (steps is not null) return steps;
        var any = false;
        for (var i = enabled.Min; !any && i <= enabled.Max && i < v.Count; i++) any = IsVisible((int)i);
        if (!any || v.Count == 0) return steps = [];
        var last = Math.Min(enabled.Max, (uint)v.Count - 1);
        var result = new uint[last - enabled.Min + 1];
        var count = 0;
        uint lastGcode = 0;
        for (var i = enabled.Min; i <= last; i++)
        {
            if (count > 0 && lastGcode == v.GcodeId[i]) result[count - 1] = i + 1;
            else { result[count++] = i + 1; lastGcode = v.GcodeId[i]; }
        }
        Array.Resize(ref result, count);
        return steps = result;
    }

    public (uint First, uint Last) SegmentRange()
    {
        var first = TopLayerOnly ? full.Min : visible.Min;
        if (SpiralVase && LayerRange.Min > 0 && LayerRange.Min == LayerRange.Max && first > 0) first--;
        return (first, visible.Max);
    }

    private uint[]? optionIds;
    public uint[] OptionVertices()
    {
        if (optionIds is null)
        {
            var ids = new List<uint>();
            for (var i = 0; i < v.Count; i++) if (PathVertices.ToOption(v.Type[i]) is not (OptionType.Count or OptionType.Travels or OptionType.Wipes)) ids.Add((uint)i);
            optionIds = ids.ToArray();
        }
        if (v.Count == 0) return [];
        var (first, last) = SegmentRange();
        if (PathVertices.ToOption(v.Type[(int)visible.Max]) is not (OptionType.Count or OptionType.Travels or OptionType.Wipes) && last + 1 < v.Count) last++;
        var start = Array.BinarySearch(optionIds, first);
        if (start < 0) start = ~start;
        var result = new List<uint>();
        for (var k = start; k < optionIds.Length && optionIds[k] < last; k++)
            if (OptionVisible[(int)PathVertices.ToOption(v.Type[(int)optionIds[k]])]) result.Add(optionIds[k]);
        return result.ToArray();
    }

    private void UpdateFullRange()
    {
        var old = enabled;
        UpdateFullRangeCore();
        // the steps depend on the enabled range and the visibility maps only (the setters of those drop them too), so dragging the
        // moves slider keeps them
        if ((old.Min, old.Max) != (enabled.Min, enabled.Max)) DropSteps();
    }
    private void DropSteps() { steps = null; stepCount = -1; }

    private void UpdateFullRangeCore()
    {
        if (v.Count == 0) { SetFull(0, 0); SetEnabled(0, 0); return; }
        var travels = OptionVisible[(int)OptionType.Travels];
        var wipes = OptionVisible[(int)OptionType.Wipes];
        var count = v.Count;
        var first = LayerRange.Min < layerFirstVertex.Length ? (int)layerFirstVertex[LayerRange.Min] : 0;
        while (first != count && (v.RawLayerId[first] < LayerRange.Min || !IsVisible(first))) first++;
        if (first != 0 && first != count && v.Type[first] == PreviewMoveType.Extrude) first--;
        if (first == count) { SetFull(0, 0); SetEnabled(full.Min, full.Max); return; }
        if (travels || wipes)
            while (first != 0 && ((travels && v.Type[first] == PreviewMoveType.Travel) || (wipes && v.Type[first] == PreviewMoveType.Wipe))) first--;
        var last = first;
        while (last != count && v.RawLayerId[last] <= LayerRange.Max) last++;
        if (last != first) last--;
        // remove disabled trailing options (reverse iterators: rev(first) - 1 points at first, rev(last) - 1 at last)
        int revFirst = first, revLast = last;
        var reduced = false;
        while (revLast != revFirst && !IsVisible(revLast)) { revLast--; reduced = true; }
        if (reduced && revLast >= 0) last = revLast;
        if (travels || wipes)
            while (last != count && last + 1 != count
                && ((travels && v.Type[last] == PreviewMoveType.Travel && v.Type[last + 1] == PreviewMoveType.Travel)
                    || (wipes && v.Type[last] == PreviewMoveType.Wipe && v.Type[last + 1] == PreviewMoveType.Wipe)))
                last++;
        if (first != last) SetFull((uint)first, (uint)last); else SetFull(0, 0);
        if (!TopLayerOnly) { SetEnabled(full.Min, full.Max); return; }
        // top_layer_only_view_range: the enabled range is the top layer's, starting one vertex before its first visible vertex and
        // ending with the full range. Known difference: libvgcode walks on to the end of the file when the top layer has nothing
        // visible; here the walk stays in the full range, so a top layer without visible moves leaves the last visible line of the selection.
        var top = (int)full.Min;
        var shortened = false;
        while (top < (int)full.Max && (v.RawLayerId[top] < LayerRange.Max || !IsVisible(top))) { top++; shortened = true; }
        if (v.RawLayerId[top] < LayerRange.Max || !IsVisible(top)) { SetEnabled(full.Max, full.Max); return; }
        if (shortened) top--;
        if (SpiralVase && LayerRange.Min > 0 && LayerRange.Min == LayerRange.Max && top > 0) top--;
        SetEnabled((uint)top, full.Max);
    }
}
