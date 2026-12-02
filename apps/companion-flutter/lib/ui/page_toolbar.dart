import 'dart:math' as math;

import 'package:flutter/widgets.dart';

import 'components.dart';
import 'steward_select.dart';

/// 页首工具栏的水平间距独立于表单和列表的纵向阅读间距。
const double pageToolbarGap = 4;

/// 将剩余宽度平均留给输入框；方形操作使用当前平台与字号的真实命中尺寸。
/// 宽度不足时返回可读下限，由 Wrap 换行，不压扁触控或手柄焦点。
double toolbarFieldWidth(
  BuildContext context,
  double width, {
  required int fields,
  required int buttons,
}) {
  final room =
      width -
      buttons * stewardControlHeight(context) -
      (fields + buttons - 1) * pageToolbarGap;
  // 两个常用汉字随系统字号增长，另留箭头、光标及左右内边距；普通字号至少 72。
  final minimum = math.max(
    72.0,
    36 + MediaQuery.textScalerOf(context).scale(28),
  );
  return (room / fields)
      .clamp(math.min(minimum, stewardSelectWidth), stewardSelectWidth)
      .toDouble();
}

/// 查询条件、分类、搜索及短操作共用的工具栏。宽度由各个字段的用途决定；放不下时
/// 按阅读顺序换行，不挤小字号与手柄/触屏命中区。Wrap 在窗口缩放时保留子树和焦点。
class PageFilterRow extends StatelessWidget {
  const PageFilterRow({required this.children, super.key});

  final List<Widget> children;

  @override
  Widget build(BuildContext context) => Padding(
    padding: const EdgeInsets.only(bottom: pageToolbarGap),
    child: Align(
      alignment: AlignmentDirectional.centerStart,
      // 作为另一行里的条件组时按内容宽度收拢，使后续结果与搜索能够紧邻排入同一行。
      widthFactor: 1,
      child: Wrap(
        spacing: pageToolbarGap,
        runSpacing: pageToolbarGap,
        crossAxisAlignment: WrapCrossAlignment.center,
        children: children,
      ),
    ),
  );
}

/// 同一个筛选下拉与搜索框都靠近列表起点，右侧的刷新、显示设置等动作紧随其后。
/// 搜索编辑控制器由页面持有；换行只影响几何，不会清除组词、光标或当前分类。
class PageToolbar extends StatelessWidget {
  const PageToolbar({
    required this.controller,
    required this.searchLabel,
    required this.onSearchChanged,
    this.searchHint,
    this.navigation,
    this.leading,
    this.leadingWidth = stewardSelectWidth,
    this.actions = const [],
    this.searchKey,
    this.fieldWidth,
    super.key,
  });

  final TextEditingController controller;
  final String searchLabel;
  final ValueChanged<String> onSearchChanged;
  final String? searchHint;

  /// 可选分类下拉。与工具栏外的工作区导航分开，扳机只在工作区之间切换。
  final Widget? navigation;

  /// 可选的首个输入项。先为它保留可读宽度，分类和名称搜索再分配余下空间。
  final Widget? leading;
  final double leadingWidth;
  final List<Widget> actions;
  final Key? searchKey;

  /// 多组条件共用一行时，由外层按全部控件共同分配字段宽度。
  final double? fieldWidth;

  @override
  Widget build(BuildContext context) => LayoutBuilder(
    builder: (context, constraints) {
      // 沿阅读顺序为分类和搜索平分宽度。达到可读下限后，后续控件自然换行。
      final inputWidth =
          fieldWidth ??
          toolbarFieldWidth(
            context,
            constraints.maxWidth -
                (leading == null ? 0 : leadingWidth + pageToolbarGap),
            fields: navigation == null ? 1 : 2,
            buttons: actions.whereType<StewardIconButton>().length,
          );
      return PageFilterRow(
        children: [
          if (leading != null)
            SizedBox(
              width: math.min(leadingWidth, constraints.maxWidth),
              child: leading,
            ),
          if (navigation != null)
            SizedBox(width: inputWidth, child: navigation),
          SizedBox(
            width: inputWidth,
            child: StewardField(
              searchLabel,
              key: searchKey,
              showLabel: false,
              compact: inputWidth < stewardSelectWidth,
              // 窄手机保留完整的可访问名称；可见提示改为两个字，避免截成“筛选料…”。
              hint: inputWidth < 110 ? '搜索' : (searchHint ?? searchLabel),
              controller: controller,
              onChanged: onSearchChanged,
            ),
          ),
          ...actions,
        ],
      );
    },
  );
}
