import 'package:flutter/widgets.dart';
import 'package:forui/forui.dart';

import '../app/workbench_model.dart';
import '../ui/components.dart';
import '../ui/entity_image.dart';
import '../ui/menu_item_content.dart';
import '../ui/steward_style.dart';

/// 地区客群是完整目录浏览，不从前八条推荐的命中情况反推喜好。使用独立只读
/// 弹层保留主列表空间；所有标签完整换行，窄屏和大字号由同一滚动轴承载。
Future<void> showNormalCustomerPreferences(
  BuildContext context,
  WorkbenchModel model,
  String place,
) => showFDialog<void>(
  context: context,
  builder: (context, style, animation) => FDialog(
    animation: MediaQuery.disableAnimationsOf(context) ? null : animation,
    builder: (context, _) {
      final media = MediaQuery.of(context);
      final customers = model
          .catalogItems('normalCustomers')
          .where((entry) => values(entry['places']).contains(place))
          .toList();
      return SizedBox(
        width: 520,
        height:
            (media.size.height -
                media.padding.vertical -
                media.viewInsets.bottom) *
            .76,
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            Row(
              children: [
                Expanded(
                  child: Text('$place · 客群偏好', style: StewardText.sectionTitle),
                ),
                StewardIconButton(
                  label: '关闭客群偏好',
                  icon: FLucideIcons.x,
                  onPressed: () => Navigator.of(context).pop(),
                ),
              ],
            ),
            const SizedBox(height: 12),
            Expanded(
              child: ListView(
                children: [
                  for (final customer in customers)
                    Section(
                      label(customer['name']),
                      [
                        MenuTagGroup(
                          '料理',
                          values(customer['positiveTags'])
                              .whereType<String>()
                              .toList(),
                          kind: OrderTagKind.success,
                        ),
                        MenuTagGroup(
                          '酒水',
                          values(customer['beverageTags'])
                              .whereType<String>()
                              .toList(),
                          kind: OrderTagKind.ingredient,
                        ),
                      ],
                      titleContent: EntityName(
                        label(customer['name']),
                        kind: EntityImageKind.normalGroup,
                        id: entityImageId(customer['id']),
                        fallback: FLucideIcons.users,
                        style: StewardText.itemTitle,
                      ),
                    ),
                ],
              ),
            ),
          ],
        ),
      );
    },
  ),
);
