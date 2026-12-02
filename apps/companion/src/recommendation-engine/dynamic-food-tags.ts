import type { IngredientCatalogItem, RecipeCatalogItem } from '@/lib/catalog-types';

const ECONOMICAL_PRICE_LIMIT = 20;
const EXPENSIVE_PRICE_LIMIT = 60;
const LARGE_PORTION_INGREDIENT_COUNT = 5;

/**
 * 根据价格、材料槽位和额外加料数量推导游戏内动态料理 Tag。
 *
 * 与 `buildDynamicFoodTags` 共用同一规则；搜索阶段只知道材料数量，因此直接按数量计算。
 */
export function buildDynamicFoodTagsForCount(
  recipe: RecipeCatalogItem,
  extraIngredientCount: number,
): string[] {
  const tags: string[] = [];
  if (!recipe.positiveTags.includes('不可加价')) {
    if (recipe.price < ECONOMICAL_PRICE_LIMIT) tags.push('实惠');
    if (recipe.price > EXPENSIVE_PRICE_LIMIT) tags.push('昂贵');
  }
  if (recipe.ingredients.length + extraIngredientCount >= LARGE_PORTION_INGREDIENT_COUNT) {
    tags.push('大份');
  }
  return tags;
}

/**
 * 根据价格、材料槽位和额外加料推导游戏内动态料理 Tag。
 *
 * 这些 Tag 不总是直接存在于静态配方表中，但会影响稀客和普客的偏好匹配。
 */
export function buildDynamicFoodTags({
  recipe,
  extraIngredients,
}: {
  recipe: RecipeCatalogItem;
  extraIngredients: IngredientCatalogItem[];
}): string[] {
  return buildDynamicFoodTagsForCount(recipe, extraIngredients.length);
}