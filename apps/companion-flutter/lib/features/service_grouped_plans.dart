import 'dart:math' as math;

import 'package:flutter/widgets.dart';
import 'package:forui/forui.dart';

import '../app/workbench_model.dart';
import '../ui/components.dart';
import '../ui/entity_image.dart';
import '../ui/menu_item_content.dart';
import '../ui/steward_style.dart';
import 'menu_recipe_media.dart';

/// 完整方案的次序与固定酒水来自 Worker。旧三层数据只提取第一份明确配对；
/// 明确返回空 displayPlans 的新版结果不能从兼容字段重新生成方案。
List<DataMap> _publishedPlans(DataMap item) {
  if (item.containsKey('displayPlans')) return records(item['displayPlans']);
  for (final group in records(item['displayGroups'])) {
    for (final variant in records(group['variants'])) {
      for (final pair in records(variant['beverages'])) {
        if (entityImageId(pair['id']) == null || group['foodId'] is! int)
          continue;
        return [
          {
            'foodId': group['foodId'],
            'name': group['name'],
            'beverage': pair,
            'estimatedPrice': pair['estimatedPrice'],
            'bucket': pair['bucket'],
            'overBudget': pair['overBudget'],
            'variants': [
              {
                ...variant,
                'recipeId': variant['recipeId'] ?? group['recipeId'],
                'reason': pair['reason'],
              },
            ],
          },
        ];
      }
    }
  }
  return const [];
}

bool hasServiceGroups(DataMap item) => _publishedPlans(item).isNotEmpty;

/// 组合合价属于当前成对方案。未知与零分别显示，免费状态不能凭空变成零标价。
String servicePairPrice(Object? raw) {
  if (raw is! num || !raw.isFinite || raw < 0) return '合计未知';
  return '合计 ${raw == raw.truncate() ? raw.truncate() : raw}';
}

/// 每项保留材料槽位与数量。null 指宿主未报告；已知空集合在配方中不添占位。
typedef ServiceRecipeIngredients = ({
  List<MenuIngredientView>? base,
  List<MenuIngredientView>? extras,
});

/// 方案几何由三端共用的数据决定。主行含菜、厨具、酒与最右侧合价，后续每行只含配方材料。
/// 单项旧订单和多套方案均通过同一组件，保证窄屏、大字号及专注开关的行为一致。
class ServicePlanBlock extends StatelessWidget {
  const ServicePlanBlock({
    this.number,
    required this.food,
    required this.drink,
    required this.recipes,
    this.estimatedPrice,
    this.overBudget,
    this.showField,
    super.key,
  });

  /// 只在同一订单实际展示多套有效方案时传入序号；单项回退自然得到无编号的标题。
  final int? number;
  final MenuItemView? food, drink;
  final List<ServiceRecipeIngredients> recipes;
  final Object? estimatedPrice, overBudget;
  final bool Function(String)? showField;
  bool _show(String k) => showField?.call(k) ?? true;

  @override
  Widget build(BuildContext context) {
    final showFood = _show('serviceFocusShowFood'),
        showCooker = _show('serviceFocusShowCooker');
    final showDrink = _show('serviceFocusShowBeverage');
    final showBase = _show('serviceFocusShowIngredients'),
        showExtras = _show('serviceFocusShowExtras');
    final prepared = food?.preparedSupply == true;
    final left = [
      if (food != null && showFood)
        _tag(
          food!.name,
          food!.entityId,
          EntityImageKind.food,
          OrderTagKind.recipe,
        ),
      if (food != null && showFood && food!.productionRecipeName != null)
        _tag(
          '基底：${food!.productionRecipeName}',
          food!.productionRecipeId,
          EntityImageKind.food,
          OrderTagKind.recipe,
        ),
      if (prepared && showFood)
        const OrderTag('保温箱成品', kind: OrderTagKind.success),
      if (food != null && !prepared && showCooker)
        _tag(
          food!.cooker ?? '厨具未知',
          food!.cookerId,
          EntityImageKind.cooker,
          OrderTagKind.cooker,
        ),
    ];
    final beverage = showDrink && drink != null
        ? _tag(
            drink!.name,
            drink!.entityId,
            EntityImageKind.beverage,
            OrderTagKind.beverage,
          )
        : null;
    // 先按实际开启的字段剔除空行，再连续编号。隐藏加料后只剩一份可见做法时显示「配方」。
    final visibleRecipes = [
      if (!prepared)
        for (final recipe in recipes)
          if (showBase && recipe.base?.isEmpty != true ||
              showExtras && recipe.extras?.isEmpty != true)
            recipe,
    ];
    final materialRows = [
      for (final (i, recipe) in visibleRecipes.indexed)
        MenuRecipeRow(
          visibleRecipes.length == 1 ? '配方' : '配方${i + 1}',
          base: recipe.base,
          extras: recipe.extras,
          showBase: showBase,
          showExtras: showExtras,
          showStock: _show('serviceFocusShowStock'),
        ),
    ];
    if (left.isEmpty && beverage == null && materialRows.isEmpty)
      return const SizedBox.shrink();
    final tags = [
      ...left,
      if (beverage != null)
        if (left.isEmpty)
          beverage
        else
          StewardBaselineRow(
            mainAxisSize: MainAxisSize.min,
            children: [
              const ExcludeSemantics(
                child: Text('+', style: StewardText.caption),
              ),
              const SizedBox(width: 4),
              Flexible(child: beverage),
            ],
          ),
    ];
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        LayoutBuilder(
          builder: (context, bounds) {
            final title = MenuInfoGroup(
              number == null ? '方案' : '方案$number',
              tags,
            );
            // 同一合计使用同一宽高；预算切换只更新左侧提示，不参与标题换行或改变下方配方位置。
            // 总价采用当前字体和系统字号实测。窄面板为金额另留整行，较长数值在各自槽内完整缩放。
            final scaler = MediaQuery.textScalerOf(context);
            final amount = servicePairPrice(estimatedPrice);
            final measure = TextPainter(
              text: TextSpan(
                text: amount,
                style: DefaultTextStyle.of(context).style
                    .merge(StewardText.value),
              ),
              textDirection: Directionality.of(context),
              textScaler: scaler,
              maxLines: 1,
            )..layout();
            final amountWidth = measure.width.ceilToDouble() + 1;
            final lineHeight = measure.height.ceilToDouble();
            measure.dispose();
            final gap = scaler.scale(6);
            final noticeWidth = math.max(
              scaler.scale(78),
              amountWidth + scaler.scale(12),
            );
            final width = math.min(
              bounds.maxWidth,
              amountWidth + gap + noticeWidth,
            );
            final costs = SizedBox(
              width: width,
              height: lineHeight,
              child: Row(
                children: [
                  Expanded(
                    child: switch (overBudget) {
                      final num excess when excess.isFinite && excess > 0 =>
                        FittedBox(
                          fit: BoxFit.scaleDown,
                          alignment: Alignment.centerRight,
                          child: Text(
                            '超预算 $excess',
                            maxLines: 1,
                            softWrap: false,
                            style: StewardText.caption,
                          ),
                        ),
                      _ => const SizedBox.shrink(),
                    },
                  ),
                  SizedBox(width: math.min(width * .08, gap)),
                  SizedBox(
                    width: math.min(amountWidth, width * .55),
                    child: FittedBox(
                      fit: BoxFit.scaleDown,
                      alignment: Alignment.centerRight,
                      child: Text(
                        amount,
                        maxLines: 1,
                        softWrap: false,
                        style: StewardText.value,
                      ),
                    ),
                  ),
                ],
              ),
            );
            if (bounds.maxWidth - width < scaler.scale(130)) {
              return Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  title,
                  Align(alignment: Alignment.centerRight, child: costs),
                ],
              );
            }
            return Row(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Expanded(child: title),
                const SizedBox(width: 6),
                Padding(padding: const EdgeInsets.only(top: 5), child: costs),
              ],
            );
          },
        ),
        ...materialRows,
      ],
    );
  }
}

Widget _tag(String name, int? id, EntityImageKind entity, OrderTagKind kind) =>
    OrderTag(
      name,
      kind: kind,
      leading: EntityImage(
        kind: entity,
        id: id,
        fallback: switch (entity) {
          EntityImageKind.cooker => FLucideIcons.cookingPot,
          EntityImageKind.beverage => FLucideIcons.glassWater,
          _ => FLucideIcons.utensils,
        },
      ),
    );

class ServiceGroupedPlans extends StatelessWidget {
  const ServiceGroupedPlans(
    this.model,
    this.item, {
    required this.scope,
    this.showField,
    this.details = false,
    this.showPlans = true,
    this.primaryDetails,
    super.key,
  });
  final WorkbenchModel model;
  final DataMap item;
  final PlanDisplayScope scope;
  final bool Function(String)? showField;
  final bool details;

  /// 双栏详情已经在列表呈现配方，只补充理由与预算；手机详情和手动试配保留方案正文。
  final bool showPlans;
  final Widget? primaryDetails;

  @override
  Widget build(BuildContext context) {
    final variantLimit = serviceGroupLimit(
      model.localPreferences,
      'variantLimit',
      scope,
    );
    bool visible(DataMap plan) {
      if (showField == null ||
          showField!('serviceFocusShowFood') ||
          showField!('serviceFocusShowBeverage'))
        return true;
      final variants = records(plan['variants']).take(variantLimit);
      if (variants.first['supplySource'] == 'stored') return false;
      if (showField!('serviceFocusShowCooker')) return true;
      // 用户仅保留材料时，成品或空配方可能整套消失。未知槽位仍有实际可读的占位说明。
      bool hasSlots(Object? raw) => raw is! List || raw.isNotEmpty;
      return variants.any(
        (v) =>
            showField!('serviceFocusShowIngredients') &&
                hasSlots(v['baseIngredients']) ||
            showField!('serviceFocusShowExtras') &&
                hasSlots(v['extraIngredients']),
      );
    }

    final plans = _publishedPlans(item)
        .where(
          (plan) =>
              plan['foodId'] is int &&
              entityImageId(object(plan['beverage'])['id']) != null &&
              records(plan['variants']).isNotEmpty,
        )
        .take(serviceGroupLimit(model.localPreferences, 'dishLimit', scope))
        .where(visible)
        .toList(growable: false);
    final rows = <Widget>[], notes = <Widget>[];
    final stock =
        showPlans && (showField?.call('serviceFocusShowStock') ?? true)
        ? menuIngredientQuantities(model)
        : const <String, Object?>{};
    final budget = object(item['budget']), order = object(item['order']);
    final limit = budget['remainingBudget'] ?? order['fund'];
    final budgetLabel = order['isFreeOrder'] == true
        ? '免单'
        : (budget['willPayMoney'] ?? order['willPayMoney']) == false
        ? '当前不付款'
        : limit is num && budget['policy'] != 'ignore'
        ? '预算 $limit'
        : '';
    if (details && budgetLabel.isNotEmpty) {
      notes.add(Text(budgetLabel, style: StewardText.caption));
    }
    for (final (index, plan) in plans.indexed) {
      final variants = records(plan['variants']).take(variantLimit).toList();
      final beverage = object(plan['beverage']);
      final planNumber = plans.length == 1 ? null : index + 1;
      if (showPlans) {
        final source = variants.first;
        final stored = source['supplySource'] == 'stored';
        final product =
            source['productionId'] != null ||
            source['productKind'] == 'dark-cuisine';
        // 成品与制作基底使用各自的 Food.id / Recipe.id 双键。缺少真实媒体身份只影响图标。
        final cooker = stored
            ? null
            : menuRecipeCookerImage(
                model,
                menuRecipeMediaKey(model, {
                  'id': product ? source['productionId'] : plan['foodId'],
                  'recipeId': product
                      ? source['productionRecipeId']
                      : source['recipeId'],
                }),
              );
        final foodView = MenuItemView(
          kind: MenuItemKind.food,
          name: label(plan['name'], '料理未知'),
          entityId: entityImageId(plan['foodId']),
          cooker: label(source['cooker'], '厨具未知'),
          cookerId: cooker,
          preparedSupply: stored,
          productionRecipeName: !stored && source['productionName'] is String
              ? source['productionName'] as String
              : null,
          productionRecipeId: entityImageId(source['productionId']),
        );
        if (rows.isNotEmpty) rows.add(const SizedBox(height: 5));
        rows.add(
          ServicePlanBlock(
            number: planNumber,
            food: foodView,
            drink: MenuItemView(
              kind: MenuItemKind.beverage,
              name: label(beverage['name'], '酒水未知'),
              entityId: entityImageId(beverage['id']),
            ),
            estimatedPrice: plan['estimatedPrice'],
            overBudget: plan['overBudget'],
            showField: showField,
            recipes: [
              for (final v in variants)
                (
                  base: _materials(v['baseIngredients'], stock),
                  extras: _materials(v['extraIngredients'], stock),
                ),
            ],
          ),
        );
      }
      if (details) {
        final rank = switch (plan['bucket']) {
          'complete' => '完整满足',
          'tradeoff' => '权衡方案',
          'preference' => '喜好备选',
          'blocked' => '当前不可执行',
          _ => '',
        };
        // 同一套方案下相同说明只写一次，仅在部分做法有此说明时指明配方号。
        final reasons = <String, List<int>>{};
        for (final (method, variant) in variants.indexed) {
          final reason = label(variant['reason'], '').trim();
          if (reason.isNotEmpty) (reasons[reason] ??= []).add(method + 1);
        }
        if (rank.isNotEmpty || reasons.isNotEmpty)
          notes.add(
            MenuInfoGroup(planNumber == null ? '方案' : '方案$planNumber', [
              if (rank.isNotEmpty) Text(rank, style: StewardText.caption),
              for (final entry in reasons.entries)
                Text(
                  entry.value.length == variants.length
                      ? entry.key
                      : '配方${entry.value.join('、')} · ${entry.key}',
                  style: StewardText.caption,
                ),
            ]),
          );
      }
    }
    // 单栏经营详情取代了列表，默认先给新的解释，玩家可以就地展开制作内容。
    // 手动推荐的完整方案是页面主体，该入口反过来保留主体并收起解释。
    if (details &&
        showPlans &&
        scope != PlanDisplayScope.recommendation &&
        rows.isNotEmpty) {
      final production = CollapsibleSection('制作配方', List<Widget>.of(rows));
      rows
        ..clear()
        ..add(production);
    }
    if (details && (primaryDetails != null || notes.isNotEmpty)) {
      final explanations = [
        ...notes,
        if (primaryDetails != null) primaryDetails!,
      ];
      if (scope == PlanDisplayScope.recommendation) {
        rows.add(CollapsibleSection('搭配理由与预算', explanations));
      } else {
        rows.insert(0, Section('搭配理由与预算', explanations));
      }
    }
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: rows,
    );
  }

  List<MenuIngredientView>? _materials(Object? raw, DataMap stock) =>
      raw is List
      ? [
          for (final item in raw)
            MenuIngredientView(
              label(object(item)['name'], '食材未知'),
              entityId: entityImageId(object(item)['id']),
              stock: menuIngredientStock(stock, object(item)['id']),
            ),
        ]
      : null;
}
