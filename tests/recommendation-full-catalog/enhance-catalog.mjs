import assert from 'node:assert/strict';
import { readFileSync, writeFileSync } from 'node:fs';
import { resolve, join } from 'node:path';
import { createHash } from 'node:crypto';

// 补充旧运行时导出没有携带的流行反应。只接受原生ID及三组静态偏好全部一致的唯一资产证据；
// 多个等价副本按完整身份/反应去重，存在不同变体时保留为未匹配，绝不按资源遍历顺序覆盖。
const evidence = resolve(process.argv[2]);
const read = file => JSON.parse(readFileSync(join(evidence, file), 'utf8').replace(/^\uFEFF/, ''));
const raw = read('runtime-data.json'); const assets = read('native-special-guest-assets.json');
const enhanced = structuredClone(raw); const matched = []; const unmatched = [];
const normalized = values => JSON.stringify([...new Set(values)].sort());
const foodNames = ids => ids.map(id => raw.foodTagIdMap[id]).filter(x => x !== undefined);
const beverageNames = ids => ids.map(id => raw.beverageTagIdMap[id]).filter(x => x !== undefined);
const native = assets.objects.flatMap(object => (object.tree.specialGuests ?? []).map(guest => ({ guest, source: object.tree.m_Name })));
for (const customer of enhanced.rareCustomers) {
  const candidates = native.filter(({ guest }) => guest.id === customer.id
    && normalized(foodNames(guest.likeFoodTag.map(x => x.tagId))) === normalized(customer.positiveTags)
    && normalized(foodNames(guest.hateFoodTag)) === normalized(customer.negativeTags)
    && normalized(beverageNames(guest.likeBevTag.map(x => x.tagId))) === normalized(customer.beverageTags));
  const variants = new Map(candidates.map(entry => [JSON.stringify({ id: entry.guest.id, stringId: entry.guest.stringId,
    reaction: entry.guest.reaction, likeFoodTag: entry.guest.likeFoodTag, hateFoodTag: entry.guest.hateFoodTag, likeBevTag: entry.guest.likeBevTag }), entry]));
  if (variants.size !== 1) { unmatched.push({ id: customer.id, name: customer.name, exactVariants: variants.size }); continue; }
  const { guest, source } = [...variants.values()][0]; const { toPop, toInfam } = guest.reaction;
  assert.ok([0, 1, 2].includes(toPop) && [0, 1, 2].includes(toInfam), '原生reaction枚举越界');
  // 原生Getter顺序：料理两分支独立；酒水厌恶为if/else-if，不能同时追加两种反应。
  customer.positiveTags = [...new Set([...customer.positiveTags, ...foodNames([...(toInfam === 0 ? [-21] : []), ...(toPop === 2 ? [-20] : [])])])];
  customer.negativeTags = [...new Set([...customer.negativeTags, ...foodNames([...(toPop === 0 ? [-20] : []), ...(toInfam === 2 ? [-21] : [])])])];
  customer.beverageNegativeTags = beverageNames(toPop === 0 ? [-20] : toInfam === 2 ? [-21] : []);
  matched.push({ id: customer.id, name: customer.name, stringId: guest.stringId, source, toPop, toInfam,
    positiveTags: customer.positiveTags, negativeTags: customer.negativeTags, beverageNegativeTags: customer.beverageNegativeTags });
}
const digest = value => createHash('sha256').update(JSON.stringify(value)).digest('hex');
writeFileSync(join(evidence, 'enhanced-runtime-data.json'), JSON.stringify(enhanced, null, 2) + '\n');
const report = { matchedCount: matched.length, unmatchedCount: unmatched.length, matched, unmatched,
  originalCatalogSha256: digest(raw), assetEvidenceSha256: digest(assets), enhancedCatalogSha256: digest(enhanced),
  boundary: '旧运行时目录与当前原生资产唯一证据联结；没有从资源顺序猜测重复ID，没有声称观察到真实游戏的当前流行标签。' };
writeFileSync(join(evidence, 'enhanced-catalog-evidence.json'), JSON.stringify(report, null, 2) + '\n');
console.log(JSON.stringify({ matched: matched.length, unmatched, enhancedCatalogSha256: report.enhancedCatalogSha256 }));
