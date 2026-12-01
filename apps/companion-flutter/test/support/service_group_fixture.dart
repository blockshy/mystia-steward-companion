import 'package:mystia_steward_companion/app/workbench_model.dart';

/// 模拟 Worker 的有界配对树，包含独有酒、跨料理共享酒及非首选配方也可用的首选酒。
/// 两份基础料和两份重复加料分别检验连接符的位置与材料份数。
List<DataMap> serviceGroupFixture() => [
  for (var dish = 1; dish <= 3; dish++)
    {
      'name': '主料理$dish',
      'foodId': dish,
      'recipeId': 100 + dish,
      'variants': [
        for (var variant = 1; variant <= 3; variant++)
          {
            'cooker': '煮锅',
            'baseIngredients': [
              {'id': 1, 'name': '基础$dish'},
              {'id': 2, 'name': '基础配料$dish'},
            ],
            'extraIngredients': [
              if (variant > 1)
                for (var n = 0; n < 2; n++)
                  {'id': variant, 'name': '加料$dish-$variant'},
            ],
            'beverages': [
              for (var drink = 1; drink <= 3; drink++)
                _drink(dish, variant, drink),
            ],
          },
      ],
    },
];

DataMap _drink(int dish, int variant, int drink) {
  var id = 100 * dish + 10 * variant + drink;
  var name = '酒$dish-$variant-$drink';
  if (dish == 1 && variant == 2 && drink == 3) {
    id = 111;
    name = '酒1-1-1';
  } else if (drink == 2 && (variant == 2 || dish == 3)) {
    id = 901;
    name = '共用酒';
  }
  return {
    'id': id,
    'name': name,
    'primary': dish == 1 && variant == 1 && drink == 1,
    'estimatedPrice': 99,
    'reason': '理由$dish-$variant-$drink',
  };
}

/// 三个已排序方案各有一款确定的酒和三种制作方法，故意共用一个单价以验证显示不会自行排序。
List<DataMap> servicePlanFixture() => [
  for (final (index, group) in serviceGroupFixture().indexed)
    {
      'foodId': group['foodId'],
      'name': group['name'],
      'beverage': {'id': 101 + index, 'name': '配酒${index + 1}'},
      'estimatedPrice': [99, 40, 0][index],
      'bucket': 'complete',
      'variants': [
        for (final (method, variant) in records(group['variants']).indexed)
          {
            for (final key in ['cooker', 'baseIngredients', 'extraIngredients'])
              key: variant[key],
            'recipeId': 101 + index,
            'reason': '理由${index + 1}-${method + 1}',
          },
      ],
    },
];
