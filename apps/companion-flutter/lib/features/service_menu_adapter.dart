import '../app/workbench_model.dart';
import '../ui/entity_image.dart';
import '../ui/menu_item_content.dart';
import 'menu_recipe_media.dart';

/// 客人图片与点单方式是两套身份。普通订单可以来自猯藏复制的稀客，必须消费宿主在
/// 主线程核对真实 GuestBase 派生类型后给出的命名空间和 ID；缺失时不能按裸数字补普客图。
/// 稀客订单原有 guestId 已由宿主规范化，可继续使用；runtimeGuestId 始终不是图片目录键。
({EntityImageKind kind, int? id}) serviceGuestImage(
  DataMap order, {
  required bool rare,
}) {
  final kind = switch (order['guestImageKind']) {
    'rare-guest' => EntityImageKind.rareGuest,
    'normal-group' => EntityImageKind.normalGroup,
    _ => null,
  };
  if (kind != null) {
    return (kind: kind, id: entityImageId(order['guestImageId']));
  }
  // 显式无效字段也不能落回旧 ID；只有真实稀客订单且未携带新字段时沿用既有规范身份。
  return (
    kind: rare ? EntityImageKind.rareGuest : EntityImageKind.normalGroup,
    id: rare && !order.containsKey('guestImageKind')
        ? entityImageId(order['guestId'])
        : null,
  );
}

/// 经营投影到纯展示模型的适配层。只按明确字段做格式化和目录联结，不执行评分、
/// 预算计算、料理替换或酒水挑选；调用者必须把同一个executionPlan的两半一起传入。
MenuItemView serviceFoodView(
  WorkbenchModel model,
  DataMap food, {
  bool normal = false,
  DataMap? plan,
  bool showCookTime = true,
}) {
  final entity = object(food['recipe']);
  final specialProduct = food['productKind'] == 'dark-cuisine';
  final production = specialProduct ? object(food['productionRecipe']) : entity;
  final recipe = normal ? food : entity;
  final names = recipe[normal ? 'baseIngredientNames' : 'ingredients'];
  // 普客FoodDetail的名称、厨具、基础材料在外层，但标价只在recipe实体中。
  // 缺少目录时C#用空baseIngredientNames回退；此时空集合不等于真实无基础材料。
  final ingredientsKnown = !(normal && entity.isEmpty && values(names).isEmpty);
  final extras = food['extraIngredients'];
  final stock = menuIngredientQuantities(model);
  final recipeKey = !normal || entityImageId(food['foodId']) == entity['id']
      ? menuRecipeMediaKey(model, production)
      : null;
  return MenuItemView(
    kind: MenuItemKind.food,
    preparedSupply: specialProduct && food['supplySource'] == 'stored',
    productionRecipeName: specialProduct && food['supplySource'] != 'stored'
        ? label(production['name'], '待确认基底')
        : null,
    productionRecipeId: specialProduct ? entityImageId(production['id']) : null,
    entityId: entityImageId(normal ? food['foodId'] : entity['id']),
    cookerId: menuRecipeCookerImage(model, recipeKey),
    cookerModelId: entityImageId((plan ?? food)['cookerModelId']),
    name: label(recipe['name'], '待确认料理'),
    cooker: serviceCookerLabel(
      plan ?? food,
      label(recipe[normal ? 'cookerName' : 'cooker'], '厨具未知'),
      showCookTime: showCookTime,
    ),
    ingredients: menuRecipeIngredientImages(
      model,
      ingredientsKnown ? _ingredients(model, names, stock) : null,
      recipeKey,
      stock,
    ),
    extras: _ingredients(model, extras, stock),
    facts: [
      if (entity['price'] != null) MenuItemFact('标价', label(entity['price'])),
      if (food['baseCost'] != null)
        MenuItemFact('基础成本', label(food['baseCost'])),
      if (food['extraCost'] != null)
        MenuItemFact('加料成本', label(food['extraCost'])),
    ],
    activeTags: _strings(food['activeTags']),
    summaryTagLabel: '生效',
    summaryTags: _strings(food['activeTags']),
    suppressedTags: _strings(food['suppressedTags']),
    targetTags: _strings(food['targetTags']),
  );
}

/// 普客的较早协议可能只附带执行菜酒的目录实体。只有各自编号与执行目标完全吻合、
/// 两个标价都有效时才相加。显示的合计不参与预算判定，也不会从原单或同名实体取价。
Object? serviceNormalPairPrice(DataMap item, WorkbenchModel model) {
  if (item['estimatedPrice'] != null) return item['estimatedPrice'];
  final food = object(item['executionFood']),
      drink = object(item['executionBeverage']);
  num? price(
    DataMap target,
    String idKey,
    String entityKey,
    String catalogKey,
  ) {
    final id = target[idKey];
    if (id is! int) return null;
    final embedded = object(target[entityKey]);
    bool matches(DataMap entry) =>
        entry['id'] == id &&
        (idKey != 'foodId' ||
            target['recipeId'] == null ||
            target['recipeId'] == entry['recipeId']);
    num? amount(Object? value) =>
        value is num && value.isFinite && value >= 0 ? value : null;
    if (embedded.isNotEmpty) {
      if (!matches(embedded)) return null;
      final result = amount(embedded['price']);
      if (result != null) return result;
    }
    // 无嵌套价格时仍可读取当前已绑定的真实目录，歧义和缺失保持未知。
    if (model.catalog['source'] != 'runtime') return null;
    final candidates = records(model.catalog[catalogKey])
        .where(matches)
        .take(2)
        .toList();
    return candidates.length == 1 ? amount(candidates.single['price']) : null;
  }

  final foodPrice = price(food, 'foodId', 'recipe', 'recipes');
  final drinkPrice = price(drink, 'beverageId', 'beverage', 'beverages');
  return foodPrice == null || drinkPrice == null
      ? null
      : foodPrice + drinkPrice;
}

/// 酒水使用本方案携带的实体ID读取观测库存，绝不从独立beverages候选列表补首项。
MenuItemView serviceBeverageView(
  WorkbenchModel model,
  DataMap beverage, {
  bool normal = false,
}) {
  final entity = object(beverage['beverage']);
  final drink = normal ? beverage : entity;
  final id = drink[normal ? 'beverageId' : 'id'];
  return MenuItemView(
    kind: MenuItemKind.beverage,
    entityId: entityImageId(id),
    name: label(drink['name'], '待确认酒水'),
    stock: menuStockText(
      id is int && id >= 0
          ? object(model.runtime['ownedBeverageQty'])['$id']
          : null,
    ),
    facts: [
      // 普客BeverageDetail同样只在嵌套实体保存标价，不从展示外层猜测价格。
      if (entity['price'] != null) MenuItemFact('标价', label(entity['price'])),
    ],
    activeTags: _strings(beverage['activeTags']),
    summaryTagLabel: '生效',
    summaryTags: _strings(beverage['activeTags']),
    suppressedTags: _strings(beverage['suppressedTags']),
  );
}

List<String> _strings(Object? value) =>
    values(value).map((entry) => label(entry)).toList(growable: false);

/// 仅名称的基础材料只能在目录名称唯一时补ID；显式ID优先，名称冲突不能取第一项。
/// 使用List保留重复材料；未知集合保持null，不能误报“不加料”。
List<MenuIngredientView>? _ingredients(
  WorkbenchModel model,
  Object? input,
  DataMap stock,
) {
  if (input is! List) return null;
  return [
    for (final raw in input)
      (() {
        final item = object(raw);
        final name = raw is Map
            ? label(item['name'], '材料未知')
            : label(raw, '材料未知');
        Object? id = item['id'];
        if (id == null && model.catalog['isComplete'] != false) {
          final matches = model
              .catalogItems('ingredients')
              .where((entry) => entry['name'] == name)
              .map((entry) => entry['id'])
              .whereType<int>()
              .where((value) => value >= 0)
              .toSet();
          if (matches.length == 1) id = matches.single;
        }
        return MenuIngredientView(
          name,
          // 名称唯一联结仅沿用既有库存展示；图片必须来自原对象的显式 ID。
          entityId: entityImageId(item['id']),
          stock: menuIngredientStock(stock, id),
        );
      })(),
  ];
}
