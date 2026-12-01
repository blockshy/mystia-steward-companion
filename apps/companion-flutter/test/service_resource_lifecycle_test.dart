import 'package:flutter/widgets.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mystia_steward_companion/app/steward_app.dart';
import 'package:mystia_steward_companion/app/workbench_model.dart';
import 'package:mystia_steward_companion/ui/components.dart';

import '../tool/preview/rich_preview_workbench_model.dart';
import 'support/steward_test_fonts.dart';

/// 路由测试使用生产壳层、资源页生命周期及生产纯订单投影；只把 HTTP 替换为可控
/// 内存读取。订阅代次和迟到结果由模型模拟，真实 LiveWorkbenchModel 单飞与轮询
/// 另在 live_http_contract_test 通过隔离宿主验证，不把这里称为真实游戏验收。
class _RouteResourceModel extends RichPreviewWorkbenchModel {
  _RouteResourceModel({required super.desktop}) {
    localPreferences = {
      ...localPreferences,
      'lastPage': 3,
      'reduceMotion': true,
      'missionListModuleEnabled': true,
    };
  }

  final subscriptions = <String, Map<String, String>>{};
  final reads = <String>[];

  @override
  void activatePage(int index) => clearResourceSubscription();

  @override
  void clearResourceSubscription() {
    subscriptions.clear();
  }

  @override
  Future<void> readResource(
    String path, {
    Map<String, String> query = const {},
  }) async {
    subscriptions[path] = Map.of(query);
    reads.add(path);
    await super.readResource(path, query: query);
  }

  Future<void> pollSubscribedResources() async {
    for (final entry in subscriptions.entries.toList()) {
      await readResource(entry.key, query: entry.value);
    }
  }
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  WidgetController.hitTestWarningShouldBeFatal = true;
  setUpAll(loadPreferredStewardTestFont);

  for (final desktop in [true, false]) {
    testWidgets('${desktop ? 'Windows最窄' : 'Android'}从扩展切至经营和专注时仅保留当前页资源订阅', (
      tester,
    ) async {
      tester.view.devicePixelRatio = 1;
      tester.view.physicalSize = Size(desktop ? 627 : 390, 1000);
      addTearDown(tester.view.resetDevicePixelRatio);
      addTearDown(tester.view.resetPhysicalSize);
      final model = _RouteResourceModel(desktop: desktop);
      addTearDown(model.dispose);
      await tester.pumpWidget(
        ProviderScope(
          overrides: [workbenchProvider.overrideWithValue(model)],
          child: const StewardApp(),
        ),
      );
      await tester.pumpAndSettle();
      expect(model.resources.containsKey('/favorites'), isFalse);
      expect(
        model.subscriptions.keys,
        containsAll(['/missions/tracked', '/missions/available']),
      );

      await tester.tap(find.byKey(const ValueKey('nav-1')));
      await tester.pumpAndSettle();
      expect(model.subscriptions, isEmpty);
      final projected = records(model.serviceOrders['recommendations']).first;
      expect(projected['presentationPending'], isFalse);
      expect(object(projected['customer'])['id'], isNotNull);
      expect(
        object(projected['customer'])['id'],
        isNot(object(projected['order'])['runtimeGuestId']),
        reason: '生产 customer 目录身份和现场实例编号不得混用',
      );

      // 专注设置跟随子页订阅；隐藏专注后轮询即应结束。
      Finder tab(String value) => find.descendant(
        of: find.byType(WorkspaceTabs<String>),
        matching: find.text(value),
      );
      await tester.tap(tab('专注'));
      await tester.pumpAndSettle();
      expect(model.subscriptions.keys, orderedEquals(['/ui/focus-overlay']));
      await tester.tap(tab('稀客'));
      await tester.pumpAndSettle();
      expect(model.subscriptions, isEmpty);
      final beforeInactive = model.reads
          .where((path) => path == '/ui/focus-overlay')
          .length;
      await model.pollSubscribedResources();
      await tester.pumpAndSettle();
      expect(
        model.reads.where((path) => path == '/ui/focus-overlay').length,
        beforeInactive,
      );

      // 切至设置和扩展以后，不应继续轮询经营子页资源。
      await tester.tap(find.byKey(const ValueKey('nav-4')));
      await tester.pumpAndSettle();
      expect(model.subscriptions.containsKey('/favorites'), isFalse);
      expect(
        model.subscriptions.keys.toList(),
        desktop ? ['/local-api/config'] : <String>[],
      );
      await tester.tap(find.byKey(const ValueKey('nav-3')));
      await tester.pumpAndSettle();
      expect(
        model.subscriptions.keys,
        containsAll(['/missions/tracked', '/missions/available']),
      );
      expect(model.subscriptions.containsKey('/local-api/config'), isFalse);
      expect(tester.takeException(), isNull);
    });
  }
}
