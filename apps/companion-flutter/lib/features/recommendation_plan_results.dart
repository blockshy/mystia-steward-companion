import 'package:flutter/widgets.dart';

import '../app/workbench_model.dart';
import '../ui/components.dart';
import '../ui/steward_style.dart';
import 'service_grouped_plans.dart';

/// 手动点单只消费本次查询返回的完整方案。按菜名或该套的酒水名保留整套，
/// 维持服务端顺序、加料选择与价格归属；不从单品参考重建配对，也不绑定现场桌位。
class RecommendationPlanResults extends StatelessWidget {
  const RecommendationPlanResults(
    this.model,
    this.result, {
    required this.filter,
    required this.ready,
    super.key,
  });
  final WorkbenchModel model;
  final DataMap result;
  final String filter;
  final bool ready;

  @override
  Widget build(BuildContext context) {
    if (!ready) return const SizedBox.shrink();
    final plans = records(result['displayPlans']);
    if (plans.isEmpty) {
      return const EmptyState('没有可用的完整方案', '按当前目录、库存与制作条件，尚未找到同时满足两项点单的方案。');
    }
    final matches = plans
        .where(
          (plan) =>
              filter.isEmpty ||
              label(plan['name'], '').contains(filter) ||
              label(object(plan['beverage'])['name'], '').contains(filter),
        )
        .toList();
    if (matches.isEmpty) return const EmptyState('没有匹配的方案', '可按料理或酒水名称筛选。');
    return ListView(
      padding: const EdgeInsets.all(12),
      children: [
        Padding(
          padding: const EdgeInsets.only(bottom: 5),
          child: Text('手动试配 · 未关联桌位预算', style: StewardText.caption),
        ),
        ServiceGroupedPlans(
          model,
          {'displayPlans': matches},
          scope: PlanDisplayScope.recommendation,
          details: true,
        ),
      ],
    );
  }
}
