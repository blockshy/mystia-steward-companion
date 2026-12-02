import type { CompanionPreferences } from '@/companion/preferences';
import type { RecommendationStateSnapshot } from '@/companion/types';
import type { RareCustomerCatalogItem } from '@/lib/catalog-types';
import type { RecommendationDataSet } from '@/lib/recommendation-data';

/**
 * 本地稀客页面上下文到网页 V1 `recommendation.request` 的映射。
 *
 * 只处理当前页面能明确表达的内容：普通稀客套餐、普通或固定点单 Tag、当前库存可用范围。
 * 网页协议无法表达的输入（特殊经营目标、双流行趋势、厨具记录 ID）在这里明确拒绝或留空，
 * 不做静默近似。
 */

export const V1_POPULAR_POSITIVE_TAG_ID = -20;
export const V1_POPULAR_NEGATIVE_TAG_ID = -21;

/** 网页当前默认排序方案；不跟随本机预设，避免近似映射造成误导。 */
export const WEB_RECOMMENDATION_STRATEGY = 'material_cost_first' as const;

export const WEB_MAX_RESULTS = 8;
export const WEB_MAX_EXTRA_INGREDIENTS = 4;
export const WEB_MAX_RATING = 4;

const DYNAMIC_FOOD_TAG_IDS: Record<string, number> = {
  实惠: -2,
  昂贵: -3,
  大份: -1,
  流行喜爱: V1_POPULAR_POSITIVE_TAG_ID,
  流行厌恶: V1_POPULAR_NEGATIVE_TAG_ID,
  招牌: 19,
};

export interface V1RecommendationRequest {
  type: 'recommendation.request';
  request_id: string;
  payload: {
    special_guest_id: number;
    order: {
      food_tag_id: number;
      beverage_tag_id: number;
    };
    options: {
      famous_shop: boolean;
      max_extra_ingredients: number;
      max_rating: number;
      max_results: number;
      mystia_cooker: boolean;
      recommendation_strategy: typeof WEB_RECOMMENDATION_STRATEGY;
      popular_trend?: {
        food_tag_id: number;
        negative: boolean;
      };
      availability: {
        foods: { include: number[] };
        beverages: { include: number[] };
        ingredients: { include: number[] };
      };
    };
  };
}

export type WebRequestBuildResult =
  | { ok: true; request: V1RecommendationRequest; warnings: string[] }
  | { ok: false; reason: string };

const REQUEST_ID_PATTERN = /^[A-Za-z0-9._:-]{1,128}$/u;

/** 生成符合 V1 `request_id` 规则的连接内唯一 ID。 */
export function buildWebRequestId(sequence: number): string {
  const random = Math.random().toString(36).slice(2, 8);
  const id = `web-${Date.now().toString(36)}-${sequence.toString(36)}-${random}`;
  return REQUEST_ID_PATTERN.test(id) ? id : `web-${sequence}`;
}

/**
 * 反查料理 Tag 的游戏稳定 ID。
 *
 * 运行时 Tag 表（`foodTagIdMap`）优先；动态 Tag 使用协议冻结 ID。
 */
export function resolveFoodTagId(data: RecommendationDataSet, tag: string): number | null {
  const name = tag.trim();
  if (!name) return null;
  for (const [id, value] of Object.entries(data.foodTagIdMap)) {
    if (value === name) {
      const parsed = Number(id);
      return Number.isSafeInteger(parsed) ? parsed : null;
    }
  }
  const dynamic = DYNAMIC_FOOD_TAG_IDS[name];
  return dynamic ?? null;
}

/** 反查酒水 Tag 的游戏稳定 ID。 */
export function resolveBeverageTagId(data: RecommendationDataSet, tag: string): number | null {
  const name = tag.trim();
  if (!name) return null;
  for (const [id, value] of Object.entries(data.beverageTagIdMap)) {
    if (value === name) {
      const parsed = Number(id);
      return Number.isSafeInteger(parsed) ? parsed : null;
    }
  }
  return null;
}

function sortedUnique(values: Iterable<number>): number[] {
  return [...new Set(values)]
    .filter((value) => Number.isSafeInteger(value) && value >= 0)
    .sort((left, right) => left - right);
}

/**
 * 构造网页请求。
 *
 * 可用范围直接使用当前运行时集合：料理范围是 Food 稳定 ID（运行时 `availableRecipeIds`
 * 即食谱所属 Food ID），食材与酒水同理；本机排除项从白名单中扣除。
 * 厨具不通过 `cooker_id` 表达（本机只有厨具类型，没有厨具记录 ID），返回结果由调用方
 * 在本地按当前厨具类型再次校验。
 */
export function buildWebRecommendationRequest({
  requestId,
  customer,
  foodTag,
  beverageTag,
  runtime,
  data,
  preferences,
}: {
  requestId: string;
  customer: RareCustomerCatalogItem;
  foodTag: string;
  beverageTag: string;
  runtime: RecommendationStateSnapshot;
  data: RecommendationDataSet;
  preferences: CompanionPreferences;
}): WebRequestBuildResult {
  if (!REQUEST_ID_PATTERN.test(requestId)) {
    return { ok: false, reason: '请求 ID 不合法' };
  }
  if (!Number.isSafeInteger(customer.id) || customer.id < 0) {
    return { ok: false, reason: '当前稀客没有可用的游戏稳定 ID' };
  }

  const foodTagId = resolveFoodTagId(data, foodTag);
  const beverageTagId = resolveBeverageTagId(data, beverageTag);
  if (foodTagId === null) {
    return { ok: false, reason: `料理点单 Tag「${foodTag}」没有网页协议可用的稳定 ID` };
  }
  if (beverageTagId === null) {
    return { ok: false, reason: `酒水点单 Tag「${beverageTag}」没有网页协议可用的稳定 ID` };
  }

  const excludedIngredients = new Set(preferences.recommendationExclusions.excludedIngredientIds);
  const excludedBeverages = new Set(preferences.recommendationExclusions.excludedBeverageIds);
  const foods = sortedUnique(runtime.availableRecipeIds);
  const ingredients = sortedUnique(runtime.availableIngredientIds)
    .filter((id) => !excludedIngredients.has(id));
  const beverages = sortedUnique(runtime.availableBeverageIds)
    .filter((id) => !excludedBeverages.has(id));

  if (foods.length === 0) return { ok: false, reason: '当前没有已解锁的料理，无法使用网页推荐' };
  if (ingredients.length === 0) return { ok: false, reason: '当前没有可用食材，无法使用网页推荐' };
  if (beverages.length === 0) return { ok: false, reason: '当前没有可用酒水，无法使用网页推荐' };

  const options: V1RecommendationRequest['payload']['options'] = {
    famous_shop: runtime.famousShopEnabled === true,
    max_extra_ingredients: WEB_MAX_EXTRA_INGREDIENTS,
    max_rating: WEB_MAX_RATING,
    max_results: WEB_MAX_RESULTS,
    mystia_cooker: false,
    recommendation_strategy: WEB_RECOMMENDATION_STRATEGY,
    availability: {
      foods: { include: foods },
      beverages: { include: beverages },
      ingredients: { include: ingredients },
    },
  };

  const warnings: string[] = [];
  if (runtime.popularFoodTag && runtime.popularHateFoodTag) {
    return { ok: false, reason: '当前同时存在流行喜爱与流行厌恶，网页协议只能表达一个趋势；请使用内置算法。' };
  }
  const positiveOrder = foodTagId === V1_POPULAR_POSITIVE_TAG_ID;
  const negativeOrder = foodTagId === V1_POPULAR_NEGATIVE_TAG_ID;
  if ((positiveOrder && !runtime.popularFoodTag) || (negativeOrder && !runtime.popularHateFoodTag)) {
    return { ok: false, reason: `当前运行时没有可用的「${negativeOrder ? '流行厌恶' : '流行喜爱'}」具体 Tag，无法表达该网页请求` };
  }
  const trendName = runtime.popularFoodTag || runtime.popularHateFoodTag;
  if (trendName) {
    const trendId = resolveFoodTagId(data, trendName);
    if (trendId === null || trendId < 0) {
      return { ok: false, reason: '当前流行趋势没有网页协议可用的稳定 ID，请使用内置算法。' };
    }
    options.popular_trend = { food_tag_id: trendId, negative: !runtime.popularFoodTag };
  }

  return {
    ok: true,
    warnings,
    request: {
      type: 'recommendation.request',
      request_id: requestId,
      payload: {
        special_guest_id: customer.id,
        order: {
          food_tag_id: foodTagId,
          beverage_tag_id: beverageTagId,
        },
        options,
      },
    },
  };
}