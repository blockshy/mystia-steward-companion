import 'dart:async';

import 'package:flutter/services.dart';
import 'package:flutter/widgets.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:forui/forui.dart';
import 'package:material_ui/material_ui.dart' as material;
import 'package:mystia_steward_companion/app/workbench_model.dart';
import 'package:mystia_steward_companion/features/extension_item_content.dart';
import 'package:mystia_steward_companion/features/tools.dart';
import 'package:mystia_steward_companion/ui/components.dart';
import 'package:mystia_steward_companion/ui/steward_theme.dart';

import 'support/fixture_model.dart';
import 'support/select_option.dart';
import 'support/steward_test_fonts.dart';

/// 纯内存模型只模拟既有 mutate 的成功回读/失败反馈，不建立HTTP或读取游戏。
/// 同编号食材和酒水用于证明写入类型精确，Completer用于覆盖真实按钮同帧重复调用。
class _AdjustmentModel extends FixtureModel {
  _AdjustmentModel({super.desktop}) {
    localPreferences = {'inventoryEditorModuleEnabled': true};
    catalog = {
      'ingredients': <DataMap>[
        {
          'id': 1,
          'name': 'A精选山珍蘑菇与竹笋',
          'tags': ['山珍', '鲜', '保留完整合成目录标签'],
        },
        {'id': 2, 'name': 'B合成豆腐'},
      ],
      'beverages': <DataMap>[
        {'id': 1, 'name': '合成茶'},
      ],
    };
    snapshot['recommendationState'] = {
      'inventoryReadReady': true,
      'ownedIngredientQty': {'1': 30, '2': 5},
      'ownedBeverageQty': {'1': 20},
    };
    snapshot['automationSessionId'] = 'fixture-session';
    snapshot['nightBusinessGeneration'] = 3;
    authority = {
      ...authority,
      'registryId': 'fixture-registry',
      'authorityRevision': 7,
      'currentDeviceId': 'fixture-primary',
      'primaryDeviceId': 'fixture-primary',
    };
  }

  int epoch = 1;
  Completer<void>? pending;
  bool fail = false;
  @override
  int get connectionVersion => epoch;

  void replaceQuantity(Object? count, {String type = 'ingredient'}) {
    final field = type == 'ingredient'
        ? 'ownedIngredientQty'
        : 'ownedBeverageQty';
    snapshot['recommendationState'] = {
      ...runtime,
      field: {...object(runtime[field]), '1': count},
    };
  }

  @override
  Future<void> mutate(
    String path, {
    Map<String, String> query = const {},
    DataMap? body,
    bool localOnly = false,
  }) async {
    writes.add((path, Map<String, String>.of(query), body));
    notice = '';
    if (pending != null) await pending!.future;
    if (fail) {
      error = '库存写入未确认，请刷新核对，不要重复提交。';
    } else {
      replaceQuantity(int.parse(query['qty']!), type: query['type']!);
      notice = '库存修改已确认，当前数量 ${query['qty']}。';
    }
    publish();
  }
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  WidgetController.hitTestWarningShouldBeFatal = true;
  setUpAll(loadPreferredStewardTestFont);

  Finder item(int id, {String type = 'ingredient'}) =>
      find.byKey(ValueKey('inventory-item-$type-$id'));
  Finder checkbox(int id, {String type = 'ingredient'}) => find.descendant(
    of: item(id, type: type),
    matching: find.byType(FCheckbox),
  );
  Finder button(bool increase, {int id = 1, String type = 'ingredient'}) =>
      find.descendant(
        of: item(id, type: type),
        matching: find.byKey(
          ValueKey('inventory-adjust-${increase ? 'increase' : 'decrease'}'),
        ),
      );
  Finder editor([int id = 1, String type = 'ingredient']) =>
      find.byKey(ValueKey('inventory-quantity-$type-$id'));
  Finder input([int id = 1, String type = 'ingredient']) => find.descendant(
    of: editor(id, type),
    matching: find.byType(EditableText),
  );
  Finder confirm([int id = 1, String type = 'ingredient']) => find.descendant(
    of: editor(id, type),
    matching: find.byKey(const ValueKey('inventory-quantity-confirm')),
  );
  // 按钮测带底色/边框的真实图层，输入框测 InputDecorator 公开的绘制容器。
  // 点击区在桌面可以比可见框高，不能用两者的最外层尺寸证明绘制等高。
  Finder paint(Finder owner) => find
      .descendant(
        of: owner,
        matching: find.byWidgetPredicate(
          (widget) =>
              widget is DecoratedBox && widget.decoration is ShapeDecoration,
        ),
      )
      .first;
  Rect inputPaint(WidgetTester tester, Finder editable) {
    final box = material.InputDecorator.containerOf(tester.element(editable))!;
    return box.localToGlobal(Offset.zero) & box.size;
  }

  Future<void> tap(WidgetTester tester, Finder target) async {
    await tester.ensureVisible(target);
    await tester.pumpAndSettle();
    await tester.tap(target);
    await tester.pumpAndSettle();
  }

  Future<ValueNotifier<bool>> open(
    WidgetTester tester,
    _AdjustmentModel model, {
    double width = 800,
    double scale = 1,
    ValueNotifier<_AdjustmentModel>? replacement,
  }) async {
    tester.view.devicePixelRatio = 1;
    tester.view.physicalSize = Size(width, 1000);
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);
    addTearDown(model.dispose);
    final active = ValueNotifier(true);
    addTearDown(active.dispose);
    final theme = stewardTheme(dark: !model.desktop, touch: !model.desktop);
    await tester.pumpWidget(
      material.MaterialApp(
        locale: const Locale('zh', 'CN'),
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
          padding: EdgeInsets.fromLTRB(
            model.desktop ? 104 : 16,
            12,
            model.desktop ? 24 : 16,
            12,
          ),
          child: ListenableBuilder(
            listenable: Listenable.merge([
              model,
              active,
              if (replacement != null) replacement,
            ]),
            builder: (_, _) =>
                ToolsPage(replacement?.value ?? model, active: active.value),
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();
    await tap(tester, find.text('库存修改'));
    return active;
  }

  test('快捷调整只接受精确整数±10，越界不夹值，未知和无限不可写', () {
    expect(inventoryAdjustmentTarget(10, -10), 0);
    expect(inventoryAdjustmentTarget(0, 10), 10);
    expect(inventoryAdjustmentTarget(9989, 10), 9999);
    expect(inventoryAdjustmentTarget(9999, -10), 9989);
    for (final value in <Object?>[null, -1, -2, 3.5, '30', double.infinity]) {
      expect(inventoryAdjustmentTarget(value, 10), isNull);
      expect(inventoryAdjustmentTarget(value, -10), isNull);
    }
    expect(inventoryAdjustmentTarget(9, -10), isNull);
    expect(inventoryAdjustmentTarget(9990, 10), isNull);
    expect(inventoryAdjustmentTarget(30, 0), isNull);
    expect(inventoryAdjustmentTarget(30, 1), isNull);
  });

  testWidgets('单条按钮不夹带批量选择、不弹确认，按最新数量写入精确类型和ID', (tester) async {
    final model = _AdjustmentModel();
    await open(tester, model);
    await tap(tester, checkbox(2));
    final oldIncrease = tester.widget<FButton>(button(true)).onPress!;
    // 保持旧控件闭包，直接替换模型事实，证明目标值在点击时而非build时计算。
    model.replaceQuantity(40);
    oldIncrease();
    await tester.pumpAndSettle();
    expect(model.writes.single.$1, '/inventory/set');
    expect(model.writes.single.$2, {
      'type': 'ingredient',
      'id': '1',
      'qty': '50',
      'expectedQuantity': '40',
    });
    expect(find.text('确认'), findsNothing);
    expect(tester.widget<FCheckbox>(checkbox(1)).value, isFalse);
    expect(tester.widget<FCheckbox>(checkbox(2)).value, isTrue);
    await tap(tester, button(false));
    expect(model.writes.last.$2, {
      'type': 'ingredient',
      'id': '1',
      'qty': '40',
      'expectedQuantity': '50',
    });
    await chooseSelectValue(tester, 'inventory-category-select', 'beverage');
    // 已经离开食材分类，之前捕获的 +10 不能写入食材，也不能借用同号酒水。
    oldIncrease();
    await tester.pumpAndSettle();
    expect(model.writes, hasLength(2));
    await tap(tester, button(true, type: 'beverage'));
    expect(model.writes.last.$2, {
      'type': 'beverage',
      'id': '1',
      'qty': '30',
      'expectedQuantity': '20',
    });
    await tap(tester, button(false, type: 'beverage'));
    expect(model.writes.last.$2, {
      'type': 'beverage',
      'id': '1',
      'qty': '20',
      'expectedQuantity': '30',
    });
    expect(object(model.runtime['ownedIngredientQty'])['1'], 40);
    expect(tester.takeException(), isNull);
  });

  testWidgets('进行中同帧重复和其它行点击只产生一次写入，不乐观更新数量', (tester) async {
    final model = _AdjustmentModel()..pending = Completer<void>();
    await open(tester, model);
    final first = tester.widget<FButton>(button(true)).onPress!;
    final other = tester.widget<FButton>(button(true, id: 2)).onPress!;
    first();
    first();
    other();
    await tester.pump();
    expect(model.writes, hasLength(1));
    expect(find.text('30'), findsOneWidget);
    expect(tester.widget<FButton>(button(true)).onPress, isNull);
    expect(tester.widget<FButton>(button(true, id: 2)).onPress, isNull);
    model.pending!.complete();
    await tester.pumpAndSettle();
    expect(find.text('40'), findsOneWidget);
    expect(tester.widget<FButton>(button(true)).onPress, isNotNull);
  });

  testWidgets('直接输入保留轮询草稿，确认只写当前类精确库存且同帧去重', (tester) async {
    final model = _AdjustmentModel()..pending = Completer<void>();
    await open(tester, model);
    await tester.showKeyboard(input());
    // 两次输入发生在同一帧；回到原数值必须撤销草稿，不应遗留可提交的中间值。
    tester.testTextInput.updateEditingValue(const TextEditingValue(text: '35'));
    tester.testTextInput.updateEditingValue(const TextEditingValue(text: '30'));
    await tester.pumpAndSettle();
    expect(tester.widget<EditableText>(input()).controller.text, '30');
    expect(tester.widget<StewardIconButton>(confirm()).onPressed, isNull);
    await tester.enterText(input(), '63');
    model.publish();
    await tester.pumpAndSettle();
    expect(tester.widget<EditableText>(input()).controller.text, '63');
    expect(model.writes, isEmpty);
    final oldConfirm = tester.widget<StewardIconButton>(confirm()).onPressed!;
    oldConfirm();
    oldConfirm();
    await tester.pump();
    expect(model.writes.single.$2, {
      'type': 'ingredient',
      'id': '1',
      'qty': '63',
      'expectedQuantity': '30',
    });
    model.pending!.complete();
    await tester.pumpAndSettle();
    expect(tester.widget<StewardIconButton>(confirm()).onPressed, isNull);
    await chooseSelectValue(tester, 'inventory-category-select', 'beverage');
    oldConfirm();
    await tester.enterText(input(1, 'beverage'), '0');
    await tester.pumpAndSettle();
    await tap(tester, confirm(1, 'beverage'));
    expect(model.writes, hasLength(2));
    expect(model.writes.last.$2, {
      'type': 'beverage',
      'id': '1',
      'qty': '0',
      'expectedQuantity': '20',
    });
  });

  testWidgets('实际数量变化保留草稿并撤销旧确认，核对重输后才可提交', (tester) async {
    final model = _AdjustmentModel();
    await open(tester, model);
    await tester.enterText(input(), '70');
    await tester.pumpAndSettle();
    final stale = tester.widget<StewardIconButton>(confirm()).onPressed!;
    model.replaceQuantity(27);
    // 服务端数量变化到下一帧重绘前也不能覆盖新的库存。
    stale();
    model.publish();
    await tester.pumpAndSettle();
    expect(tester.widget<EditableText>(input()).controller.text, '70');
    expect(tester.widget<StewardIconButton>(confirm()).onPressed, isNull);
    expect(tester.widget<StewardIconButton>(confirm()).label, contains('27'));
    model.replaceQuantity(30);
    model.publish();
    await tester.pumpAndSettle();
    stale();
    expect(model.writes, isEmpty);
    for (final invalid in ['', '10000']) {
      await tester.enterText(input(), invalid);
      await tester.pumpAndSettle();
      expect(tester.widget<StewardIconButton>(confirm()).onPressed, isNull);
    }
    await tester.enterText(input(), '9999');
    await tester.pumpAndSettle();
    await tap(tester, confirm());
    expect(model.writes.single.$2['qty'], '9999');
    expect(model.writes.single.$2['expectedQuantity'], '30');
  });

  testWidgets('失败由模型反馈且不刷新出伪成功或自动重放，批量草稿保留', (tester) async {
    final model = _AdjustmentModel()..fail = true;
    model.notice = '此前操作成功';
    await open(tester, model);
    await tap(tester, checkbox(1));
    await tap(tester, button(true));
    expect(model.writes, hasLength(1));
    expect(model.error, contains('写入未确认'));
    expect(model.notice, isEmpty);
    expect(find.text('30'), findsOneWidget);
    expect(tester.widget<FCheckbox>(checkbox(1)).value, isTrue);
    await tester.pump(const Duration(seconds: 3));
    expect(model.writes, hasLength(1));
    expect(tester.takeException(), isNull);
  });

  testWidgets('批量确认不能跨同版本同目录的新模型提交', (tester) async {
    final old = _AdjustmentModel(), next = _AdjustmentModel();
    final replacement = ValueNotifier(old);
    addTearDown(next.dispose);
    addTearDown(replacement.dispose);
    await open(tester, old, replacement: replacement);
    await tap(tester, checkbox(1));
    await tap(tester, find.byKey(const ValueKey('inventory-bulk-confirm')));
    // 对话框仍持有旧模型；新模型故意使用相同数字版本与条目，不能只靠字段巧合。
    replacement.value = next;
    await tester.pumpAndSettle();
    await tap(tester, find.text('确认'));
    expect(old.writes, isEmpty);
    expect(next.writes, isEmpty);
    expect(tester.takeException(), isNull);
  });

  for (final quantity in <Object?>[-1, -2, null, 3.5, 9990]) {
    testWidgets('旧增加回调在库存变为 $quantity 后重新拒绝，不提交旧目标', (tester) async {
      final model = _AdjustmentModel();
      await open(tester, model);
      final old = tester.widget<FButton>(button(true)).onPress!;
      model.replaceQuantity(quantity);
      old();
      await tester.pumpAndSettle();
      expect(model.writes, isEmpty);
    });
  }

  for (final change in [
    'connection',
    'authority',
    'session',
    'night',
    'day',
    'hidden',
    'disabled',
    'readonly',
    'busy',
    'catalog',
    'readiness',
    'revisit',
    'filter',
  ]) {
    testWidgets('单项旧回调遇到 $change 边界变化后不写入', (tester) async {
      final model = _AdjustmentModel();
      final active = await open(tester, model);
      await tester.enterText(input(), '51');
      await tester.pumpAndSettle();
      final oldConfirm = tester.widget<StewardIconButton>(confirm()).onPressed!;
      final old = tester.widget<FButton>(button(true)).onPress!;
      switch (change) {
        case 'connection':
          model.epoch++;
        case 'authority':
          model.authority['authorityRevision'] = 8;
        case 'session':
          model.snapshot['automationSessionId'] = 'next-session';
        case 'night':
          model.snapshot['nightBusinessGeneration'] = 4;
        case 'day':
          model.snapshot['runtimeDaySceneGeneration'] = 2;
        case 'hidden':
          active.value = false;
          await tester.pump();
        case 'disabled':
          model.localPreferences['inventoryEditorModuleEnabled'] = false;
        case 'readonly':
          model.authority['currentDeviceIsPrimary'] = false;
        case 'busy':
          model.busy = true;
        case 'catalog':
          model.catalog['ingredients'] = <DataMap>[
            ...model.catalogItems('ingredients'),
            {'id': 1, 'name': '重复编号'},
          ];
        case 'readiness':
          model.snapshot['recommendationState'] = {
            ...model.runtime,
            'inventoryReadReady': false,
          };
        case 'revisit':
          await tap(tester, find.text('任务'));
          await tap(tester, find.text('库存修改'));
        case 'filter':
          final input = find.descendant(
            of: find.byWidgetPredicate(
              (widget) => widget is StewardField && widget.title == '筛选名称',
            ),
            matching: find.byType(EditableText),
          );
          await tester.enterText(input, '山珍');
      }
      old();
      oldConfirm();
      await tester.pumpAndSettle();
      expect(model.writes, isEmpty);
      expect(tester.takeException(), isNull);
    });
  }

  for (final sample in [
    (360.0, false),
    (390.0, false),
    (624.0, true),
    (640.0, true),
    (1280.0, true),
  ]) {
    for (final scale in [1.0, 1.5]) {
      testWidgets('库存 ${sample.$1}px/$scale 选择框与全选同轴且整条居中，快捷按钮独立可达', (
        tester,
      ) async {
        final model = _AdjustmentModel(desktop: sample.$2);
        await open(tester, model, width: sample.$1, scale: scale);
        // 即使后面的搜索或刷新需要换行，最左批量输入与分类仍须相邻、同排。
        final bulk = tester.getRect(
          find.byKey(const ValueKey('inventory-bulk-quantity')),
        );
        final category = tester.getRect(
          find.byKey(const ValueKey('inventory-category-select')),
        );
        expect(bulk.center.dy, closeTo(category.center.dy, .1));
        expect(bulk.right, lessThan(category.left));
        final header = find.descendant(
          of: find.byKey(const ValueKey('inventory-select-all-ingredient')),
          matching: find.byType(FCheckbox),
        );
        final checkRect = tester.getRect(checkbox(1));
        final bodyRect = tester.getRect(
          find.descendant(
            of: item(1),
            matching: find.byKey(const ValueKey('inventory-item-body')),
          ),
        );
        expect(
          checkRect.center.dx,
          closeTo(tester.getRect(header).center.dx, .1),
        );
        expect(checkRect.center.dy, closeTo(bodyRect.center.dy, .1));
        expect(
          tester.getRect(find.text('30')).center.dy,
          closeTo(bodyRect.center.dy, .1),
          reason: '真实数量、单条调整和勾选应处于同一行',
        );
        expect(checkRect.width, greaterThanOrEqualTo(44));
        expect(checkRect.height, greaterThanOrEqualTo(44));
        expect(find.textContaining('保留完整合成目录标签'), findsNothing);
        final name = find.text('A精选山珍蘑菇与竹笋');
        expect(tester.widget<Text>(name).maxLines, 1);
        final decrease = tester.getRect(button(false));
        final increase = tester.getRect(button(true));
        expect(decrease.right, lessThan(increase.left));
        expect(increase.right, lessThan(tester.getRect(find.text('30')).left));
        expect(tester.getRect(name).right, lessThan(decrease.left));
        expect(decrease.center.dy, closeTo(increase.center.dy, .1));
        expect(bodyRect.height, closeTo(checkRect.height, .1));
        for (final increase in [false, true]) {
          expect(
            tester.widget<FButton>(button(increase)).variant,
            FButtonVariant.outline,
            reason: '快捷修改必须具有可辨识的按钮边界',
          );
          final rect = tester.getRect(button(increase));
          expect(rect.width, greaterThanOrEqualTo(44));
          final face = tester.getRect(paint(button(increase)));
          final fieldFace = inputPaint(tester, input());
          expect(face.height, closeTo(fieldFace.height, .1));
          expect(face.center.dy, closeTo(fieldFace.center.dy, .1));
          final hit = find.descendant(
            of: item(1),
            matching: find.byKey(
              ValueKey(
                'inventory-adjust-hit-${increase ? 'increase' : 'decrease'}',
              ),
            ),
          );
          expect(tester.getSize(hit).height, greaterThanOrEqualTo(44));
          expect(rect.left, greaterThanOrEqualTo(bodyRect.left + 44));
          expect(rect.right, lessThanOrEqualTo(bodyRect.right));
          expect(rect.top, greaterThanOrEqualTo(bodyRect.top));
          expect(rect.bottom, lessThanOrEqualTo(bodyRect.bottom));
          expect(button(increase).hitTestable(), findsOneWidget);
        }
        await tap(tester, button(true));
        expect(model.writes.single.$2['qty'], '40');
        expect(tester.widget<FCheckbox>(checkbox(1)).value, isFalse);
        await tap(tester, checkbox(1));
        expect(tester.widget<FCheckbox>(checkbox(1)).value, isTrue);
        expect(model.writes, hasLength(1));
        expect(tester.takeException(), isNull);
      });
    }
  }

  for (final (width, scale) in [(360.0, 1.0), (360.0, 1.5), (390.0, 1.5)]) {
    testWidgets('同行按钮固定且末列库存对齐表头 $width/$scale', (tester) async {
      final model = _AdjustmentModel(desktop: false);
      model.catalog['ingredients'] = <DataMap>[
        for (var id = 1; id <= 5; id++) {'id': id, 'name': '长名称库存项目$id'},
      ];
      model.snapshot['recommendationState'] = {
        'inventoryReadReady': true,
        'ownedIngredientQty': {'1': 0, '2': 9999, '3': 10001, '4': -1},
      };
      await open(tester, model, width: width, scale: scale);
      final headerRight = tester
          .getRect(
            find.byKey(const ValueKey('inventory-sort-ingredient-quantity')),
          )
          .right;
      final minus = tester.getRect(button(false));
      final plus = tester.getRect(button(true));
      for (final entry in {
        1: '0',
        2: '9999',
        3: '10001',
        4: '无限',
        5: '未知',
      }.entries) {
        final label = find.descendant(
          of: item(entry.key),
          matching: find.text(entry.value),
        );
        final quantity = tester.getRect(label);
        final left = tester.getRect(button(false, id: entry.key));
        final right = tester.getRect(button(true, id: entry.key));
        expect(left.left, closeTo(minus.left, .01));
        expect(right.left, closeTo(plus.left, .01));
        expect(left.right, lessThan(right.left));
        expect(right.right, lessThan(quantity.left));
        final stockColumn = entry.key < 4
            ? tester.getRect(editor(entry.key))
            : quantity;
        expect(stockColumn.right, closeTo(headerRight, .01));
        expect(quantity.center.dy, closeTo(right.center.dy, .01));
        if (entry.key < 4) {
          expect(
            tester.widget<EditableText>(input(entry.key)).textAlign,
            TextAlign.end,
          );
          expect(
            tester.getRect(confirm(entry.key)).left,
            greaterThanOrEqualTo(quantity.right),
          );
        } else {
          expect(tester.widget<Text>(label).textAlign, TextAlign.end);
          expect(editor(entry.key), findsNothing);
        }
        if (entry.key >= 4) {
          expect(
            tester.widget<FButton>(button(true, id: entry.key)).onPress,
            isNull,
          );
          expect(
            tester.widget<FButton>(button(false, id: entry.key)).onPress,
            isNull,
          );
        }
      }
      expect(tester.takeException(), isNull);
    });
  }

  testWidgets('横向调整按钮各自接受方向焦点和确认，不改变该行勾选', (tester) async {
    final model = _AdjustmentModel(desktop: false);
    await open(tester, model, width: 390, scale: 1.5);
    FocusNode buttonFocus(bool up) => Focus.of(
      tester.element(
        find.descendant(
          of: button(up),
          matching: find.text(up ? '+10' : '−10'),
        ),
      ),
    );
    buttonFocus(false).requestFocus();
    await tester.pumpAndSettle();
    expect(buttonFocus(false).hasFocus, isTrue);
    await tester.sendKeyEvent(LogicalKeyboardKey.arrowRight);
    await tester.pumpAndSettle();
    expect(buttonFocus(true).hasFocus, isTrue);
    await tester.sendKeyEvent(LogicalKeyboardKey.enter);
    await tester.pumpAndSettle();
    expect(model.writes.single.$2['qty'], '40');
    expect(tester.widget<FCheckbox>(checkbox(1)).value, isFalse);
    // 焦点会启动 Forui 的延迟提示；收起页面后推进模拟时间，校验无悬挂定时器。
    await tester.pumpWidget(const SizedBox());
    await tester.pump(const Duration(seconds: 1));
  });

  testWidgets('批量数量栏始终可见，空选择禁用操作且勾选清空不移动列表', (tester) async {
    final model = _AdjustmentModel(desktop: false);
    await open(tester, model, width: 390);
    final field = find.byKey(const ValueKey('inventory-bulk-quantity'));
    final apply = find.byKey(const ValueKey('inventory-bulk-confirm'));
    final category = find.byKey(const ValueKey('inventory-category-select'));
    expect(field, findsOneWidget);
    final first = tester.getRect(field);
    expect(first.center.dy, closeTo(tester.getCenter(category).dy, .1));
    expect(first.right, lessThan(tester.getRect(category).left));
    expect(find.text('已选 0 项'), findsNothing);
    expect(tester.widget<StewardIconButton>(apply).onPressed, isNull);
    expect(find.text('清除选择'), findsNothing);
    final initialHeader = tester.getRect(
      find.byKey(const ValueKey('inventory-select-all-ingredient')),
    );
    final initialField = tester.getRect(field);
    ShapeDecoration background() =>
        tester.widget<DecoratedBox>(paint(apply)).decoration as ShapeDecoration;
    expect(background().color?.a, greaterThan(0));
    await tap(tester, checkbox(1));
    expect(
      tester.widget<StewardIconButton>(apply).variant,
      FButtonVariant.secondary,
    );
    expect(background().color?.a, greaterThan(0));
    expect(tester.widget<StewardIconButton>(apply).onPressed, isNotNull);
    expect(tester.getRect(field), initialField);
    expect(
      tester.getRect(
        find.byKey(const ValueKey('inventory-select-all-ingredient')),
      ),
      initialHeader,
    );
    await tap(tester, checkbox(1));
    expect(tester.widget<StewardIconButton>(apply).onPressed, isNull);
    expect(tester.getRect(field), initialField);
    expect(
      tester.getRect(
        find.byKey(const ValueKey('inventory-select-all-ingredient')),
      ),
      initialHeader,
    );
    expect(model.writes, isEmpty);
    expect(tester.takeException(), isNull);
  });
}
