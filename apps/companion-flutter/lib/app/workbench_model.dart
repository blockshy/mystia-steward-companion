import 'package:flutter/foundation.dart';
import 'package:flutter/painting.dart' show ImageProvider;
import 'package:companion_platform/companion_platform.dart'
    show PlatformStorageStatus;
import 'package:flutter/widgets.dart' show Brightness, WidgetsBinding;
import 'package:companion_protocol/companion_protocol.dart'
    show CompanionProfile;
import 'package:companion_client/companion_client.dart'
    show projectLiveServiceOrders, validateEndpoint;

/// 页面只消费服务端投影；该别名不赋予页面解析租约或自行执行订单的权力。
typedef DataMap = Map<String, Object?>;

/// 四个展示入口各用两个独立的本机键。游戏内浮窗只镜像专注页，
/// 因此经营列表或手动推荐的调整不会触发游戏端配置修订。
enum PlanDisplayScope {
  rare('serviceRare'),
  normal('serviceNormal'),
  focus('serviceFocus'),
  recommendation('recommendationRare');

  const PlanDisplayScope(this._prefix);
  final String _prefix;

  String preferenceKey(String level) => switch (level) {
    'dishLimit' => '${_prefix}DishLimit',
    'variantLimit' => '${_prefix}VariantLimit',
    _ => throw ArgumentError.value(level, 'level', '未知的方案数量项'),
  };
}

const serviceGroupLevels = ['dishLimit', 'variantLimit'];

/// 只读取所属页面的设置。历史共用键无法表明用户原先想调整哪个页面；
/// 新页面缺少自己的值时统一从 1 开始，另一页面和旧键都不会参与回退。
int serviceGroupLimit(
  DataMap preferences,
  String level,
  PlanDisplayScope scope,
) {
  final value = preferences[scope.preferenceKey(level)];
  return value is int ? value.clamp(1, 8) : 1;
}

/// 安全读取可选的展示对象。缺失数据保持为空，不伪造业务状态或编号。
DataMap object(Object? value) =>
    value is Map ? value.cast<String, Object?>() : const {};

/// 仅供展示适配：忽略非对象成员，保留对象顺序；不能用于证明服务端集合完整或授权写入。
List<DataMap> records(Object? value) => value is List
    ? value
          .whereType<Map<Object?, Object?>>()
          .map((item) => item.cast<String, Object?>())
          .toList(growable: false)
    : const [];
List<Object?> values(Object? value) =>
    value is List ? value.cast<Object?>() : const [];
String label(Object? value, [String empty = '—']) =>
    value == null || value == '' ? empty : value.toString();
String words(Object? value) =>
    values(value)
        .map((item) => item is Map ? label(item['name']) : label(item))
        .join(' · ');

/// 游戏内显示配置只有完整且合法的资源才能用于下一次修订写入。不能将缺失字段
/// 的默认显示值误当成游戏电脑已保存的事实；布局写入必须携带完整归一化坐标。
/// 内容映射由应用层维护，显示字段与当前客户端专注页共用默认值。
/// 窗口外框属于客户端交互，不复制到永久鼠标穿透的游戏内只读界面。
const gameFocusContentPreferences = <String, String>{
  'showRare': 'serviceFocusShowRare',
  'showNormal': 'serviceFocusShowNormal',
  'rareFirst': 'serviceFocusRareFirst',
  'showOrderTags': 'serviceFocusShowOrderTags',
  'showFood': 'serviceFocusShowFood',
  'showIngredients': 'serviceFocusShowIngredients',
  'showStock': 'serviceFocusShowStock',
  'showExtras': 'serviceFocusShowExtras',
  'showCooker': 'serviceFocusShowCooker',
  'showCookTime': 'serviceFocusShowCookTime',
  'showBeverage': 'serviceFocusShowBeverage',
};

DataMap gameFocusContentFromPreferences(DataMap preferences) => {
  for (final entry in gameFocusContentPreferences.entries)
    entry.key: preferences[entry.value] is bool
        ? preferences[entry.value]
        : entry.key != 'rareFirst',
  for (final key in serviceGroupLevels)
    key: serviceGroupLimit(preferences, key, PlanDisplayScope.focus),
};

/// 滚动升级期间仅向已确认的 v5 宿主发送其支持的字段。本地仍保存耗时偏好，
/// 下次连接带该字段的宿主时即可同步，不会因一个新字段阻断其他显示设置。
DataMap gameFocusContentForHost(DataMap desired, DataMap reported) =>
    reported.containsKey('showCookTime')
    ? desired
    : ({...desired}..remove('showCookTime'));

/// 主题发送实际亮暗值，不能将“跟随系统”交给游戏猜测；数据读取不写入用户偏好。
String gameFocusTheme(DataMap preferences, Brightness brightness) =>
    workbenchDark(preferences, brightness) ? 'dark' : 'light';

/// 校验完整布局及设置形状；可读包括明确可恢复的损坏状态，不等同于允许普通编辑。
bool gameFocusOverlayReadable(DataMap state) {
  final settings = object(state['settings']);
  final content = object(settings['content']);
  final layout = object(settings['layout']);
  bool integer(String key, int min, int max) =>
      settings[key] is int &&
      (settings[key]! as int) >= min &&
      (settings[key]! as int) <= max;
  bool normalized(String key, double min, double max) =>
      layout[key] is num &&
      (layout[key]! as num).isFinite &&
      (layout[key]! as num) >= min &&
      (layout[key]! as num) <= max;
  return (state['ready'] == true ||
          state['ready'] == false && state['canReset'] == true) &&
      state['revision'] is int &&
      (state['revision']! as int) > 0 &&
      settings['enabled'] is bool &&
      {'light', 'dark'}.contains(settings['theme']) &&
      gameFocusContentPreferences.keys.every(
        (key) =>
            content[key] is bool ||
            key == 'showCookTime' && !content.containsKey(key),
      ) &&
      serviceGroupLevels.every((key) {
        final value = content[key];
        return value is int && value >= 1 && value <= 8;
      }) &&
      integer('backgroundOpacity', 0, 100) &&
      integer('contentOpacity', 20, 100) &&
      integer('borderWidth', 0, 6) &&
      integer('fontSize', 12, 24) &&
      integer('scrollPercent', 0, 100) &&
      normalized('x', 0, 1) &&
      normalized('y', 0, 1) &&
      normalized('width', 0, 1) &&
      normalized('height', 0, 1) &&
      (layout['width']! as num) > 0 &&
      (layout['height']! as num) > 0 &&
      (layout['x']! as num) + (layout['width']! as num) <= 1.000001 &&
      (layout['y']! as num) + (layout['height']! as num) <= 1.000001;
}

/// 正常读取成功才可编辑；磁盘损坏的完整响应仅允许用户显式恢复默认设置。
bool gameFocusOverlayConfirmed(DataMap state) =>
    state['ready'] == true && gameFocusOverlayReadable(state);

/// 此标记只能来自完整且成功的 GET。网络错误、旧回复和写入等待会同时撤销它，
/// 防止将“暂时无法确认服务端状态”误报为“可以重置损坏配置”。
bool gameFocusOverlayCanReset(DataMap state) =>
    state['ready'] == false &&
    state['canReset'] == true &&
    gameFocusOverlayReadable(state);

/// 旧客户端只保存深色布尔值；三态设置存在后以明确选择为准，避免系统模式被旧键覆盖。
String workbenchThemeMode(DataMap preferences) {
  final mode = preferences['themeMode'];
  if (mode == 'system' || mode == 'light' || mode == 'dark')
    return mode! as String;
  if (preferences['darkMode'] is bool) {
    return preferences['darkMode'] == true ? 'dark' : 'light';
  }
  return 'system';
}

/// 同一解析同时用于 Flutter 主题和原生窗口，系统亮度改变时不得只更新其中一层。
bool workbenchDark(DataMap preferences, Brightness systemBrightness) =>
    switch (workbenchThemeMode(preferences)) {
      'dark' => true,
      'light' => false,
      _ => systemBrightness == Brightness.dark,
    };

/// 配置来源与权限独立。预览须明确标识，不能把内存合成连接称为真实启动或安全存储恢复。
enum ConnectionSource { unknown, launchArguments, saved, manual, preview }

/// 操作记录只描述用户明确发起的动作结果，不保存请求正文、Token 或服务端完整响应。
/// unknown 表示请求可能已被执行而响应无法确认，界面不得将其改写为“没有修改”。
enum WorkbenchOperationResult { success, failed, unknown }

/// 一次人工动作的只读摘要；序号用于界面关联，结果未知时不能由时间戳推断是否已执行。
class WorkbenchOperation {
  const WorkbenchOperation({
    required this.id,
    required this.name,
    required this.startedAt,
    required this.completedAt,
    required this.result,
    required this.summary,
  });
  final int id;
  final String name;
  final DateTime startedAt, completedAt;
  final WorkbenchOperationResult result;
  final String summary;
}

/// 动作名采用固定清单，绝不将 URL 参数、用户输入、资源 ID 或正文拼进历史记录。
String workbenchOperationName(String path) =>
    const {
      '/devices/primary': '设置主设备',
      '/devices/sync': '同步主设备配置',
      '/devices/rename': '修改设备名称',
      '/devices/forget': '移除离线设备',
      '/custom-recipes/upsert': '保存自定义配方',
      '/custom-recipes/remove': '删除自定义配方',
      '/custom-recipes/settings': '切换配方模式',
      '/custom-recipes/update-flags': '修改配方启用状态',
      '/custom-recipes/move': '调整配方顺序',
      '/rare-guests/invite': '邀请稀客',
      '/rare-guests/invite-all': '批量邀请稀客',
      '/inventory/set': '修改库存',
      '/inventory/bulk-set': '批量修改库存',
      '/orders/rare/participation': '调整稀客调度',
      '/ui/focus-overlay': '设置游戏内专注显示',
      '/logs/config': '保存日志设置',
      '/logs/console': '切换游戏控制台',
      '/logs/open-folder': '打开日志目录',
      '/logs/export-diagnostics': '导出诊断包',
      '/logs/packages/delete': '删除诊断包',
      '/local-api/config': '保存局域网连接',
    }[path] ??
    '执行操作';

/// 展示层端口。生产实现连接 CompanionSession；组件测试注入离线事实，避免启动游戏。
/// 所有写入都经此边界做权限、连接代际和并发检查，Widget 不直接使用 HttpClient。
abstract class WorkbenchModel extends ChangeNotifier {
  DataMap get snapshot;
  DataMap get business;
  DataMap get catalog;
  DataMap get authority;
  DataMap get profile;
  DataMap get pageResult;

  /// 推荐读取独立于写操作忙碌状态；页面据此显示计算中与可重试错误。
  bool get recommendationLoading => false;
  String get recommendationError => '';
  DataMap get localPreferences;

  /// 本机路径只用于设置页展示，不属于可同步偏好、诊断或游戏 API 数据。
  PlatformStorageStatus? get storageStatus => null;
  bool get credentialUnavailable => false;
  Future<void> initializeStorage({required bool importLegacy}) async {
    throw UnsupportedError('当前模型不支持首次存储初始化。');
  }

  Map<String, DataMap> get resources;

  /// 图像资源是当前连接的只读事实；内存预览不连接宿主，可显式覆盖这些端口。
  /// 产品初始 verifying 与等待/提取共用独立门禁面板；完整验证清单后才挂载业务内容。
  DataMap get gameMediaStatus => const {
    'phase': 'ready',
    'completed': 0,
    'total': 0,
  };
  List<DataMap> get gameMediaItems => const [];
  Map<String, DataMap> get gameMediaRecipes => const {};
  int get gameMediaRevision => 0;
  ImageProvider<Object>? gameMediaImage(String namespace, int id) => null;
  bool get gameMediaReady => gameMediaStatus['phase'] == 'ready';
  Future<void> reloadGameMedia() async {}
  bool get connected;
  bool get busy;

  /// 连接专用等待状态与配置保存的busy分开，页面不能把后台保存误称为重新连接。
  bool get connecting => false;
  ConnectionSource get connectionSource => ConnectionSource.unknown;

  /// 启动参数管理的连接在本次运行期间只读；断线不解除来源限制。
  /// 生产模型还须在串行连接队列执行时校验，不能只依赖页面隐藏编辑器。
  bool get canEditConnection =>
      connectionSource != ConnectionSource.launchArguments;

  /// 仅在用户明确进入可编辑连接表单时读取；值与 endpoint 是同一内存连接的凭据。
  /// 不得把它加入普通偏好、操作历史、诊断或错误日志。启动参数管理的连接返回空值。
  String get editableConnectionToken => '';
  List<WorkbenchOperation> get recentOperations => const [];

  /// 游戏电脑的主设备修改监听设置；token 为 null 表示保留，为非空值表示明确替换。
  /// 生产实现须串行确认后续接当前设备身份，UI 不自行组合旧地址与新凭据。
  Future<void> updateLanConnection({
    required bool enabled,
    required String host,
    String? token,
  }) async {
    throw UnsupportedError('当前模型不支持局域网设置。');
  }

  bool get desktop;
  bool get canExecute;
  String get error;
  String get notice;
  String get endpoint;
  String get clientLabel;
  String get inputAction;
  int get inputSequence;

  /// 本机限定操作的界面门禁，与客户端会话使用同一地址校验规则。
  /// 主设备可能位于另一台电脑，不能由主设备身份推断本机安装资格；
  /// 这里不授予执行权限，生产写入仍须通过会话和服务端的本机检查。
  bool get localGameConnection {
    if (!desktop || !connected) return false;
    try {
      return validateEndpoint(endpoint).host.split('.').first == '127';
    } on FormatException {
      return false;
    }
  }

  /// 当前连接替换代次，只用于使用户确认失效，不能作为服务端身份。
  int get connectionVersion => 0;

  bool get primary => authority['currentDeviceIsPrimary'] == true;
  bool get canEdit => connected && primary && !busy && gameMediaReady;
  String get themeMode => workbenchThemeMode(localPreferences);
  bool get dark => workbenchDark(
    localPreferences,
    WidgetsBinding.instance.platformDispatcher.platformBrightness,
  );
  bool get reduceMotion => localPreferences['reduceMotion'] == true;

  DataMap get runtime => object(snapshot['recommendationState']);
  DataMap get night => object(snapshot['nightBusiness']);
  DataMap get automation => object(business['automation']);

  /// 诊断列表可以短时展示同单上次回执，业务操作和人工确认仍使用 [automation]。
  List<DataMap> serviceDiagnostics({required bool rare}) =>
      records(automation[rare ? 'rareDiagnostics' : 'normalDiagnostics']);
  DataMap get recommendations => object(business['recommendations']);

  /// 订单分配色是只读身份事实，真实会话可在制作规则刷新期间独立保留。
  List<DataMap> get orderColors =>
      records(object(business['gameUiTargets'])['orderColors']);

  /// 页面只读订单投影；生产由会话补充严格 sourceContext 核验，预览用同一纯值算法。
  DataMap get serviceOrders => !connected
      ? const {}
      : projectLiveServiceOrders(
          snapshot,
          recommendations,
          contextMatches: true,
          calculationFailed: business['error'] != null,
          current: business['isCurrent'] == true,
        );
  List<DataMap> catalogItems(String key) => records(catalog[key]);
  String itemName(String key, Object? id) {
    for (final item in catalogItems(key)) {
      if (item['id'] == id) return label(item['name']);
    }
    return id == null ? '—' : '编号 $id';
  }

  Future<void> connect(String endpoint, String token, String deviceLabel);

  /// 名称属于设备登记信息，与连接地址和 Token 的来源锁无关。
  Future<void> renameDevice(String name) =>
      mutate('/devices/rename', body: {'label': name.trim()});

  /// 使用当前来源及凭据重试，不接受页面提供的新地址、Token 或设备名称。
  /// 默认实现供内存模型使用；生产实现同时重试尚未完成的原生初始化。
  Future<void> retryConnection() => refresh();
  Future<void> refresh();
  Future<void> readResource(
    String path, {
    Map<String, String> query = const {},
  });

  /// 诊断页的两个只读资源属于同一个订阅组；页面只调用此入口，不自行启动
  /// 两个可能互相撤销的加载。生产实现仍保留离页、重连与迟到响应校验。
  Future<void> refreshDiagnostics() async {
    await readResource('/logs/settings');
    await readResource('/logs/packages');
  }

  Future<void> mutate(
    String path, {
    Map<String, String> query = const {},
    DataMap? body,
    bool localOnly = false,
  });
  Future<void> queryRecommendations({
    required String kind,
    String selectedPlace = '',
    int? customerId,
    String foodTag = '',
    String beverageTag = '',
    bool includeDisplayPlans = false,
  });
  Future<void> updateProfile(DataMap changes);

  /// 经营效果在所有评分模式下均可调整；普通目标仅能在自定义模式编辑。
  /// 两个入口共用这次合并，只修改指定目标的叶字段，并校验目标身份、保留列表顺序。
  /// 生产模型将在共享配置请求出队时传入当时的排序配置，避免旧表单覆盖先前的更改。
  @protected
  DataMap mergeSortObjective(DataMap sort, String key, DataMap changes) {
    if (sort['preset'] != 'custom' &&
        !CompanionProfile.effectObjectiveKeys.contains(key)) {
      throw StateError('评分模式已经变化，请先切换为自定义再调整参数。');
    }
    final objectives = records(sort['objectives']);
    if (objectives.where((item) => item['key'] == key).length != 1 ||
        changes.keys.any(
          (field) => !{'weight', 'enabled', 'direction'}.contains(field),
        )) {
      throw ArgumentError('评分目标或字段无效，请刷新设置后重试。');
    }
    return {
      ...sort,
      'objectives': [
        for (final item in objectives)
          item['key'] == key ? {...item, ...changes} : item,
      ],
    };
  }

  Future<void> updateSortObjective(String key, DataMap changes) =>
      updateProfile({
        'recommendationSortProfile': mergeSortObjective(
          object(profile['recommendationSortProfile']),
          key,
          changes,
        ),
      });

  /// 模式本身随共享配置保存。固定预设只替换常规目标，两项经营效果始终沿用当前值。
  Future<void> updateSortMode(String mode) => updateProfile({
    'recommendationSortProfile': CompanionProfile.selectSortMode(
      object(profile['recommendationSortProfile']),
      mode,
    ),
  });

  Future<void> updateLocal(DataMap changes);
  Future<void> acknowledgeBarrier(
    int sequence, {
    required String expectedSessionId,
    required int expectedGeneration,
  });
  Future<void> retryOrder(String kind, String key);

  /// 重新规划只针对确认时的订单与经营生命周期；生产实现还需拒绝在途及未知结果。
  Future<void> resetOrder(
    String kind,
    String key, {
    required String expectedSessionId,
    required int expectedGeneration,
  }) async {
    throw UnsupportedError('当前模型不支持重新规划订单。');
  }

  Future<void> platformCommand(String command);
  Future<void> importHistory(String path);

  /// 路由切换只改变读取订阅，不能隐式改变共享配置或自动化许可。
  void activatePage(int index) {}

  /// 子页面离开时撤销附加资源订阅；正在进行的读取只允许完成，不允许覆盖新页面。
  void clearResourceSubscription() {}

  /// 离开推荐页或条件失效时取消查询轮询；不影响经营业务或自动化。
  void clearRecommendationQuery() {}
}
