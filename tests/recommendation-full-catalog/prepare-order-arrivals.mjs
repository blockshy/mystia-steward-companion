import assert from 'node:assert/strict';
import { readFileSync, writeFileSync, existsSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { createHash } from 'node:crypto';

// 根据本机日志提取的稀客画像和双侧点单，生成完整目录回归套件。真实字段仅限调用者
// 提供的身份/Tag；库存99、预算1000、全解锁厨具以及同时在场订单均为明确构造。
// 不读取游戏、存档或网络，不把这份测试称为实际经营的逐帧重放。
const [evidenceArg, demandsArg] = process.argv.slice(2);
assert.ok(evidenceArg && demandsArg, '用法：prepare-order-arrivals.mjs <目录审计证据目录> <提取订单JSON>');
const evidence = resolve(evidenceArg), demandBytes = readFileSync(resolve(demandsArg));
const parse = bytes => JSON.parse(bytes.toString('utf8').replace(/^\uFEFF/, ''));
const data = parse(readFileSync(join(evidence, 'normalized-catalog.json'))), demands = parse(demandBytes);
assert.equal(demands.length, 31, '本轮普通经营包含31笔原生稀客点单');
assert.equal(new Set(demands.map(row => row.traceId)).size, demands.length);
assert.deepStrictEqual([data.recipes.length, data.ingredients.length, data.beverages.length], [163, 61, 46]);
for (const order of demands) {
  assert.ok(data.rareCustomerProfiles.some(customer => customer.id === order.guestId));
  assert.ok(order.foodTag && order.beverageTag && order.birthLine > 18738);
}
const quantities = rows => Object.fromEntries(rows.map(row => [row.id, 99]));
const cookerNames = ['煮锅', '烧烤架', '油锅', '蒸锅', '料理台'];
const runtime = {
  availableRecipeIds: data.recipes.map(row => row.id), availableIngredientIds: data.ingredients.map(row => row.id),
  availableBeverageIds: data.beverages.map(row => row.id), ownedIngredientQty: quantities(data.ingredients),
  ownedBeverageQty: quantities(data.beverages), placedCookerTypeIds: [1, 2, 3, 4, 5],
  placedCookers: cookerNames.map((name, index) => ({ controllerIndex: index, controllerIdentity: `arrival-cooker-${index}`,
    gridPosition: { x: index, y: 0, z: 0 }, name, typeIds: [index + 1], typeNames: [name],
    automationAvailable: true, automationAvailability: 'StrictIdle', couldOpen: true, challengeLocked: false })),
  placedCookerSnapshotComplete: true, placedCookerControllerCount: 5, placedCookerEmptyControllerCount: 0,
  placedCookerLockedControllerCount: 0, placedCookerReadFailureCount: 0, popularityTagsAvailable: true,
  popularFoodTags: [], popularHateFoodTags: [], popularBeverageTags: [], popularHateBeverageTags: [], famousShopEnabled: false,
};
const orders = demands.map((row, index) => ({ traceId: row.traceId, guestId: row.guestId, runtimeGuestId: row.guestId,
  guestName: row.guestName, foodTag: row.foodTag, beverageTag: row.beverageTag, deskCode: index % 8,
  orderKey: `arrival-${index}`, orderLifecycleSequence: 1000 + index, fund: 1000,
  firstSeenAtUtc: '2026-11-07T10:19:00Z', automationAllowed: true, hasServedFood: false, hasServedBeverage: false }));
const normalOrders = data.normalCustomers.slice(0, 8).map((customer, index) => ({ traceId: `N-arrival-${index}`,
  orderKey: `normal-arrival-${index}`, orderLifecycleSequence: 2000 + index, deskCode: index + 8,
  guestId: customer.id, guestName: customer.name, foodId: data.recipes[index].id, foodName: data.recipes[index].name,
  beverageId: data.beverages[0].id, beverageName: data.beverages[0].name, hasEvaluated: false,
  firstSeenAtUtc: '2026-11-07T10:19:00Z', hasServedFood: false, hasServedBeverage: false }));
const basis = { runtime, normalOrders, orders: [], specialBusiness: null, usage: 'display' };
const cases = [];
const add = (label, patch) => cases.push({ label, operation: 'orders-cached', expectedChange: false, patch: structuredClone(patch) });
add('arrival-normal-only', basis);
for (const order of orders) add(`arrival-${order.traceId}`, { ...basis, orders: [order] });
const eight = { ...basis, orders: orders.slice(0, 8) };
add('arrival-eight-cold', eight); add('arrival-eight-repeat', eight);
const observe = structuredClone(eight);
for (const order of [...observe.orders, ...observe.normalOrders]) order.lastSeenAtUtc = '2026-11-07T10:19:01Z';
add('arrival-eight-observe', observe);
for (const [field, quantity] of [['ownedBeverageQty', 98], ['ownedIngredientQty', 98], ['ownedIngredientQty', 4], ['ownedIngredientQty', 0]]) {
  const input = structuredClone(eight);
  for (const id of Object.keys(input.runtime[field])) input.runtime[field][id] = quantity;
  add(`arrival-eight-${field}-${quantity}`, input);
}
const identity = structuredClone(eight);
for (const order of identity.orders) { order.traceId += '-new'; order.orderKey += '-new'; order.orderLifecycleSequence += 100; }
add('arrival-eight-new-identities', identity);
const budget = structuredClone(eight); for (const order of budget.orders) order.fund = 30;
add('arrival-eight-budget-30', budget);
const missing = structuredClone(eight); missing.runtime.availableRecipeIds = [];
add('arrival-eight-no-recipes', missing);
const path = join(evidence, 'arrival.json'); assert.ok(!existsSync(path), '拒绝覆盖既有输入');
writeFileSync(path, JSON.stringify(cases, null, 2) + '\n');
writeFileSync(join(evidence, 'arrival-provenance.json'), JSON.stringify({
  cases: cases.length, observedOrders: demands.length, demandSha256: createHash('sha256').update(demandBytes).digest('hex'),
  boundary: '仅画像与双侧Tag来自最新普通经营日志；完整目录真实，其余运行状态为构造场景。',
}, null, 2) + '\n');
console.log(JSON.stringify({ cases: cases.length, path }));
