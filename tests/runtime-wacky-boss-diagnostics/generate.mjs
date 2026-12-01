import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const repository = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const directory = path.join(repository, 'mods/bepinex/src/Save/SpecialBusiness');
const source = fs.readFileSync(path.join(directory, 'RuntimeOrderPreparationService.WackyCookingPolicy.cs'), 'utf8');

// 仅接受精确声明及平衡的完整方法；当前方法中的注释/插值花括号均成对。
// 源码改名或结构不再满足条件时构建立即失败，不退回测试副本。
function extract(text, declaration) {
  const begin = text.indexOf(declaration);
  assert(begin >= 0, `Missing production declaration: ${declaration}`);
  const open = text.indexOf('{', begin);
  let end = open + 1;
  let depth = 1;
  for (; depth && end < text.length; end++) {
    if (text[end] === '{') depth++;
    if (text[end] === '}') depth--;
  }
  assert.equal(depth, 0, `Unbalanced declaration: ${declaration}`);
  return text.slice(begin, end);
}

const declarations = [
  'private static bool IsWackyKoishiBossRequest(',
  'private static bool RequiresLiveWackyKoishiBossController(',
  'private static bool RequiresNativeWackyKoishiBossEvaluationEntry(',
  'private static string DescribeWackyKoishiExecutionMode(',
  'private static string DescribeWackyKoishiEvaluationMode(',
  'private static bool IsExecutableWackyKoishiBossRuntimeOrder(',
  'private static string DescribeOptionalKoishiBossOrderGenerationCallback(',
  'private static object? ReadKoishiBossControllerCallback(',
  'private static void AppendWackyBossRuntimeDiagnostic(',
  'private static bool ShouldThrottleWackyBossRuntimeDiagnostic(',
  'private static string ReadRuntimeInt(',
  'private static string ReadRuntimeText(',
];
const fieldDeclarations = [
  'private static readonly object WackyBossRuntimeDiagnosticLock',
  'private static readonly Dictionary<string, DateTime> RecentWackyBossRuntimeDiagnostics',
  'private static readonly TimeSpan WackyBossRuntimeDiagnosticThrottle',
];
const selected = declarations.map(d => extract(source, d)).join('\n');
assert(!/\b(await|Task\.Run|new Thread|yield return)\b/.test(selected), 'Diagnostic must remain synchronous.');
assert.equal((source.match(/lock \(WackyBossRuntimeDiagnosticLock\)/g) ?? []).length, 1);
const methods = text => declarations.map(d => extract(text, d)).join('\n');
function wrap(name, text, baseline = false) {
  const fields = fieldDeclarations.filter(d => !baseline || !d.includes('object ')).map(d => {
    const start = text.indexOf(d);
    assert(start >= 0, `Missing field ${d}`);
    return text.slice(start, text.indexOf(';', start) + 1);
  }).join('\n');
  return `internal static class ${name}\n{\n${fields}\n${methods(text)}
public static readonly object BusinessLock = AutomationCookingJobLock;
public static object DiagnosticLock => ${baseline ? 'AutomationCookingJobLock' : 'WackyBossRuntimeDiagnosticLock'};
public static Dictionary<string, DateTime> Entries => RecentWackyBossRuntimeDiagnostics;
public static void Reset() => RecentWackyBossRuntimeDiagnostics.Clear();
public static void Run(OrderPreparationRequest r, RuntimeOrderMatch m, string e = "event", string d = "decision", string detail = "detail")
    => AppendWackyBossRuntimeDiagnostic(e, r, m, d, detail);
public static bool Executable(object? c, object? o, out string d) => IsExecutableWackyKoishiBossRuntimeOrder(c, o, out d);
}\n`;
}

let output = 'using static DiagnosticRuntime;\n';
output += wrap('BossDiagnosticProbe', source);
const baseline = process.env.WACKY_BOSS_DIAGNOSTIC_BASELINE;
if (baseline) {
  const old = fs.readFileSync(baseline, 'utf8');
  // 所有执行辅助方法逐字不变；仅限频函数和纯诊断正文属于本次允许变化范围。
  for (const declaration of declarations.filter(d => !d.includes('AppendWackyBossRuntimeDiagnostic(') && !d.includes('ShouldThrottleWackyBossRuntimeDiagnostic('))) {
    assert.equal(extract(source, declaration).replaceAll('\r\n', '\n'), extract(old, declaration).replaceAll('\r\n', '\n'), declaration);
  }
  output += wrap('BaselineBossDiagnosticProbe', old, true);
}
output += `internal static class BaselineDiagnostic { public static Action<OrderPreparationRequest, RuntimeOrderMatch>? Run => ${baseline ? '(r, m) => { BaselineBossDiagnosticProbe.Reset(); BaselineBossDiagnosticProbe.Run(r, m); }' : 'null'}; }\n`;

// 模式判定和公开格式化同样执行正式方法；仅原生对象标识及日志出口是可注入边界。
const policy = fs.readFileSync(path.join(directory, 'WackyCookingCompetitionRuntimePolicy.cs'), 'utf8');
const ids = fs.readFileSync(path.join(directory, 'SpecialBusinessIds.cs'), 'utf8');
const role = ids.match(/public const string WackyKoishiBoss = "([^"]+)";/)?.[1];
assert(role);
output += `internal static class WackyCookingCompetitionRuntimePolicy { public const string KoishiBossRole = "${role}";\n`;
for (const d of ['public static bool IsKoishiBossRole(', 'public static bool RequiresLiveKoishiBossController(', 'public static string DescribeKoishiExecutionMode(', 'public static string DescribeKoishiEvaluationMode(']) output += extract(policy, d) + '\n';
output += '}\n';
const diagnostics = fs.readFileSync(path.join(directory, 'SpecialBusinessDiagnostics.cs'), 'utf8');
output += 'internal static partial class SpecialBusinessDiagnostics {\n';
for (const d of ['public static string DescribeObject(', 'public static string FormatIdName(']) output += extract(diagnostics, d) + '\n';
output += '}\n';
const destination = process.argv[2];
assert(destination, 'Missing intermediate destination.');
fs.mkdirSync(path.dirname(destination), { recursive: true });
fs.writeFileSync(destination, output);
