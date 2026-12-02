import 'dart:math' as math;

import 'package:companion_protocol/companion_protocol.dart'
    show CompanionProfile;
import 'package:flutter/widgets.dart';
import 'package:forui/forui.dart';

import '../app/workbench_model.dart';
import '../ui/components.dart';
import '../ui/entity_image.dart';
import '../ui/page_activity.dart';
import '../ui/setting_control_row.dart';
import '../ui/steward_select.dart';
import '../ui/steward_dynamic_tags.dart';
import '../ui/steward_style.dart';
import 'profile_controls.dart';
import 'extension_modules.dart';

/// 推荐偏好属于共享业务配置，独立放在推荐工作区。模式由服务端 profile 持久保存，
/// 不用本地临时选中态，也不在运行中根据权重反向猜预设；权限与确认仍由模型执行。
class RecommendationPreferencesPanel extends StatefulWidget {
  const RecommendationPreferencesPanel(
    this.model, {
    this.active = true,
    super.key,
  }) : nightEffects = false;

  /// 两类原生效果共同影响经营排序，在单独入口中控制来源并调整这两项权重。
  const RecommendationPreferencesPanel.nightEffects(
    this.model, {
    this.active = true,
    super.key,
  }) : nightEffects = true;

  final WorkbenchModel model;
  final bool active, nightEffects;
  @override
  State<RecommendationPreferencesPanel> createState() =>
      _RecommendationPreferencesPanelState();
}

class _RecommendationPreferencesPanelState
    extends State<RecommendationPreferencesPanel> {
  WorkbenchModel get model => widget.model;
  String? _exclusionError, _sortError;
  bool _exclusionSaving = false, _sortSaving = false;
  String get _mode =>
      label(object(model.profile['recommendationSortProfile'])['preset']);
  bool get _canEdit =>
      mounted &&
      widget.active &&
      model.canEdit &&
      !_sortSaving &&
      !_exclusionSaving;

  /// 模式切换是一次完整配置修改。切换自定义由模型出队读取最新目标列表，切换预设
  /// 则原子替换该预设的全部固定值；同帧双击不会提交两份旧快照，失败不显示虚假选中状态。
  Future<void> _changeMode(String mode) async {
    if (!_canEdit || mode == _mode) return;
    final identity = _selectionIdentity();
    setState(() {
      _sortSaving = true;
      _sortError = null;
    });
    try {
      await model.updateSortMode(mode);
      if (mounted && identity == _selectionIdentity() && _mode != mode) {
        setState(
          () => _sortError = model.error.isEmpty ? '评分模式未保存，请重试。' : model.error,
        );
      }
    } catch (_) {
      if (mounted && identity == _selectionIdentity()) {
        setState(() => _sortError = '评分模式保存失败，请重试。');
      }
    } finally {
      if (mounted) setState(() => _sortSaving = false);
    }
  }

  /// 资源选择也是一次用户授权：选择器只能修改打开时的连接、场景与设备权威。
  /// 与通用确认对话框使用相同字段；等待期间不能将旧目录编号套用到新的连接。
  Object _selectionIdentity() => (
    profileControlBoundary(model),
    model.snapshot['automationSessionId'],
    model.snapshot['nightBusinessGeneration'],
    model.snapshot['runtimeDaySceneGeneration'],
  );
  Object _selectionBoundary() => (
    _selectionIdentity(),
    model.authority['authorityRevision'],
    widget.active,
  );

  /// 目录以唯一整数编号关联。重复编号不猜选哪条；同名不同编号显示编号区分，
  /// 保持原始 ID 写入协议，不把显示名称当作持久身份。
  Map<int, String> _exclusionOptions(String kind) {
    final catalog = model.catalogItems(kind);
    final counts = <int, int>{};
    for (final item in catalog) {
      if (item['id'] case final int id) counts[id] = (counts[id] ?? 0) + 1;
    }
    final options = <int, String>{};
    for (final item in catalog) {
      if (item['id'] case final int id when counts[id] == 1) {
        final name = label(item['name'], '编号 $id');
        final duplicateName =
            catalog.where((entry) => entry['name'] == item['name']).length > 1;
        options[id] = duplicateName ? '$name（编号 $id）' : name;
      }
    }
    return options;
  }

  Future<void> _changeExclusion(
    String key,
    String kind,
    int id,
    bool add,
    Object boundary,
  ) async {
    // 两组资源共用即时门闩，在调用模型前就阻止第二次写入；不能等待模型的 busy
    // 通知下一帧才禁用，否则同帧点击会携带同一份旧嵌套配置并互相覆盖。
    if (!mounted || _exclusionSaving || _sortSaving) return;
    if (!model.canEdit ||
        !widget.active ||
        boundary != _selectionBoundary() ||
        add &&
            (model.catalog['isComplete'] == false ||
                !_exclusionOptions(kind).containsKey(id))) {
      setState(() => _exclusionError = '连接、目录或主设备已变化，排除设置未保存，请重新选择。');
      return;
    }
    final current = object(model.profile['recommendationExclusions']);
    final ids = values(current[key]).whereType<int>().toSet();
    final changed = add ? ids.add(id) : ids.remove(id);
    if (!changed) return;
    final next = ids.toList()..sort();
    final identity = _selectionIdentity();
    setState(() {
      _exclusionSaving = true;
      _exclusionError = null;
    });
    try {
      // 每次明确操作读取最新 profile，保留另一组排除项及服务端增加的其它字段。
      // 标签由模型实际回传驱动，不提前修改；失败或未知写入结果不会显示虚假成功。
      await model.updateProfile({
        'recommendationExclusions': {...current, key: next},
      });
      if (!mounted || identity != _selectionIdentity()) return;
      final saved = values(
        object(model.profile['recommendationExclusions'])[key],
      ).contains(id);
      if (saved != add) {
        setState(
          () => _exclusionError = model.error.isEmpty
              ? '排除设置未保存，请重试。'
              : model.error,
        );
      }
    } catch (_) {
      if (mounted && identity == _selectionIdentity()) {
        setState(() => _exclusionError = '排除设置保存失败，请重试。');
      }
    } finally {
      if (mounted) setState(() => _exclusionSaving = false);
    }
  }

  Widget _exclusionTags(String key, String kind, String title) {
    final options = _exclusionOptions(kind);
    final boundary = _selectionBoundary();
    return StewardDynamicTags<int>(
      key: ValueKey(key),
      label: '排除$title',
      items: options,
      // 两类排除项分别使用食材/酒水命名空间；已选历史ID缺少目录时仍是同一个
      // 持久身份，显示回退图标且保留移除能力，不能用名称猜另一条资源。
      itemLeading: (id) => EntityImage(
        kind: kind == 'ingredients'
            ? EntityImageKind.ingredient
            : EntityImageKind.beverage,
        id: entityImageId(id),
        fallback: kind == 'ingredients'
            ? FLucideIcons.leaf
            : FLucideIcons.glassWater,
      ),
      addHint: '添加$title',
      allowAdd: model.catalog['isComplete'] != false,
      selected: {
        for (final id in values(
          object(model.profile['recommendationExclusions'])[key],
        ).whereType<int>())
          id: options[id] ?? '编号 $id（目录中未找到）',
      },
      enabled: _canEdit,
      saving: _exclusionSaving,
      boundary: boundary,
      onAdd: (id) => _changeExclusion(key, kind, id, true, boundary),
      onRemove: (id) => _changeExclusion(key, kind, id, false, boundary),
    );
  }

  @override
  Widget build(BuildContext context) => ListenableBuilder(
    listenable: model,
    builder: (context, child) => PageActivityReporter(
      activity: !widget.active
          ? null
          : _sortError != null || _exclusionError != null
          ? PageActivity(
              message: '推荐偏好未保存',
              details: _sortError ?? _exclusionError,
              error: true,
            )
          : _sortSaving || _exclusionSaving
          ? const PageActivity(message: '正在保存推荐偏好…', busy: true)
          : !model.primary
          ? PageActivity(
              message: widget.nightEffects ? '查看设备：经营效果只读' : '查看设备：推荐偏好只读',
            )
          : null,
      child: Align(
        alignment: Alignment.topCenter,
        child: ConstrainedBox(
          constraints: const BoxConstraints(maxWidth: 880),
          child: ListView(
            key: PageStorageKey(
              widget.nightEffects
                  ? 'night-effects'
                  : 'recommendation-preferences',
            ),
            padding: const EdgeInsets.only(right: 8, bottom: 20),
            children: widget.nightEffects
                ? _effectSettings()
                : _contents(context),
          ),
        ),
      ),
    ),
  );

  Widget _sharedToggle(
    String key,
    String title, {
    bool defaultValue = false,
    String? description,
  }) {
    final identity = _selectionIdentity();
    return SettingToggle(
      title,
      model.profile[key] as bool? ?? defaultValue,
      _canEdit
          ? (value) {
              if (_canEdit &&
                  identity == _selectionIdentity() &&
                  (model.profile[key] as bool? ?? defaultValue) != value) {
                model.updateProfile({key: value});
              }
            }
          : null,
      description: description,
      key: ValueKey(key),
    );
  }

  /// 把绘制时身份封装到回调中；原页面仍存活但已经换到另一设备时，旧手柄/输入事件
  /// 不得仅因新设备也允许编辑就写入新配置。模式数值仍由服务器 profile 决定。
  Widget _modeSelector() {
    final identity = _selectionIdentity();
    return SettingControlRow(
      title: '评分预设',
      maxControlWidth: stewardSelectWidth,
      control: StewardSelect<String>(
        key: const ValueKey('recommendation-sort-mode'),
        label: '评分预设',
        showLabel: false,
        items: const {
          'balanced': '均衡',
          'resources': '节约资源',
          'profit': '利润',
          'simple': '简单料理',
          'custom': '自定义',
        },
        value: _mode,
        enabled: _canEdit,
        boundary: identity,
        onChanged: (mode) {
          if (identity == _selectionIdentity()) _changeMode(mode);
        },
      ),
    );
  }

  Widget _objective(DataMap objective) {
    final identity = _selectionIdentity();
    return _ObjectiveRow(
      key: ValueKey(objective['key']),
      objective: objective,
      enabled: _canEdit,
      // 普通目标切换预设时撤回草稿；效果目标跨预设保留同一次拖动的授权。
      resetKey: (
        profileControlBoundary(model),
        widget.active,
        widget.nightEffects ? null : _mode,
      ),
      onSave: (changes) =>
          _changeObjective(label(objective['key']), changes, identity),
    );
  }

  List<Widget> _effectSettings() => [
    Section('效果来源', [
      for (final module in NightEffectModule.values)
        _sharedToggle(
          module.preferenceKey,
          module.title,
          defaultValue: true,
          description: module.description,
        ),
    ]),
    Section('经营权重', [
      const _PreferenceNote('同评价的方案，按已启用项目的权重和方向排序。'),
      ..._objectives(effects: true),
    ]),
  ];

  List<Widget> _contents(BuildContext context) => [
    Section('推荐规则', [
      // 两项均保留原共享设置键。说明直接指出读取哪些现场资料，避免把参考过滤
      // 理解成经营实单可绕过制作条件，或把任务列表的本机可见性当作共享偏好。
      _sharedToggle(
        'filterMissingCookers',
        '排除缺少厨具的料理',
        description: '手动推荐有摆放资料时过滤缺锅料理。经营订单始终核对制作资格。',
      ),
      _sharedToggle(
        'missionRecipePriorityEnabled',
        '任务料理优先',
        description: '经营订单优先考虑已读取的已接取任务料理。任务列表可独立开关。',
      ),
      const SizedBox(height: 8),
      SettingControlRow(
        title: '预算不足时',
        maxControlWidth: stewardSelectWidth,
        control: StewardSelect<String>(
          key: const ValueKey('recommendation-budget-policy'),
          label: '预算不足时',
          showLabel: false,
          items: const {'block': '不足时阻止', 'warn': '仅提示', 'ignore': '忽略预算'},
          enabled: _canEdit,
          boundary: profileControlBoundary(model),
          value: label(model.profile['recommendationBudgetPolicy'], 'block'),
          onChanged: (value) {
            if (_canEdit) {
              model.updateProfile({'recommendationBudgetPolicy': value});
            }
          },
        ),
      ),
    ]),
    _sortSection(),
    Section('排除资源', [
      for (final entry in const {
        'excludedIngredientIds': ('ingredients', '食材'),
        'excludedBeverageIds': ('beverages', '酒水'),
      }.entries)
        _exclusionTags(entry.key, entry.value.$1, entry.value.$2),
    ]),
  ];

  /// 保留服务端目标顺序，各页面只呈现由该入口管理的权重。
  Iterable<Widget> _objectives({required bool effects}) sync* {
    for (final objective in records(
      object(model.profile['recommendationSortProfile'])['objectives'],
    )) {
      if (CompanionProfile.effectObjectiveKeys.contains(objective['key']) ==
          effects) {
        yield _objective(objective);
      }
    }
  }

  Widget _sortSection() => Section('评分排序', [
    _modeSelector(),
    if (_mode != 'custom') const _PreferenceNote('选择“自定义”可从当前预设调整权重。'),
    if (_mode == 'custom')
      CollapsibleSection(
        '自定义评分参数',
        _objectives(effects: false).toList(),
        initiallyExpanded: true,
      ),
  ]);

  /// 只提交当前目标的叶字段；模型在串行出队时合并最新配置，不携带其他目标的旧值。
  Future<void> _changeObjective(
    String key,
    DataMap changes,
    Object identity,
  ) async {
    // 事件回调可能晚于页面切换或远端模式更新；前端先复核，模型还会在串行出队时
    // 再确认普通目标仍处于 custom。效果目标在所有模式下均可调整。
    if (!_canEdit ||
        (!widget.nightEffects && _mode != 'custom') ||
        identity != _selectionIdentity())
      return;
    await model.updateSortObjective(key, changes);
  }
}

/// 说明统一采用辅助字号，不改控件高度或用文字截断掩盖配置规则。
class _PreferenceNote extends StatelessWidget {
  const _PreferenceNote(this.text);
  final String text;
  @override
  Widget build(BuildContext context) => Text(
    text,
    style: StewardText.caption.copyWith(
      color: context.theme.colors.mutedForeground,
    ),
  );
}

/// 评分目标各控件自动提交自己的字段。启停/方向不再是隐藏草稿，权重由同一个整数
/// 选择器处理结束提交和键盘防抖；模型按目标 key 合并，不重发旧快照中的其他参数。
class _ObjectiveRow extends StatelessWidget {
  const _ObjectiveRow({
    required this.objective,
    required this.enabled,
    required this.onSave,
    required this.resetKey,
    super.key,
  });
  final DataMap objective;
  final bool enabled;
  final Future<void> Function(DataMap) onSave;
  final Object resetKey;

  @override
  Widget build(BuildContext context) {
    final name =
        const {
          'foodPreference': '料理喜好',
          'beveragePreference': '酒水喜好',
          'negativeRisk': '负面风险',
          'extraCount': '加料数量',
          'resourcePressure': '资源压力',
          'totalCost': '成本',
          'profit': '利润',
          'beverageStock': '酒水库存',
          'cookTime': '预计制作耗时',
          'reorderChance': '续单机会',
        }[objective['key']] ??
        label(objective['key']);
    final scaled = MediaQuery.textScalerOf(context);
    final toggle = FCheckbox(
      label: Text(name, style: StewardText.body),
      value: objective['enabled'] == true,
      enabled: enabled,
      onChange: (value) {
        if (enabled) onSave({'enabled': value});
      },
    );
    final weight = IntegerSetting(
      title: '$name权重',
      value: (objective['weight'] as num?)?.toInt() ?? 0,
      min: 0,
      max: 100,
      inlineValue: true,
      resetKey: resetKey,
      onSave: enabled ? (value) => onSave({'weight': value}) : null,
    );
    final direction = StewardSelect<String>(
      label: '$name的评分方向',
      showLabel: false,
      items: const {'asc': '低值优先', 'desc': '高值优先'},
      enabled: enabled,
      boundary: resetKey,
      value: label(objective['direction'], 'desc'),
      onChanged: (value) {
        if (enabled) onSave({'direction': value});
      },
    );
    return Container(
      padding: const EdgeInsets.symmetric(vertical: 4),
      decoration: BoxDecoration(
        border: Border(bottom: BorderSide(color: context.theme.colors.border)),
      ),
      child: LayoutBuilder(
        builder: (context, bounds) {
          // 三列可读时目标、权重、方向同行。桌面侧栏收窄或字号放大时，滑轨独占下一行，
          // 保留完整拖动范围和键盘焦点，方向控件也不会挤成只有图标的窄条。
          final gap = StewardDensity.controlGap;
          final directionWidth = math.min(
            bounds.maxWidth * .53,
            52 + scaled.scale(65),
          );
          final directionField = SizedBox(
            width: directionWidth,
            child: direction,
          );
          final nameWidth = 36 + scaled.scale(105);
          if (bounds.maxWidth >=
              nameWidth + scaled.scale(140) + directionWidth + 2 * gap) {
            return Row(
              children: [
                SizedBox(width: nameWidth, child: toggle),
                SizedBox(width: gap),
                Expanded(child: weight),
                SizedBox(width: gap),
                directionField,
              ],
            );
          }
          return Column(
            children: [
              Row(
                children: [
                  Expanded(child: toggle),
                  SizedBox(width: gap),
                  directionField,
                ],
              ),
              weight,
            ],
          );
        },
      ),
    );
  }
}
