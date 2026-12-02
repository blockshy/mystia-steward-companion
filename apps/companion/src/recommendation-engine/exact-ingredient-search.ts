/**
 * 稀客加料的精确状态搜索。
 *
 * 本模块只负责“可观测等价类”的状态管理与支配合并，不复制 Tag、评级或排序规则：
 * 生效 Tag 签名由调用方注入，代价由候选材料自身的价格与库存压力累加。
 *
 * 与 Beam Search 的本质区别：
 * - 没有任何宽度上限或提前退出。每一层（已选材料数量）都从上一层完整展开。
 * - 只有“对后续任何材料、任何酒水、任何排序配置都不可区分”的状态才合并：同一层、
 *   同一生效 Tag 签名（含动态 Tag）。签名相同的状态对任意后续材料都会得到相同签名，
 *   因此合并是等价而非启发式。
 * - 完全相同（Tag、成本、库存压力）的材料只保留一个代表；收藏/自定义料理参与的组合
 *   按确切材料 ID 完整保留。
 * - 同一分组内只丢弃被支配状态。支配按 (额外成本, 库存压力) 四个方向分别判定并取并集：
 *   最终排序对这两个维度是仿射的、方向任意、且归一化区间取自候选集，四个方向的 Pareto
 *   并集同时保留每个维度在任一方向上可能成为最优的状态，以及每个维度的极值见证。
 * - 收藏/自定义料理身份是硬置顶信号，它们的全部前缀分支一律保留。
 *
 * 语义边界：本仓库的食谱材料是“同一材料只占一格”，同一材料不会重复进入组合，这与当前
 * 游戏侧 `FoodModifierValidation` 的重复加料校验一致。状态空间是材料子集，不是多重集。
 */

export interface ExactIngredientCandidate {
  id: number;
  /** 该材料引入的原始 Tag。 */
  tags: readonly string[];
  /** 额外成本增量，通常为材料价格。 */
  cost: number;
  /** 库存压力增量，通常为低库存惩罚。 */
  pressure: number;
}

export interface ExactIngredientState {
  ingredientIds: number[];
  count: number;
  cost: number;
  pressure: number;
  /** 生效 Tag 签名，相同签名代表所有下游规则完全等价。 */
  signature: string;
}

export interface ExactIngredientSearchParams {
  /** 候选材料，必须给出稳定顺序；搜索按该顺序做 0/1 展开。 */
  candidates: readonly ExactIngredientCandidate[];
  /** 还允许新增的材料数量。 */
  maxCount: number;
  /** 已经被固定使用（例如特殊经营强制加料）的材料，不参与新增候选。 */
  fixedIngredientIds?: readonly number[];
  fixedTags?: readonly string[];
  fixedCost?: number;
  fixedPressure?: number;
  /**
   * 计算“固定材料 + 新增材料”的生效 Tag 签名。签名必须对任意后续材料保持同余：
   * 两个签名相同的状态，在加入同一材料后签名仍相同。
   */
  resolveSignature: (tags: readonly string[], extraCount: number) => string;
  /**
   * 需要完整保留的材料组合，元素为升序 ID 用逗号连接。收藏键包含食谱 ID，调用方按
   * 当前食谱过滤后传入材料部分即可。
   */
  preservedKeyIds?: readonly string[];
}

interface WorkingState {
  ids: number[];
  count: number;
  cost: number;
  pressure: number;
  tags: string[];
  signature: string;
}

interface SearchIndex {
  preserved: ReadonlyArray<readonly number[]>;
  maxCount: number;
  fixedIds: readonly number[];
}

/** 互相等价的一组材料：Tag、成本与库存压力相同，可互换，但可同时各占一格。 */
interface InterchangeableClass {
  cost: number;
  ids: number[];
  pressure: number;
  tagById: Map<number, readonly string[]>;
}

/** 四个方向的支配判定：任一方向上的极值见证都必须保留。 */
const ORTHANT_SIGNS: ReadonlyArray<readonly [number, number]> = [
  [1, 1],
  [1, -1],
  [-1, 1],
  [-1, -1],
];

/**
 * 精确枚举全部可观测等价类代表。
 *
 * 返回状态已按数量、成本、压力与材料身份稳定排序；调用方仍应使用自己的候选比较器
 * 做最终排序，本函数不规定业务顺序。
 */
export function searchExactIngredientStates({
  candidates,
  maxCount,
  fixedIngredientIds = [],
  fixedTags = [],
  fixedCost = 0,
  fixedPressure = 0,
  resolveSignature,
  preservedKeyIds = [],
}: ExactIngredientSearchParams): ExactIngredientState[] {
  const additionalLimit = Math.max(0, Math.trunc(maxCount));
  const fixedIds = uniqueIds(fixedIngredientIds);
  const fixedIdSet = new Set(fixedIds);
  const index: SearchIndex = {
    preserved: preservedKeyIds
      .map((key) => key.split(',').filter(Boolean).map((value) => Number(value)))
      .filter((ids) => ids.length > 0 && ids.every((id) => Number.isInteger(id) && id >= 0))
      .map((ids) => [...ids].sort((left, right) => left - right)),
    maxCount: additionalLimit,
    fixedIds,
  };

  // 已占槽或被固定材料身份排除的候选不能再次进入组合。
  const filtered = candidates.filter((candidate) => !fixedIdSet.has(candidate.id));
  const classes = groupInterchangeableCandidates(filtered, index);
  const initialTags = normalizeTagList(fixedTags);
  const initialSignature = resolveSignature(initialTags, 0);

  const layers: Array<Map<string, WorkingState[]>> = Array.from(
    { length: additionalLimit + 1 },
    () => new Map<string, WorkingState[]>(),
  );
  layers[0].set(initialSignature, [{
    ids: [],
    count: 0,
    cost: fixedCost,
    pressure: fixedPressure,
    tags: initialTags,
    signature: initialSignature,
  }]);

  for (const candidateClass of classes) {
    // 从高层向低层展开：本轮的来源层都还没被本次类别写过，因此每个材料最多使用一次。
    // 同一类别内取 k 份（k 从 1 到剩余槽位）一次性并入，等价于枚举“该类别的任意子集”。
    for (let count = additionalLimit; count >= 1; count -= 1) {
      const target = layers[count];
      if (target.size === 0 && count > 0) {
        // 目标层可能仍为空；下面的来源层检查会自然跳过。
      }

      const touched = new Set<string>();
      for (let picked = 1; picked <= candidateClass.ids.length; picked += 1) {
        const sourceCount = count - picked;
        if (sourceCount < 0) break;
        const source = layers[sourceCount];
        if (source.size === 0) continue;

        const pickedIds = candidateClass.ids.slice(0, picked);
        const pickedTags = mergeTagLists([], pickedIds.flatMap((id) => candidateClass.tagById.get(id) ?? []));
        for (const states of source.values()) {
          for (const state of states) {
            const tags = mergeTagLists(state.tags, pickedTags);
            const signature = resolveSignature(tags, count);
            const next: WorkingState = {
              ids: [...state.ids, ...pickedIds],
              count,
              cost: state.cost + candidateClass.cost * picked,
              pressure: state.pressure + candidateClass.pressure * picked,
              tags,
              signature,
            };
            const group = target.get(signature);
            if (group) group.push(next);
            else target.set(signature, [next]);
            touched.add(signature);
          }
        }
      }

      for (const signature of touched) {
        const group = target.get(signature);
        if (group) target.set(signature, keepGroupRepresentatives(group, index));
      }
    }
  }

  const result: ExactIngredientState[] = [];
  for (const layer of layers) {
    for (const states of layer.values()) {
      for (const state of states) {
        result.push({
          ingredientIds: state.ids,
          count: state.count,
          cost: state.cost,
          pressure: state.pressure,
          signature: state.signature,
        });
      }
    }
  }

  return result.sort((left, right) =>
    left.count - right.count
    || left.cost - right.cost
    || left.pressure - right.pressure
    || compareIdLists(left.ingredientIds, right.ingredientIds),
  );
}

/**
 * 把“对任何下游规则都不可区分”的材料分到同一类别。
 *
 * 两个材料若 Tag 集合、成本、库存压力完全相同，则在下游任何观察角度上都可互换：生效 Tag、
 * 额外成本、库存压力一致，排序目标也不读取材料身份。它们仍可能同时进入同一个组合（各占一
 * 格），所以类别保留全部成员，搜索时按“取 k 份”一次性展开，等价于枚举该类别的任意子集，
 * 但不会产生 C(90,4) 级别的排列爆炸。
 *
 * 例外是收藏与自定义料理：它们的置顶匹配按确切材料 ID，因此参与需保留组合的材料各自
 * 单独成类，确保任何确切身份组合都能被枚举到。
 */
function groupInterchangeableCandidates(
  candidates: readonly ExactIngredientCandidate[],
  index: SearchIndex,
): InterchangeableClass[] {
  const preservedIds = new Set(index.preserved.flat());
  const groups = new Map<string, InterchangeableClass>();

  for (const candidate of candidates) {
    if (preservedIds.has(candidate.id)) {
      const key = `\u0003${candidate.id}`;
      if (!groups.has(key)) {
        groups.set(key, {
          cost: candidate.cost,
          ids: [candidate.id],
          pressure: candidate.pressure,
          tagById: new Map([[candidate.id, normalizeTagList(candidate.tags)]]),
        });
      }
      continue;
    }
    const key = [
      normalizeTagList(candidate.tags).join('\u0001'),
      candidate.cost,
      candidate.pressure,
    ].join('\u0002');
    const existing = groups.get(key);
    if (existing) {
      existing.ids.push(candidate.id);
      existing.tagById.set(candidate.id, normalizeTagList(candidate.tags));
      continue;
    }
    groups.set(key, {
      cost: candidate.cost,
      ids: [candidate.id],
      pressure: candidate.pressure,
      tagById: new Map([[candidate.id, normalizeTagList(candidate.tags)]]),
    });
  }

  // 大类别在前可以减少中间层状态数；顺序不影响结果。
  return [...groups.values()].sort((left, right) => right.ids.length - left.ids.length);
}

/**
 * 同一层、同一签名分组内保留代表。
 *
 * 1. 四个方向并集的 Pareto 前沿：任意正权重线性目标的最优解都在其中，且各维度极值
 *    都有见证状态，因此上层按候选集求 min/max 归一化时区间不变。
 * 2. 收藏/自定义料理的全部前缀：置顶优先于权重，不能被支配合并掉。
 * 3. 相同 (cost, pressure) 的多余状态按材料身份保留一个，保持稳定且不增长。
 */
function keepGroupRepresentatives(
  states: readonly WorkingState[],
  index: SearchIndex,
): WorkingState[] {
  if (states.length <= 1) return [...states];
  const kept = new Set<WorkingState>();
  const protectedStates = new Set<WorkingState>();

  for (const [costSign, pressureSign] of ORTHANT_SIGNS) {
    for (const state of states) {
      const dominated = states.some((other) =>
        other !== state
        && costSign * (other.cost - state.cost) <= 0
        && pressureSign * (other.pressure - state.pressure) <= 0
        && (other.cost !== state.cost || other.pressure !== state.pressure),
      );
      if (!dominated) kept.add(state);
    }
  }

  for (const state of states) {
    if (canReachPreservedKey(state, index)) {
      kept.add(state);
      protectedStates.add(state);
    }
  }

  // 相同 (cost, pressure) 的重复状态只保留材料身份最小的一个，避免等价分支无限增长。
  // 能构成收藏/自定义料理的状态必须全部保留：它们身份不同，置顶匹配也不同，
  // 不能因为代价相同就被合并掉。
  const byCost = new Map<string, WorkingState>();
  const retained: WorkingState[] = [];
  for (const state of [...kept].sort(compareWorkingStates)) {
    if (protectedStates.has(state)) {
      retained.push(state);
      continue;
    }
    const key = `${state.cost}|${state.pressure}`;
    if (byCost.has(key)) continue;
    byCost.set(key, state);
    retained.push(state);
  }
  return retained;
}

/**
 * 判断该状态的后代是否仍能恰好构成某个需完整保留的组合。
 */
function canReachPreservedKey(state: WorkingState, index: SearchIndex): boolean {
  if (index.preserved.length === 0) return false;
  const ids = [...index.fixedIds, ...state.ids];
  const idSet = new Set(ids);
  const remainingSlots = index.maxCount - state.count;
  if (remainingSlots < 0) return false;

  return index.preserved.some((key) =>
    key.length >= ids.length
    && ids.every((id) => key.includes(id))
    && key.filter((id) => !idSet.has(id)).length <= remainingSlots,
  );
}

function compareWorkingStates(left: WorkingState, right: WorkingState): number {
  return left.count - right.count
    || left.cost - right.cost
    || left.pressure - right.pressure
    || compareIdLists(left.ids, right.ids);
}

function compareIdLists(left: readonly number[], right: readonly number[]): number {
  const length = Math.min(left.length, right.length);
  for (let index = 0; index < length; index += 1) {
    if (left[index] !== right[index]) return left[index] - right[index];
  }
  return left.length - right.length;
}

function uniqueIds(ids: readonly number[]): number[] {
  const seen = new Set<number>();
  const result: number[] = [];
  for (const id of ids) {
    if (seen.has(id)) continue;
    seen.add(id);
    result.push(id);
  }
  return result;
}

function normalizeTagList(tags: readonly string[]): string[] {
  const seen = new Set<string>();
  const result: string[] = [];
  for (const tag of tags) {
    const text = tag.trim();
    if (!text || seen.has(text)) continue;
    seen.add(text);
    result.push(text);
  }
  return result.sort();
}

function mergeTagLists(left: readonly string[], right: readonly string[]): string[] {
  if (right.length === 0) return [...left];
  const merged = normalizeTagList([...left, ...right]);
  return merged;
}

/** 供调用方构造稳定的材料身份键（升序 ID 用逗号连接）。 */
export function buildExactIngredientKey(ingredientIds: readonly number[]): string {
  return [...ingredientIds].sort((left, right) => left - right).join(',');
}