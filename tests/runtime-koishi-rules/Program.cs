using MystiaStewardCompanion.Save;
using Probe = Il2CppSystem.Collections.Generic.Dictionary<int, int>;

var checks = 0;
void Check(bool condition, string message)
{
    checks++;
    if (!condition) throw new InvalidOperationException(message);
}

// 成功结果必须完整、独占且只读；不能把原始字典或其枚举器传到后台业务线程。
var source = new Dictionary<int, int> { [0] = 0, [1] = 3, [4] = 100000 };
Check(RuntimeKoishiRuleReader.TryRead(source, out var map, out var error), "合法托管字典读取失败。" + error);
Check(map.Count == 3 && map[0] == 0 && map[1] == 3 && map[4] == 100000 && error.Length == 0,
    "合法边界或非连续等级键没有原样保留。");
source[1] = 99;
source.Clear();
Check(map.Count == 3 && map[1] == 3, "已交付映射仍依赖可变源字典。");
var immutable = false;
try { ((IDictionary<int, int>)map)[1] = 9; }
catch (NotSupportedException) { immutable = true; }
Check(immutable && map[1] == 3, "后台映射允许被消费者改写。");

void Reject(object? value, string scenario)
{
    Check(!RuntimeKoishiRuleReader.TryRead(value, out var rejected, out var reason), scenario + "未被拒绝。");
    Check(rejected.Count == 0 && reason.Length > 0, scenario + "泄漏部分映射或没有失败解释。");
}

Reject(null, "缺失字典");
Reject(new object(), "未知包装类型");
Reject(new Dictionary<int, int>(), "空字典");
Reject(new Dictionary<int, int> { [-1] = 5 }, "负等级");
Reject(new Dictionary<int, int> { [1] = -1 }, "负投食分");
Reject(new Dictionary<int, int> { [1] = 100001 }, "越界投食分");
Reject(new Dictionary<long, int> { [1L] = 3 }, "非Int32等级");
Reject(new Dictionary<int, long> { [1] = 3L }, "非Int32投食分");
Reject(new Dictionary<string, int> { ["1"] = 3 }, "数字字符串等级");
Reject(new Dictionary<int, double> { [1] = 3.0 }, "整数外观浮点投食分");
Reject(Enumerable.Range(0, 65).ToDictionary(level => level, level => level), "超过容量上限");
Check(RuntimeKoishiRuleReader.TryRead(Enumerable.Range(0, 64).ToDictionary(level => level, level => level),
    out var maximum, out _) && maximum.Count == 64, "容量上限边界错误。");

// 故障在枚举中途注入，验证完整读取与释放契约；不以预先制造的空数组替代异常路径。
var entries = new[] { new Il2CppSystem.Collections.Generic.KeyValuePair<int, int>(0, 0), new(1, 3) };
var good = new Probe(entries, "");
Check(RuntimeKoishiRuleReader.TryRead(good, out var nativeMap, out _) && nativeMap.Count == 2
    && nativeMap[1] == 3 && good.DisposeCalls == 1, "受控783形状未完整读取并释放。");
foreach (var fault in new[] { "count-change", "short", "extra", "move", "current", "dispose" })
{
    var probe = new Probe(entries, fault);
    Reject(probe, "枚举故障:" + fault);
    Check(probe.DisposeCalls == 1, "枚举故障没有释放对象:" + fault);
}
Reject(new Probe(new[] { entries[1], entries[1] }, ""), "包装集合重复等级");
Reject(new Probe(entries, "count-throw"), "数量读取异常");
Reject(new Probe(entries, "enumerator-throw"), "枚举器创建异常");

// 前一次成功不能成为失败读取的回退；调用方只能消费本次返回的完整值。
Check(RuntimeKoishiRuleReader.TryRead(new Dictionary<int, int> { [2] = 7 }, out var first, out _),
    "成功前序读取失败。");
Check(!RuntimeKoishiRuleReader.TryRead(null, out var next, out _) && next.Count == 0 && first[2] == 7,
    "失败读取沿用旧映射或破坏已交付映射。");
Console.WriteLine($"PASS runtime Koishi rules: {checks} assertions; managed collection boundary only; game=false.");
