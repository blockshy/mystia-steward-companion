import 'package:flutter/widgets.dart';
import 'package:forui/forui.dart';

import '../app/workbench_model.dart';
import '../ui/components.dart';
import '../ui/entity_image.dart';
import '../ui/menu_item_content.dart';
import '../ui/steward_style.dart';

/// 地区客群来自完整目录。弹层独立监听当前目录与连接状态，只读查看打开时
/// 选中的地区，模型刷新不会改变推荐表单、切换地区或产生新的推荐查询。
Future<void> showNormalCustomerPreferences(
  BuildContext context,
  WorkbenchModel model,
  String place,
) => showFDialog<void>(
  context: context,
  useSafeArea: true,
  barrierLabel: '关闭客群偏好',
  builder: (context, style, animation) => FDialog(
    animation: MediaQuery.disableAnimationsOf(context) ? null : animation,
    semanticsLabel: '$place · 客群偏好',
    // Forui 的 insetPadding 位于弹层外侧。另给标题及正文各自留出内边距，
    // 保留主题表面和描边的透明度，滚动时内容也不会盖住圆角边缘。
    style: const FDialogStyleDelta.delta(
      insetPadding: EdgeInsetsGeometryDelta.value(EdgeInsets.all(16)),
    ),
    clipBehavior: Clip.antiAlias,
    constraints: const BoxConstraints(maxWidth: 540, maxHeight: 640),
    builder: (context, _) {
      final inset = MediaQuery.sizeOf(context).width < 500 ? 12.0 : 18.0;
      return Column(
        key: const ValueKey('normal-preferences-panel'),
        mainAxisSize: MainAxisSize.min,
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Padding(
            padding: EdgeInsets.fromLTRB(inset, 8, inset, 4),
            child: Row(
              children: [
                Expanded(
                  child: Semantics(
                    header: true,
                    child: Text(
                      '$place · 客群偏好',
                      style: StewardText.sectionTitle,
                    ),
                  ),
                ),
                const SizedBox(width: 8),
                StewardIconButton(
                  label: '关闭客群偏好',
                  icon: FLucideIcons.x,
                  onPressed: () => Navigator.of(context).pop(),
                ),
              ],
            ),
          ),
          Flexible(
            child: ListenableBuilder(
              listenable: model,
              builder: (context, _) {
                final available =
                    model.catalog['normalCustomers'] is List &&
                    model.catalog['isComplete'] != false;
                final customers = available
                    ? model
                          .catalogItems('normalCustomers')
                          .where(
                            (entry) => values(entry['places']).contains(place),
                          )
                          .toList()
                    : const <DataMap>[];
                final message = !model.connected
                    ? (customers.isEmpty
                          ? '连接已断开，暂时无法读取客群资料。'
                          : '连接已断开，显示上次读取的客群资料。')
                    : !available
                    ? '正在等待完整的客群资料。'
                    : customers.isEmpty
                    ? '当前目录没有该地点的客群资料。'
                    : null;
                // 少量客群时按内容收紧；长目录和大字号仅滚动正文，标题与关闭入口常驻。
                return ListView(
                  key: const ValueKey('normal-preferences-list'),
                  shrinkWrap: true,
                  padding: EdgeInsets.fromLTRB(inset, 4, inset, 8),
                  children: [
                    if (message != null)
                      Padding(
                        padding: const EdgeInsets.only(bottom: 8),
                        child: Semantics(
                          liveRegion: true,
                          child: Text(message, style: StewardText.body),
                        ),
                      ),
                    for (final customer in customers)
                      _normalCustomerCard(customer),
                  ],
                );
              },
            ),
          ),
        ],
      );
    },
  ),
);

/// 保留原始标签顺序与图片身份。目录里没有任何已记录的标签时显式说明，
/// 避免显示只有客群名称和空白正文的卡片。
Widget _normalCustomerCard(DataMap customer) {
  final food = values(customer['positiveTags']).whereType<String>().toList();
  final drink = values(customer['beverageTags']).whereType<String>().toList();
  final name = label(customer['name']);
  return Section(
    name,
    [
      if (food.isNotEmpty) MenuTagGroup('料理', food, kind: OrderTagKind.success),
      if (drink.isNotEmpty)
        MenuTagGroup('酒水', drink, kind: OrderTagKind.ingredient),
      if (food.isEmpty && drink.isEmpty)
        const Text('暂无已记录的偏好标签。', style: StewardText.body),
    ],
    titleContent: EntityName(
      name,
      kind: EntityImageKind.normalGroup,
      id: entityImageId(customer['id']),
      fallback: FLucideIcons.users,
      style: StewardText.itemTitle,
    ),
  );
}
