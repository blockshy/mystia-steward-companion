import 'package:flutter/rendering.dart';
import 'package:flutter/widgets.dart';

/// 订单方案异步到达时，前方卡片的真实高度可能增减。滚动位置绑定到可见的
/// 订单身份，而非旧行号或永久占位；用户仍在拖动时，布局修正也不取消手势。
class OrderScrollController extends ScrollController {
  final _keys = <String, GlobalKey>{};
  Set<String> _identities = {};
  final _indices = <Key, int>{};
  ({GlobalKey key, double offset})? _anchor;

  /// 刷新前只查看当前已构建的行。重复身份和已删除的订单不作为锚点；
  /// 停在列表顶部时保留顶部，让新来的第一桌正常出现。
  void beforeUpdate(Iterable<String> identities) {
    final unique = <String>{}, duplicates = <String>{};
    _indices.clear();
    for (final (index, id) in identities.indexed) {
      if (!unique.add(id)) duplicates.add(id);
      final key = _keys[id];
      if (key != null) _indices[key] = index;
    }
    _identities = unique..removeAll(duplicates);
    for (final id in duplicates) {
      _indices.remove(_keys[id]);
    }
    _keys.removeWhere((id, _) => !_identities.contains(id));
    if (_anchor != null ||
        !hasClients ||
        !position.hasContentDimensions ||
        offset <= position.minScrollExtent)
      return;
    double? firstTop;
    for (final key in _keys.values) {
      final top = _rowOffset(key);
      if (top == null || top >= offset + position.viewportDimension) continue;
      // 当首张卡已有一部分滚出屏幕时，取起点最接近且不超过当前偏移的订单。
      // 若可见区域上方仍是专注设置，则使用设置之后的第一张可见卡。
      if (firstTop == null ||
          (top <= offset && (firstTop > offset || top > firstTop)) ||
          (firstTop > offset && top < firstTop)) {
        firstTop = top;
        _anchor = (key: key, offset: top);
      }
    }
    // 纯颜色或文本未变化时视口可以跳过本帧布局，不能将该锚点带到下次用户操作。
    if (_anchor != null) {
      WidgetsBinding.instance.addPostFrameCallback((_) => _anchor = null);
    }
  }

  Key? rowKey(String id) =>
      _identities.contains(id) ? _keys.putIfAbsent(id, GlobalKey.new) : null;

  /// 惰性列表重排时通过精确身份把已构建的卡片交回新索引，避免复用同桌的另一笔订单。
  int? indexOf(Key key) => _indices[key];

  double? _rowOffset(GlobalKey key) {
    // 行已由 ListView 的 SliverList 完成布局。直接读取父节点提供的列表坐标，
    // 避免在视口布局中跨层测量后代 RenderBox 的尺寸。
    RenderObject? node = key.currentContext?.findRenderObject();
    while (node != null && node.attached) {
      final parent = node.parent;
      if (parent is RenderSliverMultiBoxAdaptor) {
        final data = node.parentData as SliverMultiBoxAdaptorParentData;
        final layoutOffset = data.layoutOffset;
        return layoutOffset == null
            ? null
            : parent.constraints.precedingScrollExtent + layoutOffset;
      }
      node = parent;
    }
    return null;
  }

  // 同一帧中仅补偿该订单在滚动内容坐标中的位移；不覆盖用户滚动的增量。
  double _takeCorrection() {
    final anchor = _anchor;
    _anchor = null;
    if (anchor == null) return 0;
    final top = _rowOffset(anchor.key);
    return top == null ? 0 : top - anchor.offset;
  }

  @override
  ScrollPosition createScrollPosition(
    ScrollPhysics physics,
    ScrollContext context,
    ScrollPosition? oldPosition,
  ) => _OrderScrollPosition(
    physics: physics,
    context: context,
    oldPosition: oldPosition,
    takeCorrection: _takeCorrection,
  );
}

/// 使用与 Flutter 视口尺寸变化相同的布局期修正流程，立即重排可见区域，
/// 免去下一帧 jumpTo 所产生的闪动、滚动通知以及对拖动和惯性的打断。
class _OrderScrollPosition extends ScrollPositionWithSingleContext {
  _OrderScrollPosition({
    required super.physics,
    required super.context,
    super.oldPosition,
    required this.takeCorrection,
  });
  final double Function() takeCorrection;

  @override
  bool applyContentDimensions(double minScrollExtent, double maxScrollExtent) {
    final delta = takeCorrection();
    if (delta.abs() > .5) {
      final next = (pixels + delta).clamp(minScrollExtent, maxScrollExtent);
      if ((next - pixels).abs() > .5) {
        correctBy(next - pixels);
        return false;
      }
    }
    return super.applyContentDimensions(minScrollExtent, maxScrollExtent);
  }
}
