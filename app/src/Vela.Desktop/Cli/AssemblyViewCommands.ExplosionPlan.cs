using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

// ui assembly_view --explosion_plan / --clear_explosion_plan and the explosion_plan sections of the reply and of --dump
// (engine D-UI-024 11.3.8). The input is the authoring form: objects by assembly object index or unique name, directions in world
// axes. What is stored names every piece by its part GUIDs and keeps the direction in the piece's own frame.
internal static partial class AssemblyViewCommands
{
    /// <summary>What --explosion_plan made of its input: the plan in stored form, the members whose pose now differs from the
    /// input's reference pose, and warnings.</summary>
    internal sealed record AuthoredPlan(JsonObject Plan, JsonArray PoseMismatch, JsonArray Warnings);

    /// <summary>The authoring form <paramref name="text"/> against the assembly model. <paramref name="folder"/> is the folder of the
    /// plan file (a relative "transforms_file" is taken from there), null when the JSON came on the command line.</summary>
    internal static KernelResult<AuthoredPlan> AuthorPlan(string text, string? folder, AssemblyModelScene model)
    {
        static KernelResult<AuthoredPlan> Bad(string message) => new(ErrorCode.InvalidArgument, null, "--explosion_plan: " + message);
        JsonNode? root;
        try { root = JsonNode.Parse(text); }
        catch (JsonException ex) { return Bad("not JSON: " + ex.Message); }
        if (root is not JsonObject plan) return Bad("takes a JSON object.");
        if (plan["version"] is { } version && !(version is JsonValue vv && vv.TryGetValue<double>(out var vn) && vn == AssemblyExplosionPlan.Version))
            return Bad("\"version\" must be " + AssemblyExplosionPlan.Version + ".");

        var objects = model.Json.GetProperty("objects");
        var names = objects.EnumerateArray().Select(o => o.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "").ToArray();
        // an assembly object by index (as --transforms) or by its name, which must be the name of exactly one object
        string? Target(JsonNode? node, string key, out int index)
        {
            index = -1;
            if (node is JsonValue v && v.TryGetValue<string>(out var name))
            {
                var found = Enumerable.Range(0, names.Length).Where(i => string.Equals(names[i], name, StringComparison.Ordinal)).ToArray();
                if (found.Length == 1) { index = found[0]; return null; }
                return found.Length == 0 ? "\"" + key + "\": no assembly object is named \"" + name + "\"."
                    : "\"" + key + "\": " + found.Length + " assembly objects are named \"" + name + "\" (indices " + string.Join(", ", found) + "); give the index.";
            }
            return Index(node, out index) && index < names.Length ? null : "\"" + key + "\" must be an assembly object index or name.";
        }

        if (plan["groups"] is not JsonArray groupList || groupList.Count == 0) return Bad("\"groups\" takes a non-empty list.");
        if (groupList.Count > AssemblyExplosionPlan.MaximumGroups) return Bad("\"groups\" takes at most " + AssemblyExplosionPlan.MaximumGroups + " entries.");
        var groups = new JsonArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var anchors = 0;
        for (var k = 0; k < groupList.Count; k++)
        {
            var where = "group " + k + ": ";
            if (groupList[k] is not JsonObject g) return Bad(where + "not an object.");
            if (String(g["id"]) is not { Length: > 0 } id) return Bad(where + "\"id\" must be a non-empty text.");
            if (!ids.Add(id)) return Bad(where + "the id \"" + id + "\" is there twice.");
            var stored = new JsonObject { ["id"] = id };
            if (g["label"] is { } label) { if (String(label) is { } labelText) stored["label"] = labelText; else return Bad(where + "\"label\" must be a text."); }
            if (g["anchor"] is { } anchor)
            {
                if (anchor is not JsonValue av || !av.TryGetValue<bool>(out var isAnchor)) return Bad(where + "\"anchor\" must be true or false.");
                if (isAnchor) { anchors++; stored["anchor"] = true; }
            }
            groups.Add(stored);
        }
        if (anchors != 1) return Bad("exactly one group must have \"anchor\": true (found " + anchors + ").");

        if (plan["pieces"] is not JsonArray pieceList || pieceList.Count == 0) return Bad("\"pieces\" takes a non-empty list.");
        if (pieceList.Count > AssemblyExplosionPlan.MaximumPieces) return Bad("\"pieces\" takes at most " + AssemblyExplosionPlan.MaximumPieces + " entries.");
        var entries = new List<(int Object, string Group, string? Kind, int Host, int Before, double[]? Pull, double? Travel)>();
        var pieceOf = new Dictionary<int, int>();
        for (var k = 0; k < pieceList.Count; k++)
        {
            var where = "piece " + k + ": ";
            if (pieceList[k] is not JsonObject p) return Bad(where + "not an object.");
            if (p["object"] is null) return Bad(where + "\"object\" is missing.");
            if (Target(p["object"], "object", out var o) is { } objectError) return Bad(where + objectError);
            if (!pieceOf.TryAdd(o, k)) return Bad(where + "assembly object " + o + " (\"" + names[o] + "\") is in the plan twice (also piece " + pieceOf[o] + ").");
            if (String(p["group"]) is not { } group || !ids.Contains(group)) return Bad(where + "\"group\" must be the id of a group of the plan.");
            string? kind = null;
            if (p["kind"] is { } kindNode && (kind = String(kindNode)) is null) return Bad(where + "\"kind\" must be a text.");
            int host = -1, before = -1;
            if (p["host"] is { } hostNode && Target(hostNode, "host", out host) is { } hostError) return Bad(where + hostError);
            if (p["before"] is { } beforeNode && Target(beforeNode, "before", out before) is { } beforeError) return Bad(where + beforeError);
            if (host == o || before == o) return Bad(where + "\"" + (host == o ? "host" : "before") + "\" names the piece itself.");
            double[]? pull = null;
            if (p["pull"] is { } pullNode)
            {
                if (pullNode is not JsonArray pa || pa.Count != 3 || pa.Any(x => x is not JsonValue pv || !pv.TryGetValue<double>(out var d) || !double.IsFinite(d)))
                    return Bad(where + "\"pull\" takes 3 finite numbers.");
                pull = [.. pa.Select(x => x!.GetValue<double>())];
                var length = Math.Sqrt(pull[0] * pull[0] + pull[1] * pull[1] + pull[2] * pull[2]);
                if (!double.IsFinite(length) || length < 1e-6) return Bad(where + "\"pull\" must not be zero.");
                for (var a = 0; a < 3; a++) pull[a] /= length;
            }
            double? travel = null;
            if (p["travel"] is { } travelNode)
            {
                if (travelNode is not JsonValue tv || !tv.TryGetValue<double>(out var t) || !double.IsFinite(t) || t < 0 || t > AssemblyExplosionPlan.MaximumTravel)
                    return Bad(where + "\"travel\" takes a number of 0.." + AssemblyExplosionPlan.MaximumTravel.ToString(CultureInfo.InvariantCulture) + " (mm).");
                travel = t;
            }
            entries.Add((o, group, kind, host, before, pull, travel));
        }
        for (var k = 0; k < entries.Count; k++)
            foreach (var (other, key) in new[] { (entries[k].Host, "host"), (entries[k].Before, "before") })
                if (other >= 0 && !pieceOf.ContainsKey(other))
                    return Bad("piece " + k + ": \"" + key + "\" names assembly object " + other + " (\"" + names[other] + "\"), which is not a piece of the plan.");

        // the reference pose: the instance matrices the directions are valid in
        var warnings = new JsonArray();
        Dictionary<int, double[]>? reference = null;
        if (plan["transforms_file"] is { } fileNode)
        {
            if (String(fileNode) is not { Length: > 0 } file) return Bad("\"transforms_file\" must be a file path.");
            string poseText;
            try { poseText = File.ReadAllText(Path.GetFullPath(file, folder ?? Directory.GetCurrentDirectory())); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { return new(ErrorCode.IoError, null, "--explosion_plan: \"transforms_file\" could not be read: " + ex.Message); }
            JsonNode? poses;
            try { poses = JsonNode.Parse(poseText); }
            catch (JsonException ex) { return Bad("\"transforms_file\" is not JSON: " + ex.Message); }
            if (poses is not JsonArray poseList) return Bad("\"transforms_file\" must hold a JSON list (as --transforms takes).");
            JsonObject? oldNames = null;
            if (plan["transforms_object_names"] is { } namesNode && (oldNames = namesNode as JsonObject) is null) return Bad("\"transforms_object_names\" must be an object (old index: object name).");
            reference = [];
            for (var k = 0; k < poseList.Count; k++)
            {
                var where = "\"transforms_file\" entry " + k + ": ";
                if (poseList[k] is not JsonObject e) return Bad(where + "not an object.");
                if (e["part"] is not null) continue;   // a part's pose: the reference pose of a piece is its instance's
                var instance = 0;
                if (e["instance"] is { } instanceNode && !Index(instanceNode, out instance)) return Bad(where + "\"instance\" must be an index.");
                if (instance != 0) continue;   // one direction per object: the first instance's pose is the reference
                if (!Index(e["object"], out var given)) return Bad(where + "\"object\" must be an index.");
                if (e["transform"] is not JsonArray t || t.Count != 16 || t.Any(x => x is not JsonValue v || !v.TryGetValue<double>(out var d) || !double.IsFinite(d)))
                    return Bad(where + "\"transform\" takes 16 numbers (row-major 4x4).");
                int o;
                if (oldNames is not null)
                {
                    if (String(oldNames[given.ToString(CultureInfo.InvariantCulture)]) is not { } name) return Bad(where + "\"transforms_object_names\" has no name for object " + given + ".");
                    var found = Enumerable.Range(0, names.Length).Where(i => string.Equals(names[i], name, StringComparison.Ordinal)).ToArray();
                    if (found.Length > 1) return Bad(where + found.Length + " assembly objects are named \"" + name + "\" (indices " + string.Join(", ", found) + ").");
                    if (found.Length == 0) { warnings.Add("The reference pose names \"" + name + "\", which is not an object of this project: ignored."); continue; }
                    o = found[0];
                }
                else if (given < names.Length) o = given;
                else return Bad(where + "\"object\" " + given + " is not an assembly object index (give \"transforms_object_names\" when the indices are old ones).");
                if (!reference.TryAdd(o, [.. t.Select(x => x!.GetValue<double>())])) return Bad(where + "assembly object " + o + " (\"" + names[o] + "\") has two reference poses.");
            }
        }

        string[] Guids(int o) => [.. model.Parts.Where(p => p.Object == o && p.Type == 0 && p.SourceGuid.Length > 0).OrderBy(p => p.Volume).Select(p => p.SourceGuid).Distinct()];
        var mismatch = new JsonArray();
        var unreferenced = new List<string>();
        var unusedTravel = new List<string>();
        var pieces = new JsonArray();
        for (var k = 0; k < entries.Count; k++)
        {
            var (o, group, kind, host, before, pull, travel) = entries[k];
            var where = "piece " + k + " (\"" + names[o] + "\"): ";
            if (Guids(o) is not { Length: > 0 } guids) return Bad(where + "the object has no model part with a GUID.");
            var stored = new JsonObject { ["parts"] = new JsonArray([.. guids.Select(g => (JsonNode)g)]), ["name"] = names[o], ["group"] = group };
            if (kind is not null) stored["kind"] = kind;
            if (host >= 0) { if (Guids(host) is { Length: > 0 } hg) stored["host"] = hg[0]; else return Bad(where + "its host has no model part with a GUID."); }
            if (pull is not null)
            {
                if (model.InstanceCount(o) == 0) return Bad(where + "the object has no instance.");
                // the piece's own frame: its first drawn part's matrix, with the instance posed as in the reference pose
                var current = ModelTransforms.InstanceMatrix(model.Json, o, 0);
                var instance = current;
                if (reference is not null)
                {
                    if (reference.TryGetValue(o, out var posed))
                    {
                        instance = posed;
                        double linear = 0, shift = 0;
                        for (var a = 0; a < 12; a++) { var d = Math.Abs(current[a] - posed[a]); if (a % 4 == 3) shift = Math.Max(shift, d); else linear = Math.Max(linear, d); }
                        if (linear > 1e-4 || shift > 0.01)
                            mismatch.Add(new JsonObject { ["object"] = o, ["name"] = names[o], ["linear"] = Math.Round(linear, 6), ["translation_mm"] = Math.Round(shift, 3) });
                    }
                    else unreferenced.Add(names[o]);
                }
                var volume = model.Meshes.Where(m => m.ObjectIndex == o && m.InstanceIndex == 0).Select(m => m.VolumeIndex).DefaultIfEmpty(-1).Min();
                var frame = volume >= 0 ? ModelTransforms.Multiply(instance, ModelTransforms.VolumeMatrix(model.Json, o, volume)) : instance;
                double[] inverse;
                try { inverse = ModelTransforms.Invert(frame); }
                catch (InvalidOperationException) { return Bad(where + "the object's pose cannot be inverted."); }
                double x = inverse[0] * pull[0] + inverse[1] * pull[1] + inverse[2] * pull[2], y = inverse[4] * pull[0] + inverse[5] * pull[1] + inverse[6] * pull[2],
                    z = inverse[8] * pull[0] + inverse[9] * pull[1] + inverse[10] * pull[2];
                var length = Math.Sqrt(x * x + y * y + z * z);
                if (!double.IsFinite(length) || length < 1e-9) return Bad(where + "\"pull\" does not turn into a direction of the piece.");
                stored["pull_local"] = new JsonArray(Math.Round(x / length, 9), Math.Round(y / length, 9), Math.Round(z / length, 9));
                stored["travel"] = travel ?? 0;
            }
            else if (travel is not null) unusedTravel.Add(names[o]);
            if (before >= 0) { if (Guids(before) is { Length: > 0 } bg) stored["before"] = bg[0]; else return Bad(where + "the piece it must clear first has no model part with a GUID."); }
            pieces.Add(stored);
        }
        if (unreferenced.Count > 0) warnings.Add("No reference pose for " + unreferenced.Count + " piece(s) with a direction; the current pose was taken: " + Listed(unreferenced) + ".");
        if (unusedTravel.Count > 0) warnings.Add("\"travel\" without \"pull\" is not used: " + Listed(unusedTravel) + ".");

        var result = new JsonObject { ["version"] = AssemblyExplosionPlan.Version, ["groups"] = groups, ["pieces"] = pieces };
        if (Encoding.UTF8.GetByteCount(result.ToJsonString()) > 256 * 1024) return Bad("the plan is larger than 256 KiB.");
        // read it back as the view will: every piece must lead to the object it was given for
        if (AssemblyExplosionPlan.Read(JsonSerializer.SerializeToElement(result), out var refusal) is not { } read) return Bad("the plan cannot be used: " + refusal + ".");
        if (read.Notes.Count > 0) return Bad(string.Join("; ", read.Notes) + ".");
        var resolved = read.Resolve(model.Parts);
        for (var k = 0; k < entries.Count; k++)
            if (resolved.PieceObjects[k] != entries[k].Object)
                return Bad("piece " + k + " (\"" + names[entries[k].Object] + "\"): its part GUIDs lead to " + (resolved.PieceObjects[k] >= 0 ? "assembly object " + resolved.PieceObjects[k] : "no object of its own")
                    + ", not to assembly object " + entries[k].Object + " (two objects share a part GUID).");
        return new(ErrorCode.Success, new(result, mismatch, warnings));

        static string Listed(List<string> names) => string.Join(", ", names.Take(8).Select(n => "\"" + n + "\"")) + (names.Count > 8 ? ", …" : "");
    }

    /// <summary>The reply's explosion_plan section: whether the project has a plan, whether it can be used, and how much of it
    /// matches the model.</summary>
    internal static JsonObject PlanSummary(AssemblyModelScene model)
    {
        var summary = new JsonObject { ["present"] = model.ExplosionPlanText is not null, ["usable"] = model.ExplosionPlan is not null };
        if (model.ExplosionPlanRefusal is { } refusal) summary["refusal"] = refusal;
        if (model.ExplosionPlan is not { } plan) return summary;
        summary["groups"] = plan.Plan.Groups.Count; summary["pieces"] = plan.Plan.Pieces.Count; summary["resolved"] = plan.Members.Count;
        if (plan.Plan.Notes.Count > 0) summary["notes"] = new JsonArray([.. plan.Plan.Notes.Select(n => (JsonNode)n)]);
        return summary;
    }

    /// <summary>The --dump file's explosion_plan section: the stored text, whether it can be used, the anchor, how every group leaves
    /// and its members, and for every piece the object it resolves to, its group, kind, host, stored and current world direction,
    /// travel, the segment its own movement runs in and what it moves by in each segment.</summary>
    internal static JsonNode? PlanDump(AssemblyModelScene model, AssemblyExplosion.PlanLayout? layout)
    {
        if (model.ExplosionPlanText is not { } text) return null;
        var dump = new JsonObject { ["stored"] = JsonNode.Parse(text), ["usable"] = model.ExplosionPlan is not null };
        if (model.ExplosionPlanRefusal is { } refusal) dump["refusal"] = refusal;
        if (model.ExplosionPlan is not { } resolved) return dump;
        var plan = resolved.Plan;
        var objects = model.Json.GetProperty("objects");
        string ObjectName(int o) => o >= 0 && o < objects.GetArrayLength() && objects[o].TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        if (plan.Notes.Count > 0) dump["notes"] = new JsonArray([.. plan.Notes.Select(n => (JsonNode)n)]);
        dump["drawn_as_plan"] = layout is not null;
        dump["anchor"] = plan.Groups[layout?.Anchor ?? plan.Anchor].Id;
        dump["segments"] = new JsonObject { ["groups_end"] = AssemblyExplosion.GroupsEnd, ["fasteners_end"] = AssemblyExplosion.FastenersEnd, ["bodies_end"] = AssemblyExplosion.BodiesEnd,
            ["group_gap_mm"] = AssemblyExplosion.GroupGap, ["member_gap_mm"] = AssemblyExplosion.MemberGap };
        var groups = new JsonArray();
        for (var g = 0; g < plan.Groups.Count; g++)
        {
            var entry = new JsonObject { ["id"] = plan.Groups[g].Id, ["label"] = plan.Groups[g].Label };
            if (layout is not null)
            {
                entry["leaves"] = g == layout.Anchor ? "anchor" : !layout.Drawn[g] ? "not_drawn" : layout.ExitObjects[g] >= 0 ? "exit_member" : "stacking";
                if (g != layout.Anchor && layout.ExitObjects[g] >= 0) entry["exit_member"] = new JsonObject { ["object"] = layout.ExitObjects[g], ["name"] = ObjectName(layout.ExitObjects[g]) };
            }
            entry["members"] = new JsonArray([.. resolved.Members.Where(m => m.Group == g).Select(m => (JsonNode)m.Object)]);
            groups.Add(entry);
        }
        dump["groups"] = groups;
        var memberOf = new Dictionary<int, ExplosionPlanMember>();
        foreach (var m in resolved.Members) memberOf[m.Piece] = m;
        var pieces = new JsonArray();
        for (var i = 0; i < plan.Pieces.Count; i++)
        {
            var piece = plan.Pieces[i];
            var at = resolved.PieceObjects[i];
            var entry = new JsonObject { ["piece"] = i, ["status"] = at >= 0 ? "resolved" : at == ResolvedExplosionPlan.Duplicate ? "duplicate" : "missing",
                ["object"] = at >= 0 ? at : null, ["name"] = piece.Name, ["group"] = plan.Groups[piece.Group].Id, ["kind"] = piece.Kind };
            if (at >= 0) entry["object_name"] = ObjectName(at);
            if (memberOf.TryGetValue(i, out var member))
            {
                entry["host"] = member.Host >= 0 ? member.Host : null;
                entry["before"] = member.Before >= 0 ? member.Before : null;
            }
            if (piece.PullLocal is { } local) { entry["pull_local"] = Vector(local, 6); entry["travel"] = Math.Round(piece.Travel, 4); }
            if (layout is not null && at >= 0 && layout.Pieces.TryGetValue((at, 0), out var laid))
            {
                entry["pull_world"] = laid.Pull is { } world ? Vector(world, 6) : null;
                entry["own_move_in"] = laid.Stage switch { 0 => "groups", 1 => "fasteners", 2 => "bodies", _ => "none" };
                entry["move"] = new JsonObject { ["groups"] = Vector(laid.Move.Groups, 3), ["fasteners"] = Vector(laid.Move.Fasteners, 3), ["bodies"] = Vector(laid.Move.Bodies, 3) };
            }
            pieces.Add(entry);
        }
        dump["pieces"] = pieces;
        if (layout is not null)
        {
            var outside = new JsonArray();
            foreach (var p in layout.Pieces.Values.Where(p => p.Member < 0).OrderBy(p => p.Object).ThenBy(p => p.Instance))
                outside.Add(new JsonObject { ["object"] = p.Object, ["instance"] = p.Instance, ["name"] = ObjectName(p.Object), ["move"] = Vector(p.Move.Groups, 3) });
            dump["outside_the_plan"] = outside;
        }
        return dump;

        static JsonArray Vector(Vector3 v, int digits) => new(Math.Round(v.X, digits), Math.Round(v.Y, digits), Math.Round(v.Z, digits));
    }

    private static string? String(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
}
