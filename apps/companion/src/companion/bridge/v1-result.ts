import type {
  V1CancelledMessage,
  V1InboundRecommendationMessage,
  V1MealResult,
  V1RequestErrorMessage,
  V1ResultMessage,
  WebMealRating,
} from '@/companion/bridge/types';
import { buildRecommendationCookerNameSet } from '@/companion/domain/cookers';
import type { CompanionPreferences } from '@/companion/preferences';
import type { RecommendationStateSnapshot, RuntimeSets } from '@/companion/types';
import type { BeverageCatalogItem, IngredientCatalogItem, RecipeCatalogItem } from '@/lib/catalog-types';
import type { RecommendationDataSet } from '@/lib/recommendation-data';
import { isInfiniteInventoryQuantity } from '@/lib/inventory-quantity';

/**
 * 网页 V1 推荐结果的结构校验与本地可执行性检查。
 *
 * 结构校验只做协议层；可执行性检查复用本机运行时集合（解锁、库存、厨具、排除项）与
 * 现有 C# 自动化限制。网页结果只作为手动参考，不写回内置主执行方案。
 */

export interface WebMealIngredient {
  id: number;
  name: string;
  count: number;
}

export type WebMealAvailability = 'usable' | 'manual-only' | 'unverified' | 'unavailable';

export interface WebMealView {
  key: string;
  recipe: RecipeCatalogItem | null;
  beverage: BeverageCatalogItem | null;
  baseIngredients: WebMealIngredient[];
  extras: WebMealIngredient[];
  price: number;
  rating: WebMealRating;
  ratingLabel: string;
  availability: WebMealAvailability;
  issues: string[];
  /** 重复加料槽位：展示保留全部次数，但现有自动化会拒绝。 */
  automationBlocked: boolean;
  /** 缺少完整厨具快照，无法证明厨具可用；不计为“可用”。 */
  cookerUnverified: boolean;
}

const RATING_LABELS: Record<WebMealRating, string> = {
  exbad: '极度不满',
  bad: '不满',
  norm: '普通',
  good: '满意',
  exgood: '完美',
};

const REQUEST_ID_PATTERN = /^[A-Za-z0-9._:-]{1,128}$/u;
const MAX_FOOD_INGREDIENTS = 5;

export type ParseInboundResult =
  | { ok: true; message: V1InboundRecommendationMessage }
  | { ok: false; reason: string };

function isRecord(value: unknown): value is Record<string, unknown> {
  return Boolean(value) && typeof value === 'object' && !Array.isArray(value);
}

function safeInteger(value: unknown): number | null {
  return typeof value === 'number' && Number.isSafeInteger(value) ? value : null;
}

function safeNonNegativeInteger(value: unknown): number | null {
  const parsed = safeInteger(value);
  return parsed !== null && parsed >= 0 ? parsed : null;
}

function parseRating(value: unknown): WebMealRating | null {
  return value === 'exbad' || value === 'bad' || value === 'norm' || value === 'good' || value === 'exgood'
    ? value
    : null;
}

function parseMeals(value: unknown): V1MealResult[] | null {
  if (!Array.isArray(value)) return null;
  const meals: V1MealResult[] = [];
  for (const item of value) {
    if (!isRecord(item)) return null;
    const beverageId = safeInteger(item['beverage_id']);
    const price = safeNonNegativeInteger(item['price']);
    const rating = parseRating(item['rating']);
    const food = item['food'];
    if (beverageId === null || price === null || rating === null || !isRecord(food)) return null;
    const recipeId = safeInteger(food['recipe_id']);
    const rawExtras = food['extra_ingredient_ids'];
    if (recipeId === null || !Array.isArray(rawExtras)) return null;
    const extraIds: number[] = [];
    for (const extra of rawExtras) {
      const parsed = safeNonNegativeInteger(extra);
      if (parsed === null) return null;
      extraIds.push(parsed);
    }
    meals.push({
      beverage_id: beverageId,
      price,
      rating,
      food: { recipe_id: recipeId, extra_ingredient_ids: extraIds },
    });
  }
  return meals;
}

/**
 * 解析后端 `bridge-message` 转发的网页消息。
 *
 * 只接受协议定义的三种推荐消息；结构不合法时返回原因而不是抛出。
 */
export function parseInboundRecommendationMessage(value: unknown): ParseInboundResult {
  if (!isRecord(value)) return { ok: false, reason: '网页消息不是 JSON 对象' };
  const type = value['type'];
  const requestId = value['request_id'];
  if (typeof requestId !== 'string' || !REQUEST_ID_PATTERN.test(requestId)) {
    return { ok: false, reason: '网页消息缺少合法 request_id' };
  }

  if (type === 'recommendation.result') {
    const meals = parseMeals(value['meals']);
    if (meals === null) return { ok: false, reason: '网页结果结构不合法' };
    const message: V1ResultMessage = {
      type: 'recommendation.result',
      request_id: requestId,
      meals,
    };
    return { ok: true, message };
  }

  if (type === 'recommendation.cancelled') {
    const message: V1CancelledMessage = {
      type: 'recommendation.cancelled',
      request_id: requestId,
    };
    return { ok: true, message };
  }

  if (type === 'recommendation.error') {
    const code = value['code'];
    if (typeof code !== 'string' || !code) return { ok: false, reason: '网页错误消息缺少 code' };
    const rawDetails = value['details'];
    let details: V1RequestErrorMessage['details'];
    if (isRecord(rawDetails)) {
      details = {
        ...(typeof rawDetails['path'] === 'string' ? { path: rawDetails['path'] } : {}),
        ...(typeof rawDetails['reason'] === 'string' ? { reason: rawDetails['reason'] } : {}),
      };
    }
    const message: V1RequestErrorMessage = {
      type: 'recommendation.error',
      request_id: requestId,
      code,
      ...(details ? { details } : {}),
    };
    return { ok: true, message };
  }

  return { ok: false, reason: `网页消息类型不受支持：${String(type)}` };
}

export interface WebMealEvaluationContext {
  data: RecommendationDataSet;
  runtime: RecommendationStateSnapshot;
  runtimeSets: RuntimeSets;
  preferences: CompanionPreferences;
}

/**
 * 把一条网页套餐映射为可审核的展示结构，并检查本机当前条件。
 *
 * 检查项：食谱 ID 唯一、Food 已解锁、基础食材库存足够、加料存在且可用、排除项、
 * 厨具（完整快照时）、材料槽位上限、酒水可用。
 * 重复加料不视为不可用，只标记自动化不可用（保留完整次数）。
 */
export function evaluateWebMeal(
  meal: V1MealResult,
  index: number,
  context: WebMealEvaluationContext,
): WebMealView {
  const issues: string[] = [];
  // 无法验证但不等同于确认不可用的问题（例如缺少完整厨具快照）。
  const unverifiedIssues: string[] = [];
  const recipeMatches = context.data.recipes.filter((recipe) => recipe.recipeId === meal.food.recipe_id);
  if (recipeMatches.length !== 1) {
    issues.push(recipeMatches.length === 0
      ? `食谱 ID ${meal.food.recipe_id} 不在当前运行时目录`
      : `食谱 ID ${meal.food.recipe_id} 对应多个料理，无法唯一解析`);
  }
  const recipe = recipeMatches.length === 1 ? recipeMatches[0] : null;

  if (recipe && !context.runtimeSets.recipeIds.has(recipe.id)) {
    issues.push(`料理「${recipe.name}」当前未解锁`);
  }

  const ingredientById = new Map(context.data.ingredients.map((ingredient) => [ingredient.id, ingredient]));
  const excludedIngredients = new Set(context.preferences.recommendationExclusions.excludedIngredientIds);

  const resolveIngredient = (id: number): IngredientCatalogItem | null => {
    const ingredient = ingredientById.get(id) ?? null;
    if (!ingredient) {
      issues.push(`食材 ID ${id} 不在当前运行时目录`);
      return null;
    }
    if (!context.runtimeSets.ingredientIds.has(id)) {
      issues.push(`食材「${ingredient.name}」当前没有库存`);
    }
    if (excludedIngredients.has(id)) {
      issues.push(`食材「${ingredient.name}」在排除列表中`);
    }
    return ingredient;
  };

  const baseIngredients: WebMealIngredient[] = [];
  if (recipe) {
    const counts = new Map<string, number>();
    for (const name of recipe.ingredients) {
      const text = name.trim();
      if (!text) continue;
      counts.set(text, (counts.get(text) ?? 0) + 1);
    }
    for (const [name, count] of counts) {
      const ingredient = context.data.ingredients.find((item) => item.name === name);
      if (!ingredient) {
        issues.push(`基础食材「${name}」不在当前运行时目录`);
        continue;
      }
      if (!context.runtimeSets.ingredientIds.has(ingredient.id)) {
        issues.push(`基础食材「${name}」当前没有库存`);
      }
      if (excludedIngredients.has(ingredient.id)) {
        issues.push(`基础食材「${name}」在排除列表中`);
      }
      baseIngredients.push({ id: ingredient.id, name, count });
    }
  }

  const extraCounts = new Map<number, number>();
  for (const id of meal.food.extra_ingredient_ids) {
    extraCounts.set(id, (extraCounts.get(id) ?? 0) + 1);
  }
  const extras: WebMealIngredient[] = [];
  for (const [id, count] of extraCounts) {
    const ingredient = resolveIngredient(id);
    if (!ingredient) continue;
    extras.push({ id, name: ingredient.name, count });
  }
  const automationBlocked = [...extraCounts.values()].some((count) => count > 1);
  if (automationBlocked) {
    issues.push('网页结果包含重复加料槽位，现有自动化不支持，只能手动参考');
  }

  // 库存数量：基础配方与加料按同一 ID 累加后与当前持有量比较；-1 表示无限库存。
  const requiredQuantities = new Map<number, number>();
  for (const item of [...baseIngredients, ...extras]) {
    requiredQuantities.set(item.id, (requiredQuantities.get(item.id) ?? 0) + item.count);
  }
  for (const [id, required] of requiredQuantities) {
    const owned = context.runtimeSets.ownedIngredientQty[id];
    const name = ingredientById.get(id)?.name ?? `#${id}`;
    if (owned === undefined) {
      issues.push(`食材「${name}」没有运行时库存记录`);
      continue;
    }
    if (!isInfiniteInventoryQuantity(owned) && owned < required) {
      issues.push(`食材「${name}」库存不足（需 ${required}，现有 ${owned}）`);
    }
  }

  if (recipe && recipe.ingredients.length + meal.food.extra_ingredient_ids.length > MAX_FOOD_INGREDIENTS) {
    issues.push('材料槽位超过游戏上限 5 个');
  }

  let cookerUnverified = false;
  if (recipe && context.preferences.filterMissingCookers) {
    if (!context.runtimeSets.hasCookerSnapshot) {
      // 没有完整厨具快照时无法证明厨具可用，明确标为未知而不是可用。
      unverifiedIssues.push(`厨具「${recipe.cooker || '未知'}」状态未知（当前没有完整厨具快照）`);
      cookerUnverified = true;
    } else {
      const availableCookers = buildRecommendationCookerNameSet(context.runtimeSets, true);
      if (!availableCookers.has(recipe.cooker)) {
        issues.push(`厨具「${recipe.cooker || '未知'}」当前未摆放`);
      }
    }
  }

  const beverage = context.data.beverages.find((item) => item.id === meal.beverage_id) ?? null;
  if (!beverage) {
    issues.push(`酒水 ID ${meal.beverage_id} 不在当前运行时目录`);
  } else {
    // 每份套餐至少需要 1 瓶酒水；-1 表示无限库存。
    const ownedBeverage = context.runtimeSets.ownedBeverageQty[beverage.id];
    if (!context.runtimeSets.beverageIds.has(beverage.id)) {
      issues.push(`酒水「${beverage.name}」当前没有库存`);
    } else if (ownedBeverage === undefined) {
      issues.push(`酒水「${beverage.name}」没有运行时库存记录`);
    } else if (!isInfiniteInventoryQuantity(ownedBeverage) && ownedBeverage < 1) {
      issues.push(`酒水「${beverage.name}」库存不足`);
    }
    if (context.preferences.recommendationExclusions.excludedBeverageIds.includes(beverage.id)) {
      issues.push(`酒水「${beverage.name}」在排除列表中`);
    }
  }

  const hardIssues = issues.filter((issue) => issue !== '网页结果包含重复加料槽位，现有自动化不支持，只能手动参考');
  const availability: WebMealAvailability = hardIssues.length > 0
    ? 'unavailable'
    : cookerUnverified ? 'unverified'
      : automationBlocked ? 'manual-only' : 'usable';

  return {
    key: `${meal.food.recipe_id}:${[...meal.food.extra_ingredient_ids].sort((left, right) => left - right).join(',')}:${meal.beverage_id}:${index}`,
    recipe,
    beverage,
    baseIngredients,
    extras,
    price: meal.price,
    rating: meal.rating,
    ratingLabel: RATING_LABELS[meal.rating],
    availability,
    issues: [...issues, ...unverifiedIssues],
    automationBlocked,
    cookerUnverified,
  };
}

export function evaluateWebRecommendationResult(
  message: V1ResultMessage,
  context: WebMealEvaluationContext,
): WebMealView[] {
  return message.meals.map((meal, index) => evaluateWebMeal(meal, index, context));
}