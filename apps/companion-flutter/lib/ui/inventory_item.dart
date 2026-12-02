import 'dart:math' as math;

import 'package:flutter/widgets.dart';
import 'package:forui/forui.dart';

import 'entity_image.dart';
import 'steward_controls.dart';
import 'steward_opacity.dart';
import 'steward_style.dart';

/// 用同一字体实测正负号和两个数字。系统字体、无衬线回退及大字模式下，
/// 这些字符的宽度可能超过方形命中区；为内容保留边距，不缩小或截断调整值。
double inventoryAdjustmentWidth(BuildContext context) {
  final style = DefaultTextStyle.of(context).style
      .merge(StewardText.body)
      .copyWith(fontWeight: FontWeight.w500);
  final painter = TextPainter(
    textDirection: Directionality.of(context),
    textScaler: MediaQuery.textScalerOf(context),
    locale: Localizations.maybeLocaleOf(context),
  );
  var width = math.max(44.0, stewardControlHeight(context));
  for (final text in ['−10', '+10']) {
    painter.text = TextSpan(text: text, style: style);
    painter.layout();
    width = math.max(width, painter.width.ceilToDouble() + 8);
  }
  painter.dispose();
  return width;
}

/// 右列按整个分类计算一次，筛选和滚动都不改变每行两个按钮的横坐标。
/// 常见数字与只读状态预先保留空间；读到超过可写上限的数量也如实展示。
double inventoryStockColumnWidth(
  BuildContext context,
  Iterable<String> values, {
  bool editor = false,
}) {
  final inherited = DefaultTextStyle.of(context).style;
  final painter = TextPainter(
    textDirection: Directionality.of(context),
    textScaler: MediaQuery.textScalerOf(context),
    locale: Localizations.maybeLocaleOf(context),
  );
  double measure(String text, TextStyle style) {
    painter.text = TextSpan(text: text, style: inherited.merge(style));
    painter.layout();
    return painter.width.ceilToDouble();
  }

  final digit = [for (var n = 0; n <= 9; n++) measure('$n', StewardText.value)]
      .reduce(math.max);
  // 库存排序按钮包含两字、排序图标、内容间距和两侧内边距。
  final headerWidth =
      measure('库存', StewardText.body) +
      MediaQuery.textScalerOf(context).scale(14) +
      30;
  var width = 4 * digit;
  for (final value in {
    '未知',
    '无限',
    ...values.where((value) => value.length > 4),
  }) {
    width = math.max(width, measure(value, StewardText.value));
  }
  painter.dispose();
  // 输入框内有横向留白和确认图标；只在数值本身需要的宽度上追加这两项。
  return math.max(
    headerWidth,
    width + (editor ? stewardControlHeight(context) + 16 : 0),
  );
}

const double inventoryRowEndPadding = 5;

/// 食材和酒水共用一行。目录身份、数量可信度与修改权限均由页面校验；
/// 组件仅显示传入的数量及状态，不自行估算库存，也不缓存独立的选中状态。
class InventoryItem extends StatelessWidget {
  const InventoryItem({
    required this.name,
    required this.kind,
    required this.entityId,
    required this.stockText,
    required this.selected,
    required this.enabled,
    required this.onChanged,
    this.readOnlyReason,
    this.showAdjustments = false,
    this.adjusting = false,
    this.adjustmentWidth,
    this.stockWidth,
    this.quantityEditor,
    this.onDecrease,
    this.onIncrease,
    super.key,
  });

  final String name, stockText;
  final EntityImageKind kind;
  final int? entityId;
  final bool selected, enabled;
  final ValueChanged<bool>? onChanged;
  final String? readOnlyReason;
  final bool showAdjustments, adjusting;
  final double? adjustmentWidth, stockWidth;
  final Widget? quantityEditor;
  final VoidCallback? onDecrease, onIncrease;

  @override
  Widget build(BuildContext context) {
    final colors = context.theme.colors;
    final controlHeight = stewardControlHeight(context);
    final target = math.max(44.0, controlHeight);
    final checkboxSize = context.theme.checkboxStyle.size;
    final details = readOnlyReason == null ? name : '$name\n$readOnlyReason';
    final valueStyle = StewardText.value.copyWith(color: colors.foreground);
    final radius = context.theme.style.borderRadius.md;
    final select = enabled && onChanged != null
        ? () => onChanged!(!selected)
        : null;
    return Semantics(
      container: true,
      value: adjusting ? '正在修改库存' : null,
      child: Container(
        margin: const EdgeInsets.only(bottom: 2),
        padding: const EdgeInsets.only(
          top: 3,
          bottom: 3,
          left: inventoryRowEndPadding,
          right: inventoryRowEndPadding,
        ),
        decoration: BoxDecoration(
          color: context.stewardPaint.surface(
            selected ? colors.primary : colors.card,
            alpha: selected ? .09 : .35,
          ),
          borderRadius: radius,
        ),
        // 前景描边只绘制，不占用空间，保证选择框始终与表头 44px 的全选列对齐。
        foregroundDecoration: BoxDecoration(
          border: Border.all(
            color: context.stewardPaint.foreground(
              selected ? colors.primary : colors.border,
              alpha: selected ? .7 : .6,
            ),
          ),
          borderRadius: radius,
        ),
        child: LayoutBuilder(
          builder: (context, constraints) {
            final buttonWidth = showAdjustments
                ? adjustmentWidth ?? inventoryAdjustmentWidth(context)
                : 0.0;
            final desiredStockWidth =
                stockWidth ?? inventoryStockColumnWidth(context, [stockText]);
            final actionSpace = showAdjustments ? 2 * (buttonWidth + 3) : 0.0;
            final actualStockWidth = math.min(
              desiredStockWidth,
              math.max(0.0, constraints.maxWidth - actionSpace - 3),
            );
            final identity = <Widget>[
              SizedBox(
                width: 44,
                child: Semantics(
                  label: '选择$name',
                  child: FCheckbox(
                    value: selected,
                    enabled: enabled,
                    onChange: enabled ? onChanged : null,
                    style: FCheckboxStyleDelta.delta(
                      trailingLabelStyle: FLabelStyleDelta.delta(
                        childPadding: EdgeInsetsGeometryDelta.value(
                          EdgeInsets.symmetric(
                            horizontal: (44 - checkboxSize) / 2,
                            vertical: (target - checkboxSize) / 2,
                          ),
                        ),
                      ),
                    ),
                  ),
                ),
              ),
              Expanded(
                child: FTooltip(
                  // 长按或悬停可读完整名称与只读原因；额外说明不增加每行高度。
                  tipBuilder: (_, _) => Text(details),
                  child: GestureDetector(
                    behavior: HitTestBehavior.opaque,
                    excludeFromSemantics: true,
                    onTap: select,
                    child: ConstrainedBox(
                      constraints: BoxConstraints(minHeight: target),
                      child: LayoutBuilder(
                        builder: (_, constraints) => Row(
                          children: [
                            // 极窄嵌入或大字号优先留下可读名称、真实数量和两个独立动作。
                            if (constraints.maxWidth >=
                                MediaQuery.textScalerOf(context)
                                    .scale(StewardImageSize.name + 16)) ...[
                              EntityImage(
                                kind: kind,
                                id: entityId,
                                fallback: kind == EntityImageKind.ingredient
                                    ? FLucideIcons.leaf
                                    : FLucideIcons.glassWater,
                                size: StewardImageSize.name,
                              ),
                              const SizedBox(width: 4),
                            ],
                            Expanded(
                              child: Text(
                                name,
                                style: valueStyle,
                                maxLines: 1,
                                overflow: TextOverflow.ellipsis,
                              ),
                            ),
                          ],
                        ),
                      ),
                    ),
                  ),
                ),
              ),
            ];
            final adjustmentAndStock = <Widget>[
              if (showAdjustments)
                for (final (key, text, action, condition, callback) in [
                  ('decrease', '−10', '减少10', '库存至少10时可用', onDecrease),
                  ('increase', '+10', '增加10', '调整后不能超过9999', onIncrease),
                ]) ...[
                  const SizedBox(width: 3),
                  FTooltip(
                    tipBuilder: (_, _) => Text(
                      adjusting
                          ? '正在修改$name，请稍候。'
                          : readOnlyReason ?? '$name：$action，$condition。',
                    ),
                    // 两个独立原生按钮分别接受焦点和激活；固定在同排，不把点击区
                    // 并入勾选手势。按字宽与触控下限共同确定边框大小，按钮不会遮住字形。
                    child: GestureDetector(
                      key: ValueKey('inventory-adjust-hit-$key'),
                      behavior: HitTestBehavior.opaque,
                      excludeFromSemantics: true,
                      // 桌面较矮的边框上下仍可点击空白处；边框内由原生按钮处理。
                      onTap: target > controlHeight && !adjusting
                          ? callback
                          : null,
                      child: SizedBox(
                        width: buttonWidth,
                        height: target,
                        child: Center(
                          child: SizedBox(
                            width: buttonWidth,
                            height: controlHeight,
                            child: FButton(
                              key: ValueKey('inventory-adjust-$key'),
                              variant: FButtonVariant.outline,
                              style: const FButtonStyleDelta.delta(
                                contentStyle: FButtonContentStyleDelta.delta(
                                  padding: .value(
                                    EdgeInsets.symmetric(horizontal: 2),
                                  ),
                                ),
                                tappableStyle: FTappableStyleDelta.delta(
                                  motion: FTappableMotion.none,
                                ),
                              ),
                              mainAxisSize: MainAxisSize.min,
                              semanticsLabel: '$name$action',
                              onPress: adjusting ? null : callback,
                              child: Text(
                                text,
                                maxLines: 1,
                                style: StewardText.body.copyWith(
                                  fontWeight: FontWeight.w500,
                                ),
                              ),
                            ),
                          ),
                        ),
                      ),
                    ),
                  ),
                ],
              const SizedBox(width: 3),
              if (quantityEditor != null)
                SizedBox(width: actualStockWidth, child: quantityEditor)
              else
                GestureDetector(
                  behavior: HitTestBehavior.opaque,
                  excludeFromSemantics: true,
                  onTap: select,
                  child: Container(
                    alignment: Alignment.centerRight,
                    width: actualStockWidth,
                    constraints: BoxConstraints(minHeight: target),
                    child: Text(
                      stockText,
                      textAlign: TextAlign.end,
                      style: valueStyle,
                      // 极窄预览中遇到非常大的真实数值时允许数字换行，避免截断数量。
                      maxLines: actualStockWidth >= desiredStockWidth
                          ? 1
                          : null,
                      semanticsLabel: readOnlyReason == null
                          ? '库存 $stockText'
                          : '库存 $stockText。$readOnlyReason',
                    ),
                  ),
                ),
            ];
            // 只有当剩余宽度连约两个名称字符都放不下时，才把物品身份移到上一行。
            // 同一分类共享条件，整列按钮始终水平排列；表头与库存值仍对齐最末端。
            const bodyKey = ValueKey('inventory-item-body');
            final minimumName = MediaQuery.textScalerOf(context).scale(28);
            if (constraints.maxWidth <
                44 + minimumName + actionSpace + desiredStockWidth + 3) {
              return Column(
                key: bodyKey,
                children: [
                  Row(children: identity),
                  Row(
                    mainAxisAlignment: MainAxisAlignment.end,
                    children: adjustmentAndStock,
                  ),
                ],
              );
            }
            return Row(
              key: bodyKey,
              children: [...identity, ...adjustmentAndStock],
            );
          },
        ),
      ),
    );
  }
}
