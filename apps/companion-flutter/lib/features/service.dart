import 'dart:math' as math;

import 'package:flutter/widgets.dart';
import 'package:forui/forui.dart';

import '../app/workbench_model.dart';
import '../ui/components.dart';
import '../ui/menu_item_content.dart';
import '../ui/page_activity.dart';
import '../ui/page_toolbar.dart';
import 'automation_status_content.dart';
import 'service_focus.dart';
import 'service_order_content.dart';
import 'service_order_plan_limit.dart';
import 'service_grouped_plans.dart';
import 'service_plan_placeholder.dart';
import 'service_order_highlight.dart';
import 'service_plan_activity.dart';
import 'service_statistics.dart';
import 'rare_guest_scheduling.dart';

/// 经营工作区按 C# 给出的顺序展示搭配、执行诊断和资源占用。浏览备选仅改变本机界面。
class ServicePage extends StatefulWidget {
  const ServicePage(
    this.model, {
    this.active = true,
    this.onFocusModeChanged,
    super.key,
  });
  final WorkbenchModel model;
  final bool active;

  /// 壳层只需要知道专注视图是否在前台；订单选择及滚动仍归本页面所有。
  final ValueChanged<bool>? onFocusModeChanged;
  @override
  State<ServicePage> createState() => _ServicePageState();
}

class _ServicePageState extends State<ServicePage>
    with ActiveResourcePage<ServicePage> {
  String kind = 'rare';
  bool focusMode = false;
  bool statisticsMode = false;
  bool schedulingMode = false;
  bool diagnostics = false;
  bool _resetPending = false;
  // 搜索状态归页面控制器所有；窄宽重排、切换方案/状态时不丢选择区或输入法组合文本。
  final searchInput = TextEditingController();
  String get search => searchInput.text;
  final controlsScroll = ScrollController();
  WorkbenchModel get model => widget.model;

  @override
  bool get resourcePageActive => widget.active;
  @override
  WorkbenchModel get resourceModel => model;
  @override
  void loadActiveResource() async {
    // 经营订单由会话快照供给，只有进入专注时才订阅宿主的浮窗配置。
    if (widget.active && model.connected && focusMode) {
      await model.readResource('/ui/focus-overlay');
    }
  }

  @override
  void dispose() {
    controlsScroll.dispose();
    searchInput.dispose();
    super.dispose();
  }

  /// 专注页只改变查看方式，不覆盖原先选择的客人类型、搜索草稿或执行诊断页签。
  /// 订单与专注各保留自己的导航实例；切换统计时也保持原列表、详情与筛选状态。
  Widget _navigation() => WorkspaceTabs(
    horizontalScroll: !model.desktop,
    items: const {
      'rare': '稀客',
      'normal': '普客',
      'focus': '专注',
      'scheduling': '稀客调度',
      'statistics': '统计信息',
    },
    value: schedulingMode
        ? 'scheduling'
        : statisticsMode
        ? 'statistics'
        : focusMode
        ? 'focus'
        : kind,
    onChanged: (value) {
      final wasFocus = focusMode;
      setState(() {
        focusMode = value == 'focus';
        statisticsMode = value == 'statistics';
        schedulingMode = value == 'scheduling';
        if (!focusMode && !statisticsMode && !schedulingMode) kind = value;
      });
      if (wasFocus != focusMode && widget.active) {
        // 离开专注即撤销游戏内设置订阅，再恢复当前经营所需资源；实际
        // 游戏内显示仍由游戏电脑持有，不因客户端切换页签而被关闭。
        model.clearResourceSubscription();
        loadActiveResource();
      }
      widget.onFocusModeChanged?.call(focusMode);
    },
  );

  @override
  Widget build(BuildContext context) {
    synchronizeResourceActivation();
    final liveOrders = model.serviceOrders;
    final raw = diagnostics
        ? records(
            model.automation[kind == 'rare'
                ? 'rareDiagnostics'
                : 'normalDiagnostics'],
          )
        : records(
            liveOrders[kind == 'rare'
                ? 'recommendations'
                : 'normalOrderDetailPlans'],
          );
    // 筛选与屏幕上的桌号使用同一展示映射；不能要求玩家用原始零基编号查桌。
    // 执行诊断的 title 已由 C# 格式化，直接匹配它，避免再次加一。
    final items = raw.where((item) {
      final order = object(item['order']);
      final desk = _displayDesk(order['deskCode']);
      final text = diagnostics
          ? label(item['title'], '')
          : '${label(order['guestName'], '')} $desk 桌 桌 $desk';
      return text.contains(search.trim());
    }).toList();
    final barriers = records(model.automation['safetyBarriers']);
    final special = object(model.snapshot['specialBusiness']);
    final planActivity = servicePlanActivity(
      connected: model.connected,
      business: model.business,
      // 执行诊断行不是现场订单方案，不能让其历史任务数驱动“正在计算”动画。
      visibleOrders: diagnostics ? const <DataMap>[] : items,
    );
    final messages = <String>[
      if (!model.connected)
        '连接后查看经营订单'
      else ...[
        planActivity?.message ?? label(model.automation['message'], '等待经营状态'),
        if (special['active'] == true) label(special['displayName']),
        if (barriers.isNotEmpty) '需人工处理 ${barriers.length} 项',
      ],
    ];
    final controls = <Widget>[
      _navigation(),
      PageToolbar(
        key: const ValueKey('service-results-toolbar'),
        controller: searchInput,
        searchLabel: '筛选客人或桌号',
        searchKey: const ValueKey('service-name-filter'),
        onSearchChanged: (_) => setState(() {}),
        actions: [
          if (!diagnostics)
            ServiceOrderPlanLimitButton(
              model,
              kind == 'rare' ? PlanDisplayScope.rare : PlanDisplayScope.normal,
            ),
        ],
        navigation: WorkspaceTabs(
          horizontalScroll: true,
          inToolbar: true,
          items: const {false: '订单方案', true: '自动化状态'},
          value: diagnostics,
          onChanged: (value) => setState(() => diagnostics = value),
        ),
      ),
    ];
    final results = DenseListDetail(
      key: ValueKey('service-$kind-$diagnostics'),
      // 现场事实当次重建立即显示，方案等待只由卡片内等结构占位承担。
      items: items,
      itemTint: (item) => serviceOrderHighlight(
        model,
        rare: kind == 'rare',
        order: diagnostics
            ? object(item['colorOrderIdentity'])
            : object(item['order']),
      ),
      richSummary: !diagnostics,
      identity: (item) => diagnostics
          ? label(item['orderKey'])
          : item['presentationKey'] is String
          ? item['presentationKey'] as String
          : '${object(item['order'])['traceId']}:${object(item['order'])['deskCode']}:${object(item['order'])['orderLifecycleSequence']}',
      title: (item) => diagnostics
          ? label(item['title'])
          : '${_displayDesk(object(item['order'])['deskCode'])} 桌 · ${label(object(item['order'])['guestName'])}',
      titleContent: (item) => diagnostics
          ? AutomationOrderHeading(item)
          : ServiceOrderHeading(item, rare: kind == 'rare'),
      subtitle: (item) => diagnostics
          ? '${label(item['stepLabel'])} · ${label(item['detailMessage'], '')}'
          : kind == 'rare'
          ? '料理点单 ${label(object(item['order'])['foodTag'])} / 酒水点单 ${label(object(item['order'])['beverageTag'])}'
          : '${label(object(item['executionFood'])['name'])} / ${label(object(item['executionBeverage'])['name'])}',
      summary: diagnostics
          ? (item) => AutomationStatusContent(
              item,
              model: model,
              compact: true,
              headerInParent: true,
            )
          : (item) => ServiceOrderSummary(model, item, rare: kind == 'rare'),
      detail: diagnostics
          ? _diagnostic
          : kind == 'rare'
          ? _rare
          : _normal,
      // 单栏详情会取代列表。旧单项响应仍须显示完整的材料与酒水，否则离开列表后
      // 玩家只能看到评分说明；宽屏详情利用左侧已有主体，继续使用增量说明。
      standaloneDetail: diagnostics
          ? _diagnostic
          : kind == 'rare'
          ? (item) => _rare(item, standalone: true)
          : (item) => _normal(item, standalone: true),
      empty: model.connected
          ? !diagnostics &&
                    liveOrders[kind == 'rare'
                            ? 'rareSnapshotAvailable'
                            : 'normalSnapshotAvailable'] ==
                        false
                ? '现场订单读取尚未完成'
                : '当前没有${kind == 'rare' ? '稀客' : '普客'}${diagnostics ? '执行任务' : '订单'}'
          : '连接后查看经营订单',
    );
    return PageActivityReporter(
      activity: focusMode || statisticsMode || schedulingMode
          ? null
          : PageActivity(
              message: messages.join(' · '),
              busy: planActivity?.busy ?? false,
              error: planActivity?.error ?? false,
              details: [
                ...messages,
                if (planActivity != null &&
                    planActivity.details != null &&
                    planActivity.details != planActivity.message)
                  planActivity.details!,
                if (model.connected && special['active'] == true)
                  label(special['ruleSummary']),
                if (model.connected)
                  for (final barrier in barriers)
                    '${label(barrier['title'])} · ${label(barrier['message'])}',
              ].join('\n'),
            ),
      child: IndexedStack(
        index: schedulingMode
            ? 3
            : statisticsMode
            ? 2
            : focusMode
            ? 1
            : 0,
        children: [
          // IndexedStack 只隐藏绘制，不会停用子树的返回处理和焦点。显式跟随可见性
          // 禁用 ticker，让窄屏详情的 PopScope 放行返回；排除焦点则避免隐藏输入框
          // 继续接收键盘或手柄输入。两层包装始终存在，原列表和控制器 State 不销毁。
          TickerMode(
            enabled: !focusMode && !statisticsMode && !schedulingMode,
            child: ExcludeFocus(
              excluding: focusMode || statisticsMode || schedulingMode,
              child: LayoutBuilder(
                builder: (context, constraints) => Column(
                  crossAxisAlignment: CrossAxisAlignment.stretch,
                  children: [
                    if (model.desktop)
                      ...controls
                    else
                      // 手机旋转或键盘弹出后，只按剩余正文高度分配控制区；至少40%留给结果。
                      // 320px上限避免高屏也被长状态占满。提示、屏障及确认按钮全部保留在可滚动区，
                      // 不能通过裁去阻断提示或隐藏操作来“解决”小屏溢出。
                      ConstrainedBox(
                        constraints: BoxConstraints(
                          maxHeight: math.min(
                            320.0,
                            constraints.maxHeight * .6,
                          ),
                        ),
                        child: SingleChildScrollView(
                          key: const ValueKey('service-controls'),
                          controller: controlsScroll,
                          child: Column(
                            crossAxisAlignment: CrossAxisAlignment.stretch,
                            children: controls,
                          ),
                        ),
                      ),
                    Expanded(
                      child: diagnostics
                          ? results
                          : MenuRecipeColumns(child: results),
                    ),
                  ],
                ),
              ),
            ),
          ),
          TickerMode(
            enabled: focusMode,
            child: ExcludeFocus(
              excluding: !focusMode,
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  // 保留同一个导航子树，收起外框不会销毁专注滚动、显示偏好或订单状态。
                  // 隐藏导航不参与焦点与手柄页签登记；本机显示设置始终可访问以恢复 UI。
                  Offstage(
                    offstage: !serviceFocusShowsWindowUi(model),
                    child: TickerMode(
                      enabled: serviceFocusShowsWindowUi(model),
                      child: ExcludeFocus(
                        excluding: !serviceFocusShowsWindowUi(model),
                        child: _navigation(),
                      ),
                    ),
                  ),
                  Expanded(
                    child: MenuRecipeColumns(
                      child: ServiceFocusPage(model, active: focusMode),
                    ),
                  ),
                ],
              ),
            ),
          ),
          // 统计页也保留独立滚动节点；隐藏的订单页不能继续接收返回、手柄或输入。
          TickerMode(
            enabled: statisticsMode,
            child: ExcludeFocus(
              excluding: !statisticsMode,
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  _navigation(),
                  Expanded(
                    child: ServiceStatisticsPage(
                      model,
                      // 统计中的入口复用现有弹窗和会话/代次检查，不另建确认写入通道。
                      onReviewBarriers: () =>
                          showServiceBarriers(context, model),
                    ),
                  ),
                ],
              ),
            ),
          ),
          TickerMode(
            enabled: schedulingMode,
            child: ExcludeFocus(
              excluding: !schedulingMode,
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  _navigation(),
                  Expanded(child: RareGuestSchedulingPage(model)),
                ],
              ),
            ),
          ),
        ],
      ),
    );
  }

  /// 游戏与 API 的 deskCode 从0开始；沿用 C# DisplayDesk 与原客户端 formatDesk 的
  /// 非负编号加一规则。这里只生成文字，列表 identity、重试键和 dismiss payload 保留原码。
  String _displayDesk(Object? value) =>
      value is int && value >= 0 ? '${value + 1}' : label(value);

  /// 详情中的理由展开状态只属于当前连接与当前那一单；同桌换客时重置。
  /// 展示状态与自动化许可相互独立；旧版测试数据也可按同一组订单标识换代。
  Key _groupKey(DataMap item) {
    final order = object(item['order']);
    return ValueKey((
      model.connectionVersion,
      model.snapshot['automationSessionId'],
      model.snapshot['nightBusinessGeneration'],
      kind,
      item['presentationKey'],
      order['traceId'],
      order['orderLifecycleSequence'],
      order['deskCode'],
    ));
  }

  Widget _rare(DataMap item, {bool standalone = false}) {
    // 确认弹窗期间模型可能轮询更新；复制本次渲染的标量身份，避免复用可变 Map 时
    // 把新订单的原始编号带入旧确认。服务端仍须核对这些原始 ID，不发送显示桌号。
    final order = Map<String, Object?>.of(object(item['order']));
    final plans = values(item['executionPlans']);
    final primary = object(plans.firstOrNull);
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        ServiceOrderHeading(
          item,
          rare: true,
          title:
              '${label(order['guestName'])} · ${_displayDesk(order['deskCode'])} 桌',
        ),
        const SizedBox(height: 10),
        ServiceOrderStatus(
          item,
          rare: true,
          details: true,
          includeOrderFacts: standalone,
          leading: [
            if (standalone) ...[
              OrderTag(
                '料理：${label(order['foodTag'])}',
                kind: OrderTagKind.request,
              ),
              OrderTag(
                '酒水：${label(order['beverageTag'])}',
                kind: OrderTagKind.request,
              ),
            ],
            if (order['remainingOrderCount'] != null)
              OrderTag(
                '剩余 ${label(order['remainingOrderCount'])} 单',
                kind: OrderTagKind.request,
              ),
          ],
        ),
        if (item['presentationIssue'] is String)
          Text(label(item['presentationIssue'])),
        const SizedBox(height: 18),
        ServicePlanRegion(
          key: ValueKey('rare-detail-plan-${item['presentationKey']}'),
          pending: item['presentationPending'] == true,
          placeholder: const ServicePlanPlaceholder(
            details: true,
            budget: true,
          ),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              if (hasServiceGroups(item) && item['presentationIssue'] == null)
                ServiceGroupedPlans(
                  model,
                  item,
                  key: _groupKey(item),
                  scope: PlanDisplayScope.rare,
                  details: true,
                  showPlans: standalone,
                  primaryDetails: primary.isEmpty
                      ? null
                      : _plan(primary, grouped: true),
                )
              else ...[
                if (primary.isEmpty || primary['budget'] == null)
                  ServiceBudget(item['budget']),
                if (primary.isNotEmpty && item['presentationIssue'] == null)
                  _plan(primary, showBasics: standalone),
              ],
            ],
          ),
        ),
        if (values(item['blockedMessages']).isNotEmpty)
          Section('阻断原因', [
            Text(words(item['blockedMessages'])),
            MenuTagGroup(
              '缺料',
              values(
                object(item['blockedDiagnostic'])['missingIngredientNames'],
              ).map((value) => label(value)).toList(growable: false),
              kind: OrderTagKind.warning,
            ),
            MenuTagGroup(
              '厨具',
              values(object(item['blockedDiagnostic'])['requiredCookerNames'])
                  .map((value) => label(value))
                  .toList(growable: false),
              kind: OrderTagKind.cooker,
            ),
          ]),
      ],
    );
  }

  /// 详情沿用同一个服务端方案对象，备选仅供查看，不改变实际执行选择。
  Widget _plan(DataMap plan, {bool showBasics = false, bool grouped = false}) {
    final bucket =
        const {
          'complete': '完整满足',
          'tradeoff': '权衡方案',
          'preference': '喜好备选',
          'blocked': '不可执行',
        }[plan['bucket']] ??
        '待确认';
    final content = ServicePlanContent(
      model,
      plan,
      details: true,
      showBasics: false,
      showBudget: !grouped,
    );
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        const MenuItemDivider(),
        if (!grouped)
          Align(alignment: Alignment.centerLeft, child: StatusBadge(bucket)),
        const SizedBox(height: 8),
        content,
        if (showBasics)
          CollapsibleSection('制作配方', [ServicePlanContent(model, plan)]),
      ],
    );
  }

  Widget _normal(DataMap item, {bool standalone = false}) => Column(
    crossAxisAlignment: CrossAxisAlignment.stretch,
    children: [
      ServiceOrderHeading(
        item,
        rare: false,
        title:
            '${label(object(item['order'])['guestName'])} · ${_displayDesk(object(item['order'])['deskCode'])} 桌',
      ),
      const SizedBox(height: 10),
      ServiceOrderStatus(
        item,
        rare: false,
        details: true,
        includeOrderFacts: standalone,
        leading: [
          if (standalone) ...[
            ServiceOriginalOrderTag(object(item['originalFood']), food: true),
            ServiceOriginalOrderTag(
              object(item['originalBeverage']),
              food: false,
            ),
          ],
        ],
      ),
      ServicePlanRegion(
        key: ValueKey('normal-detail-plan-${item['presentationKey']}'),
        pending: item['presentationPending'] == true,
        placeholder: const ServicePlanPlaceholder(details: true),
        child: item['presentationIssue'] is String
            ? Text(label(item['presentationIssue']))
            : hasServiceGroups(item)
            ? ServiceGroupedPlans(
                model,
                item,
                key: _groupKey(item),
                scope: PlanDisplayScope.normal,
                details: true,
                showPlans: standalone,
                primaryDetails: ServiceNormalPlanContent(
                  model,
                  item,
                  details: true,
                  showBasics: false,
                ),
              )
            : Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  ServiceNormalPlanContent(
                    model,
                    item,
                    details: true,
                    showBasics: false,
                  ),
                  if (standalone)
                    CollapsibleSection('制作配方', [
                      ServiceNormalPlanContent(model, item),
                    ]),
                ],
              ),
      ),
    ],
  );
  Widget _diagnostic(DataMap item) => AutomationStatusContent(
    item,
    model: model,
    // 保留原有执行权限、暂停及人工处理门禁；纯展示组件不会放宽操作范围。
    onRetry:
        model.canExecute &&
            item['paused'] == true &&
            item['manualResolutionRequired'] != true
        ? () => model.retryOrder(kind, label(item['orderKey'], ''))
        : null,
    onReset: !_resetPending && model.canExecute && item['canReset'] == true
        ? () => _resetOrder(item)
        : null,
  );

  /// 重置确认绑定打开时的会话、经营代次和订单键。页面刷新不借旧弹窗修改新订单；
  /// 真正的锅次、回执、人工屏障与在途操作限制由服务端在提交瞬间再次检查。
  Future<void> _resetOrder(DataMap item) async {
    final expectedModel = model;
    final selectedKind = label(item['kind'], kind);
    final key = label(item['orderKey'], '');
    final connection = model.connectionVersion;
    final session = label(model.snapshot['automationSessionId'], '');
    final generation = model.snapshot['nightBusinessGeneration'];
    if (_resetPending ||
        !TickerMode.valuesOf(context).enabled ||
        !diagnostics ||
        focusMode ||
        statisticsMode ||
        kind != selectedKind ||
        !model.canExecute ||
        item['canReset'] != true ||
        key.isEmpty ||
        session.isEmpty ||
        generation is! int)
      return;
    setState(() => _resetPending = true);
    try {
      if (!await confirmCurrentAction(
        context,
        model,
        '重置此订单的规划状态',
        '${label(item['title'])}。下轮按当前现场重新选择方案；不会取消正在制作的料理或清除人工确认事项。',
      ))
        return;
      if (!mounted ||
          !identical(model, expectedModel) ||
          !TickerMode.valuesOf(context).enabled ||
          !diagnostics ||
          focusMode ||
          statisticsMode ||
          kind != selectedKind ||
          model.connectionVersion != connection ||
          label(model.snapshot['automationSessionId'], '') != session ||
          model.snapshot['nightBusinessGeneration'] != generation ||
          !model.canExecute)
        return;
      await model.resetOrder(
        selectedKind,
        key,
        expectedSessionId: session,
        expectedGeneration: generation,
      );
    } finally {
      if (mounted) setState(() => _resetPending = false);
    }
  }
}

/// 人工屏障移到标题旁的明确入口，完整说明与原确认动作仍可滚动访问。
/// 弹窗固定游戏会话和经营代次；重连或换局后只允许关闭重开，不能确认新一局的同序号。
Future<void> showServiceBarriers(
  BuildContext context,
  WorkbenchModel model,
) async {
  final expectedConnection = model.connectionVersion;
  final expectedSessionId = label(model.snapshot['automationSessionId'], '');
  final expectedGeneration = model.snapshot['nightBusinessGeneration'];
  bool sameScope() =>
      model.connected &&
      model.connectionVersion == expectedConnection &&
      label(model.snapshot['automationSessionId'], '') == expectedSessionId &&
      model.snapshot['nightBusinessGeneration'] == expectedGeneration;
  await showFDialog<void>(
    context: context,
    builder: (context, style, animation) => FDialog(
      animation: MediaQuery.disableAnimationsOf(context) ? null : animation,
      builder: (context, _) => ListenableBuilder(
        listenable: model,
        builder: (context, _) {
          final current = sameScope();
          final entries = current
              ? records(model.automation['safetyBarriers'])
              : const <DataMap>[];
          final media = MediaQuery.of(context);
          return SizedBox(
            width: 560,
            height: math.min(
              520.0,
              math.max(
                0.0,
                (media.size.height -
                        media.viewInsets.bottom -
                        media.padding.vertical) *
                    .75,
              ),
            ),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                const Text('人工确认事项'),
                const SizedBox(height: 8),
                Expanded(
                  child: ListView(
                    children: [
                      if (!current)
                        const Text('连接或经营场次已变化，请关闭后重新打开。')
                      else if (entries.isEmpty)
                        const Text('当前没有待确认事项。'),
                      for (final barrier in entries)
                        Section(label(barrier['title']), [
                          Text(label(barrier['message'])),
                          ToolRow([
                            StewardButton(
                              '已人工处理',
                              onPressed:
                                  !model.canExecute ||
                                      barrier['sequence'] is! int ||
                                      expectedGeneration is! int ||
                                      expectedSessionId.isEmpty
                                  ? null
                                  : () async {
                                      if (!sameScope() || !model.canExecute)
                                        return;
                                      if (await confirmCurrentAction(
                                        context,
                                        model,
                                        '确认已人工处理',
                                        label(barrier['message']),
                                      )) {
                                        if (!sameScope() || !model.canExecute)
                                          return;
                                        await model.acknowledgeBarrier(
                                          barrier['sequence'] as int,
                                          expectedSessionId: expectedSessionId,
                                          expectedGeneration:
                                              expectedGeneration,
                                        );
                                      }
                                    },
                            ),
                          ]),
                        ]),
                    ],
                  ),
                ),
                ToolRow([
                  StewardButton('关闭', onPressed: () => Navigator.pop(context)),
                ]),
              ],
            ),
          );
        },
      ),
    ),
  );
}

/// 自动化配置与人工确认属于页头信息。这里不占用横向 Tab 的可用宽度，
/// 点击确认入口仍使用同一个现场弹窗，不把业务动作塞入通用只读提示通道。
class ServiceAutomationHeader extends StatelessWidget {
  const ServiceAutomationHeader(this.model, {super.key});
  final WorkbenchModel model;

  @override
  Widget build(BuildContext context) {
    final count = records(model.automation['safetyBarriers']).length;
    return Wrap(
      spacing: 4,
      runSpacing: 2,
      crossAxisAlignment: WrapCrossAlignment.center,
      children: [
        StatusBadge(
          model.profile['automationEnabled'] == true ? '自动化已开启' : '自动化已关闭',
        ),
        if (count > 0)
          StewardButton(
            '待确认 $count',
            onPressed: () => showServiceBarriers(context, model),
          ),
      ],
    );
  }
}
