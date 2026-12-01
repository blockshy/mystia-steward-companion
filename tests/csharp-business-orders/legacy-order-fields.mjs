import assert from 'node:assert/strict';

// 冻结 TS 参照早于三级展示协议。先校验新版独有的树结构，再比较两版共有的全部字段。
// 只处理订单公开契约规定的位置；冷/热缓存之间的比较仍直接使用未经裁剪的当前结果。
export function legacyOrderFields(result) {
  if (result === null || typeof result !== 'object' || Array.isArray(result)) return result;
  const value = structuredClone(result);
  const rows = [...value.recommendations ?? [], ...value.normalOrderDetailPlans ?? []];
  if (Object.hasOwn(value, 'displayGroups')) rows.push(value);
  for (const row of rows) {
    if (!Object.hasOwn(row, 'displayGroups')) continue;
    const groups = row.displayGroups;
    assert.ok(Array.isArray(groups) && groups.length <= 3);
    assert.equal(new Set(groups.map(dish => dish.foodId)).size, groups.length);
    for (const dish of groups) {
      assert.ok(dish.variants.length >= 1 && dish.variants.length <= 3);
      for (const method of dish.variants) {
        assert.ok(method.beverages.length >= 1 && method.beverages.length <= 3);
        assert.equal(new Set(method.beverages.map(drink => drink.id)).size, method.beverages.length);
      }
    }
    // 冻结的 TypeScript 版本没有显示方案。先确认本版上限和固定酒水契约，再剥离显示字段。
    if (row.displayPlans) {
      assert.ok(row.displayPlans.length <= 8);
      for (const plan of row.displayPlans) {
        assert.ok(Number.isFinite(plan.beverage.id));
        assert.ok(plan.variants.length >= 1 && plan.variants.length <= 8);
      }
      delete row.displayPlans;
    }
    delete row.displayGroups;
  }
  return value;
}
