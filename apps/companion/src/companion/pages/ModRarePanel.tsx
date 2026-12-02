import { useEffect, useMemo } from 'react';
import { Card, CardContent, EmptyRow, EmptyState, ListPanel, SelectBox } from '@/components/ui-kit';
import type { WebRecommendationController } from '@/companion/features/bridge/useRecommendationBridge';
import { useWebRareRecommendations } from '@/companion/features/bridge/useWebRareRecommendations';
import { WebMealRecommendationList } from '@/companion/features/bridge/WebMealRecommendationList';
import {
  beverageFavoriteKey,
  findBeverageFavorite,
  findRecipeFavorite,
  recipeFavoriteKey,
} from '@/companion/domain/favorites';
import {
  isOrderableRareFoodTag,
  isSelectableRareCustomer,
} from '@/companion/domain/service-recommendations';
import { usePageRecommendations } from '@/companion/hooks/usePageRecommendations';
import { useEffectiveCustomRecipesDisclosure } from '@/companion/hooks/useEffectiveCustomRecipesDisclosure';
import type { CompanionPreferences, RecommendationSource } from '@/companion/preferences';
import type { CustomRecipeData, FavoriteData, RecommendationStateSnapshot, RuntimeSets, ToggleBeverageFavorite, ToggleRecipeFavorite } from '@/companion/types';
import {
  BeverageRecommendationRow,
  EffectiveCustomRecipesDetails,
  EffectiveCustomRecipesTrigger,
  PlaceToolbar,
  RecipeRecommendationRow,
  RuntimeUnavailable,
} from '@/companion/pages/shared';
import { DENSE_THREE_COLUMN_GRID, DENSE_TWO_COLUMN_GRID, RECOMMENDATION_SCROLL_AREA } from '@/companion/pages/shared-constants';
import { buildRecommendationDataIndexes, getRareCustomersByPlace, type RecommendationDataSet } from '@/lib/recommendation-data';
import type { PlaceName } from '@/lib/catalog-types';

export function ModRarePanel({
  runtime,
  runtimeSets,
  selectedPlace,
  detectedPlace,
  data,
  rareCustomerId,
  requiredFoodTag,
  requiredBeverageTag,
  favorites,
  customRecipes,
  favoriteBusyKey,
  favoriteError,
  preferences,
  active,
  recommendationSource,
  bridge,
  specialBusinessActive,
  onPlaceChange,
  onFollowDetectedPlace,
  onRareCustomerChange,
  onFoodTagChange,
  onBeverageTagChange,
  onToggleRecipeFavorite,
  onToggleBeverageFavorite,
}: {
  runtime: RecommendationStateSnapshot | null;
  runtimeSets: RuntimeSets | null;
  selectedPlace: PlaceName | null;
  detectedPlace: PlaceName | null;
  data: RecommendationDataSet;
  rareCustomerId: number | null;
  requiredFoodTag: string;
  requiredBeverageTag: string;
  favorites: FavoriteData;
  customRecipes: CustomRecipeData;
  favoriteBusyKey: string;
  favoriteError: string;
  preferences: CompanionPreferences;
  active: boolean;
  recommendationSource: RecommendationSource;
  bridge: WebRecommendationController;
  specialBusinessActive: boolean;
  onPlaceChange: (place: PlaceName) => void;
  onFollowDetectedPlace: () => void;
  onRareCustomerChange: (customerId: number | null) => void;
  onFoodTagChange: (tag: string) => void;
  onBeverageTagChange: (tag: string) => void;
  onToggleRecipeFavorite: ToggleRecipeFavorite;
  onToggleBeverageFavorite: ToggleBeverageFavorite;
}) {
  const dataIndexes = useMemo(() => buildRecommendationDataIndexes(data), [data]);
  const customers = useMemo(() => {
    if (!selectedPlace) return [];
    return getRareCustomersByPlace(selectedPlace, data).filter((customer) =>
      isSelectableRareCustomer(customer),
    );
  }, [data, selectedPlace]);
  const selectedCustomer = useMemo(
    () => customers.find((customer) => customer.id === rareCustomerId) ?? customers[0] ?? null,
    [customers, rareCustomerId],
  );
  const selectedFoodTags = useMemo(
    () => selectedCustomer?.positiveTags.filter(isOrderableRareFoodTag) ?? [],
    [selectedCustomer],
  );
  const selectedBeverageTags = useMemo(
    () => selectedCustomer?.beverageTags ?? [],
    [selectedCustomer],
  );
  const foodTag = requiredFoodTag && selectedFoodTags.includes(requiredFoodTag)
    ? requiredFoodTag
    : selectedFoodTags[0] ?? '';
  const beverageTag = requiredBeverageTag && selectedBeverageTags.includes(requiredBeverageTag)
    ? requiredBeverageTag
    : selectedBeverageTags[0] ?? '';

  useEffect(() => {
    if (!selectedCustomer) {
      if (rareCustomerId !== null) onRareCustomerChange(null);
      return;
    }
    if (rareCustomerId !== selectedCustomer.id) onRareCustomerChange(selectedCustomer.id);
    if (requiredFoodTag !== foodTag) onFoodTagChange(foodTag);
    if (requiredBeverageTag !== beverageTag) onBeverageTagChange(beverageTag);
  }, [
    beverageTag,
    foodTag,
    onBeverageTagChange,
    onFoodTagChange,
    onRareCustomerChange,
    rareCustomerId,
    requiredBeverageTag,
    requiredFoodTag,
    selectedCustomer,
  ]);

  const webEnabled = recommendationSource === 'web';
  const webConnected = bridge.status?.state === 'connected';
  const webRecommendations = useWebRareRecommendations({
    enabled: active && webEnabled && !specialBusinessActive,
    connected: webConnected,
    request: bridge.request,
    cancel: bridge.cancel,
    customer: selectedCustomer,
    foodTag,
    beverageTag,
    runtime,
    runtimeSets,
    data,
    preferences,
  });

  const recommendationPayload = useMemo(
    () => (active && !webEnabled && runtime && selectedCustomer && foodTag && beverageTag
      ? {
        kind: 'rare' as const,
        runtime,
        selectedCustomer,
        foodTag,
        beverageTag,
        favorites,
        customRecipes,
        preferences,
        data,
      }
      : null),
    [
      active,
      beverageTag,
      customRecipes,
      data,
      favorites,
      foodTag,
      preferences,
      runtime,
      selectedCustomer,
      webEnabled,
    ],
  );
  const pageRecommendations = usePageRecommendations(recommendationPayload);
  const rareResult = pageRecommendations.result?.kind === 'rare'
    ? pageRecommendations.result
    : null;
  const recipes = rareResult?.recipes ?? [];
  const beverages = rareResult?.beverages ?? [];
  const recipeEmptyText = pageRecommendations.error
    || (pageRecommendations.pending && recipes.length === 0 ? '推荐计算中' : '暂无可推荐料理');
  const beverageEmptyText = pageRecommendations.error
    || (pageRecommendations.pending && beverages.length === 0 ? '推荐计算中' : '暂无可推荐酒水');
  const customRecipeDisclosure = useEffectiveCustomRecipesDisclosure(
    selectedCustomer?.id ?? null,
    foodTag,
    customRecipes,
  );
  const webNotice = !webEnabled
    ? ''
    : !bridge.supported
      ? '当前运行环境没有桌面桥接后端，无法连接网页。'
      : specialBusinessActive
        ? '特殊经营只支持内置算法，网页桥接仅用于普通稀客套餐。'
        : !webConnected
          ? `在线助手尚未连接：${describeBridgeState(bridge.status?.state ?? 'stopped')}。请在设置 → 推荐中点击“登录 / 授权”。`
          : '';

  if (!runtime || !runtimeSets) return <RuntimeUnavailable />;

  return (
    <div className="space-y-4">
      <PlaceToolbar
        selectedPlace={selectedPlace}
        detectedPlace={detectedPlace}
        onPlaceChange={onPlaceChange}
        onFollowDetectedPlace={onFollowDetectedPlace}
      />

      {!selectedPlace && <EmptyState text="请选择地区后查看稀客推荐" />}

      {selectedPlace && customers.length === 0 && <EmptyState text="该地区没有稀客" />}

      {selectedPlace && selectedCustomer && (
        <>
          <Card>
            <CardContent className={`${DENSE_THREE_COLUMN_GRID} p-4 text-sm`} data-gamepad-axis="x">
              <div>
                <div className="mb-1 text-xs text-muted-foreground">稀客</div>
                <SelectBox
                  value={String(selectedCustomer.id)}
                  aria-label="稀客"
                  searchable
                  className="w-full"
                  options={customers.map((customer) => ({ value: String(customer.id), label: customer.name }))}
                  onValueChange={(value) => onRareCustomerChange(Number(value))}
                />
              </div>

              <div>
                <div className="mb-1 text-xs text-muted-foreground">点单料理 Tag</div>
                <SelectBox
                  value={foodTag}
                  aria-label="点单料理 Tag"
                  searchable
                  className="w-full"
                  options={selectedFoodTags.map((tag) => ({ value: tag, label: tag }))}
                  onValueChange={onFoodTagChange}
                />
              </div>

              <div>
                <div className="mb-1 text-xs text-muted-foreground">点单酒水 Tag</div>
                <SelectBox
                  value={beverageTag}
                  aria-label="点单酒水 Tag"
                  searchable
                  className="w-full"
                  options={selectedBeverageTags.map((tag) => ({ value: tag, label: tag }))}
                  onValueChange={onBeverageTagChange}
                />
              </div>
            </CardContent>
          </Card>
          {favoriteError && (
            <div className="border border-destructive/30 px-3 py-2 text-sm text-destructive">
              {favoriteError}
            </div>
          )}

          {webEnabled ? (
            <ListPanel
              title={`网页推荐套餐 (${webRecommendations.meals.length})`}
              contentClassName={RECOMMENDATION_SCROLL_AREA}
              gamepadScrollKey={`rare:${selectedCustomer.id}:${foodTag}:web-meals`}
              gamepadScrollLabel={`${selectedCustomer.name}网页推荐套餐`}
            >
              {webNotice && <EmptyRow text={webNotice} />}
              {!webNotice && webRecommendations.warning && (
                <div className="border px-3 py-2 text-xs text-muted-foreground">
                  {webRecommendations.warning}
                </div>
              )}
              {!webNotice && (
                <WebMealRecommendationList
                  meals={webRecommendations.meals}
                  pending={webRecommendations.pending}
                  error={webRecommendations.error}
                  emptyText="网页没有返回符合条件的套餐"
                  gamepadOccurrenceKey={`rare:${selectedCustomer.id}:${foodTag}:web-meals`}
                />
              )}
            </ListPanel>
          ) : (
          <div className={DENSE_TWO_COLUMN_GRID}>
            <ListPanel
              title={`料理推荐 (${recipes.length})`}
              action={customRecipeDisclosure.available ? (
                <EffectiveCustomRecipesTrigger
                  open={customRecipeDisclosure.open}
                  count={customRecipeDisclosure.entries.length}
                  gamepadFocusKey={`rare:${selectedCustomer.id}:${foodTag}:custom-recipes:toggle`}
                  gamepadConfirmFocusKey={`rare:${selectedCustomer.id}:${foodTag}:custom-recipes`}
                  onToggle={customRecipeDisclosure.toggle}
                />
              ) : undefined}
              contentClassName={RECOMMENDATION_SCROLL_AREA}
              gamepadScrollKey={`rare:${selectedCustomer.id}:${foodTag}:recipes`}
              gamepadScrollLabel={`${selectedCustomer.name}料理推荐`}
            >
              <EffectiveCustomRecipesDetails
                open={customRecipeDisclosure.open}
                entries={customRecipeDisclosure.entries}
                customer={selectedCustomer}
                runtimeSets={runtimeSets}
                dataIndexes={dataIndexes}
                gamepadScrollKey={`rare:${selectedCustomer.id}:${foodTag}:custom-recipes`}
              />
              {recipes.length === 0 && <EmptyRow text={recipeEmptyText} />}
              <div className="space-y-2">
                {recipes.map((recipe, index) => (
                  <RecipeRecommendationRow
                    key={`${recipe.recipe.id}-${index}`}
                    recipe={recipe}
                    index={index}
                    ownedIngredientQty={runtimeSets.ownedIngredientQty}
                    ingredientIdByName={dataIndexes.ingredientIdByName}
                    favorite={findRecipeFavorite(favorites, selectedCustomer.id, foodTag, recipe)}
                    favoriteKey={recipeFavoriteKey(selectedCustomer.id, foodTag, recipe)}
                    favoriteBusyKey={favoriteBusyKey}
                    gamepadOccurrenceKey={`rare:${selectedCustomer.id}:${foodTag}:recipes`}
                    onToggleFavorite={() => onToggleRecipeFavorite(selectedCustomer, foodTag, recipe)}
                  />
                ))}
              </div>
            </ListPanel>

            <ListPanel
              title={`酒水推荐 (${beverages.length})`}
              contentClassName={RECOMMENDATION_SCROLL_AREA}
              gamepadScrollKey={`rare:${selectedCustomer.id}:${beverageTag}:beverages`}
              gamepadScrollLabel={`${selectedCustomer.name}酒水推荐`}
            >
              {beverages.length === 0 && <EmptyRow text={beverageEmptyText} />}
              <div className="space-y-2">
                {beverages.map((beverage, index) => (
                  <BeverageRecommendationRow
                    key={beverage.beverage.id}
                    beverage={beverage}
                    index={index}
                    ownedBeverageQty={runtimeSets.ownedBeverageQty}
                    favorite={findBeverageFavorite(favorites, selectedCustomer.id, beverageTag, beverage)}
                    favoriteKey={beverageFavoriteKey(selectedCustomer.id, beverageTag, beverage)}
                    favoriteBusyKey={favoriteBusyKey}
                    gamepadOccurrenceKey={`rare:${selectedCustomer.id}:${beverageTag}:beverages`}
                    onToggleFavorite={() => onToggleBeverageFavorite(selectedCustomer, beverageTag, beverage)}
                  />
                ))}
              </div>
            </ListPanel>
          </div>
          )}
        </>
      )}
    </div>
  );
}

function describeBridgeState(state: string): string {
  switch (state) {
    case 'starting':
      return '正在启动';
    case 'listening':
      return '等待网页连接';
    case 'waiting-browser':
      return '网页握手中';
    case 'error':
      return '服务错误';
    default:
      return '未启动';
  }
}
