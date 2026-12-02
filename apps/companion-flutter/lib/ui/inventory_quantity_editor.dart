import 'package:flutter/services.dart';
import 'package:flutter/widgets.dart';
import 'package:forui/forui.dart';

import 'components.dart';
import 'steward_controls.dart' show stewardFieldStyle;

/// 输入必须是十进制非负整数；不将粘贴的小数去掉小数点后当成另一个数量。
/// 空字符串允许作为编辑过程，范围和格式都合法后才可提交。
int? inventoryEnteredQuantity(String text) {
  if (!RegExp(r'^[0-9]+$').hasMatch(text)) return null;
  final amount = int.tryParse(text);
  return amount != null && amount <= 9999 ? amount : null;
}

/// 单项与批量修改共用的数量输入。确认是输入框内的独立按钮，
/// 打字只更新草稿；键盘完成输入和切换焦点均不直接写入游戏。
class InventoryQuantityEditor extends StatefulWidget {
  const InventoryQuantityEditor({
    required this.text,
    required this.label,
    required this.confirmLabel,
    required this.enabled,
    required this.onChanged,
    required this.onConfirm,
    this.confirmKey = const ValueKey('inventory-quantity-confirm'),
    super.key,
  });

  final String text, label, confirmLabel;
  final bool enabled;
  final Key confirmKey;
  final ValueChanged<String> onChanged;
  final VoidCallback? onConfirm;

  @override
  State<InventoryQuantityEditor> createState() =>
      _InventoryQuantityEditorState();
}

class _InventoryQuantityEditorState extends State<InventoryQuantityEditor> {
  late final _input = TextEditingController(text: widget.text);
  late String _lastText = widget.text;

  @override
  void didUpdateWidget(covariant InventoryQuantityEditor oldWidget) {
    super.didUpdateWidget(oldWidget);
    // 只在实际显示值变化时同步；普通库存轮询和无关行刷新保留选区、输入法与光标。
    _lastText = widget.text;
    if (_input.text != widget.text) {
      _input.value = TextEditingValue(
        text: widget.text,
        selection: TextSelection.collapsed(offset: widget.text.length),
      );
    }
  }

  @override
  void dispose() {
    _input.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => Stack(
    alignment: AlignmentDirectional.centerEnd,
    children: [
      Semantics(
        label: widget.label,
        child: FTextField(
          // 输入框自身也包含水平滚动区。独立存储它的位置，避免输入框的 0px
          // 覆盖上一层库存列表在 PageStorage 中保存的垂直滚动位置。
          key: PageStorageKey(widget.key),
          style: stewardFieldStyle(context, compact: true),
          textAlign: TextAlign.end,
          textAlignVertical: TextAlignVertical.center,
          keyboardType: TextInputType.number,
          autocorrect: false,
          enableSuggestions: false,
          enabled: widget.enabled,
          selectAllOnFocus: true,
          control: FTextFieldControl.managed(
            controller: _input,
            onChange: (value) {
              // 同一帧可能连续输入和撤销；比较最新输入而非上一帧的属性，既不漏掉
              // 撤销，也不将仅移动光标当成重新确认已冲突的草稿。
              if (value.text != _lastText) {
                _lastText = value.text;
                widget.onChanged(value.text);
              }
            },
          ),
          inputFormatters: [
            TextInputFormatter.withFunction(
              (oldValue, newValue) =>
                  RegExp(r'^[0-9]*$').hasMatch(newValue.text)
                  ? newValue
                  : oldValue,
            ),
          ],
          // 装饰仅预留图标位置。将带工具提示的按钮放入输入装饰会让它继承
          // EditableText 的语义裁剪，列表滚走后可能生成上下边界颠倒的离屏节点。
          suffixBuilder: (_, _, _) =>
              SizedBox(width: stewardControlHeight(context)),
        ),
      ),
      StewardIconButton(
        key: widget.confirmKey,
        label: widget.confirmLabel,
        icon: FLucideIcons.check,
        variant: FButtonVariant.secondary,
        onPressed:
            widget.enabled && inventoryEnteredQuantity(widget.text) != null
            ? widget.onConfirm
            : null,
      ),
    ],
  );
}
