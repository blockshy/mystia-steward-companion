import 'package:flutter/widgets.dart';
import 'package:forui/forui.dart';

import '../app/workbench_model.dart';
import '../ui/components.dart';
import '../ui/steward_style.dart';
import 'profile_controls.dart';

/// 两个数量字段在专注设置中直接显示，在其余三个页面嵌入各自的弹窗。
/// 复用与字号/外观相同的整型滑条：显示当前整数，拖动或键盘均以 1 为步长。
class PlanCountSliders extends StatelessWidget {
  const PlanCountSliders(this.model, this.scope, {this.draft, super.key});
  final WorkbenchModel model;
  final PlanDisplayScope scope;
  final Map<String, int>? draft;

  static const labels = {'dishLimit': '方案数', 'variantLimit': '每套配方数'};

  @override
  Widget build(BuildContext context) => StatefulBuilder(
    builder: (context, redraw) => Column(
      mainAxisSize: MainAxisSize.min,
      children: [
        for (final entry in labels.entries)
          IntegerSetting(
            key: ValueKey(scope.preferenceKey(entry.key)),
            title: entry.value,
            min: 1,
            max: 8,
            expandTrackOnNarrowWidth: true,
            value:
                draft?[entry.key] ??
                serviceGroupLimit(model.localPreferences, entry.key, scope),
            onDraftChanged: draft == null ? null : (n) => draft![entry.key] = n,
            onSave: (n) async {
              final changes = draft;
              if (changes == null) {
                await model.updateLocal({scope.preferenceKey(entry.key): n});
              } else {
                // 弹窗的拖动结束时只更新自己的滑块值。整组设置在确认后一次写入。
                redraw(() => changes[entry.key] = n);
              }
            },
          ),
      ],
    ),
  );
}

/// 经营稀客、经营普客和手动稀客分别传入自己的范围，弹窗草稿只存活到关闭时。
class ServiceOrderPlanLimitButton extends StatelessWidget {
  const ServiceOrderPlanLimitButton(this.model, this.scope, {super.key});
  final WorkbenchModel model;
  final PlanDisplayScope scope;

  @override
  Widget build(BuildContext context) => StewardIconButton(
    key: const ValueKey('service-order-plan-limit'),
    label: '订单搭配显示数量',
    icon: FLucideIcons.listChecks,
    onPressed: () => _choose(context),
  );

  Future<void> _choose(BuildContext context) async {
    final draft = {
      for (final key in serviceGroupLevels)
        key: serviceGroupLimit(model.localPreferences, key, scope),
    };
    final selected = await showFDialog<bool>(
      context: context,
      builder: (dialogContext, style, animation) => FDialog(
        animation: model.reduceMotion ? null : animation,
        semanticsLabel: '订单搭配显示数量',
        builder: (context, _) => ConstrainedBox(
          constraints: BoxConstraints(
            maxWidth: 360,
            maxHeight: MediaQuery.sizeOf(context).height * .8,
          ),
          child: SingleChildScrollView(
            padding: const EdgeInsets.all(16),
            child: Column(
              mainAxisSize: MainAxisSize.min,
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                const Text('订单搭配显示数量', style: StewardText.sectionTitle),
                PlanCountSliders(model, scope, draft: draft),
                const SizedBox(height: 12),
                Wrap(
                  spacing: 8,
                  runSpacing: 4,
                  children: [
                    StewardButton(
                      '保存',
                      primary: true,
                      onPressed: () => Navigator.pop(dialogContext, true),
                    ),
                    StewardButton(
                      '取消',
                      onPressed: () => Navigator.pop(dialogContext, false),
                    ),
                  ],
                ),
              ],
            ),
          ),
        ),
      ),
    );
    if (selected != true || !context.mounted) return;
    final changes = <String, Object?>{
      for (final entry in draft.entries)
        if (entry.value !=
            serviceGroupLimit(model.localPreferences, entry.key, scope))
          scope.preferenceKey(entry.key): entry.value,
    };
    if (changes.isNotEmpty) await model.updateLocal(changes);
  }
}
