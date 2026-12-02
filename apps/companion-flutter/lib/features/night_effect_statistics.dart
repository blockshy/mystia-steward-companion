import 'package:flutter/widgets.dart';

import '../app/workbench_model.dart';
import '../ui/components.dart';
import 'extension_modules.dart';

/// 只读展示游戏快照中的登记规则。条件谓词、厨具状态和概率都由宿主解释，
/// 统计页只展示原始适用范围及数值，不执行条件，也不计算某一桌的最终收益。
class NightBuffStatistics extends StatelessWidget {
  const NightBuffStatistics(this.model, {super.key});
  final WorkbenchModel model;

  @override
  Widget build(BuildContext context) {
    if (!model.connected) return const Fact('营业 BUFF', '未连接');
    final enabled = NightEffectModule.buffs.enabled(model.profile);
    final rules = object(model.runtime['nightCookingRules']);
    if (rules['status'] != 'ready') {
      final status = switch (rules['status']) {
        'inactive' => '当前未营业',
        'unavailable' => '当前规则读取不完整',
        _ => '等待游戏同步规则',
      };
      return Fact('营业 BUFF', enabled ? status : '推荐已停用 · $status');
    }
    final catalog = model.catalog;
    String tag(Object? id, {bool beverage = false}) => id == -100
        ? '全部标签'
        : label(
            object(
              catalog[beverage ? 'beverageTagIdMap' : 'foodTagIdMap'],
            )['$id'],
            '标签 #$id',
          );
    String scope(DataMap row) {
      final type = const {
        0: '全部厨具',
        1: '煮锅',
        2: '烧烤架',
        3: '油锅',
        4: '蒸锅',
        5: '料理台',
      }[row['cookerTypeId']];
      return [
        type ?? '锅类待确认',
        if (row['tagId'] != -100) tag(row['tagId']),
        if (row['conditional'] == true) '有附加条件',
      ].join(' · ');
    }

    final detail = <(String, String)>[];
    void addList(String name, Object? field, String Function(int) display) {
      final entries = values(field).whereType<int>().map(display).toList();
      if (entries.isNotEmpty) detail.add((name, entries.join('、')));
    }

    // 游戏未登记与读取失败必须区分。免费状态优先于倍率；中性倍率不额外占一行。
    for (final (name, freeKey, costKey) in const [
      ('制作消耗', 'freeCook', 'ingredientCostMultiplier'),
      ('酒水消耗', 'freeBeverage', 'beverageCostMultiplier'),
    ]) {
      if (rules[freeKey] == true) {
        detail.add((name, '免耗'));
      } else if (rules[costKey] case final num multiplier when multiplier > 1) {
        detail.add((name, '×${effectNumber(multiplier)}'));
      }
    }
    if (rules['cookTimingAvailable'] == true) {
      if (rules['quickCook'] == true) detail.add(('快煮', '已生效'));
      for (final row in records(rules['cookTimeModifiers'])) {
        if (row['multiplier'] case final num value when value.isFinite) {
          detail.add(('制作耗时', '${scope(row)} ×${effectNumber(value)}'));
        }
      }
    }
    if (rules['reorderAvailable'] == true) {
      if (rules['orderCycleRate'] case final num rate
          when rate.isFinite && rate != 1) {
        detail.add(('全店续单倍率', '×${effectNumber(rate)}'));
      }
      for (final row in records(rules['reorderModifiers'])) {
        if (row['bonus'] case final num bonus when bonus.isFinite) {
          detail.add(('续单加成', '${scope(row)} ${effectBonus(bonus)}'));
        }
      }
    }
    for (final row in records(rules['evaluationFloors'])) {
      if (row['minimum'] case final int minimum) {
        final beverage = row['beverage'] == true;
        detail.add((
          '评价下限',
          '${beverage ? '酒水' : '料理'} · ${tag(row['tagId'], beverage: beverage)} · $minimum 档',
        ));
      }
    }
    addList('成品追加标签', rules['extraCookTagIds'], (id) => tag(id));
    addList('禁用食材标签', rules['sealedIngredientTagIds'], (id) => tag(id));
    for (final (name, field, table, idKey) in const [
      ('禁用食材', 'sealedIngredientIds', 'ingredients', 'id'),
      ('禁用配方', 'lockedRecipeIds', 'recipes', 'recipeId'),
    ]) {
      if (values(rules[field]).isEmpty) continue;
      final names = {
        for (final row in model.catalogItems(table)) row[idKey]: row['name'],
      };
      addList(name, rules[field], (id) => label(names[id], '编号 #$id'));
    }
    // 该集合只含宿主识别的特殊状态，不能用它的长度代表游戏中全部 BUFF 数。
    addList(
      '已识别状态',
      rules['activeTimedBuffIds'],
      (id) =>
          const {
            24: '文化之风', 62: '猫醉步', 110: '剧毒中和', 127: '鳞粉乃梦泉',
            141: '恶灵缠怨', 152: '神灵圣裁', 162: '仅限当日菜单',
            // 两个挑战共用“已使用食材封印”的读取标记，不能据此反推施加者。
            167: '已使用食材封印', 163: '灵魂之呓语', 173: '魔神复诵', 194: '试炼食材标签封印',
          }[id] ??
          '#$id',
    );
    final missing = [
      if (rules['cookTimingAvailable'] != true) '制作耗时',
      if (rules['reorderAvailable'] != true) '续单',
      if (rules['evaluationFloors'] is! List) '评价下限',
    ];
    final categories = detail.map((row) => row.$1).toSet();
    final summary = switch (categories.length) {
      0 => missing.isEmpty ? '暂无修正' : '部分规则待确认',
      1 => categories.first,
      _ => '${categories.first}等 ${categories.length} 类',
    };
    return CollapsibleSection('营业 BUFF · ${enabled ? summary : '推荐已停用'}', [
      Fact('效果推荐', enabled ? '已启用' : '已停用'),
      if (detail.isEmpty)
        Fact('当前规则', missing.isEmpty ? '暂无生效的修正' : '已读取项没有修正'),
      for (final (name, value) in detail) Fact(name, value),
      if (missing.isNotEmpty) Fact('未确认项', missing.join('、')),
    ]);
  }
}
