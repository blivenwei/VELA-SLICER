using System.Numerics;
using Vela.Application;

namespace Vela.Desktop;

// The explosion driven by the project's explosion plan (engine D-UI-024 section 11). The slider runs in three segments:
//   1 .. GroupsEnd            the groups move apart, each as a rigid whole; the anchor group stays
//   GroupsEnd .. FastenersEnd  pins and plugs come out along their own directions
//   FastenersEnd .. BodiesEnd  the other pieces of each group move apart; pins and plugs follow the piece they sit in
// A piece with a direction moves by direction × (travel + gap) on top of its host's movement. A group leaves by the movement of its
// exit member: the first member whose host is in another group. Pieces without a direction, groups without an exit member and
// objects outside the plan use the stacking rule, a translation of Bambu Studio's AssemblyStepsUtils::auto_explode_current_keyframe.
// Nothing is checked for collisions.
internal static partial class AssemblyExplosion
{
    /// <summary>The slider values where the segments end.</summary>
    internal const float GroupsEnd = 2f, FastenersEnd = 2.5f, BodiesEnd = 3f;

    /// <summary>Added to a travel so the pieces read as apart, in mm: between groups, and between the pieces of a group. Chosen on
    /// the 51-piece figure the feature was built for (engine D-UI-024 11.7): with these two no piece comes within 3 mm of a piece
    /// it moved against at the slider's 2 and 2.5, and at 3 nothing is closer than in the plan author's own layout. The way between
    /// those values is a straight line and is not checked: on that figure the hands still pass through the pulled hip plugs between
    /// 2.5 and 3 (known limit, 11.6).</summary>
    internal const float GroupGap = 28f, MemberGap = 6f;

    /// <summary>How far each segment has run at <paramref name="ratio"/>, 0..1 each.</summary>
    internal static (float Groups, float Fasteners, float Bodies) Stages(float ratio) =>
        (Math.Clamp((ratio - 1) / (GroupsEnd - 1), 0, 1), Math.Clamp((ratio - GroupsEnd) / (FastenersEnd - GroupsEnd), 0, 1),
            Math.Clamp((ratio - FastenersEnd) / (BodiesEnd - FastenersEnd), 0, 1));

    /// <summary>What one object instance moves by in each of the three segments (world mm).</summary>
    internal readonly record struct Staged(Vector3 Groups, Vector3 Fasteners, Vector3 Bodies)
    {
        internal Vector3 At(float ratio)
        {
            var (a, b, c) = Stages(ratio);
            return Groups * a + Fasteners * b + Bodies * c;
        }
    }

    /// <summary>One object instance under the plan. <see cref="Member"/> indexes the plan's resolved members (-1: outside the plan);
    /// <see cref="Pull"/> is its direction in world axes; <see cref="Stage"/> is the segment its own movement runs in (0 groups,
    /// 1 pins and plugs, 2 other pieces, -1 no movement of its own).</summary>
    internal sealed record PlanPiece(int Object, int Instance, int Member, int Group, Staged Move, Vector3? Pull, int Stage);

    /// <summary>The plan laid out on the drawn parts: the anchor group, per plan group the object of its exit member (-1: none) and
    /// whether any of its pieces is drawn, and every object instance's movement.</summary>
    internal sealed record PlanLayout(int Anchor, IReadOnlyList<int> ExitObjects, IReadOnlyList<bool> Drawn, IReadOnlyDictionary<(int Object, int Instance), PlanPiece> Pieces);

    private sealed class Node
    {
        public (int Object, int Instance) Key;
        public Vector3 Min = new(float.MaxValue), Max = new(float.MinValue);
        public float[] Frame = [];
        public int FrameVolume = int.MaxValue;
        public int MemberIndex = -1;
        public ExplosionPlanMember? Member;
        public int Group;
        public Vector3? Pull;
        public Node? Parent;
        public bool Stacked;
        public int Stage = -1;
        public Vector3 Plain, Own;
        public Staged Total;
        public bool Done;
        public int Mark;
    }

    /// <summary>Lays <paramref name="plan"/> out on <paramref name="parts"/> (their matrices at ratio 1). Null when no piece of the plan
    /// is drawn: the view then explodes as without a plan.</summary>
    internal static PlanLayout? Layout(IReadOnlyList<Part> parts, ResolvedExplosionPlan plan)
    {
        // every object instance: its box at ratio 1 and its frame (the matrix of its first drawn part)
        var nodes = new Dictionary<(int, int), Node>();
        var drawnOrder = new List<Node>();
        foreach (var part in parts)
        {
            if (Box(part.Mesh.Mesh, part.Matrix) is not { } box) continue;
            var key = (part.Mesh.ObjectIndex, part.Mesh.InstanceIndex);
            if (!nodes.TryGetValue(key, out var n)) { nodes[key] = n = new Node { Key = key }; drawnOrder.Add(n); }
            n.Min = Vector3.Min(n.Min, box.Min); n.Max = Vector3.Max(n.Max, box.Max);
            if (part.Mesh.VolumeIndex < n.FrameVolume) { n.FrameVolume = part.Mesh.VolumeIndex; n.Frame = part.Matrix; }
        }

        var groups = plan.Plan.Groups.Count;
        var memberOf = new Dictionary<int, int>();
        for (var i = 0; i < plan.Members.Count; i++) memberOf.TryAdd(plan.Members[i].Object, i);
        var drawn = new bool[groups];
        var outside = groups;
        foreach (var n in drawnOrder)
        {
            if (memberOf.TryGetValue(n.Key.Object, out var mi) && plan.Members[mi] is { } m && m.Group >= 0 && m.Group < groups)
            {
                n.MemberIndex = mi; n.Member = m; n.Group = m.Group; drawn[m.Group] = true;
                if (m.PullLocal is { } local) n.Pull = World(n.Frame, local);
            }
            else n.Group = outside++;   // outside the plan: a group of its own
        }
        var anchor = plan.Plan.Anchor >= 0 && plan.Plan.Anchor < groups && drawn[plan.Plan.Anchor] ? plan.Plan.Anchor : Array.IndexOf(drawn, true);
        if (anchor < 0) return null;

        // the instance of a member's object that goes with instance `instance`: the same number, else the first
        Node? At(int obj, int instance) => obj < 0 ? null : nodes.TryGetValue((obj, instance), out var n) || nodes.TryGetValue((obj, 0), out n) ? n : null;

        // the plan's pieces in plan order, the instances of one object in turn
        var instances = drawnOrder.Where(n => n.Member is not null).ToLookup(n => n.MemberIndex);
        var planNodes = new List<Node>();
        for (var i = 0; i < plan.Members.Count; i++) planNodes.AddRange(instances[i].OrderBy(n => n.Key.Instance));

        // a group's exit member: the first member with a direction whose host is in another group; the anchor group has none
        var exit = new Node?[groups];
        foreach (var n in planNodes)
        {
            var m = n.Member!;
            if (n.Key.Instance != 0 || m.Group == anchor || exit[m.Group] is not null || n.Pull is null) continue;
            if (At(m.Host, 0) is { } host && host.Group != m.Group) exit[m.Group] = n;
        }

        // what each piece's movement stands on, and its own movement before the "before" rule
        var baseNode = new Node?[groups];
        foreach (var n in planNodes)
        {
            var m = n.Member!; var g = m.Group;
            if (exit[g] is { } e && e.Key.Object == n.Key.Object)
            {
                // the exit member carries the group: its own movement is the group's (the other instances of its object go along)
                if (ReferenceEquals(n, e)) { n.Parent = At(m.Host, 0); n.Plain = n.Pull!.Value * (m.Travel + GroupGap); n.Stage = 0; }
                else n.Parent = e;
                continue;
            }
            var host = At(m.Host, n.Key.Instance) is { } h && h.Group == g && !ReferenceEquals(h, n) ? h : null;
            if (n.Pull is { } pull)
            {
                n.Parent = host ?? exit[g];
                n.Plain = pull * (m.Travel + MemberGap); n.Stage = m.Fastener ? 1 : 2;
                continue;
            }
            // no direction: the stacking rule against the host, else against the group's base piece (which stays where it is)
            var reference = host ?? exit[g] ?? (baseNode[g] ??= n);
            if (ReferenceEquals(reference, n)) continue;
            n.Parent = reference; n.Stacked = true; n.Stage = m.Fastener ? 1 : 2;
        }

        // a ring of parents: the piece that closes it stands on its group instead
        var stamp = 0;
        foreach (var n in planNodes)
        {
            stamp++;
            for (var at = n; at is not null && at.Mark == 0; at = at.Parent)
            {
                at.Mark = stamp;
                if (at.Parent is { } up && up.Mark == stamp) { at.Parent = null; if (at.Stacked) { at.Stacked = false; at.Stage = -1; } }
            }
        }

        // the stacking rule inside the groups: the pieces without a direction, per reference piece
        foreach (var set in planNodes.Where(n => n.Stacked).GroupBy(n => n.Parent!))
        {
            var items = set.ToArray();
            var moves = Stack(set.Key.Min, set.Key.Max, [.. items.Select(n => (n.Min, n.Max))], MemberGap);
            for (var k = 0; k < items.Length; k++) items[k].Plain = moves[k];
        }

        // the stacking rule between the groups: plan groups without an exit member, and every object instance outside the plan,
        // against the anchor group's box
        var groupMin = new Dictionary<int, Vector3>(); var groupMax = new Dictionary<int, Vector3>();
        foreach (var n in drawnOrder)
        {
            groupMin[n.Group] = groupMin.TryGetValue(n.Group, out var lo) ? Vector3.Min(lo, n.Min) : n.Min;
            groupMax[n.Group] = groupMax.TryGetValue(n.Group, out var hi) ? Vector3.Max(hi, n.Max) : n.Max;
        }
        var stacked = Enumerable.Range(0, groups).Where(g => g != anchor && drawn[g] && exit[g] is null)
            .Concat(drawnOrder.Where(n => n.Member is null).Select(n => n.Group)).ToArray();
        var groupMoves = Stack(groupMin[anchor], groupMax[anchor], [.. stacked.Select(g => (groupMin[g], groupMax[g]))], GroupGap);
        var groupMove = new Dictionary<int, Vector3>();
        for (var k = 0; k < stacked.Length; k++) groupMove[stacked[k]] = groupMoves[k];
        Vector3 GroupMove(int g) => groupMove.TryGetValue(g, out var d) ? d : Vector3.Zero;

        // the plan's pieces, each after the piece it stands on
        var sequence = new List<Node>(planNodes.Count);
        var chain = new List<Node>();
        foreach (var n in planNodes)
        {
            chain.Clear();
            for (var at = n; at is not null && !at.Done; at = at.Parent) { at.Done = true; chain.Add(at); }
            for (var i = chain.Count - 1; i >= 0; i--) sequence.Add(chain[i]);
        }
        void Totals()
        {
            foreach (var n in sequence)
            {
                var basis = n.Parent?.Total ?? new Staged(GroupMove(n.Group), default, default);
                n.Total = n.Stage switch
                {
                    0 => basis with { Groups = basis.Groups + n.Own },
                    1 => basis with { Fasteners = basis.Fasteners + n.Own },
                    2 => basis with { Bodies = basis.Bodies + n.Own },
                    _ => basis,
                };
            }
        }
        foreach (var n in sequence) n.Own = n.Plain;
        Totals();

        // the "before" rule: a piece ends at least one gap farther along its direction than the piece it must clear first, both
        // measured from what this piece stands on. A piece that moves with this one cannot be cleared that way: no rule then.
        // Rules that build on each other settle in a few rounds; the number of rounds is bounded.
        var rules = new List<(Node Piece, Node Other)>();
        foreach (var n in sequence)
        {
            if (n.Stage <= 0 || n.Stacked || n.Pull is null || At(n.Member!.Before, n.Key.Instance) is not { } other) continue;
            var rides = false;
            for (var at = other; at is not null && !rides; at = at.Parent) rides = ReferenceEquals(at, n);
            if (!rides) rules.Add((n, other));
        }
        for (var round = 0; round < 16 && rules.Count > 0; round++)
        {
            var changed = false;
            foreach (var (n, other) in rules)
            {
                var from = n.Parent?.Total ?? new Staged(GroupMove(n.Group), default, default);
                var pull = n.Pull!.Value;
                var need = MathF.Max(n.Plain.Length(), Vector3.Dot(End(other.Total) - End(from), pull) + MemberGap);
                if (MathF.Abs(need - n.Own.Length()) <= 1e-4f) continue;
                n.Own = pull * need; changed = true;
            }
            if (!changed) break;
            Totals();
        }
        static Vector3 End(Staged s) => s.Groups + s.Fasteners + s.Bodies;

        var pieces = new Dictionary<(int, int), PlanPiece>();
        foreach (var n in drawnOrder)
        {
            if (n.Member is null) n.Total = new Staged(GroupMove(n.Group), default, default);
            pieces[n.Key] = new(n.Key.Object, n.Key.Instance, n.MemberIndex, n.Member is null ? -1 : n.Group, n.Total, n.Pull, n.Own == Vector3.Zero ? -1 : n.Stage);
        }
        return new(anchor, [.. exit.Select(e => e?.Key.Object ?? -1)], drawn, pieces);
    }

    /// <summary>The stacking rule, a translation of Bambu Studio 2.9.2.62 AssemblyStepsUtils::auto_explode_current_keyframe
    /// (AssemblyStepsUtils.cpp 3891–3935): every item leaves along the axis its box centre is farthest from the reference centre on
    /// (the lower axis on a tie; the positive side when that component is not negative); the items of one side leave nearest first and
    /// line up one after the other, <paramref name="gap"/> apart. Different from the original: the reference is the box of the piece
    /// that stays (the original: the box of everything), an item moves by at least one gap, and equal distances keep the given order.
    /// Returns one movement per item.</summary>
    internal static Vector3[] Stack(Vector3 referenceMin, Vector3 referenceMax, IReadOnlyList<(Vector3 Min, Vector3 Max)> items, float gap)
    {
        var centre = (referenceMin + referenceMax) / 2;
        var result = new Vector3[items.Count];
        var sides = new List<(float Distance, int Item)>?[6];
        for (var k = 0; k < items.Count; k++)
        {
            var delta = (items[k].Min + items[k].Max) / 2 - centre;
            var axis = 0;
            if (MathF.Abs(delta.Y) > MathF.Abs(delta[axis])) axis = 1;
            if (MathF.Abs(delta.Z) > MathF.Abs(delta[axis])) axis = 2;
            (sides[axis * 2 + (delta[axis] >= 0 ? 0 : 1)] ??= []).Add((MathF.Abs(delta[axis]), k));
        }
        for (var side = 0; side < 6; side++)
        {
            if (sides[side] is not { } list) continue;
            var axis = side / 2; var positive = side % 2 == 0;
            var boundary = (positive ? referenceMax : referenceMin)[axis];
            foreach (var (_, k) in list.OrderBy(x => x.Distance))   // a stable sort: equal distances keep the given order
            {
                float move;
                if (positive) { move = MathF.Max(gap, boundary + gap - items[k].Min[axis]); boundary = items[k].Max[axis] + move; }
                else { move = MathF.Min(-gap, boundary - gap - items[k].Max[axis]); boundary = items[k].Min[axis] + move; }
                var d = Vector3.Zero; d[axis] = move;
                result[k] = d;
            }
        }
        return result;
    }

    /// <summary>The local direction through the linear part of the row-major matrix <paramref name="frame"/>, as a unit vector in
    /// world axes; null when nothing usable comes out.</summary>
    internal static Vector3? World(float[] frame, Vector3 local)
    {
        if (frame.Length < 12) return null;
        var v = new Vector3(frame[0] * local.X + frame[1] * local.Y + frame[2] * local.Z, frame[4] * local.X + frame[5] * local.Y + frame[6] * local.Z,
            frame[8] * local.X + frame[9] * local.Y + frame[10] * local.Z);
        var length = v.Length();
        return float.IsFinite(length) && length >= 1e-6f ? v / length : null;
    }
}
