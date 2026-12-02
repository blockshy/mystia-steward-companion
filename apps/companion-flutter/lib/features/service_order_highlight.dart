import 'package:flutter/widgets.dart';

import '../app/workbench_model.dart';

/// 顶部亮条属于共享游戏界面辅助模块，仅决定绘制，不改变订单分配色、底色或身份。
/// 首次连接尚未拿到共享配置时不绘制。旧配置的分项默认值由协议迁移统一提供。
bool serviceOrderColorBandEnabled(WorkbenchModel model, {required bool rare}) {
  final kind = rare ? 'rare' : 'normal';
  final profile = model.profile;
  return profile['gameUiEnabled'] == true &&
      profile['${kind}GameUiEnabled'] == true &&
      profile['${kind}OrderColorBandEnabled'] == true;
}

/// 颜色由 C# 按经营代次和精确订单身份分配。页面只读取颜色，不按桌号、列表位置
/// 或客人类型自行计算；未取得当前订单映射时使用中性背景，避免借用另一单的颜色。
Color? serviceAssignedOrderColor(
  WorkbenchModel model, {
  required bool rare,
  DataMap order = const {},
}) {
  final generation = model.snapshot['nightBusinessGeneration'];
  final trace = order['traceId'];
  final sequence = order['orderLifecycleSequence'];
  final orderKey = order['orderKey'];
  if (generation is! int ||
      generation <= 0 ||
      trace is! String ||
      trace.isEmpty ||
      sequence is! int ||
      sequence <= 0 ||
      !rare && (orderKey is! String || orderKey.isEmpty))
    return null;
  final rows = model.orderColors;
  final matches = rows
      .where(
        (row) =>
            row['kind'] == (rare ? 'rare' : 'normal') &&
            row['businessGeneration'] == generation &&
            row['traceId'] == order['traceId'] &&
            row['orderLifecycleSequence'] == order['orderLifecycleSequence'] &&
            (rare || row['orderKey'] == order['orderKey']),
      )
      .toList();
  final value = matches.length == 1 ? matches.single['color'] : null;
  if (value is! String || !RegExp(r'^#[0-9A-F]{6}$').hasMatch(value)) {
    return null;
  }
  return Color(0xff000000 | int.parse(value.substring(1), radix: 16));
}

/// 未分配颜色时底色仍可用中性灰绘制。亮条只读取真实分配色，避免将其他订单误标。
const neutralOrderBackground = Color(0xff929AA6);

Color serviceOrderHighlight(
  WorkbenchModel model, {
  required bool rare,
  DataMap order = const {},
}) =>
    serviceAssignedOrderColor(model, rare: rare, order: order) ??
    neutralOrderBackground;
