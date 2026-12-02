import 'dart:async';

import 'package:companion_client/companion_client.dart';
import 'package:flutter/widgets.dart';

import '../ui/steward_style.dart';

/// 新点单的标题和进度已经可读；尚未返回的方案只需要一行状态说明。
/// 专注页隐藏全部制作字段时也隐藏等待提示，避免空方案仍撑开卡片。
class ServicePlanPlaceholder extends StatelessWidget {
  const ServicePlanPlaceholder({this.visible = true, super.key});

  final bool visible;

  @override
  Widget build(BuildContext context) => visible
      ? const Text('方案待加载', style: StewardText.caption)
      : const SizedBox.shrink();
}

/// 新单首次等待只有一行。已就绪的同单重新核验时，暂借这一处正文最近一次真实高度，
/// 避免其他订单随两次连续排版上下跳动。缓存仅是一组尺寸，不持有旧配方或任何可点击内容。
class ServicePlanRegion extends StatefulWidget {
  const ServicePlanRegion({
    required this.item,
    this.placeholder = const ServicePlanPlaceholder(),
    required this.child,
    super.key,
  });

  final Map<String, Object?> item;
  bool get pending => item['presentationPending'] == true;
  bool get refreshing => item['presentationRefreshing'] == true;
  final ServicePlanPlaceholder placeholder;
  final Widget child;

  @override
  State<ServicePlanRegion> createState() => _ServicePlanRegionState();
}

class _ServicePlanRegionState extends State<ServicePlanRegion> {
  Timer? _expiry;
  double? _height;
  double? _widthConstraint;
  TextScaler? _readyScale;

  @override
  void didUpdateWidget(ServicePlanRegion oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (!widget.pending ||
        !widget.refreshing ||
        !widget.placeholder.visible ||
        widget.item['presentationAppearanceScope'] !=
            oldWidget.item['presentationAppearanceScope'] ||
        widget.item['presentationKey'] != oldWidget.item['presentationKey']) {
      _expiry?.cancel();
      _height = null;
      return;
    }
    if (oldWidget.pending) return;
    final body = context.findRenderObject();
    if (body is! RenderBox || !body.attached || !body.hasSize) return;
    // 当前 build 替换正文之前，RenderBox 仍是上一次提交给屏幕的精确布局。
    // 不从内容行数、窗口宽度或字号推算，也不把首次等待提示的高度记作制作正文。
    _height = body.size.height;
    _widthConstraint = body.constraints.maxWidth;
    _expiry?.cancel();
    _expiry = Timer(servicePresentationRefreshWindow, () {
      if (mounted && _height != null) setState(() => _height = null);
    });
  }

  @override
  void dispose() {
    _expiry?.cancel();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final scale = MediaQuery.maybeTextScalerOf(context);
    if (!widget.pending) {
      _readyScale = scale;
      return widget.child;
    }
    final height = _height;
    if (height == null || scale != _readyScale) return widget.placeholder;
    return LayoutBuilder(
      builder: (context, constraints) {
        if (constraints.maxWidth != _widthConstraint) return widget.placeholder;
        return ConstrainedBox(
          constraints: BoxConstraints(minHeight: height),
          child: Align(
            alignment: Alignment.topLeft,
            heightFactor: 1,
            child: widget.placeholder,
          ),
        );
      },
    );
  }
}
