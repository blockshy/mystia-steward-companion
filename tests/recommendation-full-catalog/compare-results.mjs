import assert from 'node:assert/strict';
import { nativeEvaluation } from '../recommendation-pair-search/native-ranking-reference.mjs';

const key = plan => `${plan.food?.recipe?.id}:${(plan.food?.extraIngredients ?? []).map(x => x.id).sort((a, b) => a - b)}|${plan.beverage?.beverage?.id}`;

/**
 * 普通方案仅允许本轮明确增加的原生评级优先级造成变化。这里不把所有排序差异列为白名单：
 * 元信息、独立展示行及共同方案的完整 JSON 必须相同；同档共同方案仍须保持旧权重顺序；
 * 新进入 Top80 的方案必须严格优于被挤出的原生档位。完整候选空间的 TopK 正确性另由
 * recommendation-pair-search 的全量无剪枝对照覆盖，本工具不把旧 Top80 当成全部候选。
 */
export function compareOrdinary(left, right, label) {
  const counts = { changedOrders: 0, commonPlans: 0, promotedPlans: 0 };
  assert.deepStrictEqual(Object.keys(right), Object.keys(left), `${label}根字段变化`);
  for (const name of Object.keys(left).filter(x => x !== 'recommendations'))
    assert.deepStrictEqual(right[name], left[name], `${label}.${name}不得随排序改变`);
  assert.equal(right.recommendations.length, left.recommendations.length, `${label}订单数量变化`);
  for (let index = 0; index < left.recommendations.length; index++) {
    const oldRow = left.recommendations[index], newRow = right.recommendations[index];
    for (const name of Object.keys(oldRow).filter(x => x !== 'executionPlans'))
      assert.deepStrictEqual(newRow[name], oldRow[name], `${label}[${index}].${name}出现非方案排序变化`);
    const before = oldRow.executionPlans, after = newRow.executionPlans;
    if (JSON.stringify(before) === JSON.stringify(after)) continue;
    counts.changedOrders++;
    assert.equal(after.length, before.length, `${label}[${index}]方案数量改变`);
    const previous = new Map(before.map(plan => [key(plan), plan]));
    const next = new Map(after.map(plan => [key(plan), plan]));
    assert.equal(previous.size, before.length, '旧方案键重复'); assert.equal(next.size, after.length, '新方案键重复');
    // 全目录普通场景不设置自定义或特殊排序前缀。若未来场景加入它们，必须显式扩展验证，
    // 不能把条件顺序误当成纯原生档位排序；现有相关场景应继续完整 JSON 相等。
    const prefix = plan => JSON.stringify([plan.bucket, plan.warnings.length, Boolean(plan.food?.customRecipePinned),
      plan.food?.customRecipePinned ? plan.food.customRecipeSortOrder : null]);
    assert.deepStrictEqual(after.map(prefix), before.map(prefix), `${label}[${index}]非评级排序前缀的数量/顺序变化`);
    const lastGradeByPrefix = new Map();
    for (const plan of after) {
      const grade = nativeEvaluation(plan).evaluation;
      assert.ok(grade <= (lastGradeByPrefix.get(prefix(plan)) ?? Infinity), `${label}[${index}]相同前缀内原生档位未降序排列`);
      lastGradeByPrefix.set(prefix(plan), grade);
      if (previous.has(key(plan))) {
        assert.deepStrictEqual(plan, previous.get(key(plan)), `${label}[${index}]共同方案事实被改变`); counts.commonPlans++;
      }
    }
    for (const group of new Set(before.map(prefix))) for (let grade = 0; grade <= 4; grade++) {
      const keys = list => list.filter(plan => prefix(plan) === group && previous.has(key(plan)) && next.has(key(plan)) && nativeEvaluation(plan).evaluation === grade).map(key);
      assert.deepStrictEqual(keys(after), keys(before), `${label}[${index}]原生同档的旧权重/并列顺序被改变`);
    }
    for (const group of new Set(before.map(prefix))) {
      const removed = before.filter(plan => prefix(plan) === group && !next.has(key(plan)));
      const added = after.filter(plan => prefix(plan) === group && !previous.has(key(plan)));
      assert.equal(added.length, removed.length);
      if (added.length) {
        assert.ok(Math.min(...added.map(plan => nativeEvaluation(plan).evaluation)) > Math.max(...removed.map(plan => nativeEvaluation(plan).evaluation)),
          `${label}[${index}]进入Top80的方案并非更高原生档位`);
        counts.promotedPlans += added.length;
      }
    }
  }
  return counts;
}
