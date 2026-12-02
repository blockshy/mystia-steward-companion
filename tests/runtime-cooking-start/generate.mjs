import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const repository = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const save = path.join(repository, 'mods/bepinex/src/Save');
const source = fs.readFileSync(path.join(save, 'RuntimeOrderPreparationService.Cooking.cs'), 'utf8');
const payment = fs.readFileSync(path.join(save, 'RuntimeOrderPreparationService.CookingPayment.cs'), 'utf8');

// 这些生产方法内的插值字符串/注释的花括号均成对；缺少精确声明立即失败，不能悄悄测旧副本。
function extract(text, signature) {
  const begin = text.indexOf(signature);
  assert(begin >= 0, `Missing production declaration: ${signature}`);
  const open = text.indexOf('{', begin);
  let depth = 1;
  let end = open + 1;
  for (; depth > 0 && end < text.length; end += 1) {
    if (text[end] === '{') depth += 1;
    if (text[end] === '}') depth -= 1;
  }
  assert.equal(depth, 0, `Unbalanced production declaration: ${signature}`);
  return text.slice(begin, end);
}

const declarations = [
  'private static CookingStartResult TryStartCooking(',
  'private ref struct CookingStartFrame',
  'private static CookingStartResult? PrepareCookingStart(',
  'private static CookingStartResult? ValidateCookingStart(',
  'private static CookingStartResult CommitCookingStart(',
  'private static CookingStartResult CompleteCookingStartRegistration(',
  'private static CookingStartResult BlockCookingStartUnowned(',
];

const entry = extract(source, declarations[0]);
for (const [stage, method] of [
  ['precheck', 'PrepareCookingStart'], ['validate', 'ValidateCookingStart'], ['commit', 'CommitCookingStart'],
]) {
  assert(entry.includes(`MeasureStage("action.cook.${stage}")`));
  assert(entry.includes(`${method}(ref frame)`));
}
assert(extract(source, declarations[4]).includes('MeasureStage("action.cook.register")'));
for (const declaration of declarations.slice(2, 6)) {
  const at = source.indexOf(declaration);
  assert.match(source.slice(at - 90, at), /MethodImpl\(MethodImplOptions\.NoInlining\)/);
}
assert(!/\b(await|Task|Thread|yield)\b/.test(declarations.map(s => extract(source, s)).join('\n')),
  'Cooking phases must not introduce a task, thread or cross-frame continuation.');

// 小入口必须只含原谓词和一次 Core 调用；这项契约使不适用挑战不会进入大型格式化体。
const diagnosticWrappers = [];
for (const [file, name, guard, args] of [
  ['WackyCookingPolicy', 'AppendWackyRequestDiagnostic', '!AggregateModLogService.Enabled || !IsWackyRequestContext(request)', 'eventName, request, traceId, orderKind'],
  ['YuyukoChallengePolicy', 'AppendYuyukoRequestDiagnostic', '!IsYuyukoRequestContext(request)', 'eventName, request, traceId, orderKind'],
  ['SpecialFoodTargetPolicy', 'AppendYuumaAutomationDiagnostic', '!IsYuumaBossRequest(request)', 'eventName, request, traceId, decision, detail'],
]) {
  const text = fs.readFileSync(path.join(save, `SpecialBusiness/RuntimeOrderPreparationService.${file}.cs`), 'utf8');
  const wrapper = extract(text, `private static void ${name}(`);
  diagnosticWrappers.push(wrapper);
  const body = wrapper.slice(wrapper.indexOf('{') + 1, -1).replace(/\s+/g, ' ').trim();
  assert.equal(body, `if (${guard}) return; ${name}Core(${args});`);
  const coreIndex = text.indexOf(`private static void ${name}Core(`);
  assert.match(text.slice(coreIndex - 160, coreIndex), /MethodImplOptions\.NoInlining/);
  const core = extract(text, `private static void ${name}Core(`);
  // 本轮重构验收可传入冻结旧源码：逐字比较原谓词之后的全部语句，覆盖所有模式与事实/日志顺序。
  // 正式独立门禁不依赖本机证据目录或 Git 历史；小入口契约始终执行。
  if (process.env.COOKING_DIAGNOSTIC_BASELINE_ROOT) {
    const old = fs.readFileSync(path.join(process.env.COOKING_DIAGNOSTIC_BASELINE_ROOT,
      `RuntimeOrderPreparationService.${file}.cs`), 'utf8');
    const previous = extract(old, `private static void ${name}(`).replaceAll('\r\n', '\n');
    const oldBody = previous.slice(previous.indexOf('{') + 1, -1).trim();
    const firstStatement = `if (${guard}) return;`;
    assert(oldBody.startsWith(firstStatement));
    const oldCore = oldBody.slice(firstStatement.length).trim();
    const currentCore = core.slice(core.indexOf('{') + 1, -1).replaceAll('\r\n', '\n').trim();
    assert.equal(currentCore, oldCore, `${name}: facts, calls, exceptions or log ordering changed`);
  }
}

function wrap(name, text, split) {
  const selected = split ? declarations : [declarations[0], declarations.at(-1)];
  return `internal static class ${name}\n{\n${selected.map(s => extract(text, s)).join('\n')}\n`
    + (split ? [extract(text, 'private static bool TryValidateCookingServedBeverage('),
      extract(payment, 'private sealed class CookingPaymentAudit'),
      extract(payment, 'private static bool TryPrepareCookingPayment('), extract(payment, 'private static bool CommitCookingPayment('), extract(text, 'private static bool HasEnoughIngredients('),
      extract(payment, 'private static void ApplyCookingIngredientRange('), extract(payment, 'private static bool RollNativeCookingRefund('),
      extract(payment, 'private static void DeductCookingCharge('), extract(payment, 'private static bool TryBindQuickCookingRecipe(')].join('\n') : '')
    + `\npublic static CookingStartResult Run() => TryStartCooking(42, "fixture", Configuration.Extras, 2, "native:202", 1, 2, 3, new CookingCollectionTarget(Configuration.Bound)${split ? ', Configuration.ExpectedCookerId, Configuration.ExpectedRules, Configuration.ExpectedBeverage, new RuntimeOrderMatch()' : ''});\n}\n`;
}

let output = 'using System.Reflection;\nusing System.Runtime.CompilerServices;\nusing static CookingTestRuntime;\n';
// 使用生产事务记录和提交主体；边界替身只负责记录真实扣库/扣次入口和读写锅次属性。
output += extract(payment, 'private sealed record CookingPayment(').replace('private sealed', 'internal sealed') + '\n';
output += wrap('CookingStartProbe', source, true);
// 常规送酒直送复用尤魔路径已验证的免费/倍耗计算，单独提取两段生产方法证明实际接线。
const direct = fs.readFileSync(path.join(save, 'RuntimeOrderPreparationService.DirectDelivery.cs'), 'utf8');
const settlement = fs.readFileSync(path.join(save, 'RuntimeOrderPreparationService.YuumaSettlement.cs'), 'utf8');
output += 'internal static partial class BeverageCostProbe\n{\n'
  + extract(direct, 'private static (bool Ok, string Message, string Code) TryDeliverOrderBeverage(')
  + '\n' + extract(settlement, 'private static void ApplyYuumaBeverageCostPolicy(') + '\n}\n';
// 直接执行三个真实 guard；Core 在此用访问探针代替，其全部原有正文已由可选冻结对照逐字核验。
output += `internal static class DiagnosticGuardProbe
{
${diagnosticWrappers.join('\n')}
public static void Run(OrderPreparationRequest request)
{
    AppendWackyRequestDiagnostic("event", request, "trace", "normal");
    AppendYuyukoRequestDiagnostic("event", request, "trace", "normal");
    AppendYuumaAutomationDiagnostic("event", request, "trace", "decision");
}
private static bool IsWackyRequestContext(OrderPreparationRequest request) => Visit("wacky.guard") && request.Wacky;
private static bool IsYuyukoRequestContext(OrderPreparationRequest request) => Visit("yuyuko.guard") && request.Yuyuko;
private static bool IsYuumaBossRequest(OrderPreparationRequest request) => Visit("yuuma.guard") && request.Yuuma;
private static void AppendWackyRequestDiagnosticCore(string e, OrderPreparationRequest r, string t, string k) => Visit("wacky.core");
private static void AppendYuyukoRequestDiagnosticCore(string e, OrderPreparationRequest r, string t, string k) => Visit("yuyuko.core");
private static void AppendYuumaAutomationDiagnosticCore(string e, OrderPreparationRequest r, string t, string d, string detail) => Visit("yuuma.core");
}\n`;
const baselinePath = process.env.COOKING_START_BASELINE;
if (baselinePath) output += wrap('BaselineCookingStartProbe', fs.readFileSync(baselinePath, 'utf8'), false);
output += `internal static class ProbeVersions { public static Func<CookingStartResult>? Baseline => ${baselinePath ? 'BaselineCookingStartProbe.Run' : 'null'}; }\n`;
const destination = process.argv[2];
assert(destination, 'The intermediate output path is required.');
fs.mkdirSync(path.dirname(destination), { recursive: true });
fs.writeFileSync(destination, output);
