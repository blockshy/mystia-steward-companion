using System.Text;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MystiaStewardCompanion.Business.Domain.Recommendation;

/// <summary>
/// 完整料理候选的私有不可变值图。相同配方、材料、条件文字及子树只保存一次，候选数组仍
/// 保留全部元素和原顺序；去重的是表示，不是候选。缓存仅保存此图的二进制正文，命中解码
/// 不创建整批 JsonNode。当前计算使用的图不会挂到最终结果或宿主发布对象中。
/// </summary>
internal sealed class FrozenFoodCandidateBatch
{
    private enum Kind : byte { Null, Object, Array, String, Number, False, True }
    private readonly record struct Node(Kind Kind, int Text, int First, int Count);
    private readonly string[] _strings;
    private readonly Node[] _nodes;
    private readonly int[] _edges;
    private readonly int _root;
    private readonly object?[] _numberValues;
    private const int Format = 0x4D534631;

    private FrozenFoodCandidateBatch(string[] strings, Node[] nodes, int[] edges, int root)
    {
        _strings = strings; _nodes = nodes; _edges = edges; _root = root;
        _numberValues = new object?[strings.Length];
        foreach (var node in nodes)
        {
            if (node.Kind != Kind.Number || _numberValues[node.Text] != null) continue;
            var literal = strings[node.Text];
            // 通常数值只解析一次为CLR标量，避免为每个输出数值创建独立JsonDocument。
            // 非规范数字文本仍保存不可变JsonElement，保留未知目录字段的原始表示。
            if (int.TryParse(literal, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer)
                && integer.ToString(CultureInfo.InvariantCulture) == literal) _numberValues[node.Text] = integer;
            else if (long.TryParse(literal, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var large)
                && large.ToString(CultureInfo.InvariantCulture) == literal) _numberValues[node.Text] = large;
            else if (double.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                && double.IsFinite(number) && JsonSerializer.Serialize(number) == literal) _numberValues[node.Text] = number;
            else _numberValues[node.Text] = ((JsonValue)JsonNode.Parse(literal)!).GetValue<JsonElement>();
        }
    }

    /// <summary>
    /// 从本轮独占的完整候选建立不可变值图。目录原文包括未知字段，数值保留原JSON表示；
    /// 不能仅按游戏ID合并目录项，否则重复ID但内容不同的配方会丢失原先的稳定顺序。
    /// </summary>
    internal static FrozenFoodCandidateBatch Freeze(JsonArray candidates)
    {
        var builder = new Builder();
        return builder.Finish(builder.Visit(candidates));
    }

    /// <summary>
    /// 冷搜索直接收集纯值，不先生成包含重复目录正文的整批JSON。目录按对象身份冻结一次，
    /// 再按完整子树内容合并表示；重复ID和不同正文绝不会被按ID覆盖。构建器仅在单次同步
    /// 调用中持有输入引用，Finish之后的批次只含独立标量/数组，不能借用外部可变目录。
    /// </summary>
    internal sealed class Builder
    {
        private readonly List<string> strings = new();
        private readonly Dictionary<string, int> stringIds = new(StringComparer.Ordinal);
        private readonly List<Node> nodes = new();
        private readonly List<int> edges = new();
        private readonly Dictionary<Node, int> nodeIds;
        private readonly Dictionary<JsonObject, int> directory = new();
        private readonly Dictionary<JsonObject, int> candidates = new();
        internal Builder() => nodeIds = new(new NodeComparer(edges));

        /// <summary>
        /// 节点按类型、标量文本索引和有序子边比较，不为每次查重生成十进制索引签名。
        /// First只是本构建器中的存放位置，不参与值相等；字段顺序、数组重复项和类型仍
        /// 全部参与比较。字典中已提交节点引用的边前缀只追加、不修改，因此扩容或后续
        /// 临时边的撤回都不会改变已入字典键的哈希值。比较器不跨出单次同步构图调用。
        /// </summary>
        private sealed class NodeComparer : IEqualityComparer<Node>
        {
            private readonly List<int> _edges;
            internal NodeComparer(List<int> edges) => _edges = edges;
            public bool Equals(Node left, Node right)
            {
                if (left.Kind != right.Kind || left.Text != right.Text || left.Count != right.Count) return false;
                for (var index = 0; index < left.Count; index++)
                    if (_edges[left.First + index] != _edges[right.First + index]) return false;
                return true;
            }
            public int GetHashCode(Node value)
            {
                var hash = new HashCode(); hash.Add(value.Kind); hash.Add(value.Text); hash.Add(value.Count);
                for (var index = 0; index < value.Count; index++) hash.Add(_edges[value.First + index]);
                return hash.ToHashCode();
            }
        }
        private int Text(string value)
        {
            if (stringIds.TryGetValue(value, out var found)) return found;
            var id = strings.Count; strings.Add(value); stringIds.Add(value, id); return id;
        }
        internal int Visit(JsonNode? value)
        {
            // 标量没有子边，不分配空List。只有容器在递归期间暂存自己的直接子边，避免
            // 父边与递归中新加入的子节点边交错；全部子节点完成后才在Intern提交父边。
            var kind = Kind.Null; var text = -1; List<int>? children = null;
            if (value is JsonObject obj)
            {
                kind = Kind.Object; children = new List<int>(obj.Count * 2);
                foreach (var field in obj) { children.Add(Text(field.Key)); children.Add(Visit(field.Value)); }
            }
            else if (value is JsonArray array)
            {
                kind = Kind.Array; children = new List<int>(array.Count);
                foreach (var child in array) children.Add(Visit(child));
            }
            else if (value is JsonValue scalar)
            {
                if (scalar.TryGetValue<string>(out var content)) { kind = Kind.String; text = Text(content); }
                else if (scalar.TryGetValue<bool>(out var boolean)) kind = boolean ? Kind.True : Kind.False;
                else
                {
                    // 兼容外部目录包含JsonElement包装值。通常为数值；少见的包装对象/数组
                    // 先解析再访问，保持旧Clone/序列化边界的完整JSON，而不是丢掉未知字段。
                    var json = scalar.ToJsonString();
                    if (json.StartsWith('{') || json.StartsWith('[')) return Visit(JsonNode.Parse(json));
                    if (json == "null") kind = Kind.Null;
                    else { kind = Kind.Number; text = Text(json); }
                }
            }
            return Intern(kind, text, children);
        }
        private int Intern(Kind kind, int text, List<int>? children)
        {
            // 此时递归子节点均已提交，探测只在稳定前缀后追加当前节点自己的边。重复时
            // 仅撤回本段尾部，绝不截掉任何既有子节点；首次出现则永久保留这段边供键比较。
            // 零子边标量的First虽可不同，但比较器只读Count项，不影响标量去重。
            var first = edges.Count; var count = children?.Count ?? 0;
            if (children != null) edges.AddRange(children);
            var node = new Node(kind, text, first, count);
            if (nodeIds.TryGetValue(node, out var existing))
            {
                if (count > 0) edges.RemoveRange(first, count);
                return existing;
            }
            var id = nodes.Count; nodes.Add(node); nodeIds.Add(node, id); return id;
        }
        private int Directory(JsonObject value)
        {
            if (directory.TryGetValue(value, out var id)) return id;
            // 沿用原公开候选Clone的标量规范化，不能因紧凑存储改变目录数值精度语义。
            id = Visit(RecommendationJson.Clone(value)); directory.Add(value, id); return id;
        }
        internal void Add(JsonObject summary, JsonObject recipe, IEnumerable<JsonObject> ingredients)
        {
            var children = new List<int>(summary.Count * 2);
            foreach (var field in summary)
            {
                children.Add(Text(field.Key));
                children.Add(field.Key == "recipe" ? Directory(recipe)
                    : field.Key == "extraIngredients" ? Intern(Kind.Array, -1, ingredients.Select(Directory).ToList()) : Visit(field.Value));
            }
            candidates.Add(summary, Intern(Kind.Object, -1, children));
        }
        /// <summary>排序仍由原候选比较器完成，根数组只按该顺序保存全部候选索引。</summary>
        internal FrozenFoodCandidateBatch Complete(JsonArray ordered)
            => Finish(Intern(Kind.Array, -1, ordered.OfType<JsonObject>().Select(value => candidates[value]).ToList()));
        internal FrozenFoodCandidateBatch Finish(int root)
            => new(strings.ToArray(), nodes.ToArray(), edges.ToArray(), root);
    }

    /// <summary>
    /// 二进制仅供同进程私有缓存使用。所有正文与索引都在返回byte[]内；缓存按该数组实际
    /// 长度计费，不另外保留免费的展开树或字符串表。没有公共协议或磁盘迁移依赖。
    /// </summary>
    internal byte[] Encode()
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            writer.Write(Format); writer.Write(_root); writer.Write(_strings.Length);
            foreach (var value in _strings) writer.Write(value);
            writer.Write(_nodes.Length);
            foreach (var node in _nodes)
            { writer.Write((byte)node.Kind); writer.Write(node.Text); writer.Write(node.First); writer.Write(node.Count); }
            writer.Write(_edges.Length); foreach (var edge in _edges) writer.Write(edge);
        }
        return stream.ToArray();
    }

    /// <summary>
    /// 命中只还原只读的标量/索引数组。解码上限由入缓存时记录的真实原始字节数给出，
    /// 不信任正文内的计数；损坏计数不能要求巨型数组、无限解压或循环引用。
    /// </summary>
    internal static FrozenFoodCandidateBatch Decode(Stream stream, int encodedLength)
    {
        using var bounded = new BoundedReadStream(stream, encodedLength);
        using var reader = new BinaryReader(bounded, Encoding.UTF8, true);
        int Count(int minimumBytes)
        {
            var count = reader.ReadInt32();
            if (count < 0 || count > bounded.Remaining / minimumBytes)
                throw new InvalidDataException("料理缓存计数越界。");
            return count;
        }
        if (reader.ReadInt32() != Format) throw new InvalidDataException("料理缓存私有格式不匹配。");
        var root = reader.ReadInt32(); var strings = new string[Count(1)];
        for (var index = 0; index < strings.Length; index++)
        {
            var length = reader.Read7BitEncodedInt();
            if (length < 0 || length > bounded.Remaining) throw new InvalidDataException("料理缓存字符串长度越界。");
            var bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException("料理缓存字符串不完整。");
            strings[index] = Encoding.UTF8.GetString(bytes);
        }
        var nodes = new Node[Count(13)];
        for (var index = 0; index < nodes.Length; index++) nodes[index] = new((Kind)reader.ReadByte(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
        var edges = new int[Count(4)];
        for (var index = 0; index < edges.Length; index++) edges[index] = reader.ReadInt32();
        if (bounded.Remaining != 0 || stream.ReadByte() != -1 || root < 0 || root >= nodes.Length || nodes[root].Kind != Kind.Array)
            throw new InvalidDataException("料理缓存根或正文长度不匹配。");
        var depths = new int[nodes.Length];
        for (var index = 0; index < nodes.Length; index++)
        {
            var node = nodes[index]; var depth = 1;
            if (node.Kind > Kind.True || node.First < 0 || node.Count < 0 || node.First > edges.Length - node.Count
                || (node.Kind == Kind.Object && node.Count % 2 != 0)
                || (node.Kind is not (Kind.Object or Kind.Array) && node.Count != 0)
                || (node.Kind is Kind.String or Kind.Number ? node.Text < 0 || node.Text >= strings.Length : node.Text != -1))
                throw new InvalidDataException("料理缓存节点格式无效。");
            for (var child = 0; child < node.Count; child++)
            {
                var edge = edges[node.First + child];
                if (node.Kind == Kind.Object && child % 2 == 0)
                {
                    if (edge < 0 || edge >= strings.Length) throw new InvalidDataException("料理缓存字段名越界。");
                }
                else
                {
                    // 编码后序遍历保证子节点严格早于父节点，借此排除任意环路。
                    if (edge < 0 || edge >= index) throw new InvalidDataException("料理缓存引用越界或形成环路。");
                    depth = Math.Max(depth, depths[edge] + 1);
                }
            }
            // 原JSON编码边界的默认最大深度为64；计入标量层后至多65。
            if (depth > 65) throw new InvalidDataException("料理缓存嵌套深度超出JSON边界。");
            depths[index] = depth;
        }
        return new(strings, nodes, edges, root);
    }

    /// <summary>只允许消费已知正文长度；不接管底层流，确保GZip结尾仍由外层验证。</summary>
    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _source;
        internal int Remaining { get; private set; }
        internal BoundedReadStream(Stream source, int length)
        { if (length < 0) throw new InvalidDataException("料理缓存长度无效。"); _source = source; Remaining = length; }
        public override int Read(byte[] buffer, int offset, int count)
        { var read = _source.Read(buffer, offset, Math.Min(count, Remaining)); Remaining -= read; return read; }
        public override int Read(Span<byte> buffer)
        { var read = _source.Read(buffer[..Math.Min(buffer.Length, Remaining)]); Remaining -= read; return read; }
        public override int ReadByte()
        { if (Remaining == 0) return -1; var value = _source.ReadByte(); if (value >= 0) Remaining--; return value; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private JsonNode? Materialize(int id)
    {
        var node = _nodes[id];
        if (node.Kind == Kind.Null) return null;
        if (node.Kind == Kind.String) return JsonValue.Create(_strings[node.Text]);
        if (node.Kind == Kind.Number) return JsonValue.Create(_numberValues[node.Text]);
        if (node.Kind is Kind.True or Kind.False) return JsonValue.Create(node.Kind == Kind.True);
        if (node.Kind == Kind.Array)
        {
            var array = new JsonArray(); for (var i = 0; i < node.Count; i++) array.Add(Materialize(_edges[node.First + i])); return array;
        }
        var obj = new JsonObject();
        for (var i = 0; i < node.Count; i += 2) obj[_strings[_edges[node.First + i]]] = Materialize(_edges[node.First + i + 1]);
        return obj;
    }

    /// <summary>公开完整候选接口仍返回独立整树，调用方任意修改不会影响缓存及下一次命中。</summary>
    internal JsonArray MaterializeAll() => (JsonArray)Materialize(_root)!;

    private JsonObject ProjectObject(int id, HashSet<string> fields)
    {
        var result = new JsonObject(); var node = _nodes[id];
        if (node.Kind != Kind.Object) return result;
        for (var i = 0; i < node.Count; i += 2)
        {
            var name = _strings[_edges[node.First + i]];
            if (fields.Contains(name)) result[name] = Materialize(_edges[node.First + i + 1]);
        }
        return result;
    }
    // 仅标准食品内部过滤/排序/配对读取这些目录字段。完整目录及条件仍在值图中，
    // 不以白名单改写公开候选。幽幽子评分额外读取positiveTags，不能遗漏该规则依赖。
    private static readonly HashSet<string> RecipeFields = new(StringComparer.Ordinal)
        { "id", "recipeId", "name", "price", "level", "cooker", "baseCookTime", "positiveTags", "ingredientIds" };
    private static readonly HashSet<string> IngredientFields = new(StringComparer.Ordinal) { "id" };
    private static readonly HashSet<string> ConditionFields = new(StringComparer.Ordinal) { "status", "severity" };

    /// <summary>
    /// 过渡期内部搜索视图：只物化规则真正读取的轻量JSON，复用现有单一评分实现；
    /// 配方/材料完整正文及解释条件不为每个候选反复展开。视图不能返回到公共接口，
    /// 所有最终方案和列表行必须通过同一Views.Materialize恢复完整源值。
    /// </summary>
    internal Views CreateSearchViews()
    {
        var roots = _nodes[_root]; var rows = new JsonArray(); var sources = new Dictionary<JsonObject, int>();
        for (var index = 0; index < roots.Count; index++)
        {
            var source = _edges[roots.First + index]; var node = _nodes[source]; var row = new JsonObject();
            for (var field = 0; field < node.Count; field += 2)
            {
                var name = _strings[_edges[node.First + field]]; var id = _edges[node.First + field + 1];
                if (name == "recipe") row[name] = ProjectObject(id, RecipeFields);
                else if (name is "extraIngredients" or "conditionResults")
                {
                    var children = _nodes[id]; var array = new JsonArray();
                    for (var child = 0; child < children.Count; child++) array.Add(ProjectObject(_edges[children.First + child], name == "extraIngredients" ? IngredientFields : ConditionFields));
                    row[name] = array;
                }
                else row[name] = Materialize(id);
            }
            rows.Add(row); sources.Add(row, source);
        }
        return new(this, rows, sources);
    }

    internal sealed class Views
    {
        private readonly FrozenFoodCandidateBatch _batch;
        private readonly Dictionary<JsonObject, int> _sources;
        internal JsonArray Rows { get; }
        internal Views(FrozenFoodCandidateBatch batch, JsonArray rows, Dictionary<JsonObject, int> sources)
        { _batch = batch; Rows = rows; _sources = sources; }
        /// <summary>自定义来源不在标准批次中，保持原复制契约；返回节点始终独立且没有父级。</summary>
        internal JsonObject Materialize(JsonObject view) => _sources.TryGetValue(view, out var id)
            ? (JsonObject)_batch.Materialize(id)! : RecommendationJson.Obj(RecommendationJson.Clone(view));
    }
}
