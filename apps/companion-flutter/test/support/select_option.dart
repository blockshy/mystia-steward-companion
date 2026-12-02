import 'package:flutter/widgets.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:forui/forui.dart';
import 'package:mystia_steward_companion/ui/steward_select.dart';

/// 从真实弹层选择具名选项。锚点、弹层和列表正文可显示相同文字，因此先在
/// 指定下拉查出选项值，再精确点击 Forui 的对应项，同时覆盖弹层打开与关闭。
Future<void> chooseSelectOption(
  WidgetTester tester,
  String controlKey,
  String title,
) async {
  final anchor = find.byKey(ValueKey(controlKey));
  final options = tester.widget<StewardSelect<String>>(anchor).items;
  final value = options.entries
      .singleWhere((entry) => entry.value == title)
      .key;
  await chooseSelectValue(tester, controlKey, value);
}

/// 用协议值选中弹层项目，适用于动态标签或不同类型可能显示相同标题的筛选器。
Future<void> chooseSelectValue(
  WidgetTester tester,
  String controlKey,
  String value,
) async {
  final anchor = find.byKey(ValueKey(controlKey));
  await tester.ensureVisible(anchor);
  await tester.pumpAndSettle();
  await tester.tap(anchor);
  await tester.pumpAndSettle();
  final item = find.byWidgetPredicate(
    (widget) => widget is FSelectItem<String> && widget.value == value,
  );
  await tester.ensureVisible(item);
  await tester.pumpAndSettle();
  await tester.tap(item);
  await tester.pumpAndSettle();
}
