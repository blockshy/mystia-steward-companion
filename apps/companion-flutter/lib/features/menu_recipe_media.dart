import '../app/workbench_model.dart';
import '../ui/entity_image.dart';
import '../ui/menu_item_content.dart';
import 'extension_item_content.dart' show inventoryEditingQuantities;

/// 复用库存页对真实快照和稀疏数量的校验。只有已确认的库存与完整目录才能将未列出的
/// 食材视为零；离线、未读存档和游戏推荐兜底的 99 一律保持未知。调用方一组材料只取一次。
DataMap menuIngredientQuantities(WorkbenchModel model) => !model.connected
    ? const {}
    : inventoryEditingQuantities(
        model.catalogItems('ingredients'),
        model.runtime,
        type: 'ingredient',
        complete:
            model.snapshot['runtimeLoaded'] == true &&
            model.snapshot['runtimeDataComplete'] == true &&
            model.catalog['isComplete'] != false,
      );

String menuIngredientStock(DataMap quantities, Object? id) {
  final value = id is int && id >= 0 ? quantities['$id'] : null;
  return menuStockText(value is int ? value : null);
}

/// 只展示与首选型号同时投影的基准耗时。最多显示两位小数，区分极短的正值与真正的零；
/// 客户端不推算可用锅位、排队时间、QTE 或玩家的实际交付时间。
String serviceCookerLabel(
  DataMap method,
  String typeName, {
  bool showCookTime = true,
}) {
  final name = label(method['cookerDisplayName'], typeName);
  // 专注显示只隐藏时间后缀，始终使用同一个实物名称和型号图片。
  if (!showCookTime) return name;
  final seconds = method['estimatedBaseCookSeconds'];
  if (entityImageId(method['cookerModelId']) == null ||
      seconds is! num ||
      !seconds.isFinite ||
      seconds < 0)
    return name;
  if (seconds > 0 && seconds < .01) return menuNameWithValue(name, '不足0.01秒');
  // 与游戏浮窗一致：按协议中可往返的十进制秒数平移两位，再四舍五入。
  // 直接乘 100 会让 1.005 秒落到 100.5 的下方。整数无需平移，快煮的负零统一显示为零。
  final rounded = seconds == seconds.truncateToDouble()
      ? seconds.abs()
      : double.parse('${seconds}e2').roundToDouble() / 100;
  final text = rounded
      .toStringAsFixed(2)
      .replaceFirst(RegExp(r'\.00$|(?<=\.\d)0$'), '');
  return menuNameWithValue(name, '约${text}秒');
}

/// 图片依赖需要 Food.id 和独立 Recipe.id 同时匹配当前唯一目录条目。
/// 不完整/重复目录或不一致的配方编号一律不用资源依赖；显示名称仍保留原 DTO。
String? menuRecipeMediaKey(WorkbenchModel model, DataMap entity) {
  final foodId = entityImageId(entity['id']);
  final recipeId = entityImageId(entity['recipeId']);
  if (model.catalog['isComplete'] == false ||
      foodId == null ||
      recipeId == null)
    return null;
  final matches = model
      .catalogItems('recipes')
      .where((item) => item['id'] == foodId)
      .take(2)
      .toList();
  return matches.length == 1 && matches.single['recipeId'] == recipeId
      ? '$foodId:$recipeId'
      : null;
}

/// 当前资源代次保留 Recipe.ingredients 的原顺序与重复项，只有长度也一致时才逐位
/// 附加图片身份。切代次、断线或资源尚未就绪时模型撤回索引，这里自动保留无图的
/// 原 DTO。命中明确的材料 ID 后按该 ID 读取实存，避免同名材料之间借用库存。
List<MenuIngredientView>? menuRecipeIngredientImages(
  WorkbenchModel model,
  List<MenuIngredientView>? ingredients,
  String? recipeKey,
  DataMap quantities,
) {
  final ids = recipeKey == null
      ? null
      : model.gameMediaRecipes[recipeKey]?['ingredientIds'];
  if (ingredients == null ||
      ids is! List ||
      ids.length != ingredients.length ||
      ids.any((id) => entityImageId(id) == null))
    return ingredients;
  return [
    for (var index = 0; index < ingredients.length; index++)
      MenuIngredientView(
        ingredients[index].name,
        stock: menuIngredientStock(quantities, ids[index]),
        entityId: ids[index] as int,
      ),
  ];
}

/// cookerType 与场景里的升级厨具 ID 是两种身份；只读取已验证配方的类型映射。
int? menuRecipeCookerImage(WorkbenchModel model, String? recipeKey) {
  final type = recipeKey == null
      ? null
      : entityImageId(model.gameMediaRecipes[recipeKey]?['cookerType']);
  // 当前游戏的基础厨具类型严格为 1..5；升级实例编号和未来未知值保持原图标。
  return type != null && type >= 1 && type <= 5 ? type : null;
}
