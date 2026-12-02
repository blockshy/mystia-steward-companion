import 'package:flutter/widgets.dart';
import 'package:forui/forui.dart';

import '../app/workbench_model.dart';
import '../ui/components.dart';
import '../ui/entity_image.dart';
import '../ui/menu_item_content.dart';
import '../ui/semantic_tag.dart';
import '../ui/steward_opacity.dart';
import '../ui/steward_style.dart';
import 'service_menu_adapter.dart';
import 'service_grouped_plans.dart';
import 'service_plan_placeholder.dart';

/// 订单标题与短进度共用一行。长名称和受限说明保留完整提示与语义，视觉上省略，
/// 不因新增“待评价”等状态使右列换行，从而推动下方整份料理配方。
class OrderHeading extends StatelessWidget {
  const OrderHeading(
    this.title, {
    this.statuses = const [],
    this.statusDescription = '',
    this.leading,
    this.budget,
    super.key,
  });
  final String title;
  final List<Widget> statuses;
  final String statusDescription;
  final Widget? leading;

  /// 当前客组的实读余额，与标题共用一行并为长名称和金额分别保留宽度。
  final String? budget;

  @override
  Widget build(BuildContext context) => StewardBaselineRow(
    children: [
      if (leading != null) ...[
        StewardFirstLineCenter(
          textStyle: StewardText.value,
          referenceText: title,
          child: leading!,
        ),
        const SizedBox(width: 6),
      ],
      Expanded(
        child: LayoutBuilder(
          builder: (context, space) {
            // 先给桌号和省略号留出宽度，余下空间足够时显示完整金额；大字号窄窗仍可查看整行提示。
            final gap = space.maxWidth.clamp(0.0, 4.0).toDouble();
            final budgetWidth =
                (space.maxWidth -
                        gap -
                        MediaQuery.textScalerOf(context)
                            .scale(54)
                            .clamp(0.0, space.maxWidth * .5))
                    .clamp(0.0, space.maxWidth);
            return FTooltip(
              tipBuilder: (_, _) => Text([title, ?budget].join(' · ')),
              child: Row(
                children: [
                  Flexible(
                    child: Text(
                      title,
                      style: StewardText.value,
                      maxLines: 1,
                      overflow: TextOverflow.ellipsis,
                    ),
                  ),
                  if (budget != null) ...[
                    SizedBox(width: gap),
                    ConstrainedBox(
                      constraints: BoxConstraints(
                        maxWidth: budgetWidth.toDouble(),
                      ),
                      child: Text(
                        budget!,
                        maxLines: 1,
                        overflow: TextOverflow.ellipsis,
                        style: StewardText.caption,
                      ),
                    ),
                  ],
                ],
              ),
            );
          },
        ),
      ),
      if (statuses.isNotEmpty) ...[
        const SizedBox(width: 8),
        FTooltip(
          tipBuilder: (_, _) => Text(statusDescription),
          child: Semantics(
            label: statusDescription,
            excludeSemantics: true,
            // 阶段拥有实际所需宽度，不与客人类型、警告等分剩余空间。
            // 这些短内容全部有界；只有左侧长名称可以省略，关键阶段不能消失。
            child: Row(
              mainAxisSize: MainAxisSize.min,
              children: [
                for (var index = 0; index < statuses.length; index++) ...[
                  if (index > 0) const SizedBox(width: 5),
                  statuses[index],
                ],
              ],
            ),
          ),
        ),
      ],
    ],
  );
}

/// 送达只能依据现场布尔事实。请求标志不参与推导；缺失字段不能解释为“待送”。
/// 诊断显式展示未知，普通订单只呈现已知事实，均不会凭标签赋予执行权限。
List<Widget> orderProgressTags(DataMap order, {bool includeUnknown = false}) =>
    [
      for (final (field, name) in [
        ('hasServedFood', '料理'),
        ('hasServedBeverage', '酒水'),
      ])
        if (order[field] is bool || includeUnknown)
          OrderTag(
            order[field] == true
                ? '已有$name'
                : order[field] == false
                ? '待送$name'
                : '$name送达待确认',
            kind: order[field] == true
                ? OrderTagKind.success
                : OrderTagKind.request,
          ),
      if (order['hasEvaluated'] == true)
        const OrderTag('已评价', kind: OrderTagKind.success)
      else if (order['readyToEvaluate'] == true)
        const OrderTag('待评价', kind: OrderTagKind.request)
      else if (includeUnknown && order['hasEvaluated'] == false)
        const OrderTag('未评价', kind: OrderTagKind.request),
    ];

/// 普客、稀客以及专注复用相同订单标题与进度映射；桌号只在展示时由零基转一基。
class ServiceOrderHeading extends StatelessWidget {
  const ServiceOrderHeading(
    this.item, {
    required this.rare,
    this.showKind = false,
    this.title,
    super.key,
  });
  final DataMap item;
  final bool rare, showKind;
  final String? title;

  @override
  Widget build(BuildContext context) {
    final order = object(item['order']);
    final desk = order['deskCode'];
    final fund = order['fund'];
    final deskText = desk is int && desk >= 0 ? '${desk + 1}' : label(desk);
    final guestImage = serviceGuestImage(order, rare: rare);
    final progress = orderProgressTags(order).cast<OrderTag>();
    final blocked = order[rare ? 'automationAllowed' : 'canAutomate'] == false;
    final summary = _orderHeadingProgress(order);
    final schedulingPaused =
        rare && item['presentationSchedulingPaused'] == true;
    return LayoutBuilder(
      builder: (context, constraints) {
        // 窄屏保留客人名与现有送达阶段，调度暂停使用独立图标和完整提示。
        // 不增加正文行，也不把暂停解释为订单失效或自动化恢复授权。
        final compactPause =
            constraints.maxWidth < MediaQuery.textScalerOf(context).scale(420);
        return OrderHeading(
          title ?? '$deskText 桌 · ${label(order['guestName'])}',
          // GetFund 是本桌此刻的余额，免费单也能有余额；不从原始携带额或菜酒合价反推。
          budget: fund is int && fund >= 0 ? '预算 $fund' : '预算未知',
          // 头像身份与订单通道独立：复制稀客也可能提交普通订单。
          // 精确类型或目录身份缺失时保留通用图标，不按订单类型猜测客群图片。
          leading: EntityImage(
            kind: guestImage.kind,
            id: guestImage.id,
            fallback: FLucideIcons.userRound,
            size: StewardImageSize.name,
          ),
          statusDescription: [
            if (showKind) rare ? '稀客' : '普客',
            if (schedulingPaused) '调度暂停，可在稀客调度中启用',
            ...progress.map((tag) => tag.text),
            if (blocked) '暂不可自动处理',
          ].join(' · '),
          statuses: [
            if (schedulingPaused)
              FTooltip(
                tipBuilder: (_, _) => const Text('调度暂停，可在稀客调度中启用'),
                child: compactPause
                    ? Icon(
                        FLucideIcons.circlePause,
                        semanticLabel: '调度暂停，可在稀客调度中启用',
                        size: MediaQuery.textScalerOf(context).scale(14),
                        color: context.theme.colors.mutedForeground,
                      )
                    : const _OrderHeadingStage('调度暂停', success: false),
              ),
            // 专注混合列表保留完整类型文字，但省去第二个标签外壳，
            // 让窄屏优先完整显示当前阶段和尽可能多的客人名称。
            if (showKind)
              Text(
                rare ? '稀客' : '普客',
                style: StewardText.caption.copyWith(
                  color: context.theme.colors.mutedForeground,
                ),
              ),
            // 进度只显示当前最值得关注的阶段。完整送达事实仍留在提示与读屏中，
            // 自动化诊断继续使用原始多标签，不丢失矛盾或未知的服务端事实。
            // 尚未读到状态时只保留同高空槽，首次送达也不会改变正文起点。
            Visibility(
              visible: summary != null,
              maintainSize: true,
              maintainState: true,
              maintainAnimation: true,
              child: _OrderHeadingStage(
                summary?.text ?? '状态',
                success: summary?.kind == OrderTagKind.success,
              ),
            ),
            if (blocked)
              FTooltip(
                tipBuilder: (_, _) => const Text('暂不可自动处理'),
                child: Icon(
                  FLucideIcons.triangleAlert,
                  size: MediaQuery.textScalerOf(context).scale(16),
                  color: context.stewardPaint.foreground(
                    context.theme.colors.background.computeLuminance() < .3
                        ? const Color(0xffffc195)
                        : const Color(0xff965230),
                  ),
                ),
              ),
          ],
        );
      },
    );
  }
}

/// 标题阶段沿用项目语义标签的真实字体、行高、表面透明度及请求/成功色调，
/// 仅省去装饰图标。短状态完整可见，比等分压缩后的图标或省略号更容易辨认。
class _OrderHeadingStage extends StatelessWidget {
  const _OrderHeadingStage(this.text, {required this.success});
  final String text;
  final bool success;

  @override
  Widget build(BuildContext context) {
    final dark = context.theme.colors.background.computeLuminance() < .3;
    return SemanticTag(
      text: text,
      semanticLabel: '订单状态：$text',
      tone: success
          ? Color(dark ? 0xff9fddbb : 0xff30694e)
          : Color(dark ? 0xffe5cb91 : 0xff805d25),
    );
  }
}

/// 标题阶段优先级为已评价、待评价、已知送达事实。只消费现有布尔事实，
/// 不由“两项已送达”推断 readyToEvaluate，也不把未知当成尚未送达。
OrderTag? _orderHeadingProgress(DataMap order) {
  if (order['hasEvaluated'] == true) {
    return const OrderTag('已评价', kind: OrderTagKind.success);
  }
  if (order['readyToEvaluate'] == true) {
    return const OrderTag('待评价', kind: OrderTagKind.request);
  }
  if (order['hasServedFood'] == true && order['hasServedBeverage'] == true) {
    return const OrderTag('已送齐', kind: OrderTagKind.success);
  }
  if (order['hasServedFood'] == true) {
    return const OrderTag('已有料理', kind: OrderTagKind.success);
  }
  if (order['hasServedBeverage'] == true) {
    return const OrderTag('已有酒水', kind: OrderTagKind.success);
  }
  if (order['hasServedFood'] == false && order['hasServedBeverage'] == false) {
    return const OrderTag('待送达', kind: OrderTagKind.request);
  }
  if (order['hasServedFood'] == false) {
    return const OrderTag('待送料理', kind: OrderTagKind.request);
  }
  if (order['hasServedBeverage'] == false) {
    return const OrderTag('待送酒水', kind: OrderTagKind.request);
  }
  return null;
}

/// 明确的空方案和阻断事实共同确认不可开锅。旧协议没有这些字段，继续走旧版单项显示。
bool serviceNormalBlocked(DataMap item) =>
    item['displayPlans'] is List &&
    (item['displayPlans'] as List).isEmpty &&
    (values(item['blockedMessages']).isNotEmpty ||
        label(item['selectionMessage'], '').trim().isNotEmpty);

/// 原点单保留在卡头，正文只显示宿主给出的具体阻断事实，不将原菜酒包装成执行目标。
class ServiceBlockedOrder extends StatelessWidget {
  const ServiceBlockedOrder(this.item, {super.key});
  final DataMap item;

  @override
  Widget build(BuildContext context) {
    final reasons = values(item['blockedMessages']);
    return MenuInfoGroup('暂不可制作', [
      Text(reasons.isEmpty ? label(item['selectionMessage']) : words(reasons)),
    ]);
  }
}

/// 订单卡片只格式化服务端已选定的结果。这里的库存查找仅补充展示数量，
/// 不重新选料理、不拼接酒水候选，也不计算满足点单、预算或特殊经营规则。
class ServiceOrderSummary extends StatelessWidget {
  const ServiceOrderSummary(
    this.model,
    this.item, {
    required this.rare,
    super.key,
  });
  final WorkbenchModel model;
  final DataMap item;
  final bool rare;

  @override
  Widget build(BuildContext context) {
    final order = object(item['order']);
    final primary = object(values(item['executionPlans']).firstOrNull);
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        ServiceOrderStatus(
          item,
          rare: rare,
          leading: [
            if (rare) ...[
              OrderTag(
                '料理：${label(order['foodTag'])}',
                kind: OrderTagKind.request,
              ),
              OrderTag(
                '酒水：${label(order['beverageTag'])}',
                kind: OrderTagKind.request,
              ),
            ] else ...[
              ServiceOriginalOrderTag(
                object(item['originalFood']),
                food: true,
                labelRole: true,
              ),
              ServiceOriginalOrderTag(
                object(item['originalBeverage']),
                food: false,
                labelRole: true,
              ),
            ],
          ],
        ),
        const MenuItemDivider(),
        // 订单事实即时显示；尚未返回的推荐使用同结构占位，不把原点料理冒充执行结果。
        // 常态 current/pending 信封变化仍只更新页头；这里仅依据逐单精确联结的待加载状态。
        ServicePlanRegion(
          key: ValueKey('summary-plan-${item['presentationKey']}'),
          item: item,
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              if (item['usesSpecialExecution'] == true)
                const Text('执行方案', style: StewardText.caption),
              if (item['presentationIssue'] is String)
                Text(label(item['presentationIssue']))
              else if (!rare && serviceNormalBlocked(item))
                ServiceBlockedOrder(item)
              else if (hasServiceGroups(item))
                ServiceGroupedPlans(
                  model,
                  item,
                  scope: rare ? PlanDisplayScope.rare : PlanDisplayScope.normal,
                )
              else if (rare && primary.isNotEmpty)
                ServicePlanContent(model, primary)
              else if (rare)
                const _Tags([OrderTag('暂无可执行主方案', kind: OrderTagKind.warning)])
              else
                ServiceNormalPlanContent(model, item),
              if (rare && !hasServiceGroups(item))
                ServiceBudget(item['budget']),
            ],
          ),
        ),
        if (rare && values(item['blockedMessages']).isNotEmpty)
          Padding(
            padding: const EdgeInsets.only(top: 5),
            child: Text(
              '阻断 · ${words(item['blockedMessages'])}',
              maxLines: 2,
              overflow: TextOverflow.ellipsis,
            ),
          ),
      ],
    );
  }
}

/// 原订单的料理/酒水身份来自NormalDetail的显式foodId/beverageId，与执行方案独立。
/// 经营外层、详情及专注共用本组件，防止某一视图只保留名称后漏图或误用替换方案ID。
class ServiceOriginalOrderTag extends StatelessWidget {
  const ServiceOriginalOrderTag(
    this.item, {
    required this.food,
    this.labelRole = false,
    super.key,
  });
  final DataMap item;
  final bool food, labelRole;

  @override
  Widget build(BuildContext context) => OrderTag(
    '${labelRole ? (food ? '原料理：' : '原酒水：') : ''}${label(item['name'])}',
    kind: labelRole
        ? OrderTagKind.request
        : food
        ? OrderTagKind.recipe
        : OrderTagKind.beverage,
    leading: EntityImage(
      kind: food ? EntityImageKind.food : EntityImageKind.beverage,
      id: entityImageId(item[food ? 'foodId' : 'beverageId']),
      fallback: food ? FLucideIcons.utensils : FLucideIcons.glassWater,
    ),
  );
}

/// 点单、剩余单数与短业务附注共享一条流式标签带，按实际宽度整体换行。
/// 不为“免费订单”等少量附注强制占用单独一行；完整阻断原因则作为说明段落保留，
/// 避免将长句塞进短标签，或把送达／评价进度从标题右侧重复到正文。
class ServiceOrderStatus extends StatelessWidget {
  const ServiceOrderStatus(
    this.item, {
    required this.rare,
    this.details = false,
    this.leading = const [],
    this.includeOrderFacts = true,
    super.key,
  });
  final DataMap item;
  final bool rare;
  final bool details;
  final List<Widget> leading;

  /// 双栏右侧保留阻断或剩余单数，已在左侧显示的点单与短状态不再复述。
  final bool includeOrderFacts;
  @override
  Widget build(BuildContext context) {
    final order = object(item['order']);
    final block = order[rare ? 'automationBlockReason' : 'actionBlockReason'];
    final tags = <Widget>[
      ...leading,
      if (includeOrderFacts) ...[
        if (label(order['specialBusinessRoleLabel'], '').isNotEmpty)
          OrderTag(
            label(order['specialBusinessRoleLabel']),
            kind: OrderTagKind.request,
          ),
        if (order['isFreeOrder'] == true)
          const OrderTag('免费订单', kind: OrderTagKind.success),
        if (item['hasExecutionOverride'] == true)
          const OrderTag('含替换或加料方案', kind: OrderTagKind.request),
      ],
    ];
    final showBlock =
        details &&
        order[rare ? 'automationAllowed' : 'canAutomate'] == false &&
        label(block, '').isNotEmpty &&
        block != '暂不可自动处理';
    if (tags.isEmpty && !showBlock) return const SizedBox.shrink();
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        if (tags.isNotEmpty) MenuInfoGroup('点单', tags),
        if (showBlock)
          Padding(
            padding: const EdgeInsets.only(top: 5),
            child: Text(label(block), style: StewardText.caption),
          ),
      ],
    );
  }
}

/// 单个主方案或备选必须作为同一个 C# 结果展示；料理与酒水不能分别取独立候选首项。
class ServicePlanContent extends StatelessWidget {
  const ServicePlanContent(
    this.model,
    this.plan, {
    this.details = false,
    this.showBasics = true,
    this.showBudget = true,
    super.key,
  });
  final WorkbenchModel model;
  final DataMap plan;
  final bool details;
  final bool showBasics;
  final bool showBudget;

  @override
  Widget build(BuildContext context) {
    final food = object(plan['food']);
    final beverage = object(plan['beverage']);
    final foodView = serviceFoodView(model, food, plan: plan);
    final beverageView = serviceBeverageView(model, beverage);
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        // 首行绑定这一份执行方案的菜、厨具与酒，材料只列一次；库存和标签另保留原实体归属。
        if (showBasics) ...[
          ServicePlanBlock(
            food: foodView,
            drink: beverageView,
            estimatedPrice: plan['estimatedPrice'],
            recipes: [(base: foodView.ingredients, extras: foodView.extras)],
          ),
          MenuItemContent(foodView, showName: false, showRecipe: false),
        ],
        if (details) MenuItemDetails(foodView, showName: !showBasics),
        const MenuItemDivider(),
        if (showBasics)
          MenuItemContent(beverageView, showName: false, showRecipe: false),
        if (details) MenuItemDetails(beverageView, showName: !showBasics),
        if (details) ...[
          _Tags([
            if (food['customRecipe'] == true)
              OrderTag(
                food['customRecipePinned'] == true ? '自定义置顶' : '自定义',
                kind: OrderTagKind.success,
              ),
            if (food['customRecipeScope'] == 'all')
              const OrderTag('全部点单', kind: OrderTagKind.request),
            if (food['meetsRequiredFood'] is bool)
              OrderTag(
                food['meetsRequiredFood'] == true ? '料理满足点单' : '料理偏好备选',
                kind: food['meetsRequiredFood'] == true
                    ? OrderTagKind.success
                    : OrderTagKind.warning,
              ),
            if (beverage['meetsRequiredBeverage'] is bool)
              OrderTag(
                beverage['meetsRequiredBeverage'] == true ? '酒水满足点单' : '酒水偏好备选',
                kind: beverage['meetsRequiredBeverage'] == true
                    ? OrderTagKind.success
                    : OrderTagKind.warning,
              ),
          ]),
          if (showBudget) ServiceBudget(plan['budget']),
          if (values(plan['reasons']).isNotEmpty)
            // reasons 是方案解释，不是菜品标签；保留原句与顺序，以说明段落展示。
            MenuInfoGroup('理由', [
              for (final reason in values(plan['reasons'])) Text(label(reason)),
            ]),
          for (final warning in values(plan['warnings']))
            _Tags([OrderTag(label(warning), kind: OrderTagKind.warning)]),
        ],
      ],
    );
  }
}

/// 普客执行详情与原订单分别展示；执行原因和选择消息是两个不同的服务端字段，不能互相覆盖。
class ServiceNormalPlanContent extends StatelessWidget {
  const ServiceNormalPlanContent(
    this.model,
    this.item, {
    this.details = false,
    this.showBasics = true,
    super.key,
  });
  final WorkbenchModel model;
  final DataMap item;
  final bool details;
  final bool showBasics;
  @override
  Widget build(BuildContext context) {
    final food = object(item['executionFood']);
    final drink = object(item['executionBeverage']);
    final foodView = serviceFoodView(model, food, normal: true);
    final beverageView = serviceBeverageView(model, drink, normal: true);
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        // 首行绑定这一份执行方案的菜、厨具与酒，材料只列一次；库存和标签另保留原实体归属。
        if (showBasics) ...[
          ServicePlanBlock(
            food: foodView,
            drink: beverageView,
            estimatedPrice: serviceNormalPairPrice(item, model),
            overBudget: item['overBudget'],
            recipes: [(base: foodView.ingredients, extras: foodView.extras)],
          ),
          MenuItemContent(foodView, showName: false, showRecipe: false),
        ],
        if (details) MenuItemDetails(foodView, showName: !showBasics),
        const MenuItemDivider(),
        if (showBasics)
          MenuItemContent(beverageView, showName: false, showRecipe: false),
        if (details) MenuItemDetails(beverageView, showName: !showBasics),
        if (details) ...[
          if (label(item['executionReason'], '').isNotEmpty)
            MenuInfoGroup('规则', [Text(label(item['executionReason']))]),
          if (label(item['selectionMessage'], '').isNotEmpty)
            MenuInfoGroup('说明', [Text(label(item['selectionMessage']))]),
        ],
      ],
    );
  }
}

/// 预算数值与超支结果均取自 C#；忽略预算策略只显示预估，不把未知预算显示成零。
class ServiceBudget extends StatelessWidget {
  const ServiceBudget(this.value, {super.key});
  final Object? value;
  @override
  Widget build(BuildContext context) {
    final budget = object(value);
    if (budget.isEmpty) return const SizedBox.shrink();
    final over = budget['overBudget'];
    final text = budget['policy'] == 'ignore'
        ? '预估 ${label(budget['estimatedPrice'])}'
        : budget['willPayMoney'] == false
        ? '预估 ${label(budget['estimatedPrice'])} · 当前不会付款'
        : budget['remainingBudget'] == null
        ? '预估 ${label(budget['estimatedPrice'])} · 预算未知'
        : over is num && over > 0
        ? '预估 ${label(budget['estimatedPrice'])} · 超预算 ${label(over)}'
        : '预估 ${label(budget['estimatedPrice'])} / 预算 ${label(budget['remainingBudget'])}';
    return _Tags([
      OrderTag(
        text,
        kind:
            budget['policy'] != 'ignore' &&
                (budget['willPayMoney'] == false || over is num && over > 0)
            ? OrderTagKind.warning
            : OrderTagKind.request,
      ),
    ]);
  }
}

class _Tags extends StatelessWidget {
  const _Tags(this.children);
  final List<Widget> children;
  @override
  Widget build(BuildContext context) => children.isEmpty
      ? const SizedBox.shrink()
      : Padding(
          padding: const EdgeInsets.only(top: 5),
          child: Wrap(
            spacing: 5,
            runSpacing: 5,
            // 标签长度不同而换行时，同行短标签仍与长标签的首行对齐。
            crossAxisAlignment: WrapCrossAlignment.start,
            children: children,
          ),
        );
}
