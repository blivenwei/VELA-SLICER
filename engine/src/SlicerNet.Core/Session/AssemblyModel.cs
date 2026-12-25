using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>独立装配模型：零件 GUID、<c>Metadata/assembly_model.json</c> 的读写与重建，照 Bambu Studio AssemblyStepsJson.cpp。</summary>
public static class AssemblyModel
{
    public const string EntryName = "Metadata/assembly_model.json";

    /// <summary>新的零件 GUID：36 字符小写 UUID 文本（原版 <c>boost::uuids::to_string(random_generator()())</c>）。</summary>
    internal static string NewGuid() => Guid.NewGuid().ToString("D");

    /// <summary>
    /// 补给过的 GUID，按零件记录记着（记录没人引用了随之回收）。模型模式的编辑命令先把结果写成 owned 3MF、再提交
    /// （<c>DocumentSessionHost.WriteOwned</c> 在 <see cref="DocumentSession.TryCommit"/> 之前），两处各补一次：同一条记录两次要得到同一个 GUID，
    /// 文件、引擎为这份文件记着的状态、会话里的状态三者才一致。否则准备视图撤销 / 重做回到"加进这个零件的那一步"时，引擎按文件
    /// （或记着的状态）另补一个 GUID，应用换回的装配快照按旧 GUID 认零件，就对不上了（D-UI-024 12.1 丙）。
    /// 一条记录在同一趟里出现第 k 次时取它的第 k 个 GUID，所以共用同一条记录的几个零件仍各有各的。
    /// </summary>
    private static readonly ConditionalWeakTable<DocumentVolume, List<string>> AssignedGuids = new();

    /// <summary>给没有 GUID 的模型零件补一个（原版 <c>ensure_part_guid</c>）。不去重。都有时原样返回同一引用。同一条零件记录再补一次得到同一个 GUID（见 <see cref="AssignedGuids"/>）。</summary>
    public static ImmutableArray<DocumentObject> EnsurePartGuids(ImmutableArray<DocumentObject> objects)
    {
        ImmutableArray<DocumentObject>.Builder? result = null;
        Dictionary<DocumentVolume, int>? seen = null;
        for (int o = 0; o < objects.Length; o++)
        {
            DocumentObject obj = objects[o];
            ImmutableArray<DocumentVolume>.Builder? volumes = null;
            for (int v = 0; v < obj.Volumes.Length; v++)
            {
                DocumentVolume vol = obj.Volumes[v];
                if (vol.Type == DocumentVolumeType.ModelPart && string.IsNullOrEmpty(vol.PartGuid))
                {
                    seen ??= new Dictionary<DocumentVolume, int>(ReferenceEqualityComparer.Instance);
                    int occurrence = seen.TryGetValue(vol, out int count) ? count : 0;
                    seen[vol] = occurrence + 1;
                    volumes ??= obj.Volumes.ToBuilder();
                    volumes[v] = vol with { PartGuid = AssignedGuid(vol, occurrence) };
                }
            }

            if (volumes is not null)
            {
                result ??= objects.ToBuilder();
                result[o] = obj with { Volumes = volumes.ToImmutable() };
            }
        }

        return result?.ToImmutable() ?? objects;
    }

    internal static DocumentState EnsurePartGuids(DocumentState state)
    {
        ImmutableArray<DocumentObject> objects = EnsurePartGuids(state.Objects);
        return objects == state.Objects ? state : state with { Objects = objects };
    }

    private static string AssignedGuid(DocumentVolume record, int occurrence)
    {
        List<string> assigned = AssignedGuids.GetOrCreateValue(record);
        lock (assigned)
        {
            while (assigned.Count <= occurrence)
            {
                assigned.Add(NewGuid());
            }

            return assigned[occurrence];
        }
    }

    /// <summary>读工程时的派生（原版 <c>derive_assemble_model</c>）：按 JSON 重建，读不成时整体克隆。<paramref name="prepare"/> 须已补好 GUID。</summary>
    internal static ImmutableArray<DocumentObject> Derive(string? json, ImmutableArray<DocumentObject> prepare, ref ulong nextId)
    {
        if (!string.IsNullOrEmpty(json) && FromJson(json, prepare, ref nextId) is { } restored)
        {
            return restored;
        }

        return Clone(prepare, ref nextId);
    }

    /// <summary>整体克隆：对象、零件、实例各一份（新 ID），网格共用；零件的装配源 = 自己的 GUID。</summary>
    internal static ImmutableArray<DocumentObject> Clone(ImmutableArray<DocumentObject> prepare, ref ulong nextId)
    {
        var result = ImmutableArray.CreateBuilder<DocumentObject>(prepare.Length);
        foreach (DocumentObject o in prepare)
        {
            var volumes = ImmutableArray.CreateBuilder<DocumentVolume>(o.Volumes.Length);
            foreach (DocumentVolume v in o.Volumes)
            {
                volumes.Add(v with { Id = nextId++, AssemblySource = v.PartGuid });
            }

            var instances = ImmutableArray.CreateBuilder<DocumentInstance>(o.Instances.Length);
            foreach (DocumentInstance i in o.Instances)
            {
                instances.Add(i with { Id = nextId++ });
            }

            result.Add(o with { Id = nextId++, Volumes = volumes.MoveToImmutable(), Instances = instances.MoveToImmutable() });
        }

        return result.MoveToImmutable();
    }

    /// <summary>
    /// 按 <c>assembly_model.json</c> 重建装配模型。不能解析、没有 <c>nodes</c> 数组或取值类型不对（原版 <c>get&lt;double&gt;</c> 抛出）时 null。
    /// </summary>
    public static ImmutableArray<DocumentObject>? FromJson(string json, ImmutableArray<DocumentObject> prepare, ref ulong nextId)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (json.Length == 0)
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 256 });
            JsonElement root = doc.RootElement;
            if (!TryGet(root, "nodes", out JsonElement nodes) || nodes.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            // 准备零件按 GUID 建索引，同 GUID 先到者（unordered_map::emplace）。
            var sources = new Dictionary<string, (DocumentObject Object, DocumentVolume Volume)>(StringComparer.Ordinal);
            foreach (DocumentObject o in prepare)
            {
                foreach (DocumentVolume v in o.Volumes)
                {
                    if (!string.IsNullOrEmpty(v.PartGuid))
                    {
                        sources.TryAdd(v.PartGuid, (o, v));
                    }
                }
            }

            ulong id = nextId;
            var objects = ImmutableArray.CreateBuilder<DocumentObject>();
            foreach (JsonElement jobj in nodes.EnumerateArray())
            {
                string name = TryGet(jobj, "name", out JsonElement n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : string.Empty;
                var volumes = ImmutableArray.CreateBuilder<DocumentVolume>();
                if (TryGet(jobj, "nodes", out JsonElement jvols) && jvols.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement jv in jvols.EnumerateArray())
                    {
                        string src = TryGet(jv, "volume", out JsonElement s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : string.Empty;
                        if (src.Length == 0 || !sources.TryGetValue(src, out (DocumentObject Object, DocumentVolume Volume) source))
                        {
                            continue; // 准备零件已不在：丢掉这个零件
                        }

                        DocumentVolume av = source.Volume with { Id = id++, AssemblySource = src, PartGuid = source.Volume.PartGuid ?? src };
                        if (!av.Config.TryGetValue("extruder", out string? e) || DocumentImport.Atoi(e) == 0)
                        {
                            av = av with { Config = av.Config.SetItem("extruder", ExtruderId(source.Object, source.Volume).ToString(CultureInfo.InvariantCulture)) };
                        }

                        if (TryGet(jv, "name", out JsonElement vn) && vn.ValueKind == JsonValueKind.String)
                        {
                            av = av with { Name = vn.GetString()! };
                        }

                        if (Matrix(jv) is { } m)
                        {
                            av = av with { Assemble = m };
                        }

                        volumes.Add(av);
                    }
                }

                var instances = ImmutableArray.CreateBuilder<DocumentInstance>();
                if (TryGet(jobj, "instances", out JsonElement jinsts) && jinsts.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement ji in jinsts.EnumerateArray())
                    {
                        instances.Add(Instance(ji, id++));
                    }
                }
                else if (TryGet(jobj, "assemble_transform", out _) || TryGet(jobj, "offset_to_assembly", out _))
                {
                    instances.Add(Instance(jobj, id++));
                }

                if (instances.Count == 0)
                {
                    instances.Add(new DocumentInstance(id++, Affine34.Identity, true, false));
                }

                objects.Add(new DocumentObject(id++, name, DocumentState.EmptySettings, [], volumes.ToImmutable(), instances.ToImmutable()));
            }

            nextId = id;
            return objects.ToImmutable();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>原版 <c>ModelVolume::extruder_id</c>（Model.cpp 3352–3363）：零件的 extruder 没有或为 0 时取对象的，对象也没有为 1。</summary>
    private static int ExtruderId(DocumentObject o, DocumentVolume v)
    {
        if (v.Config.TryGetValue("extruder", out string? e) && DocumentImport.Atoi(e) != 0)
        {
            return DocumentImport.Atoi(e);
        }

        return o.Config.TryGetValue("extruder", out string? oe) ? DocumentImport.Atoi(oe) : 1;
    }

    private static DocumentInstance Instance(JsonElement e, ulong id)
    {
        var i = new DocumentInstance(id, Affine34.Identity, true, false);
        if (Matrix(e) is { } m)
        {
            i = i with { Assemble = m, AssembleInitialized = true };
        }

        if (TryGet(e, "offset_to_assembly", out JsonElement off) && off.ValueKind == JsonValueKind.Array && off.GetArrayLength() == 3)
        {
            i = i with { OffsetToAssembly = new MeshOffset(off[0].GetDouble(), off[1].GetDouble(), off[2].GetDouble()) };
        }

        return i;
    }

    /// <summary><c>json_to_matrix4</c>：<c>assemble_transform</c> 为 16 个数时按行主序 4×4 取前三行，否则 null。</summary>
    private static Affine34? Matrix(JsonElement e)
    {
        if (!TryGet(e, "assemble_transform", out JsonElement a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() != 16)
        {
            return null;
        }

        return new Affine34(
            a[0].GetDouble(), a[1].GetDouble(), a[2].GetDouble(), a[3].GetDouble(),
            a[4].GetDouble(), a[5].GetDouble(), a[6].GetDouble(), a[7].GetDouble(),
            a[8].GetDouble(), a[9].GetDouble(), a[10].GetDouble(), a[11].GetDouble());
    }

    private static bool TryGet(JsonElement e, string key, out JsonElement value)
    {
        value = default;
        return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out value);
    }

    /// <summary>
    /// 装配模型的序列化（nlohmann <c>dump(2)</c>：键按字母序、两格缩进）。零件写装配源 GUID 与零件装配矩阵（未记录时取零件变换）；
    /// 只有一个实例时对象上直接带实例的两项，否则 <c>instances</c> 数组。
    /// </summary>
    public static string ToJson(ImmutableArray<DocumentObject> assembly)
    {
        var w = new NlohmannWriter();
        w.BeginObject();
        w.Key("nodes");
        w.BeginArray();
        foreach (DocumentObject o in assembly)
        {
            w.BeginObject();
            if (o.Instances.Length == 1)
            {
                w.Key("assemble_transform");
                w.Matrix(AssemblePose.Instance(o.Instances[0]));
            }

            w.Key("id");
            w.Integer((long)o.Id);
            if (o.Instances.Length != 1)
            {
                w.Key("instances");
                w.BeginArray();
                foreach (DocumentInstance i in o.Instances)
                {
                    w.BeginObject();
                    w.Key("assemble_transform");
                    w.Matrix(AssemblePose.Instance(i));
                    w.Key("offset_to_assembly");
                    w.Vector(i.OffsetToAssembly);
                    w.EndObject();
                }

                w.EndArray();
            }

            w.Key("name");
            w.String(o.Name);
            w.Key("nodes");
            w.BeginArray();
            foreach (DocumentVolume v in o.Volumes)
            {
                w.BeginObject();
                w.Key("assemble_transform");
                w.Matrix(AssemblePose.Volume(v));
                w.Key("id");
                w.Integer((long)v.Id);
                w.Key("name");
                w.String(v.Name);
                w.Key("type");
                w.String("leaf");
                w.Key("volume");
                w.String(v.AssemblySource ?? string.Empty);
                w.EndObject();
            }

            w.EndArray();
            if (o.Instances.Length == 1)
            {
                w.Key("offset_to_assembly");
                w.Vector(o.Instances[0].OffsetToAssembly);
            }

            w.Key("type");
            w.String("group");
            w.EndObject();
        }

        w.EndArray();
        w.Key("version");
        w.Integer(1);
        w.EndObject();
        return w.ToString();
    }

    /// <summary>写进 3MF 的文本：装配模型已派生时为它的序列化，否则为读入的原文；都没有时 null（原版空则不写）。</summary>
    public static string? PackageText(DocumentState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Assembly is { } assembly)
        {
            return ToJson(assembly);
        }

        return string.IsNullOrEmpty(state.AssemblyJson) ? null : state.AssemblyJson;
    }

    /// <summary>nlohmann <c>dump(2)</c> 的写法：两格缩进、<c>": "</c>、数组元素各占一行、空容器 <c>[]</c> / <c>{}</c>、不转义非 ASCII。</summary>
    private sealed class NlohmannWriter
    {
        private readonly StringBuilder sb = new();
        private readonly Stack<bool> first = new();
        private bool afterKey;

        public void BeginObject() => Open('{');

        public void EndObject() => Close('}');

        public void BeginArray() => Open('[');

        public void EndArray() => Close(']');

        public void Key(string k)
        {
            Item();
            Quote(k);
            sb.Append(": ");
            afterKey = true;
        }

        public void String(string s)
        {
            Item();
            Quote(s);
        }

        public void Integer(long v)
        {
            Item();
            sb.Append(v.ToString(CultureInfo.InvariantCulture));
        }

        public void Number(double v)
        {
            Item();
            sb.Append(FormatDouble(v));
        }

        public void Matrix(Affine34 m)
        {
            BeginArray();
            foreach (double d in (ReadOnlySpan<double>)[m.A00, m.A01, m.A02, m.A03, m.A10, m.A11, m.A12, m.A13, m.A20, m.A21, m.A22, m.A23, 0, 0, 0, 1])
            {
                Number(d);
            }

            EndArray();
        }

        public void Vector(MeshOffset o)
        {
            BeginArray();
            Number(o.X);
            Number(o.Y);
            Number(o.Z);
            EndArray();
        }

        public override string ToString() => sb.ToString();

        private void Open(char c)
        {
            Item();
            sb.Append(c);
            first.Push(true);
        }

        private void Close(char c)
        {
            bool empty = first.Pop();
            if (!empty)
            {
                sb.Append('\n').Append(' ', first.Count * 2);
            }

            sb.Append(c);
        }

        // 容器内一项的开头：值紧跟键时不换行，否则逗号、换行、缩进。
        private void Item()
        {
            if (afterKey)
            {
                afterKey = false;
                return;
            }

            if (first.Count == 0)
            {
                return;
            }

            if (!first.Pop())
            {
                sb.Append(',');
            }

            first.Push(false);
            sb.Append('\n').Append(' ', first.Count * 2);
        }

        private void Quote(string s)
        {
            sb.Append('"');
            foreach (char ch in s)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < 0x20)
                        {
                            sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(ch);
                        }

                        break;
                }
            }

            sb.Append('"');
        }
    }

    /// <summary>
    /// nlohmann 的浮点写法：最短往返的十进制数字，小数点在 1..15 位内直接写（整数值补 <c>.0</c>），在 −3..0 写成 <c>0.000ddd</c>，其余写成 <c>d.ddde±XX</c>（指数至少两位）。非有限值写 <c>null</c>。
    /// </summary>
    /// <summary>最短往返的十进制文本（System.Text.Json 的数字写法，如 <c>0.1</c>、<c>1E-05</c>）。</summary>
    private static string Shortest(double v)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(32);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteNumberValue(v);
        }

        return Encoding.ASCII.GetString(buffer.WrittenSpan);
    }

    internal static string FormatDouble(double v)
    {
        if (!double.IsFinite(v))
        {
            return "null";
        }

        bool negative = double.IsNegative(v);
        if (v == 0)
        {
            return negative ? "-0.0" : "0.0";
        }

        string r = Shortest(Math.Abs(v));
        int ePos = r.IndexOfAny(['E', 'e']);
        string mantissa = ePos < 0 ? r : r[..ePos];
        int exp = ePos < 0 ? 0 : int.Parse(r[(ePos + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        int dot = mantissa.IndexOf('.', StringComparison.Ordinal);
        string digits = dot < 0 ? mantissa : mantissa.Remove(dot, 1);
        int point = (dot < 0 ? mantissa.Length : dot) + exp; // 小数点在 digits 第 point 位之后
        int lead = 0;
        while (lead < digits.Length - 1 && digits[lead] == '0')
        {
            lead++;
        }

        digits = digits[lead..];
        point -= lead;
        digits = digits.TrimEnd('0');
        int k = digits.Length, n = point;
        var sb = new StringBuilder(32);
        if (negative)
        {
            sb.Append('-');
        }

        if (k <= n && n <= 15)
        {
            sb.Append(digits).Append('0', n - k).Append(".0");
        }
        else if (0 < n && n <= 15)
        {
            sb.Append(digits, 0, n).Append('.').Append(digits, n, k - n);
        }
        else if (-4 < n && n <= 0)
        {
            sb.Append("0.").Append('0', -n).Append(digits);
        }
        else
        {
            sb.Append(digits[0]);
            if (k > 1)
            {
                sb.Append('.').Append(digits, 1, k - 1);
            }

            int e = n - 1;
            sb.Append('e').Append(e < 0 ? '-' : '+');
            e = Math.Abs(e);
            sb.Append(e < 10 ? "0" : string.Empty).Append(e.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }
}
