import 'dart:convert';
import 'dart:io';
import 'dart:ui' as ui;

import 'package:crypto/crypto.dart';
import 'package:flutter/rendering.dart';

import 'package:flutter/services.dart';
import 'package:flutter/widgets.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mystia_steward_companion/app/steward_app.dart';
import 'package:mystia_steward_companion/app/workbench_model.dart';
import 'package:mystia_steward_companion/features/service.dart';
import 'package:mystia_steward_companion/features/service_order_content.dart';
import 'package:mystia_steward_companion/features/service_menu_adapter.dart';
import 'package:mystia_steward_companion/features/service_grouped_plans.dart';
import 'package:mystia_steward_companion/ui/components.dart';
import 'package:mystia_steward_companion/ui/entity_image.dart';
import 'package:mystia_steward_companion/ui/menu_item_content.dart';

import 'support/fixture_model.dart';
import 'support/service_group_fixture.dart';
import 'support/steward_test_fonts.dart';

/// 使用游戏/API的原始桌号0与7，不沿用历史UI夹具的一基编号。
/// 推荐料理和酒水来自同一个主方案，独立候选故意不同，防止展示层拼成错误搭配。
class _ServiceModel extends FixtureModel {
  @override
  int connectionVersion = 0;

  @override
  Future<void> resetOrder(
    String kind,
    String key, {
    required String expectedSessionId,
    required int expectedGeneration,
  }) async {
    writes.add((
      'reset',
      {'kind': kind, 'key': key},
      {'session': expectedSessionId, 'generation': expectedGeneration},
    ));
  }

  // 媒体依赖在生产中来自已验证的当前代次清单。编号特意与同名菜和厨具实例编号分离。
  @override
  final Map<String, DataMap> gameMediaRecipes = {
    '1:101': {'cookerType': 4},
    '2:102': {'cookerType': 2},
  };
  // 截图使用指定游戏缓存中的原始图片。常规 CI 跑合成夹具时保持为空，不依赖玩家文件。
  final _replayImages = <String, MemoryImage>{};

  @override
  ImageProvider<Object>? gameMediaImage(String namespace, int id) =>
      _replayImages['$namespace:$id'];

  /// 通过当前代次、清单摘要和逐图摘要绑定实机图标。只在显式提供回放输入时调用，
  /// 不把游戏图片复制进应用资源，也不使用中文名替代配方或厨具的身份。
  Future<void> loadReplayMedia(String cachePath, String catalogPath) async {
    final pointer = object(
      jsonDecode(await File('$cachePath/current.json').readAsString()),
    );
    final generation = pointer['generation'] as String;
    expect(generation, matches(RegExp(r'^[a-f0-9]{32}$')));
    final directory = '$cachePath/$generation';
    final bytes = await File('$directory/manifest.json').readAsBytes();
    expect(sha256.convert(bytes).toString(), pointer['manifestSha256']);
    final manifest = object(jsonDecode(utf8.decode(bytes)));
    expect(manifest['generation'], generation);
    gameMediaRecipes.clear();
    for (final recipe in records(manifest['recipes'])) {
      gameMediaRecipes['${recipe['foodId']}:${recipe['recipeId']}'] = recipe;
    }
    for (final item in records(manifest['items'])) {
      final kind = item['kind'], id = entityImageId(item['id']);
      expect(
        EntityImageKind.values.any((type) => type.namespace == kind),
        isTrue,
      );
      expect(id, isNotNull);
      final png = await File('$directory/$kind-$id.png').readAsBytes();
      expect(sha256.convert(png).toString(), item['sha256']);
      _replayImages['$kind:$id'] = MemoryImage(png);
    }
    catalog = object(jsonDecode(await File(catalogPath).readAsString()));
  }

  _ServiceModel({bool touch = false}) : super(desktop: !touch, orderCount: 0) {
    business = {
      'automation': {
        'rareDiagnostics': [
          {
            'orderKey': 'rare:7|991|1|2',
            'kind': 'rare',
            'colorOrderIdentity': order(7),
            'title': '雾雨魔理沙 · 桌 8',
            'stepLabel': '等待重试',
            'paused': true,
          },
        ],
        'normalDiagnostics': [
          {
            'orderKey': 'normal:0|100|200',
            'kind': 'normal',
            'colorOrderIdentity': order(0, rareGuest: false),
            'title': '桌 1 · 海鲜味噌汤',
            'stepLabel': '等待重试',
            'paused': true,
          },
        ],
      },
      'recommendations': {
        'recommendations': [
          for (final desk in [0, 7]) rare(desk),
        ],
        'normalOrderDetailPlans': [
          for (final desk in [0, 7])
            {
              'order': order(desk, rareGuest: false),
              'originalFood': {'foodId': 71, 'name': '饭团'},
              'originalBeverage': {'beverageId': 72, 'name': '绿茶'},
              'executionFood': {
                'foodId': 73,
                'name': '海鲜味噌汤',
                'cookerName': '煮锅',
                'baseIngredientNames': ['豆腐', '海苔'],
                'extraIngredients': [
                  {'id': 2, 'name': '蘑菇'},
                ],
                'activeTags': ['鲜'],
                'targetTags': ['家常'],
                'suppressedTags': ['重油'],
              },
              'executionBeverage': {
                'name': '冰山毛玉冻柠',
                'beverageId': 3,
                'activeTags': ['无酒精'],
                'suppressedTags': ['高酒精'],
              },
              'usesSpecialExecution': true,
              'hasExecutionOverride': true,
              'executionReason': '按特殊经营规则替换',
              'selectionMessage': '当前库存满足主方案',
            },
        ],
      },
    };
  }

  static DataMap order(int desk, {bool rareGuest = true}) => {
    'deskCode': desk,
    'guestName': rareGuest
        ? (desk == 0 ? '博丽灵梦' : '雾雨魔理沙')
        : (desk == 0 ? '人类村民' : '妖精'),
    'traceId': '${rareGuest ? 'rare' : 'normal'}-$desk',
    'orderLifecycleSequence': 1,
    if (!rareGuest) 'orderKey': 'ptr:${desk + 1}',
    'runtimeGuestId': 991,
    'foodTagId': 1,
    'beverageTagId': 2,
    'foodTag': '清淡',
    'beverageTag': '无酒精',
  };

  static DataMap rare(int desk) => {
    'order': order(desk),
    'executionPlans': [
      {
        'bucket': 'complete',
        'food': {
          'recipe': {
            'name': '海鲜味噌汤',
            'cooker': '煮锅',
            'ingredients': ['豆腐', '海苔'],
          },
          'extraIngredients': [
            {'id': 2, 'name': '蘑菇'},
          ],
          'activeTags': ['鲜'],
          'suppressedTags': ['重油'],
          'meetsRequiredFood': true,
        },
        'beverage': {
          'beverage': {'id': 3, 'name': '冰山毛玉冻柠'},
          'activeTags': ['无酒精'],
          'meetsRequiredBeverage': true,
        },
      },
    ],
    'beverages': [
      {
        'beverage': {'name': '不属于主方案的候选酒水'},
      },
    ],
  };
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  WidgetController.hitTestWarningShouldBeFatal = true;
  test('续单加成按百分点显示，未知、零与没有待制作的锅可区分', () {
    String? amount(Object? value) => serviceReorderContribution({
      'cookerModelId': 0,
      'reorderChanceContribution': value,
    });
    expect(amount(.30), '首选厨具续单加成 · +30 个百分点');
    expect(amount(-.125), '首选厨具续单加成 · −12.5 个百分点');
    expect(amount(0), '首选厨具续单加成 · 0 个百分点');
    expect(amount(null), '首选厨具续单加成 · 未知');
    expect(amount(double.nan), '首选厨具续单加成 · 未知');
    expect(serviceReorderContribution({}), isNull);
    for (final source in ['stored', 'served']) {
      expect(
        serviceReorderContribution({
          'supplySource': source,
          'cookerModelId': 0,
        }),
        isNull,
      );
    }
  });
  setUpAll(() async {
    if (Platform.environment['MYSTIA_GROUP_REPLAY'] != null) {
      await loadPreferredStewardTestFont();
      await (FontLoader('packages/forui_lucide/ForuiLucideIcons')..addFont(
            rootBundle.load('packages/forui_lucide/assets/lucide.ttf'),
          ))
          .load();
    }
    final font = Platform.environment['MYSTIA_UI_FONT'];
    if (font != null) {
      final bytes = await File(font).readAsBytes();
      await (FontLoader(
        'Microsoft YaHei',
      )..addFont(Future.value(ByteData.sublistView(bytes)))).load();
    }
  });

  Future<void> open(
    WidgetTester tester,
    _ServiceModel model, {
    double width = 1280,
    int scale = 100,
    GlobalKey? capture,
  }) async {
    tester.view.devicePixelRatio = 1;
    tester.view.physicalSize = Size(width, 920);
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);
    model.localPreferences = {
      ...model.localPreferences,
      'fontScalePercent': scale,
      'reduceMotion': true,
    };
    await tester.pumpWidget(
      RepaintBoundary(
        key: capture,
        child: ProviderScope(
          overrides: [workbenchProvider.overrideWithValue(model)],
          child: const StewardApp(),
        ),
      ),
    );
    await tester.pumpAndSettle();
  }

  Finder serviceText(String value) =>
      find.descendant(of: find.byType(ServicePage), matching: find.text(value));
  Finder orderRow(String kind, int desk) =>
      find.byKey(ValueKey('$kind-$desk:$desk:1'));

  for (final width in [320.0, 390.0, 1280.0]) {
    testWidgets('超预算出现与撤回均保持菜酒、合计、配方及卡片位置：$width', (tester) async {
      final model = _ServiceModel(touch: width < 640);
      addTearDown(model.dispose);
      final rare = records(model.recommendations['recommendations']).first;
      final plan = servicePlanFixture().first;
      rare['displayPlans'] = [plan];
      await open(tester, model, width: width, scale: width < 640 ? 150 : 100);
      final card = orderRow('rare', 0);
      Finder value(String t) =>
          find.descendant(of: card, matching: find.text(t));
      // 真实组件复用同一张订单卡；涵盖正常金额以及挤压窄屏的长小数，比较实际全局矩形。
      for (final price in [125, 123456789.5]) {
        final amount = '合计 $price';
        plan['estimatedPrice'] = price;
        plan.remove('overBudget');
        model.publish();
        await tester.pumpAndSettle();
        List<Rect> positions() => [
          for (final title in ['主料理1', '配酒1', amount, '配方'])
            tester.getRect(value(title)),
          tester.getRect(card),
        ];
        final before = positions();
        final excess = price - 1;
        plan['overBudget'] = excess;
        model.publish();
        await tester.pumpAndSettle();
        final notice = value('超预算 $excess');
        expect(notice, findsOneWidget);
        expect(positions(), before);
        final a = tester.getRect(value(amount)), n = tester.getRect(notice);
        expect(n.right, lessThan(a.left));
        expect(n.center.dy, closeTo(a.center.dy, 1));
        expect(tester.widget<Text>(notice).maxLines, 1);
        expect(tester.widget<Text>(value(amount)).softWrap, false);
        plan.remove('overBudget');
        model.publish();
        await tester.pumpAndSettle();
        expect(notice, findsNothing);
        expect(positions(), before);
        expect(tester.takeException(), isNull);
      }
    });
  }

  for (final width in [390.0, 640.0, 1280.0]) {
    testWidgets('普稀客按已发布方案顺序显示固定菜酒与独立合计：$width', (tester) async {
      final model = _ServiceModel(touch: width < 640);
      addTearDown(model.dispose);
      final rare = records(model.recommendations['recommendations']).first;
      final normal = records(model.recommendations['normalOrderDetailPlans'])
          .first;
      rare['displayPlans'] = servicePlanFixture();
      rare['budget'] = {'remainingBudget': 120, 'policy': 'block'};
      normal['displayPlans'] = servicePlanFixture();
      // 模拟同一方案的首选实物和原因。两种窗口均应采用 Worker 给出的实例名和评价，
      // 取图仍验证下文配方双键对应的类型，不能把实物编号混成媒体编号。
      for (final item in [rare, normal]) {
        final first = records(records(item['displayPlans']).first['variants'])
            .first;
        first['cookerDisplayName'] = '夜雀煮锅';
        first['cookerEvaluationReason'] = '夜雀按当前客人喜恶评价';
        first['predictedEvaluation'] = 4;
        final second = records(
          records(item['displayPlans']).first['variants'],
        )[1];
        second['cookerModelId'] = 25;
        second['reorderChanceContribution'] = .30;
      }
      for (final scope in [PlanDisplayScope.rare, PlanDisplayScope.normal]) {
        for (final level in serviceGroupLevels) {
          model.localPreferences[scope.preferenceKey(level)] = 2;
        }
      }
      object(normal['order'])['fund'] = 120;
      await open(tester, model, width: width, scale: 150);
      for (final kind in ['rare', 'normal']) {
        if (kind == 'normal') {
          await tester.tap(serviceText('普客'));
          await tester.pumpAndSettle();
        }
        final row = orderRow(kind, 0);
        Finder within(Finder owner, String t) =>
            find.descendant(of: owner, matching: find.text(t));
        expect(within(row, '方案1'), findsOneWidget);
        expect(within(row, '方案2'), findsOneWidget);
        expect(within(row, '方案3'), findsNothing);
        expect(within(row, '主料理1'), findsOneWidget);
        expect(within(row, '配酒1'), findsOneWidget);
        expect(within(row, '基础1 | 未知'), findsNWidgets(2));
        expect(within(row, '加料1-2 | 3'), findsNWidgets(2));
        expect(within(row, '配方1'), findsNWidgets(2));
        expect(within(row, '配方2'), findsNWidgets(2));
        expect(within(row, '合计 99'), findsOneWidget);
        expect(within(row, '合计 40'), findsOneWidget);
        expect(within(row, '首选'), findsNothing);
        expect(within(row, '酒水'), findsNothing);
        final cost = tester.getRect(within(row, '合计 99'));
        expect(
          cost.right,
          closeTo(tester.getRect(within(row, '合计 40')).right, .1),
        );
        expect(
          cost.bottom,
          lessThan(tester.getRect(within(row, '配方1').first).top),
        );
        expect(
          tester.getRect(within(row, '配酒1')).bottom,
          lessThan(tester.getRect(within(row, '配方1').first).top),
        );
        final secondMethod = find.ancestor(
          of: within(row, '加料1-2 | 3').first,
          matching: find.byType(MenuRecipeRow),
        );
        expect(within(secondMethod, '+'), findsOneWidget);
        expect(within(secondMethod, '基础配料1 | 3'), findsOneWidget);
        expect(within(secondMethod, '配酒1'), findsNothing);
        // 厨具图片只采纳确切的菜品与配方双键。缺目录的那道菜保留一般图标。
        final cookers = tester
            .widgetList<EntityImage>(
              find.descendant(of: row, matching: find.byType(EntityImage)),
            )
            .where((i) => i.kind == EntityImageKind.cooker)
            .map((i) => i.id);
        expect(cookers, [4, null]);
        if (width < 740) {
          final title = within(row, '主料理1');
          await tester.ensureVisible(title);
          await tester.tap(title);
          await tester.pumpAndSettle();
        }
        final detail = find.byKey(const ValueKey('dense-detail-surface'));
        final notes = within(detail, '搭配理由与预算');
        await tester.ensureVisible(notes);
        expect(within(detail, '配方2 · 首选厨具续单加成 · +30 个百分点'), findsOneWidget);
        expect(within(detail, '基础配料1 | 3'), findsNothing);
        if (width < 740) {
          final production = within(detail, '制作配方');
          await tester.ensureVisible(production);
          await tester.tap(production);
        }
        await tester.pumpAndSettle();
        expect(
          find.descendant(
            of: detail,
            matching: find.textContaining('预计评价 · 完美'),
          ),
          findsOneWidget,
        );
        expect(
          find.descendant(
            of: detail,
            matching: find.textContaining('夜雀按当前客人喜恶评价'),
          ),
          findsOneWidget,
        );
        expect(
          find.descendant(of: detail, matching: find.textContaining('理由2-2')),
          findsOneWidget,
        );
        expect(
          find.descendant(of: detail, matching: find.text('预算 120')),
          findsWidgets,
        );
        final scope = kind == 'rare'
            ? PlanDisplayScope.rare
            : PlanDisplayScope.normal;
        await model.updateLocal({
          for (final level in serviceGroupLevels) scope.preferenceKey(level): 1,
        });
        await tester.pumpAndSettle();
        expect(within(detail, '方案2'), findsNothing);
        expect(within(detail, '配方2'), findsNothing);
        expect(
          within(detail, '配酒1'),
          width < 740 ? findsOneWidget : findsNothing,
        );
        (kind == 'rare' ? rare : normal).remove('displayPlans');
        model.publish();
        await tester.pumpAndSettle();
        expect(within(detail, '配酒1'), findsNothing);
        if (width < 740) {
          final back = serviceText('返回列表');
          await tester.ensureVisible(back);
          await tester.tap(back);
          await tester.pumpAndSettle();
        }
        await model.updateLocal({
          for (final level in serviceGroupLevels) scope.preferenceKey(level): 2,
        });
        await tester.pumpAndSettle();
      }
      expect(tester.takeException(), isNull);
      expect(model.writes, isEmpty);
      await tester.pumpWidget(const SizedBox());
    });
  }

  testWidgets('稀客八套各八配方使用本页上限，过滤无效行后仍连续编号且稀疏库存可显示零', (tester) async {
    final model = _ServiceModel();
    addTearDown(model.dispose);
    final item = records(model.recommendations['recommendations']).first;
    final seed = servicePlanFixture().first;
    final method = records(seed['variants']).first;
    final candidates = [
      {'variants': <DataMap>[]},
      for (int dish = 1; dish <= 9; dish++)
        {
          ...seed,
          'foodId': dish,
          'variants': [
            for (int variant = 1; variant <= 9; variant++)
              {
                ...method,
                'extraIngredients': [
                  {'id': 32, 'name': '空库存材料'},
                ],
              },
          ],
        },
    ];
    item['displayPlans'] = candidates;
    model.catalog['ingredients'] = [
      {'id': 32, 'name': '空库存材料'},
    ];
    model.snapshot = {
      ...model.snapshot,
      'runtimeLoaded': true,
      'runtimeDataComplete': true,
      'recommendationState': {
        ...model.runtime,
        'availableIngredientIds': [2],
      },
    };
    for (final level in serviceGroupLevels) {
      model.localPreferences[PlanDisplayScope.rare.preferenceKey(level)] = 8;
    }
    await open(tester, model);
    final row = orderRow('rare', 0);
    Finder text(String value) =>
        find.descendant(of: row, matching: find.text(value));
    expect(text('方案8'), findsOneWidget);
    expect(text('配方8'), findsNWidgets(8));
    expect(text('方案9'), findsNothing);
    expect(text('配方9'), findsNothing);
    expect(text('空库存材料 | 0'), findsNWidgets(64));
    // 列表减少为一套一做法，即使偏好仍是 8，也必须以实际可见条数决定编号。
    item['displayPlans'] = [
      {
        ...seed,
        'variants': [method],
      },
    ];
    object(model.snapshot['recommendationState'])['inventoryReadReady'] = false;
    object(model.runtime['ownedIngredientQty'])['2'] = 99;
    model.publish();
    await tester.pumpAndSettle();
    expect(text('方案'), findsOneWidget);
    expect(text('配方'), findsOneWidget);
    expect(text('方案1'), findsNothing);
    expect(text('基础配料1 | 未知'), findsOneWidget);
    expect(text('基础配料1 | 99'), findsNothing);
    expect(tester.takeException(), isNull);
  });

  testWidgets('无分组普客原单在列表和专注共用业务确认的超预算金额', (tester) async {
    final model = _ServiceModel();
    addTearDown(model.dispose);
    final normal = records(model.recommendations['normalOrderDetailPlans'])
        .first;
    normal['estimatedPrice'] = 80;
    normal['overBudget'] = 50;
    // 收起稀客以便同一笔普客始终在专注页的可见区域，无需依赖滚动缓存。
    model.localPreferences['serviceFocusShowRare'] = false;
    await open(tester, model);
    for (final tab in ['普客', '专注']) {
      await tester.tap(serviceText(tab));
      await tester.pumpAndSettle();
      expect(find.text('合计 80'), findsWidgets);
      expect(find.text('超预算 50'), findsWidgets);
    }
    // 模拟收到同桌最新权威详情。即使合计仍然相同，也不能沿用先前一轮的超额。
    normal.remove('overBudget');
    model.publish();
    await tester.pumpAndSettle();
    expect(find.text('合计 80'), findsWidgets);
    expect(find.text('超预算 50'), findsNothing);
  });

  testWidgets('旧三层数据只采用第一份明确配对，不借后续酒水或材料补全', (tester) async {
    final model = _ServiceModel();
    addTearDown(model.dispose);
    final item = records(model.recommendations['recommendations']).first;
    final legacy = serviceGroupFixture();
    final valid = records(records(legacy.first['variants']).first['beverages'])
        .first;
    valid['estimatedPrice'] = 0;
    valid['overBudget'] = 3;
    item['displayGroups'] = legacy;
    await open(tester, model);
    final card = orderRow('rare', 0);
    Finder value(String t) => find.descendant(of: card, matching: find.text(t));
    expect(value('方案'), findsOneWidget);
    expect(value('配方'), findsOneWidget);
    expect(value('方案1'), findsNothing);
    expect(value('方案2'), findsNothing);
    expect(value('配方2'), findsNothing);
    expect(value('酒1-1-1'), findsOneWidget);
    expect(value('合计 0'), findsOneWidget);
    expect(value('超预算 3'), findsOneWidget);
    valid.remove('estimatedPrice');
    model.publish();
    await tester.pumpAndSettle();
    expect(value('合计未知'), findsOneWidget);
    expect(value('首选'), findsNothing);
  });

  test('普通单项只用明确成对标价或与执行身份匹配的实物价合计，缺失并非零', () {
    final model = _ServiceModel();
    addTearDown(model.dispose);
    final item = <String, Object?>{
      'executionFood': {
        'foodId': 103,
        'recipeId': 23,
        'recipe': {'id': 103, 'recipeId': 23, 'price': 0},
      },
      'executionBeverage': {
        'beverageId': 4,
        'beverage': {'id': 4, 'price': 17},
      },
      'originalFood': {'price': 220},
    };
    expect(serviceNormalPairPrice(item, model), 17);
    object(object(item['executionFood'])['recipe'])['recipeId'] = 19;
    expect(serviceNormalPairPrice(item, model), isNull);
    item['estimatedPrice'] = 0;
    expect(serviceNormalPairPrice(item, model), 0);
  });

  testWidgets('不同基底按配方编号绑定厨具图片，保温箱不继承制作材料', (tester) async {
    final model = _ServiceModel();
    addTearDown(model.dispose);
    final row = records(model.recommendations['recommendations']).first;
    final variants = records(serviceGroupFixture().first['variants']);
    final stored = {
      ...variants[0],
      'productKind': 'dark-cuisine',
      'supplySource': 'stored',
    };
    final prepared = {
      ...variants[1],
      'productKind': 'dark-cuisine',
      'supplySource': 'cook',
      'productionName': '制作基底',
      'productionId': 2,
      'productionRecipeId': 102,
      'cookerId': 500,
      'cooker': '基底厨具',
    };
    model.catalog['recipes'] = [
      {'id': 2, 'recipeId': 102, 'name': '制作基底'},
    ];
    // 同一成品与酒若制作来源不同，应收到两套方案，Flutter 按原方案身份显示。
    model.localPreferences[PlanDisplayScope.rare.preferenceKey('dishLimit')] =
        2;
    row['displayPlans'] = [
      for (final method in [stored, prepared])
        {
          'foodId': -1,
          'name': '黑暗料理',
          'beverage': {'id': 0, 'name': '绿茶'},
          'estimatedPrice': 20,
          'variants': [method],
        },
    ];
    await open(tester, model);
    final card = orderRow('rare', 0);
    final blocks = find.descendant(
      of: card,
      matching: find.byType(ServicePlanBlock),
    );
    expect(blocks, findsNWidgets(2));
    expect(
      find.descendant(of: blocks.first, matching: find.text('保温箱成品')),
      findsOneWidget,
    );
    expect(
      find.descendant(of: blocks.first, matching: find.byType(MenuRecipeRow)),
      findsNothing,
    );
    expect(
      find.descendant(of: blocks.last, matching: find.text('基底厨具')),
      findsOneWidget,
    );
    expect(
      find.descendant(of: blocks.last, matching: find.text('基础1 | 未知')),
      findsOneWidget,
    );
    Iterable<int?> cookerIds() => tester
        .widgetList<EntityImage>(
          find.descendant(of: card, matching: find.byType(EntityImage)),
        )
        .where((image) => image.kind == EntityImageKind.cooker)
        .map((image) => image.id);
    expect(cookerIds(), [2]);
    // 取不到精确的基底 Recipe.id 时，已知的基底 Food.id 和同名厨具均不足以选择游戏图片。
    prepared.remove('productionRecipeId');
    model.publish();
    await tester.pumpAndSettle();
    expect(cookerIds(), [null]);
    // 实物型号来自求解器，与基底配方是否在媒体索引中无关。0 也是有效型号；
    // 保温箱方案即使夹带旧型号也不能再画锅，与同数值的类型图不能混用。
    prepared['cookerModelId'] = 0;
    prepared['estimatedBaseCookSeconds'] = .01;
    stored['cookerModelId'] = 5001;
    model.publish();
    await tester.pumpAndSettle();
    expect(cookerIds(), isEmpty);
    expect(
      find.descendant(of: blocks.last, matching: find.text('基底厨具 | 约0.01秒')),
      findsOneWidget,
    );
    expect(
      tester
          .widgetList<EntityImage>(
            find.descendant(of: card, matching: find.byType(EntityImage)),
          )
          .where((image) => image.kind == EntityImageKind.cookerModel)
          .map((image) => image.id),
      [0],
    );
    stored['supplySource'] = 'served';
    model.publish();
    await tester.pumpAndSettle();
    expect(
      find.descendant(of: blocks.first, matching: find.text('已上桌')),
      findsOneWidget,
    );
    expect(
      find.descendant(of: blocks.first, matching: find.byType(MenuRecipeRow)),
      findsNothing,
    );
    expect(tester.takeException(), isNull);
  });

  // 可选实包证据使用离线 Worker 的原始经营结果，避开预览模型构造菜酒的路径。
  // 同一份输出同时经过窄屏、大字号及宽屏的正式经营列表、专注页和本机设置。
  final replayPath = Platform.environment['MYSTIA_GROUP_REPLAY'];
  final evidence = Platform.environment['MYSTIA_UI_EVIDENCE'];
  if (replayPath != null && evidence != null) {
    for (final width in [390.0, 1280.0]) {
      testWidgets('完整目录真实推荐渲染：$width', (tester) async {
        final model = _ServiceModel(touch: width < 640);
        // 默认截图沿用玩家初始值，也可显式取同一现场的多套方案供逐行对照。
        final displayCount =
            int.tryParse(Platform.environment['MYSTIA_UI_PLAN_LIMIT'] ?? '') ??
            1;
        for (final scope in PlanDisplayScope.values) {
          for (final level in serviceGroupLevels) {
            model.localPreferences[scope.preferenceKey(level)] = displayCount;
          }
        }
        Future<void> loadStock(String field) async {
          final path = Platform.environment[field];
          // 各个样本来自不同经营，必须读取该样本自己的库存。没有真实输入时保留未知。
          final observed = path == null
              ? <String, Object?>{}
              : object(
                  jsonDecode(
                    await tester.runAsync(() => File(path).readAsString()) ??
                        '{}',
                  ),
                );
          model.snapshot = {
            ...model.snapshot,
            'recommendationState': observed['recommendationState'] ?? observed,
            'runtimeLoaded': observed['runtimeLoaded'],
            'runtimeDataComplete': observed['runtimeDataComplete'],
          };
          model.publish();
        }

        await loadStock('MYSTIA_UI_INVENTORY_SNAPSHOT');
        addTearDown(model.dispose);
        final raw = await tester.runAsync(() => File(replayPath).readAsBytes());
        final result = object(jsonDecode(utf8.decode(gzip.decode(raw!))));
        final cachePath = Platform.environment['MYSTIA_REPLAY_MEDIA'];
        if (cachePath != null) {
          await tester.runAsync(
            () => model.loadReplayMedia(
              cachePath,
              Platform.environment['MYSTIA_REPLAY_CATALOG']!,
            ),
          );
        }
        final normalPath = Platform.environment['MYSTIA_NORMAL_GROUP_REPLAY'];
        if (normalPath != null) {
          final bytes = await tester.runAsync(
            () => File(normalPath).readAsBytes(),
          );
          final normal = object(jsonDecode(utf8.decode(gzip.decode(bytes!))));
          result['normalOrderDetailPlans'] = normal['normalOrderDetailPlans'];
        }
        model.business = {...model.business, 'recommendations': result};
        final rows = records(result['recommendations']);
        final groups = records(rows.first['displayGroups']);
        expect(groups.length, greaterThan(1));
        final key = GlobalKey();
        await open(
          tester,
          model,
          width: width,
          scale: width < 640 ? 150 : 100,
          capture: key,
        );
        // 用预算 30 的真实订单核对标题。每套只采用一杯酒，显示的合价属于该做法与该杯酒。
        // 同一输入给旧客户端的候选树可能包含多杯酒，不能据此重建或替换本次游戏输出。
        if (Platform.environment['MYSTIA_UI_BUDGET_CASE'] == '1') {
          final first = records(rows.first['displayPlans']).first;
          expect(first['name'], '炒肉丝');
          expect(object(first['beverage'])['name'], '果味High Ball');
          expect(first['estimatedPrice'], 27);
          expect(serviceText(displayCount == 1 ? '方案' : '方案1'), findsWidgets);
          expect(serviceText('首选'), findsNothing);
        }
        Future<void> capture(String name) async {
          expect(tester.takeException(), isNull);
          if (cachePath != null) {
            // 仅检查当前页面真实用到的厨具。预解码相同的 ResizeImage，让异步图片在
            // FakeAsync 的截图前完成首帧，避免把缺图占位符误记为真实 Sprite。
            final cookers = find.byWidgetPredicate(
              (widget) =>
                  widget is EntityImage &&
                  widget.kind == EntityImageKind.cooker,
            );
            expect(cookers, findsWidgets);
            for (final node in cookers.evaluate()) {
              final cooker = node.widget as EntityImage;
              expect(cooker.id, isNotNull);
              expect(model.gameMediaImage('cooker', cooker.id!), isNotNull);
            }
            final images = tester
                .widgetList<Image>(find.byType(Image))
                .map((widget) => widget.image)
                .toList();
            await tester.runAsync(
              () => Future.wait(
                images.map(
                  (provider) => precacheImage(provider, key.currentContext!),
                ),
              ),
            );
            await tester.pumpAndSettle();
          }
          await tester.runAsync(() async {
            final image =
                await (key.currentContext!.findRenderObject()!
                        as RenderRepaintBoundary)
                    .toImage();
            final bytes = await image.toByteData(
              format: ui.ImageByteFormat.png,
            );
            await Directory(evidence).create(recursive: true);
            await File('$evidence/$name-${width.toInt()}.png')
                .writeAsBytes(bytes!.buffer.asUint8List());
            image.dispose();
          });
        }

        expect(serviceText(groups.first['name'] as String), findsWidgets);
        await capture('rare');
        if (normalPath != null) {
          await loadStock('MYSTIA_UI_NORMAL_INVENTORY_SNAPSHOT');
          await tester.tap(serviceText('普客'));
          await tester.pumpAndSettle();
          final normal = records(result['normalOrderDetailPlans']).first;
          final dishes = records(normal['displayPlans']);
          expect(dishes.length, greaterThan(1));
          expect(
            serviceText(dishes[displayCount > 1 ? 1 : 0]['name'] as String),
            findsWidgets,
          );
          await capture('normal');
        }
        await loadStock('MYSTIA_UI_INVENTORY_SNAPSHOT');
        await tester.tap(serviceText('专注'));
        await tester.pumpAndSettle();
        expect(serviceText(groups.first['name'] as String), findsWidgets);
        await capture('focus');
        final pagePath = Platform.environment['MYSTIA_REPLAY_PAGE_RESULT'];
        if (pagePath != null) {
          final bytes = await tester.runAsync(
            () => File(pagePath).readAsBytes(),
          );
          model.pageResult = object(
            jsonDecode(utf8.decode(gzip.decode(bytes!))),
          );
          model.snapshot = {
            ...model.snapshot,
            'nightBusiness': {...model.night, 'place': '妖怪兽道'},
          };
          model.publish();
          await tester.tap(find.byKey(const ValueKey('nav-2')));
          await tester.pumpAndSettle();
          final firstRecipe = object(
            records(model.pageResult['recipes']).first['recipe'],
          );
          expect(find.text(firstRecipe['name']! as String), findsWidgets);
          await capture('recommendation');
          // 使用实际手动查询的返回值走正常的稀客页签；与没有桌位预算的查询身份一致。
          // 不能把经营订单的结果填进手动试配界面来代替这一条入口的截图验证。
          final manualPath = Platform.environment['MYSTIA_MANUAL_PLAN_RESULT'];
          if (manualPath != null) {
            await loadStock('MYSTIA_UI_MANUAL_INVENTORY_SNAPSHOT');
            final bytes = await tester.runAsync(
              () => File(manualPath).readAsBytes(),
            );
            final payload = object(
              jsonDecode(utf8.decode(gzip.decode(bytes!))),
            );
            model.pageResult = object(payload['result']);
            model.publish();
            await tester.tap(find.text('稀客').hitTestable());
            await tester.pumpAndSettle();
            final dish = records(model.pageResult['displayPlans']).first;
            expect(find.text(dish['name']! as String), findsWidgets);
            expect(find.text('完整方案'), findsOneWidget);
            await capture('manual-rare');
          }
        }
      });
    }
  }

  Finder filter() => find.descendant(
    of: find.byWidgetPredicate(
      (widget) => widget is StewardField && widget.title == '筛选客人或桌号',
    ),
    matching: find.byType(EditableText),
  );

  Finder orderTag(Finder owner, String text, OrderTagKind kind) =>
      find.descendant(
        of: owner,
        matching: find.byWidgetPredicate(
          (widget) =>
              widget is OrderTag && widget.text == text && widget.kind == kind,
        ),
      );

  for (final width in [1280.0, 640.0, 390.0]) {
    for (final scale in [100, 150]) {
      testWidgets('稀客外层点单料理酒水及普客桌号可见：$width px / $scale%', (tester) async {
        final model = _ServiceModel(touch: width < 640);
        addTearDown(model.dispose);
        for (final item in records(model.recommendations['recommendations'])) {
          object(item['order'])['hasServedFood'] = false;
          object(item['order'])['hasServedBeverage'] = true;
        }
        await open(tester, model, width: width, scale: scale);
        expect(serviceText('1 桌 · 博丽灵梦'), findsOneWidget);
        expect(serviceText('0 桌 · 博丽灵梦'), findsNothing);
        final listScroll = find
            .descendant(
              of: find
                  .descendant(
                    of: find.byType(ServicePage),
                    matching: find.byType(ListView),
                  )
                  .first,
              matching: find.byType(Scrollable),
            )
            .first;
        for (final desk in [0, 7]) {
          final row = orderRow('rare', desk);
          // 大字号长卡片下ListView只创建视口附近的行；通过真实滚动触达下一桌，
          // 不要求屏外行预先创建，也不能把关闭惰性加载当作可浏览性的修复。
          if (row.evaluate().isEmpty) {
            await tester.scrollUntilVisible(row, 250, scrollable: listScroll);
            await tester.pumpAndSettle();
          }
          expect(
            find.descendant(
              of: row,
              matching: find.text(desk == 0 ? '1 桌 · 博丽灵梦' : '8 桌 · 雾雨魔理沙'),
            ),
            findsOneWidget,
          );
          final rowRect = tester.getRect(row);
          final heading = find.descendant(
            of: row,
            matching: find.byType(ServiceOrderHeading),
          );
          final headingTitle = find.descendant(
            of: heading,
            matching: find.text(desk == 0 ? '1 桌 · 博丽灵梦' : '8 桌 · 雾雨魔理沙'),
          );
          final served = find.descendant(
            of: heading,
            matching: find.text('已有酒水'),
          );
          expect(served, findsOneWidget);
          expect(
            tester.getRect(served).left,
            greaterThan(tester.getRect(headingTitle).right),
          );
          expect(
            tester.getRect(served).right,
            lessThanOrEqualTo(rowRect.right),
          );
          // 进度属于标题右列，不在配方摘要底部再复制一遍。
          expect(
            find.descendant(
              of: find.descendant(
                of: row,
                matching: find.byType(ServiceOrderSummary),
              ),
              matching: find.text('已有酒水'),
            ),
            findsNothing,
          );
          for (final text in [
            '料理：清淡',
            '酒水：无酒精',
            '海鲜味噌汤',
            '煮锅',
            '豆腐 | 未知',
            '海苔 | 未知',
            '蘑菇 | 3',
            '冰山毛玉冻柠',
          ]) {
            final line = find.descendant(of: row, matching: find.text(text));
            expect(line, findsOneWidget);
            final rect = tester.getRect(line);
            // 摘要随内容自然增高并可滚动，不给尾部酒水或配方设总行数截断。
            expect(rect.top, greaterThanOrEqualTo(rowRect.top));
            expect(rect.bottom, lessThanOrEqualTo(rowRect.bottom));
            expect(rect.right, lessThanOrEqualTo(rowRect.right));
          }
          final beverage = find.descendant(
            of: row,
            matching: find.text('冰山毛玉冻柠'),
          );
          await tester.ensureVisible(beverage);
          await tester.pumpAndSettle();
          expect(beverage.hitTestable(), findsOneWidget);
        }
        expect(serviceText('不属于主方案的候选酒水'), findsNothing);
        await tester.tap(serviceText('普客'));
        await tester.pumpAndSettle();
        expect(serviceText('1 桌 · 人类村民'), findsOneWidget);
        // 大字号下首张完整卡片可能已超过首屏，第二张由ListView按需构建。
        // 先通过实际列表滚动使其进入视口，不能假定屏外条目始终存在于元素树。
        final serviceList = find
            .descendant(
              of: find.byType(ServicePage),
              matching: find.byType(ListView),
            )
            .first;
        await tester.scrollUntilVisible(
          serviceText('8 桌 · 妖精'),
          240,
          scrollable: find
              .descendant(of: serviceList, matching: find.byType(Scrollable))
              .first,
        );
        await tester.pumpAndSettle();
        expect(serviceText('8 桌 · 妖精'), findsOneWidget);
        if (width == 1280) {
          expect(serviceText('人类村民 · 1 桌'), findsOneWidget);
          // 外层材料与库存不再截断，150%字号时第二张卡片可低于首屏；通过真实滚动
          // 到达该卡片再选择，不能用关闭命中检查掩盖用户无法点击的问题。
          await tester.ensureVisible(orderRow('normal', 7));
          await tester.pumpAndSettle();
          await tester.tap(orderRow('normal', 7));
          await tester.pumpAndSettle();
          expect(serviceText('妖精 · 8 桌'), findsOneWidget);
        }
        expect(tester.takeException(), isNull);
        await tester.pumpWidget(const SizedBox());
      });
    }
  }

  testWidgets('按显示桌号筛选订单，同单内展开诊断并用独立动作键重试', (tester) async {
    final model = _ServiceModel();
    addTearDown(model.dispose);
    await open(tester, model);
    for (final kind in ['稀客', '普客']) {
      await tester.tap(serviceText(kind));
      await tester.enterText(filter(), '8');
      await tester.pumpAndSettle();
      expect(orderRow(kind == '稀客' ? 'rare' : 'normal', 7), findsOneWidget);
      expect(orderRow(kind == '稀客' ? 'rare' : 'normal', 0), findsNothing);
      await tester.enterText(filter(), '7');
      await tester.pumpAndSettle();
      expect(find.byType(DenseListDetail).first, findsOneWidget);
      expect(orderRow(kind == '稀客' ? 'rare' : 'normal', 7), findsNothing);
      await tester.enterText(filter(), '1');
      await tester.pumpAndSettle();
      expect(orderRow(kind == '稀客' ? 'rare' : 'normal', 0), findsOneWidget);
    }
    expect(
      find.descendant(
        of: orderRow('normal', 0),
        matching: find.text('自动化 · 已暂停 · 等待重试'),
      ),
      findsNothing,
    );
    await tester.enterText(filter(), '8');
    await tester.tap(serviceText('稀客'));
    await tester.pumpAndSettle();
    expect(
      find.descendant(
        of: orderRow('rare', 7),
        matching: find.text('自动化 · 已暂停 · 等待重试'),
      ),
      findsNothing,
    );
    await tester.tap(serviceText('自动化状态'));
    await tester.pumpAndSettle();
    expect(serviceText('当前阶段'), findsOneWidget);
    expect(serviceText('等待重试'), findsOneWidget);
    expect(find.textContaining('自动化 · '), findsNothing);
    await tester.ensureVisible(serviceText('重试暂停订单'));
    await tester.tap(serviceText('重试暂停订单'));
    await tester.pumpAndSettle();
    final retry = model.writes.single;
    expect(retry.$1, 'retry');
    expect(retry.$2, {'kind': 'rare', 'key': 'rare:7|991|1|2'});
    expect(retry.$3, isNull);
    expect(tester.takeException(), isNull);
    await tester.pumpWidget(const SizedBox());
  });

  testWidgets('订单内重置重验同场生命周期，旧确认和上次回执都不能修改换客后的订单', (tester) async {
    final model = _ServiceModel();
    addTearDown(model.dispose);
    model.snapshot['automationSessionId'] = '本场测试';
    model.snapshot['nightBusinessGeneration'] = 7;
    final diagnostic = records(model.automation['normalDiagnostics']).single;
    diagnostic['canReset'] = true;
    await open(tester, model);
    await tester.tap(serviceText('普客'));
    await tester.pumpAndSettle();
    Future<void> openReset() async {
      await tester.tap(serviceText('自动化状态'));
      await tester.pumpAndSettle();
      await tester.ensureVisible(serviceText('重置规划状态'));
      await tester.tap(serviceText('重置规划状态'));
      await tester.pumpAndSettle();
      expect(find.text('重置此订单的规划状态'), findsOneWidget);
    }

    await openReset();
    // 同桌、同名、同动作键；只改变生命周期，即使原地更新夹具 JSON 旧确认也应立即失效。
    final row = records(model.recommendations['normalOrderDetailPlans']).first;
    object(row['order'])['orderLifecycleSequence'] = 2;
    object(diagnostic['colorOrderIdentity'])['orderLifecycleSequence'] = 2;
    model.publish();
    await tester.pump();
    await tester.tap(find.text('确认'));
    await tester.pumpAndSettle();
    expect(model.writes, isEmpty);

    await openReset();
    await tester.tap(find.text('确认'));
    await tester.pumpAndSettle();
    final write = model.writes.single;
    expect(write.$1, 'reset');
    expect(write.$2, {'kind': 'normal', 'key': 'normal:0|100|200'});
    expect(write.$3, {'session': '本场测试', 'generation': 7});
    diagnostic['presentationDiagnosticReference'] = true;
    model.publish();
    await tester.pumpAndSettle();
    final reset = tester.widget<StewardButton>(
      find.widgetWithText(StewardButton, '重置规划状态'),
    );
    expect(reset.onPressed, isNull);
    expect(tester.takeException(), isNull);
    await tester.pumpWidget(const SizedBox());
  });

  testWidgets('窄屏无主方案仍外显阻断原因，不从独立候选伪造酒水', (tester) async {
    final model = _ServiceModel(touch: true);
    addTearDown(model.dispose);
    final item = records(model.recommendations['recommendations']).first;
    item['executionPlans'] = <DataMap>[];
    item['blockedMessages'] = ['所需食材不足，等待补充'];
    await open(tester, model, width: 390, scale: 150);
    final row = orderRow('rare', 0);
    final rowRect = tester.getRect(row);
    for (final text in ['料理：清淡', '酒水：无酒精', '暂无可执行主方案', '阻断 · 所需食材不足，等待补充']) {
      final line = find.descendant(of: row, matching: find.text(text));
      expect(line, findsOneWidget);
      expect(tester.getRect(line).bottom, lessThanOrEqualTo(rowRect.bottom));
      expect(tester.getRect(line).bottom, lessThan(920));
    }
    expect(serviceText('不属于主方案的候选酒水'), findsNothing);
    expect(tester.takeException(), isNull);
    await tester.pumpWidget(const SizedBox());
  });

  for (final desk in [0, 7]) {
    testWidgets('稀客详情显示${desk + 1}桌并移除旧捕获清除入口', (tester) async {
      final model = _ServiceModel();
      addTearDown(model.dispose);
      await open(tester, model);
      await tester.tap(orderRow('rare', desk));
      await tester.pumpAndSettle();
      final guest = desk == 0 ? '博丽灵梦' : '雾雨魔理沙';
      expect(serviceText('$guest · ${desk + 1} 桌'), findsOneWidget);
      expect(serviceText('清除此捕获缓存'), findsNothing);
      expect(model.writes, isEmpty);
      expect(tester.takeException(), isNull);
      await tester.pumpWidget(const SizedBox());
    });
  }

  testWidgets('外层共用菜品主体与彩色材料分组，普客原订单执行方案和送达状态清楚区分', (tester) async {
    final model = _ServiceModel();
    addTearDown(model.dispose);
    final normal = records(model.recommendations['normalOrderDetailPlans'])
        .first;
    normal['order'] = {
      ...object(normal['order']),
      'hasServedFood': false,
      'hasServedBeverage': true,
      'readyToEvaluate': true,
      'hasEvaluated': false,
      'canAutomate': false,
      'actionBlockReason': '特殊经营等待确认',
    };
    await open(tester, model);
    final rareRow = orderRow('rare', 0);
    for (final entry in {
      '豆腐 | 未知': OrderTagKind.ingredient,
      '蘑菇 | 3': OrderTagKind.extra,
      '煮锅': OrderTagKind.cooker,
      '料理：清淡': OrderTagKind.request,
    }.entries) {
      expect(orderTag(rareRow, entry.key, entry.value), findsOneWidget);
    }
    // 料理/酒水名称各出现一次，主体使用相同公共组件；不再为标题额外叠一层名称标签。
    final menuItems = tester
        .widgetList<MenuItemContent>(
          find.descendant(of: rareRow, matching: find.byType(MenuItemContent)),
        )
        .map((widget) => (widget.item.kind, widget.item.name))
        .toList();
    expect(menuItems, [
      (MenuItemKind.food, '海鲜味噌汤'),
      (MenuItemKind.beverage, '冰山毛玉冻柠'),
    ]);
    // 此夹具仅酒水有库存指标，料理未提供标价或成本；不能为缺失数值伪造指标行。
    expect(
      find.descendant(of: rareRow, matching: find.text('指标')),
      findsOneWidget,
    );
    expect(
      find.descendant(of: rareRow, matching: find.text('主方案')),
      findsNothing,
    );
    // 分隔线取代重复标题；第一条位于点单与料理之间，第二条只分隔同一plan的
    // 料理和酒水。校验实际几何顺序，避免只增加不可见Divider便宣称展示已修复。
    final dividers = find.descendant(
      of: rareRow,
      matching: find.byType(MenuItemDivider),
    );
    final bodies = find.descendant(
      of: rareRow,
      matching: find.byType(MenuItemContent),
    );
    expect(dividers, findsNWidgets(2));
    expect(
      tester.getRect(dividers.at(0)).bottom,
      lessThanOrEqualTo(tester.getRect(bodies.at(0)).top),
    );
    expect(
      tester.getRect(dividers.at(1)).top,
      greaterThanOrEqualTo(tester.getRect(bodies.at(0)).bottom),
    );
    expect(
      tester.getRect(dividers.at(1)).bottom,
      lessThanOrEqualTo(tester.getRect(bodies.at(1)).top),
    );
    expect(serviceText('主方案 · 完整满足'), findsNothing);
    expect(serviceText('完整满足'), findsOneWidget);
    expect(
      find.descendant(of: rareRow, matching: find.text('配方')),
      findsOneWidget,
    );
    expect(
      find.descendant(of: rareRow, matching: find.text('方案')),
      findsOneWidget,
    );
    await tester.tap(serviceText('普客'));
    await tester.pumpAndSettle();
    final row = orderRow('normal', 0);
    for (final text in ['原料理：饭团', '原酒水：绿茶', '执行方案', '待评价']) {
      expect(
        find.descendant(of: row, matching: find.text(text)),
        findsOneWidget,
      );
    }
    // 待评价是标题当前阶段；已知送达事实保留在提示/语义，不再追加第三个
    // 可换行标签挤动下方配方。即使夹具提供矛盾事实，也不能擅自更改原值。
    final heading = tester.widget<OrderHeading>(
      find.descendant(of: row, matching: find.byType(OrderHeading)),
    );
    expect(heading.statusDescription, contains('待送料理'));
    expect(heading.statusDescription, contains('已有酒水'));
    expect(heading.statusDescription, contains('待评价'));
    expect(heading.statusDescription, contains('暂不可自动处理'));
    final details = find.byWidgetPredicate(
      (widget) => widget is ServiceNormalPlanContent && widget.details,
    );
    for (final text in ['按特殊经营规则替换', '当前库存满足主方案', '已抵消 重油', '已抵消 高酒精']) {
      expect(
        find.descendant(of: details, matching: find.text(text)),
        findsOneWidget,
      );
    }
    // 目标改为独立字段前缀，仍核实标签属于目标组而不是其它生效/目录行。
    final targetGroup = find.descendant(
      of: details,
      matching: find.byWidgetPredicate(
        (widget) => widget is MenuTagGroup && widget.label == '目标',
      ),
    );
    expect(
      find.descendant(of: targetGroup, matching: find.text('家常')),
      findsOneWidget,
    );
    expect(serviceText('特殊经营等待确认'), findsOneWidget);
    final status = find.byWidgetPredicate(
      (widget) =>
          widget is ServiceOrderStatus && !widget.rare && widget.details,
    );
    // 桌面原单实体与图像只在外层；右侧仍可读到只属于该桌的执行规则与阻断原因。
    final originalTags = find.descendant(
      of: row,
      matching: find.byType(ServiceOriginalOrderTag),
    );
    final images = tester.widgetList<EntityImage>(
      find.descendant(of: originalTags, matching: find.byType(EntityImage)),
    );
    expect(images.map((image) => (image.kind, image.id)), [
      (EntityImageKind.food, 71),
      (EntityImageKind.beverage, 72),
    ]);
    expect(
      find.descendant(
        of: status,
        matching: find.byType(ServiceOriginalOrderTag),
      ),
      findsNothing,
    );
    final reason = find.descendant(of: status, matching: find.text('特殊经营等待确认'));
    expect(reason, findsOneWidget);
    expect(model.writes, isEmpty);
    expect(tester.takeException(), isNull);
  });

  testWidgets('外层库存明确标注且仅名称唯一时联结，未知负数不伪造零或配方用量', (tester) async {
    final model = _ServiceModel();
    addTearDown(model.dispose);
    model.catalog['ingredients'] = [
      {'id': 10, 'name': '豆腐'},
      {'id': 11, 'name': '豆腐'},
      {'id': 5, 'name': '海苔'},
      {'id': 2, 'name': '蘑菇'},
    ];
    object(model.snapshot['recommendationState'])['ownedIngredientQty'] = {
      '10': 99,
      '11': 4,
      '5': 0,
      '2': -1,
    };
    object(model.snapshot['recommendationState'])['ownedBeverageQty'] =
        <String, Object?>{};
    await open(tester, model);
    final detail = orderRow('rare', 0);
    for (final text in ['豆腐 | 未知', '海苔 | 0', '蘑菇 | 无限', '库存 未知']) {
      expect(
        find.descendant(of: detail, matching: find.text(text)),
        findsOneWidget,
      );
    }
    expect(find.textContaining('×'), findsNothing);
    expect(find.textContaining('库存 -1'), findsNothing);
    // -1 是服务端定义的无限库存；其他负数仍未知，两个类别均不能把它印成配方用量。
    object(model.snapshot['recommendationState'])['ownedIngredientQty'] = {
      '2': -2,
    };
    object(model.snapshot['recommendationState'])['ownedBeverageQty'] = {
      '3': -1,
    };
    model.publish();
    await tester.pumpAndSettle();
    expect(
      find.descendant(of: detail, matching: find.text('蘑菇 | 未知')),
      findsOneWidget,
    );
    expect(
      find.descendant(of: detail, matching: find.text('库存 无限')),
      findsOneWidget,
    );
    expect(find.textContaining('库存 -2'), findsNothing);
    expect(model.writes, isEmpty);
  });

  testWidgets('稀客预算直接展示服务端policy与overBudget，不在界面重算或以fund代替', (tester) async {
    final model = _ServiceModel();
    addTearDown(model.dispose);
    final item = records(model.recommendations['recommendations']).first;
    object(item['order'])['fund'] = 9999;
    await open(tester, model);
    for (final scenario in [
      (
        {
          'policy': 'warn',
          'estimatedPrice': 100,
          'remainingBudget': 500,
          'overBudget': 0,
          'willPayMoney': false,
        },
        '预估 100 · 当前不会付款',
      ),
      (
        {
          'policy': 'ignore',
          'estimatedPrice': 100,
          'remainingBudget': 500,
          'overBudget': 0,
          'willPayMoney': false,
        },
        '预估 100',
      ),
      (
        {
          'policy': 'block',
          'estimatedPrice': 100,
          'remainingBudget': 10,
          'overBudget': 0,
        },
        '预估 100 / 预算 10',
      ),
      (
        {
          'policy': 'warn',
          'estimatedPrice': 100,
          'remainingBudget': 10,
          'overBudget': 90,
        },
        '预估 100 · 超预算 90',
      ),
      (
        {
          'policy': 'ignore',
          'estimatedPrice': 100,
          'remainingBudget': 10,
          'overBudget': 90,
        },
        '预估 100',
      ),
      (
        {
          'policy': 'block',
          'estimatedPrice': 100,
          'remainingBudget': null,
          'overBudget': 0,
        },
        '预估 100 · 预算未知',
      ),
    ]) {
      item['budget'] = scenario.$1;
      model.publish();
      await tester.pumpAndSettle();
      expect(
        find.descendant(
          of: orderRow('rare', 0),
          matching: find.text(scenario.$2),
        ),
        findsOneWidget,
      );
    }
    // 标题随现场显示当前余额；下面方案的预算提示仍须逐项采用服务端判定的金额。
    expect(
      find.descendant(of: orderRow('rare', 0), matching: find.text('预算 9999')),
      findsOneWidget,
    );
    expect(
      find.descendant(
        of: find.byType(ServiceBudget),
        matching: find.textContaining('9999'),
      ),
      findsNothing,
    );
  });

  testWidgets('异常桌号保留负数哨兵或未知标记，不伪造成第一桌', (tester) async {
    final model = _ServiceModel();
    addTearDown(model.dispose);
    final items = records(model.recommendations['recommendations']);
    for (final value in <Object?>[-1, -9, null, '未知', 1.5]) {
      items[0]['order'] = {...object(items[0]['order']), 'deskCode': value};
      await open(tester, model);
      expect(serviceText('${label(value)} 桌 · 博丽灵梦'), findsOneWidget);
      expect(serviceText('1 桌 · 博丽灵梦'), findsNothing);
      expect(tester.takeException(), isNull);
      await tester.pumpWidget(const SizedBox());
    }
  });
}
