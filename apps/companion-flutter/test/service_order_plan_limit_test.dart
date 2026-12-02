import 'package:flutter/rendering.dart';
import 'package:flutter/services.dart';
import 'package:flutter/widgets.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:forui/forui.dart';
import 'package:material_ui/material_ui.dart' as material;
import 'package:mystia_steward_companion/app/workbench_model.dart';
import 'package:mystia_steward_companion/features/recommendations.dart';
import 'package:mystia_steward_companion/features/service.dart';
import 'package:mystia_steward_companion/ui/steward_theme.dart';

import 'support/fixture_model.dart';
import 'support/select_option.dart';

void main() {
  test('四页数量分别从1开始，仅专注的两项进入游戏内容镜像', () {
    for (final scope in PlanDisplayScope.values) {
      for (final key in serviceGroupLevels) {
        for (final (value, expected) in [
          (null, 1),
          ('3', 1),
          (2.5, 1),
          (0, 1),
          (9, 8),
          (6, 6),
        ]) {
          final preferences = <String, Object?>{
            'serviceDishLimit': 3,
            'serviceVariantLimit': 2,
            scope.preferenceKey(key): value,
          };
          for (final other in PlanDisplayScope.values) {
            expect(
              serviceGroupLimit(preferences, key, other),
              scope == other ? expected : 1,
            );
          }
          final content = gameFocusContentFromPreferences(preferences);
          expect(content[key], scope == PlanDisplayScope.focus ? expected : 1);
          expect(content['showStock'], true);
        }
      }
    }
  });

  /// 从各页面的真实入口进弹窗/内联设置，使用键盘逐格移动真实 FSlider，
  /// 随后观察重新打开控件时的值，同时核对辅助设备是否只写本机。
  for (final width in [320.0, 390.0]) {
    testWidgets('四个页面的滑条、保存、取消、离开再进入及专注库存开关 $width', (tester) async {
      final viewer = FixtureModel(desktop: false, orderCount: 0)
        ..authority = {};
      addTearDown(viewer.dispose);
      tester.view.devicePixelRatio = 1;
      tester.view.physicalSize = Size(width, 750);
      addTearDown(tester.view.resetDevicePixelRatio);
      addTearDown(tester.view.resetPhysicalSize);
      final theme = stewardTheme(dark: false, touch: true);
      Future<void> page({required bool recommendation}) async {
        await tester.pumpWidget(
          material.MaterialApp(
            localizationsDelegates: FLocalizations.localizationsDelegates,
            supportedLocales: FLocalizations.supportedLocales,
            theme: theme.toApproximateMaterialTheme(),
            builder: (context, child) => FTheme(
              data: theme,
              child: MediaQuery(
                data: MediaQuery.of(context)
                    .copyWith(textScaler: TextScaler.linear(1.5)),
                child: child!,
              ),
            ),
            home: ListenableBuilder(
              listenable: viewer,
              builder: (_, _) => recommendation
                  ? RecommendationsPage(viewer)
                  : ServicePage(viewer),
            ),
          ),
        );
        await tester.pumpAndSettle();
      }

      Finder setting(PlanDisplayScope scope, String key) =>
          find.byKey(ValueKey(scope.preferenceKey(key)));
      Future<void> move(PlanDisplayScope scope, String key, int steps) async {
        final slider = find.descendant(
          of: setting(scope, key),
          matching: find.byType(FSlider),
        );
        final title = find.descendant(
          of: setting(scope, key),
          matching: find.byKey(const ValueKey('setting-control-label')),
        );
        final titleText = tester.widget<Text>(title).data!;
        expect(titleText, key == 'dishLimit' ? '方案数' : '每套配方数');
        final paragraph = tester.renderObject<RenderParagraph>(
          find.descendant(of: title, matching: find.byType(RichText)),
        );
        final lines = paragraph.getBoxesForSelection(
          TextSelection(baseOffset: 0, extentOffset: titleText.length),
        );
        expect(
          lines.map((box) => box.top.round()).toSet(),
          hasLength(1),
          reason: '窄屏大字号的标题只占一行',
        );
        final value = find.descendant(
          of: setting(scope, key),
          matching: find.byKey(const ValueKey('integer-setting-value')),
        );
        final row = tester.getRect(title),
            number = tester.getRect(value),
            track = tester.getRect(slider);
        expect(number.center.dy, closeTo(row.center.dy, 5));
        expect(track.top, greaterThanOrEqualTo(number.bottom));
        expect(track.left, closeTo(row.left, 1));
        expect(track.right, closeTo(number.right, 1));
        await tester.ensureVisible(slider);
        final outline = find
            .descendant(of: slider, matching: find.byType(FFocusedOutline))
            .first;
        Focus.of(tester.element(outline)).requestFocus();
        await tester.pump();
        for (var i = 0; i < steps; i++) {
          await tester.sendKeyEvent(LogicalKeyboardKey.arrowRight);
          await tester.pump();
        }
      }

      Future<void> tap(Finder f) async {
        await tester.ensureVisible(f);
        await tester.tap(f);
        await tester.pumpAndSettle();
      }

      final button = find.byKey(const ValueKey('service-order-plan-limit'));
      Future<void> dialog(
        PlanDisplayScope scope,
        int steps, {
        bool save = true,
      }) async {
        await tap(button);
        expect(find.byType(FSlider), findsNWidgets(2));
        await move(scope, 'dishLimit', steps);
        await move(scope, 'variantLimit', steps);
        // 第二个滑块的键盘防抖还没有到期，立即确认也应保存最近的值。
        await tap(find.text(save ? '保存' : '取消'));
        expect(tester.takeException(), isNull);
      }

      await page(recommendation: false);
      await dialog(PlanDisplayScope.rare, 7, save: false);
      expect(
        serviceGroupLimit(
          viewer.localPreferences,
          'dishLimit',
          PlanDisplayScope.rare,
        ),
        1,
      );
      await dialog(PlanDisplayScope.rare, 7);
      await tap(find.text('普客').hitTestable());
      await dialog(PlanDisplayScope.normal, 5);
      await tap(find.text('专注').hitTestable());
      await tap(find.text('专注显示'));
      expect(button.hitTestable(), findsNothing);
      await move(PlanDisplayScope.focus, 'dishLimit', 3);
      await move(PlanDisplayScope.focus, 'variantLimit', 3);
      await tester.pump(const Duration(milliseconds: 250));
      await tester.pumpAndSettle();
      await tap(
        find.descendant(
          of: find.byKey(const ValueKey('serviceFocusShowStock')),
          matching: find.byType(FSwitch),
        ),
      );
      expect(
        gameFocusContentFromPreferences(viewer.localPreferences)['showStock'],
        false,
      );
      await page(recommendation: true);
      expect(button, findsNothing);
      await tap(find.text('稀客').hitTestable());
      await dialog(PlanDisplayScope.recommendation, 2);
      await chooseSelectOption(
        tester,
        'recommendation-result-category',
        '酒水参考',
      );
      expect(button, findsNothing);
      for (final (scope, value) in [
        (PlanDisplayScope.rare, 8),
        (PlanDisplayScope.normal, 6),
        (PlanDisplayScope.focus, 4),
        (PlanDisplayScope.recommendation, 3),
      ]) {
        for (final key in serviceGroupLevels) {
          expect(serviceGroupLimit(viewer.localPreferences, key, scope), value);
        }
      }
      await page(recommendation: false);
      await tap(button);
      expect(
        find.descendant(
          of: setting(PlanDisplayScope.rare, 'dishLimit'),
          matching: find.text('8'),
        ),
        findsOneWidget,
      );
      expect(tester.takeException(), isNull);
    });
  }
}
