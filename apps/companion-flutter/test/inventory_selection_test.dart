import 'dart:io';

import 'package:flutter/services.dart';
import 'package:flutter/widgets.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:forui/forui.dart';
import 'package:material_ui/material_ui.dart' as material;
import 'package:mystia_steward_companion/app/workbench_model.dart';
import 'package:mystia_steward_companion/features/tools.dart';
import 'package:mystia_steward_companion/ui/components.dart';
import 'package:mystia_steward_companion/ui/inventory_item.dart';
import 'package:mystia_steward_companion/ui/steward_select.dart';
import 'package:mystia_steward_companion/ui/steward_theme.dart';

import 'support/fixture_model.dart';
import 'support/select_option.dart';

/// 使用明确的目录编号和纯内存写入记录验证库存全选；不读取真实库存或建立连接。
/// 食材与酒水故意复用编号1，证明切换类型后不能误用上一类型的本地选择。
class _InventoryModel extends FixtureModel {
  _InventoryModel({super.desktop}) {
    localPreferences = {'inventoryEditorModuleEnabled': true};
    catalog = {
      'ingredients': <DataMap>[
        {'id': 1, 'name': 'A蘑菇'},
        {'id': 2, 'name': 'B蘑菇'},
        {'id': 3, 'name': 'C豆腐'},
      ],
      'beverages': <DataMap>[
        {'id': 1, 'name': '合成茶'},
        {'id': 9, 'name': '合成水'},
      ],
    };
    snapshot['recommendationState'] = {
      'inventoryReadReady': true,
      'ownedIngredientQty': {'1': 3, '2': 4, '3': 0},
      'ownedBeverageQty': {'1': 2, '9': 5},
    };
  }
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  WidgetController.hitTestWarningShouldBeFatal = true;

  setUpAll(() async {
    final font = Platform.environment['MYSTIA_UI_FONT'];
    if (font != null) {
      final bytes = await File(font).readAsBytes();
      await (FontLoader(
        'Microsoft YaHei',
      )..addFont(Future.value(ByteData.sublistView(bytes)))).load();
    }
  });

  final all = find.byKey(const ValueKey('inventory-select-all-ingredient'));
  Finder allCheckbox() =>
      find.descendant(of: all, matching: find.byType(FCheckbox));
  Finder row(String name) => find.descendant(
    of: find.ancestor(
      of: find.text(name),
      matching: find.byType(InventoryItem),
    ),
    matching: find.byType(FCheckbox),
  );
  Finder search() => find.descendant(
    of: find.byWidgetPredicate(
      (widget) => widget is StewardField && widget.title == '筛选名称',
    ),
    matching: find.byType(EditableText),
  );

  Future<void> tap(WidgetTester tester, Finder target) async {
    await tester.ensureVisible(target);
    await tester.pumpAndSettle();
    await tester.tap(target);
    await tester.pumpAndSettle();
  }

  Future<ValueNotifier<bool>> open(
    WidgetTester tester,
    _InventoryModel model, {
    double width = 800,
    double scale = 1,
  }) async {
    tester.view.devicePixelRatio = 1;
    tester.view.physicalSize = Size(width, 900);
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);
    addTearDown(model.dispose);
    final active = ValueNotifier(true);
    addTearDown(active.dispose);
    final theme = stewardTheme(dark: width < 640, touch: !model.desktop);
    await tester.pumpWidget(
      material.MaterialApp(
        localizationsDelegates: FLocalizations.localizationsDelegates,
        supportedLocales: FLocalizations.supportedLocales,
        theme: theme.toApproximateMaterialTheme(),
        builder: (context, child) => FTheme(
          data: theme,
          child: MediaQuery(
            data: MediaQuery.of(context)
                .copyWith(textScaler: TextScaler.linear(scale)),
            child: child!,
          ),
        ),
        home: Padding(
          // 与正式桌面80px侧栏+24px正文间距、手机16px正文间距保持一致。
          padding: EdgeInsets.fromLTRB(
            model.desktop ? 104 : 16,
            12,
            model.desktop ? 24 : 16,
            12,
          ),
          child: ListenableBuilder(
            listenable: Listenable.merge([model, active]),
            builder: (_, _) => ToolsPage(model, active: active.value),
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();
    await tap(tester, find.text('库存修改'));
    return active;
  }

  testWidgets('宽窄布局均只显示选中类别，同号的食材酒水分别保留草稿并按类提交', (tester) async {
    final model = _InventoryModel();
    await open(tester, model, width: 1280);
    const categoryKey = 'inventory-category-select';
    final category = find.byKey(const ValueKey(categoryKey));
    final quantity = find.descendant(
      of: find.byKey(const ValueKey('inventory-bulk-quantity')),
      matching: find.byType(EditableText),
    );
    expect(tester.widget<StewardSelect<String>>(category).value, 'ingredient');
    expect(row('合成茶'), findsNothing);
    await tap(tester, row('A蘑菇'));
    await tester.enterText(quantity, '18');
    await chooseSelectValue(tester, categoryKey, 'beverage');
    expect(row('A蘑菇'), findsNothing);
    expect(tester.widget<FCheckbox>(row('合成茶')).value, isFalse);
    await tap(tester, row('合成茶'));
    await tester.enterText(quantity, '32');

    // 两个目录都含 ID=1。切换桌面/手机宽度仍只出现当前列表，数量输入绑定原类别。
    tester.view.physicalSize = const Size(390, 900);
    await tester.pumpAndSettle();
    expect(tester.widget<EditableText>(quantity).controller.text, '32');
    expect(row('A蘑菇'), findsNothing);
    await chooseSelectValue(tester, categoryKey, 'ingredient');
    expect(tester.widget<FCheckbox>(row('A蘑菇')).value, isTrue);
    expect(tester.widget<EditableText>(quantity).controller.text, '18');
    await chooseSelectValue(tester, categoryKey, 'beverage');
    expect(tester.widget<FCheckbox>(row('合成茶')).value, isTrue);
    expect(tester.widget<EditableText>(quantity).controller.text, '32');

    final oldCategoryChange = tester
        .widget<StewardSelect<String>>(category)
        .onChanged;
    await tap(tester, find.byKey(const ValueKey('inventory-bulk-confirm')));
    expect(find.textContaining('酒水 1 项'), findsOneWidget);
    // 模态确认期间，旧的下拉回调不能先切类、再借用确认去写另一个目录。
    oldCategoryChange('ingredient');
    await tester.pumpAndSettle();
    expect(tester.widget<StewardSelect<String>>(category).value, 'beverage');
    await tap(tester, find.text('确认'));
    expect(model.writes.single.$2, {
      'type': 'beverage',
      'ids': '1',
      'qty': '32',
    });
    expect(tester.takeException(), isNull);
  });

  testWidgets('切类后列表恢复各自的滚动位置', (tester) async {
    final model = _InventoryModel();
    model.catalog['ingredients'] = <DataMap>[
      for (var i = 1; i <= 60; i++) {'id': i, 'name': '食材$i'},
    ];
    model.snapshot['recommendationState'] = {
      ...model.runtime,
      'ownedIngredientQty': {for (var i = 1; i <= 60; i++) '$i': i},
    };
    await open(tester, model);
    Finder list(String type) =>
        find.byKey(PageStorageKey('inventory-scroll-$type'));
    double offset(String type) => tester
        .state<ScrollableState>(
          find
              .descendant(of: list(type), matching: find.byType(Scrollable))
              .first,
        )
        .position
        .pixels;
    // 让批量与单行确认多次移入、移出同时启用的无障碍树，涵盖快速拖动和快照刷新。
    for (final distance in [-350.0, -326.0, 238.0, -151.0, 337.0]) {
      await tester.drag(list('ingredient'), Offset(0, distance));
      model.publish();
      await tester.pumpAndSettle();
      final before = offset('ingredient');
      expect(before, greaterThan(0));
      await chooseSelectValue(tester, 'inventory-category-select', 'beverage');
      expect(offset('beverage'), 0);
      await chooseSelectValue(
        tester,
        'inventory-category-select',
        'ingredient',
      );
      expect(offset('ingredient'), before);
      expect(tester.takeException(), isNull);
    }
  }, semanticsEnabled: true);

  testWidgets('隐藏分类中的库存暂时变为无限时撤销旧勾选', (tester) async {
    final model = _InventoryModel();
    await open(tester, model);
    await tap(tester, row('A蘑菇'));
    await tap(tester, row('B蘑菇'));
    await chooseSelectValue(tester, 'inventory-category-select', 'beverage');
    for (final quantity in [-1, 3]) {
      model.snapshot['recommendationState'] = {
        'inventoryReadReady': true,
        'ownedIngredientQty': {'1': quantity, '2': 4, '3': 0},
        'ownedBeverageQty': {'1': 2, '9': 5},
      };
      model.publish();
      await tester.pumpAndSettle();
    }
    await chooseSelectValue(tester, 'inventory-category-select', 'ingredient');
    expect(tester.widget<FCheckbox>(row('A蘑菇')).value, isFalse);
    expect(tester.widget<FCheckbox>(row('B蘑菇')).value, isTrue);
    expect(model.writes, isEmpty);
  });

  testWidgets('全选仅作用当前筛选，部分选择可补齐，筛选外数量与确认载荷明确', (tester) async {
    final model = _InventoryModel();
    await open(tester, model);
    final semantics = tester.ensureSemantics();
    try {
      await tap(tester, row('C豆腐'));
      expect(tester.getSemantics(all), isSemantics(isCheckStateMixed: true));
      await tester.enterText(search(), '蘑菇');
      await tester.pumpAndSettle();
      expect(
        tester.widget<Semantics>(all).properties.value,
        contains('筛选外已选 1 项'),
      );
      expect(tester.widget<FCheckbox>(allCheckbox()).value, isFalse);
      await tap(tester, allCheckbox());
      expect(find.bySemanticsLabel('设置已选食材 3 项'), findsOneWidget);
      expect(
        tester.getSemantics(all),
        isSemantics(hasCheckedState: true, isChecked: true),
      );
      await tap(tester, allCheckbox());
      expect(
        find.bySemanticsLabel('设置已选食材 1 项'),
        findsOneWidget,
        reason: '清选当前范围不能删除筛选外已选豆腐',
      );
      expect(
        tester.widget<Semantics>(all).properties.value,
        contains('筛选外已选 1 项'),
      );
      await tap(tester, row('A蘑菇'));
      expect(tester.getSemantics(all), isSemantics(isCheckStateMixed: true));
      await tap(tester, allCheckbox());
      expect(find.bySemanticsLabel('设置已选食材 3 项'), findsOneWidget);
      await tap(tester, find.byKey(const ValueKey('inventory-bulk-confirm')));
      expect(find.textContaining('其中包含当前筛选外 1 项'), findsOneWidget);
      await tap(tester, find.text('取消'));
      expect(model.writes, isEmpty);
      await tap(tester, find.byKey(const ValueKey('inventory-bulk-confirm')));
      await tap(tester, find.text('确认'));
      expect(model.writes.single.$1, '/inventory/bulk-set');
      expect(model.writes.single.$2, {
        'type': 'ingredient',
        'ids': '1,2,3',
        'qty': '99',
      });
      expect(tester.takeException(), isNull);
    } finally {
      semantics.dispose();
    }
  });

  testWidgets('无限和未知库存只读，全选只提交有限库存，零库存仍可补货', (tester) async {
    final model = _InventoryModel();
    model.snapshot['recommendationState'] = {
      'inventoryReadReady': true,
      'ownedIngredientQty': {'1': -1, '3': 0},
    };
    await open(tester, model);
    expect(tester.widget<FCheckbox>(row('A蘑菇')).enabled, isFalse);
    expect(tester.widget<FCheckbox>(row('B蘑菇')).enabled, isFalse);
    expect(
      tester.widget<Text>(find.text('无限')).semanticsLabel,
      contains('无限库存，不能修改数量。'),
    );
    expect(
      find.descendant(
        of: find.byKey(const ValueKey('inventory-section-ingredient')),
        matching: find.byWidgetPredicate(
          (widget) =>
              widget is Text &&
              (widget.semanticsLabel?.contains('库存数量未知，读取到有效数量后才能修改。') ??
                  false),
        ),
      ),
      findsOneWidget,
    );
    await tap(tester, allCheckbox());
    expect(find.bySemanticsLabel('设置已选食材 1 项'), findsOneWidget);
    await tap(tester, find.byKey(const ValueKey('inventory-bulk-confirm')));
    await tap(tester, find.text('确认'));
    expect(model.writes.single.$2['ids'], '3');
  });

  for (final ready in <bool?>[false, null]) {
    testWidgets('业务兜底99在实读标记 $ready 时不显示为真实库存或允许全选', (tester) async {
      final model = _InventoryModel();
      model.snapshot['runtimeLoaded'] = true;
      model.snapshot['runtimeDataComplete'] = true;
      model.snapshot['recommendationState'] = {
        if (ready != null) 'inventoryReadReady': ready,
        'ownedIngredientQty': {'1': 99, '2': 99, '3': 99},
        'availableIngredientIds': [1, 2, 3],
      };
      await open(tester, model);
      expect(tester.widget<FCheckbox>(allCheckbox()).enabled, isFalse);
      expect(tester.widget<FCheckbox>(row('A蘑菇')).enabled, isFalse);
      expect(
        find.descendant(
          of: find.byType(InventoryItem),
          matching: find.text('99'),
        ),
        findsNothing,
      );
      expect(
        find.descendant(
          of: find.byKey(const ValueKey('inventory-section-ingredient')),
          matching: find.text('未知'),
        ),
        findsNWidgets(3),
      );
      expect(model.writes, isEmpty);
    });
  }

  for (final next in <Object?>[-1, null, -2, 1.5]) {
    testWidgets('确认期间库存变为 $next 时不发送旧数量写入', (tester) async {
      final model = _InventoryModel();
      await open(tester, model);
      await tap(tester, row('A蘑菇'));
      await tap(tester, find.byKey(const ValueKey('inventory-bulk-confirm')));
      model.snapshot['recommendationState'] = {
        'inventoryReadReady': true,
        'ownedIngredientQty': {'1': next, '2': 4, '3': 0},
      };
      model.publish();
      await tester.pumpAndSettle();
      await tap(tester, find.text('确认'));
      expect(model.writes, isEmpty);
      expect(tester.widget<FCheckbox>(row('A蘑菇')).value, isFalse);
    });
  }

  testWidgets('完整稀疏快照可修改真实零库存，未加载与矛盾集合不补造零', (tester) async {
    final model = _InventoryModel();
    model.snapshot['runtimeLoaded'] = true;
    model.snapshot['runtimeDataComplete'] = true;
    model.snapshot['recommendationState'] = {
      'inventoryReadReady': true,
      'ownedIngredientQty': {'1': -1, '2': 2},
      'availableIngredientIds': [1, 2],
    };
    await open(tester, model);
    expect(tester.widget<FCheckbox>(row('C豆腐')).enabled, isTrue);
    await tap(tester, row('C豆腐'));
    model.snapshot['runtimeLoaded'] = false;
    model.publish();
    await tester.pumpAndSettle();
    expect(tester.widget<FCheckbox>(row('C豆腐')).enabled, isFalse);
    expect(find.bySemanticsLabel('设置已选食材 1 项'), findsNothing);
    model.snapshot['runtimeLoaded'] = true;
    model.snapshot['recommendationState'] = {
      'inventoryReadReady': true,
      'ownedIngredientQty': {'1': -1, '2': 2},
      'availableIngredientIds': [1, 2, 3],
    };
    model.publish();
    await tester.pumpAndSettle();
    expect(tester.widget<FCheckbox>(row('C豆腐')).enabled, isFalse);
    expect(model.writes, isEmpty);
  });

  testWidgets('完整目录的重复或非法编号不可选择，刷新只保留仍唯一的已选编号', (tester) async {
    final model = _InventoryModel();
    model.catalog['ingredients'] = <DataMap>[
      ...model.catalogItems('ingredients'),
      {'id': 2, 'name': 'D隐藏重复'},
      {'id': -1, 'name': 'E非法编号'},
      {'name': 'F缺失编号'},
    ];
    await open(tester, model);
    await tester.enterText(search(), '蘑菇');
    await tester.pumpAndSettle();
    expect(
      tester.widget<FCheckbox>(row('B蘑菇')).enabled,
      isFalse,
      reason: '筛选外的重复编号也必须使当前行不可选',
    );
    await tap(tester, allCheckbox());
    expect(find.bySemanticsLabel('设置已选食材 1 项'), findsOneWidget);
    model.catalog['ingredients'] = <DataMap>[
      {'id': 3, 'name': 'C豆腐'},
      {'id': 4, 'name': '新蘑菇'},
    ];
    model.snapshot['recommendationState'] = {
      'inventoryReadReady': true,
      'ownedIngredientQty': {'3': 0, '4': 6},
    };
    model.publish();
    await tester.pumpAndSettle();
    expect(find.bySemanticsLabel('设置已选食材 1 项'), findsNothing);
    expect(tester.widget<FCheckbox>(row('新蘑菇')).value, isFalse);
    await tap(tester, allCheckbox());
    await tap(tester, find.byKey(const ValueKey('inventory-bulk-confirm')));
    await tap(tester, find.text('确认'));
    expect(model.writes.single.$2['ids'], '4');
    await tester.enterText(search(), '不存在');
    await tester.pumpAndSettle();
    expect(tester.widget<FCheckbox>(allCheckbox()).enabled, isFalse);
    expect(
      tester.widget<Semantics>(all).properties.value,
      contains('筛选外已选 1 项'),
    );
    expect(tester.takeException(), isNull);
  });

  for (final change in [
    'filter',
    'revisit',
    'category-revisit',
    'catalog',
    'authority',
    'disabled',
    'hidden',
    'busy',
  ]) {
    testWidgets('旧全选及单选回调在 $change 变化后不改变选择或发起写入', (tester) async {
      final model = _InventoryModel();
      final active = await open(tester, model);
      final oldAll = tester.widget<FCheckbox>(allCheckbox()).onChange!;
      final oldRow = tester.widget<FCheckbox>(row('A蘑菇')).onChange!;
      switch (change) {
        case 'filter':
          await tester.enterText(search(), '蘑菇');
        case 'revisit':
          await tap(tester, find.text('任务'));
          await tap(tester, find.text('库存修改'));
        case 'category-revisit':
          await chooseSelectValue(
            tester,
            'inventory-category-select',
            'beverage',
          );
          await chooseSelectValue(
            tester,
            'inventory-category-select',
            'ingredient',
          );
        case 'catalog':
          model.catalog['ingredients'] = <DataMap>[
            ...model.catalogItems('ingredients'),
            {'id': 4, 'name': '新增目录行'},
          ];
        case 'authority':
          model.authority = {
            ...model.authority,
            'currentDeviceIsPrimary': false,
          };
        case 'disabled':
          model.localPreferences['inventoryEditorModuleEnabled'] = false;
        case 'hidden':
          active.value = false;
        case 'busy':
          model.busy = true;
      }
      model.publish();
      await tester.pumpAndSettle();
      oldAll(true);
      oldRow(true);
      await tester.pumpAndSettle();
      // 批量图标的语义随选中范围变化；旧回调不能重新勾选或开放提交入口。
      expect(find.bySemanticsLabel('设置已选食材 1 项'), findsNothing);
      expect(find.bySemanticsLabel('设置已选食材 2 项'), findsNothing);
      expect(find.bySemanticsLabel('设置已选食材 3 项'), findsNothing);
      for (final button in tester.widgetList<StewardIconButton>(
        find.byKey(const ValueKey('inventory-bulk-confirm')),
      )) {
        expect(button.onPressed, isNull);
      }
      expect(model.writes, isEmpty);
      expect(tester.takeException(), isNull);
    });
  }

  testWidgets('查看设备允许下拉切类和本地全选，但不能修改任一类库存', (tester) async {
    final model = _InventoryModel();
    model.authority = {...model.authority, 'currentDeviceIsPrimary': false};
    await open(tester, model, width: 1280);
    await tap(tester, allCheckbox());
    final edit = find.byKey(const ValueKey('inventory-bulk-confirm'));
    expect(tester.widget<StewardIconButton>(edit).onPressed, isNull);
    expect(find.bySemanticsLabel('设置已选食材 3 项'), findsOneWidget);
    await chooseSelectValue(tester, 'inventory-category-select', 'beverage');
    expect(tester.widget<FCheckbox>(row('合成茶')).value, isFalse);
    final beverageAll = find.descendant(
      of: find.byKey(const ValueKey('inventory-select-all-beverage')),
      matching: find.byType(FCheckbox),
    );
    await tap(tester, beverageAll);
    expect(find.bySemanticsLabel('设置已选酒水 2 项'), findsOneWidget);
    expect(model.writes, isEmpty);
    expect(tester.takeException(), isNull);
  });

  testWidgets('数量刷新改变排序位置时复用同一库存复选框，不丢勾选或重建动画', (tester) async {
    final model = _InventoryModel();
    await open(tester, model);
    await tap(tester, row('A蘑菇'));
    await tap(
      tester,
      find.byKey(const ValueKey('inventory-sort-ingredient-quantity')),
    );
    final item = find.byKey(const ValueKey('inventory-item-ingredient-1'));
    final element = tester.element(item);
    final checkboxElement = tester.element(row('A蘑菇'));
    final before = tester.getTopLeft(item).dy;
    model.snapshot['recommendationState'] = {
      'inventoryReadReady': true,
      'ownedIngredientQty': {'1': 8, '2': 4, '3': 0},
    };
    model.publish();
    await tester.pumpAndSettle();
    expect(tester.getTopLeft(item).dy, greaterThan(before));
    expect(identical(tester.element(item), element), isTrue);
    expect(identical(tester.element(row('A蘑菇')), checkboxElement), isTrue);
    expect(tester.widget<FCheckbox>(row('A蘑菇')).value, isTrue);
    expect(find.bySemanticsLabel('设置已选食材 1 项'), findsOneWidget);
    expect(model.writes, isEmpty);
    expect(tester.takeException(), isNull);
  });

  for (final duplicate in [false, true]) {
    testWidgets('确认期间目录${duplicate ? '新增歧义' : '移除已选'}后不发送库存写入', (tester) async {
      final model = _InventoryModel();
      await open(tester, model);
      await tap(tester, allCheckbox());
      await tap(tester, find.byKey(const ValueKey('inventory-bulk-confirm')));
      model.catalog['ingredients'] = <DataMap>[
        ...model
            .catalogItems('ingredients')
            .where((row) => duplicate || row['id'] != 1),
        if (duplicate) {'id': 1, 'name': '另一同编号条目'},
      ];
      model.publish();
      await tester.pumpAndSettle();
      await tap(tester, find.text('确认'));
      expect(model.writes, isEmpty);
      expect(tester.takeException(), isNull);
    });
  }

  for (final sample in [
    (360.0, false),
    (390.0, true),
    (640.0, true),
    (1280.0, true),
  ]) {
    testWidgets('库存全选在 ${sample.$1} / 150% 保留44px命中区、筛选外数量与列表', (tester) async {
      final model = _InventoryModel(desktop: sample.$2);
      await open(tester, model, width: sample.$1, scale: 1.5);
      final control = tester.getRect(allCheckbox());
      expect(control.width, greaterThanOrEqualTo(44));
      expect(control.height, greaterThanOrEqualTo(44));
      expect(allCheckbox().hitTestable(), findsOneWidget);
      await tap(tester, allCheckbox());
      await tester.enterText(search(), '蘑菇');
      await tester.pumpAndSettle();
      expect(
        tester.widget<Semantics>(all).properties.value,
        contains('筛选外已选 1 项'),
      );
      expect(find.text('筛选外 1 项'), findsNothing);
      expect(
        tester
            .getSize(
              find.byKey(const PageStorageKey('inventory-scroll-ingredient')),
            )
            .height,
        greaterThan(100),
      );
      expect(model.writes, isEmpty);
      expect(tester.takeException(), isNull);
    });
  }
}
