import 'package:flutter/widgets.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:forui/forui.dart';
import 'package:mystia_steward_companion/app/steward_app.dart';
import 'package:mystia_steward_companion/app/workbench_model.dart';
import 'package:mystia_steward_companion/ui/components.dart';

import '../tool/preview/rich_preview_workbench_model.dart';
import 'support/select_option.dart';

/// 在展示层端口记录实际请求，验证可见输入与传入 C# 查询的条件一致，而非只检查文字。
class _QueryRecordingModel extends RichPreviewWorkbenchModel {
  final List<DataMap> queries = [];
  @override
  Future<void> queryRecommendations({
    required String kind,
    String selectedPlace = '',
    int? customerId,
    String foodTag = '',
    String beverageTag = '',
    bool includeDisplayPlans = false,
  }) async {
    queries.add({
      'kind': kind,
      'customerId': customerId,
      'foodTag': foodTag,
      'beverageTag': beverageTag,
    });
    await super.queryRecommendations(
      kind: kind,
      selectedPlace: selectedPlace,
      customerId: customerId,
      foodTag: foodTag,
      beverageTag: beverageTag,
      includeDisplayPlans: includeDisplayPlans,
    );
  }
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  WidgetController.hitTestWarningShouldBeFatal = true;

  testWidgets('推荐切换自定义子页后选项和筛选仍可见，重新查询条件一致', (tester) async {
    final model = _QueryRecordingModel();
    addTearDown(model.dispose);
    tester.view.devicePixelRatio = 1;
    tester.view.physicalSize = const Size(1280, 920);
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);
    await tester.pumpWidget(
      ProviderScope(
        overrides: [workbenchProvider.overrideWithValue(model)],
        child: const StewardApp(),
      ),
    );
    await tester.pumpAndSettle();
    await tester.tap(find.byKey(const ValueKey('nav-2')));
    await tester.pumpAndSettle();
    await tester.tap(find.text('稀客'));
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 250));
    await tester.pumpAndSettle();

    Finder input(String title) => find.descendant(
      of: find.byWidgetPredicate(
        (widget) => widget is StewardField && widget.title == title,
      ),
      matching: find.byType(EditableText),
    );
    // 点单需求只能从该客人的目录选择；名称搜索仍验证持久控制器的真实可见文字。
    await tester.tap(find.byKey(const ValueKey('rare-food-tag-selector')));
    await tester.pumpAndSettle();
    await tester.tap(
      find.byWidgetPredicate(
        (widget) => widget is FSelectItem<String> && widget.value == '鲜',
      ),
    );
    await tester.pumpAndSettle();
    await tester.tap(find.byKey(const ValueKey('rare-beverage-tag-selector')));
    await tester.pumpAndSettle();
    await tester.tap(
      find.byWidgetPredicate(
        (widget) => widget is FSelectItem<String> && widget.value == '清爽',
      ),
    );
    await tester.pumpAndSettle();
    // 单品参考保持原有名称、详情与自定义往返工作流，首次进入稀客则显示成对方案。
    await chooseSelectOption(tester, 'recommendation-result-category', '料理参考');
    await tester.pumpAndSettle();
    await tester.enterText(input('筛选料理名称'), '味噌');
    await tester.pump(const Duration(milliseconds: 250));
    await tester.pumpAndSettle();
    expect(model.queries.last, {
      'kind': 'rare',
      'customerId': 301,
      'foodTag': '鲜',
      'beverageTag': '清爽',
    });

    // 自定义页移除料理与酒水条件栏，切回稀客必须恢复查询条件。
    for (final title in ['自定义配方', '稀客']) {
      await tester.tap(find.text(title));
      await tester.pump();
      await tester.pump(const Duration(milliseconds: 250));
      await tester.pumpAndSettle();
    }
    expect(find.text('料理：鲜'), findsOneWidget);
    expect(find.text('酒水：清爽'), findsOneWidget);
    expect(tester.widget<EditableText>(input('筛选料理名称')).controller.text, '味噌');
    await tester.pump(const Duration(milliseconds: 250));
    await tester.pumpAndSettle();
    expect(model.queries.last['foodTag'], '鲜');
    expect(model.queries.last['beverageTag'], '清爽');
    expect(
      tester.widget<DenseListDetail>(find.byType(DenseListDetail)).items,
      hasLength(1),
    );

    // 清空搜索只取消结果过滤；已选合法需求保持可见，不能隐式重新查询或提交空标签。
    final count = model.queries.length;
    await tester.enterText(input('筛选料理名称'), '');
    await tester.pump(const Duration(milliseconds: 250));
    await tester.pumpAndSettle();
    expect(model.queries.last['foodTag'], '鲜');
    expect(model.queries.last['beverageTag'], '清爽');
    expect(model.queries.length, count);
    expect(
      tester.widget<DenseListDetail>(find.byType(DenseListDetail)).items,
      hasLength(8),
    );
    // 自定义模式按客人分组，跨客人检索应统计外层主体数量。
    await tester.tap(find.text('自定义配方'));
    await tester.pumpAndSettle();
    final searchInput = input('筛选料理 / 稀客');
    await tester.enterText(searchInput, '雾雨魔理沙');
    await tester.pumpAndSettle();
    final expected = records(model.resources['/custom-recipes']?['recipes'])
        .where((item) => label(item['customerName'], '').contains('雾雨魔理沙'))
        .map((item) => item['customerId'])
        .toSet();
    expect(expected, isNotEmpty);
    expect(
      tester.widget<DenseListDetail>(find.byType(DenseListDetail)).items,
      hasLength(expected.length),
    );
    expect(tester.takeException(), isNull);
    await tester.pumpWidget(const SizedBox());
  });
}
