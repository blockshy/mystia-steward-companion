import 'package:flutter/widgets.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:forui/forui.dart';
import 'package:material_ui/material_ui.dart' as material;
import 'package:mystia_steward_companion/ui/components.dart';
import 'package:mystia_steward_companion/ui/steward_theme.dart';
import 'package:mystia_steward_companion/features/service_order_highlight.dart';

import 'support/fixture_model.dart';

void main() {
  test('订单颜色匹配完整身份；辅助关闭保留颜色，旧代次和同桌新单不能借色', () {
    final model = FixtureModel();
    addTearDown(model.dispose);
    model.snapshot['nightBusinessGeneration'] = 7;
    model.profile = {...model.profile, 'gameUiEnabled': false};
    const order = {
      'traceId': 'R-1',
      'orderLifecycleSequence': 10,
      'deskCode': 1,
    };
    model.business['gameUiTargets'] = {
      'orderColors': [
        {
          'kind': 'rare',
          'traceId': 'R-1',
          'orderLifecycleSequence': 10,
          'businessGeneration': 7,
          'color': '#123ABC',
        },
        {
          'kind': 'rare',
          'traceId': 'R-2',
          'orderLifecycleSequence': 11,
          'businessGeneration': 7,
          'color': '#DEF456',
        },
      ],
    };
    expect(
      serviceOrderHighlight(model, rare: true, order: order),
      const Color(0xff123abc),
    );
    expect(
      serviceOrderHighlight(
        model,
        rare: true,
        order: {...order, 'orderLifecycleSequence': 12},
      ),
      const Color(0xff929aa6),
    );
    model.snapshot['nightBusinessGeneration'] = 8;
    expect(
      serviceOrderHighlight(model, rare: true, order: order),
      const Color(0xff929aa6),
    );
  });

  for (final dark in [false, true]) {
    testWidgets('订单底色保留自定义RGB且仅受背景透明度影响：dark=$dark', (tester) async {
      tester.view.physicalSize = const Size(640, 800);
      tester.view.devicePixelRatio = 1;
      addTearDown(tester.view.resetPhysicalSize);
      addTearDown(tester.view.resetDevicePixelRatio);
      const tint = Color(0xff2468ac);
      final showBand = ValueNotifier(true);
      addTearDown(showBand.dispose);
      await tester.pumpWidget(
        material.MaterialApp(
          home: FTheme(
            data: stewardTheme(
              dark: dark,
              touch: false,
              backgroundOpacity: .4,
              contentOpacity: .2,
            ),
            child: SizedBox(
              width: 500,
              child: ValueListenableBuilder<bool>(
                valueListenable: showBand,
                builder: (_, enabled, _) => DenseListDetail(
                  showColorBand: enabled,
                  items: const [
                    {'id': 'one'},
                  ],
                  identity: (item) => '${item['id']}',
                  title: (_) => '合成订单',
                  subtitle: (_) => '只读摘要',
                  itemTint: (_) => tint,
                  detail: (_) => const Text('合成详情'),
                ),
              ),
            ),
          ),
        ),
      );
      await tester.pumpAndSettle();
      final surfaces = tester
          .widgetList<Container>(find.byType(Container))
          .map((widget) => widget.decoration)
          .whereType<BoxDecoration>()
          .map((decoration) => decoration.color)
          .whereType<Color>()
          .toList();
      // 窄屏未选择行不会借用主强调色；文字透明度 .2 不参与底色计算。
      expect(
        surfaces.any(
          (color) =>
              color.r == tint.r &&
              color.g == tint.g &&
              color.b == tint.b &&
              (color.a - .11 * .4).abs() < .001,
        ),
        isTrue,
      );
      final stripe = tester.widget<DecoratedBox>(
        find.byKey(const ValueKey('order-color-band')),
      );
      final accent = (stripe.decoration as BoxDecoration).color!;
      expect(accent.r, tint.r);
      expect(accent.a, closeTo(.2, .001));
      await tester.tap(find.text('合成订单'));
      await tester.pump(const Duration(milliseconds: 250));
      await tester.pumpAndSettle();
      final detail = tester.widget<DecoratedBox>(
        find.byKey(const ValueKey('dense-detail-surface')),
      );
      final color = (detail.decoration as BoxDecoration).color!;
      expect(color.r, tint.r);
      expect(color.g, tint.g);
      expect(color.b, tint.b);
      expect(color.a, closeTo(.09 * .4, .001));
      expect(
        tester
            .getSize(find.byKey(const ValueKey('dense-detail-surface')))
            .height,
        lessThan(140),
      );
      expect(find.text('合成详情'), findsOneWidget);
      // 玩家已经进入详情时来回切换亮条，同一订单应保留详情元素、底色和尺寸。
      final detailFinder = find.byKey(const ValueKey('dense-detail-surface'));
      final originalElement = tester.element(detailFinder);
      final originalSize = tester.getSize(detailFinder);
      for (final enabled in [false, true]) {
        showBand.value = enabled;
        await tester.pumpAndSettle();
        expect(tester.element(detailFinder), same(originalElement));
        expect(tester.getSize(detailFinder), originalSize);
        final current = tester.widget<DecoratedBox>(detailFinder);
        expect((current.decoration as BoxDecoration).color, color);
        expect(
          find.byKey(const ValueKey('order-color-band')),
          enabled ? findsWidgets : findsNothing,
        );
      }
      expect(tester.takeException(), isNull);
    });
  }

  testWidgets('滚动中的首张订单不会因上一桌正文收拢或增长而偏移', (tester) async {
    tester.view.physicalSize = const Size(500, 700);
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);
    final height = ValueNotifier<double>(170);
    addTearDown(height.dispose);
    final orders = List.generate(18, (i) => {'id': i});
    await tester.pumpWidget(
      material.MaterialApp(
        home: FTheme(
          data: stewardTheme(dark: false, touch: false),
          child: ValueListenableBuilder<double>(
            valueListenable: height,
            builder: (_, firstHeight, _) => DenseListDetail(
              items: orders,
              identity: (o) => '桌${o['id']}',
              title: (o) => '订单${o['id']}',
              subtitle: (_) => '',
              itemTint: (_) => null,
              detail: (_) => const Text('详情'),
              summary: (o) => SizedBox(height: o['id'] == 0 ? firstHeight : 68),
            ),
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();
    final list = find.byType(ListView);
    final controller = tester.widget<ListView>(list).controller!;
    controller.jumpTo(241);
    await tester.pump();
    final key = find.byKey(const ValueKey('桌2'));
    final anchored = tester.getTopLeft(key);
    for (final value in [28.0, 150.0]) {
      height.value = value;
      await tester.pumpAndSettle();
      expect(tester.getTopLeft(key).dy, closeTo(anchored.dy, .01));
    }
    // 未分配真实订单色时保留中性底色，不显示亮色条。
    expect(find.byKey(const ValueKey('order-color-band')), findsNothing);
    expect(tester.takeException(), isNull);
  });
}
