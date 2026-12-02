/// 扩展工作区的本机模块目录。Tab 始终可访问，开关控制附加读取与人工操作，
/// 不进入共享业务 profile，也不改变任务料理优先、自动化或其他设备的配置。
class ExtensionModule {
  const ExtensionModule(
    this.id,
    this.preferenceKey,
    this.title,
    this.tabLabel,
    this.description,
  );
  final String id, preferenceKey, title, tabLabel, description;

  /// 只有明确持久化的 true 才启用；首次启动、缺字段和错误类型均保持关闭。
  bool enabled(Map<String, Object?> preferences) =>
      preferences[preferenceKey] == true;
}

const extensionModules = <ExtensionModule>[
  ExtensionModule(
    'missions',
    'missionListModuleEnabled',
    '任务列表',
    '任务',
    '读取追踪任务与可接取任务。关闭不影响任务料理优先。',
  ),
  ExtensionModule(
    'invitations',
    'rareGuestInvitationModuleEnabled',
    '稀客邀请',
    '稀客邀请',
    '读取日间候选，并按明确选择单独或批量邀请。',
  ),
  ExtensionModule(
    'inventory',
    'inventoryEditorModuleEnabled',
    '库存修改',
    '库存修改',
    '查看材料与酒水数量，确认后修改选中条目的库存。',
  ),
];

/// 夜间推荐扩展使用当前主设备的共享配置，和上面的本机读取工具分开。
/// 旧版本已默认接入这两类效果，缺少新增字段时保持开启。
enum NightEffectModule {
  cookers('cookerEffectsModuleEnabled', '厨具效果', '推荐和自动选锅时考虑每台厨具的效果。'),
  buffs('buffEffectsModuleEnabled', 'BUFF 效果', '按当晚的评价、耗时和续单修正调整推荐。');

  const NightEffectModule(this.preferenceKey, this.title, this.description);
  final String preferenceKey, title, description;

  bool enabled(Map<String, Object?> activeProfile) =>
      activeProfile[preferenceKey] != false;
}

/// 实物和登记规则显示同一类原生倍率。六位有效数字保留千分之一快煮倍率，
/// 同时避免十进制游戏参数被二进制浮点表示成一长串近似小数。
String effectNumber(num value) {
  final rounded = double.parse(value.toStringAsPrecision(6));
  return rounded == rounded.truncateToDouble()
      ? rounded.toInt().toString()
      : rounded.toString();
}

/// 原生续单字段在基础概率上相加，显示为百分点，和概率的乘法倍率区分。
String effectBonus(num value) =>
    '${value >= 0 ? '+' : ''}${effectNumber(value * 100)} 个百分点';
