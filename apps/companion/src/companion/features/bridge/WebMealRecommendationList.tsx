import { RecommendationItem, RecommendationMetaBadge } from '@/components/RecommendationItem';
import { Badge, EmptyRow } from '@/components/ui-kit';
import type { WebMealView } from '@/companion/bridge/v1-result';

/**
 * 网页推荐结果列表。
 *
 * 每个条目是一份完整套餐（料理 + 加料 + 酒水 + 评级 + 价格），不拆成两个独立列表，
 * 避免用户自行错配。重复加料保留完整次数，只标记自动化不可用。
 */
export function WebMealRecommendationList({
  meals,
  pending,
  error,
  emptyText,
  gamepadOccurrenceKey,
}: {
  meals: WebMealView[];
  pending: boolean;
  error: string;
  emptyText: string;
  gamepadOccurrenceKey: string;
}) {
  if (error) return <EmptyRow text={error} />;
  if (pending && meals.length === 0) return <EmptyRow text="网页计算中" />;
  if (meals.length === 0) return <EmptyRow text={emptyText} />;

  return (
    <div className="space-y-2">
      {meals.map((meal, index) => (
        <RecommendationItem
          key={meal.key}
          index={index}
          title={meal.recipe ? `${meal.recipe.name} + ${meal.beverage?.name ?? '未知酒水'}` : `未解析套餐 #${index + 1}`}
          badges={(
            <>
              <Badge variant="outline">{meal.ratingLabel}</Badge>
              <Badge variant={availabilityVariant(meal)}>{availabilityLabel(meal)}</Badge>
            </>
          )}
          summary={`价格 ${meal.price}${meal.automationBlocked ? ' · 自动化不可用' : ''}`}
          inlineMeta={meal.recipe ? <RecommendationMetaBadge label="厨具" value={meal.recipe.cooker || '未知'} tone="cooker" /> : undefined}
          meta={(
            <>
              <RecommendationMetaBadge
                label="基础配方"
                value={meal.baseIngredients.map((item) => formatCount(item)).join(', ') || '无'}
                tone="base"
              />
              <RecommendationMetaBadge
                label="加料"
                value={meal.extras.map((item) => formatCount(item)).join(', ') || '不加料'}
                tone="extra"
              />
              {meal.beverage && (
                <RecommendationMetaBadge label="酒水" value={`${meal.beverage.name} · ${meal.beverage.price}`} tone="neutral" />
              )}
            </>
          )}
          compact={false}
          gamepadOccurrenceKey={gamepadOccurrenceKey}
        >
          {meal.issues.length > 0 && (
            <div className="mt-1 space-y-0.5 text-xs text-muted-foreground">
              {meal.issues.map((issue) => <div key={issue}>{issue}</div>)}
            </div>
          )}
        </RecommendationItem>
      ))}
    </div>
  );
}

function formatCount(item: { name: string; count: number }): string {
  return item.count > 1 ? `${item.name} x${item.count}` : item.name;
}

function availabilityLabel(meal: WebMealView): string {
  if (meal.availability === 'unavailable') return '当前不可执行';
  if (meal.availability === 'unverified') return '厨具状态未知';
  if (meal.availability === 'manual-only') return '仅手动参考';
  return '可手动执行';
}

function availabilityVariant(meal: WebMealView): 'secondary' | 'outline' | 'destructive' {
  if (meal.availability === 'unavailable') return 'destructive';
  if (meal.availability === 'manual-only' || meal.availability === 'unverified') return 'outline';
  return 'secondary';
}