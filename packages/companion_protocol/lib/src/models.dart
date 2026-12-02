import 'json.dart';
import 'profile.dart';

/// 业务查询、设备注册和人工交互分别协商版本，不能以其中一个版本代替其余协议检查。
const businessProtocolVersion = 1;
const deviceProtocolVersion = 1;
const interactionProtocolVersion = 3;

/// 设备权威使用服务端修订进行 CAS；本地缓存只为展示和生成预期修订。
class DeviceAuthorityState {
  DeviceAuthorityState.fromJson(JsonMap value) : json = jsonMap(value) {
    requireOperationSuccess(json);
    if (jsonInt(json, 'protocolVersion') != deviceProtocolVersion ||
        jsonInt(json, 'profileSchemaVersion') !=
            CompanionProfile.schemaVersion) {
      throw const ApiException('incompatible', '设备配置协议不兼容，请安装成套客户端和 Mod。');
    }
    activeProfile = CompanionProfile(jsonMap(json['activeProfile']));
    currentDeviceProfile = CompanionProfile(
      jsonMap(json['currentDeviceProfile']),
    );
    if (registryId.isEmpty ||
        authorityRevision <= 0 ||
        currentDeviceId.isEmpty ||
        activeProfileHash.isEmpty) {
      throw const FormatException('设备权威缺少完整身份。');
    }
  }
  final JsonMap json;
  late final CompanionProfile activeProfile;
  late final CompanionProfile currentDeviceProfile;
  String get registryId => jsonString(json, 'registryId');
  int get authorityRevision => jsonInt(json, 'authorityRevision');
  int get stateRevision => jsonInt(json, 'stateRevision');
  String get primaryDeviceId => jsonString(json, 'primaryDeviceId');
  String get currentDeviceId => jsonString(json, 'currentDeviceId');
  bool get currentDeviceIsPrimary => jsonBool(json, 'currentDeviceIsPrimary');
  int get activeProfileRevision => jsonInt(json, 'activeProfileRevision');
  String get activeProfileHash => jsonString(json, 'activeProfileHash');
  int get currentDeviceProfileRevision =>
      jsonInt(json, 'currentDeviceProfileRevision');
  String get currentDeviceProfileHash =>
      jsonString(json, 'currentDeviceProfileHash');
  String? get pendingSyncId =>
      json['pendingSyncId'] == null ? null : jsonString(json, 'pendingSyncId');
  List<JsonMap> get devices => jsonObjects(json['devices']);
}

/// 一次租约请求的服务端结果；拒绝也是有效响应，不在构造阶段转换为传输异常。
/// [owned] 只表示该响应中的归属，实际执行还须核对本地期限、权威修订及会话状态。
class AutomationLease {
  AutomationLease.fromJson(JsonMap value) : json = jsonMap(value) {
    jsonBool(json, 'ok');
    jsonBool(json, 'owned');
    if (ttlMs <= 0 || ttlMs > 60000) throw const FormatException('租约 TTL 无效。');
  }
  final JsonMap json;
  bool get ok => jsonBool(json, 'ok');
  bool get owned => ok && jsonBool(json, 'owned');
  int get ttlMs => jsonInt(json, 'ttlMs');
  int get authorityRevision => jsonInt(json, 'authorityRevision', fallback: 0);
  String get error => jsonString(json, 'error', fallback: '');
  String get ownerLabel => jsonString(json, 'ownerLabel', fallback: '');
}

/// 完整游戏快照只读保存领域载荷；动作会话必须显式读取，不能从列表位置推断。
class GameSnapshot {
  GameSnapshot.fromJson(JsonMap value) : json = jsonMap(value) {
    if (json['unchanged'] == true)
      throw const FormatException('unchanged 必须合并已有快照后再构造。');
  }
  final JsonMap json;
  String get signature => jsonString(json, 'snapshotSignature', fallback: '');
  String get automationSessionId =>
      jsonString(json, 'automationSessionId', fallback: '');
  int get nightBusinessGeneration =>
      jsonInt(json, 'nightBusinessGeneration', fallback: 0);
  bool get nightActive =>
      json['nightBusinessLifecyclePhase'] == 'Active' &&
      nightBusinessGeneration > 0;
  String get runtimeDataSignature =>
      jsonString(json, 'runtimeDataSignature', fallback: '');
  bool get runtimeDataComplete =>
      jsonBool(json, 'runtimeDataComplete', fallback: false);
}

/// 展示边界不含倒计时或库存变化；只读旧结果可保留，但不能因此恢复执行权。
class BusinessSourceContext {
  BusinessSourceContext.fromJson(JsonMap value) : json = jsonMap(value) {
    jsonMap(json['snapshot']);
    final authority = jsonMap(json['authority']);
    if (jsonString(authority, 'registryId').isEmpty ||
        jsonString(authority, 'activeProfileHash').isEmpty) {
      throw const FormatException('展示上下文缺少权威身份。');
    }
  }
  final JsonMap json;
  String get key => canonicalJson(json);

  /// 订单卡的颜色和已测版面属于当前经营中的精确订单。更换锅具或制作效果只撤回
  /// 未重新验证的配方。流行标签完整性、阶段内挑战进度同理。场景、挑战/阶段、权威
  /// 配置、目录以及未来新增的未知上下文仍按严格边界处理。
  /// 这个键只供显示使用，不能替代 [key] 核实推荐、动作或租约。
  String get orderAppearanceKey => canonicalJson({
    ...json,
    'snapshot': {
      for (final entry in (json['snapshot']! as JsonMap).entries)
        if (entry.key != 'nightCooking' &&
            entry.key != 'popularity' &&
            entry.key != 'specialBusiness')
          entry.key: entry.value,
      'specialBusiness': switch ((json['snapshot']!
          as JsonMap)['specialBusiness']) {
        final JsonMap special => {
          for (final key in [
            'active',
            'challengeTypeAvailable',
            'challengeType',
            'phase',
          ])
            key: special[key],
        },
        final value => value,
      },
    },
  });

  /// 与 C# GetPlacedCookerModels 和 GetPlacedCookerProfiles 使用相同的可选实物。
  /// 同型号且行为一致时合并，多部同型号的数据冲突则标为未知。坐标和忙闲仅服务预约。
  static JsonMap _nightCookingContext(JsonMap state, JsonMap rules) {
    final models = <String, Set<int>>{};
    final profiles = <String, JsonMap>{};
    var hasNativeEffects = false;
    final placed = state['placedCookers'];
    if (placed is List) {
      for (final cooker in placed.whereType<JsonMap>()) {
        if (cooker.containsKey('nativeEffect')) hasNativeEffects = true;
        final id = cooker['cookerId'];
        final names = cooker['typeNames'];
        if (cooker['couldOpen'] != true ||
            cooker['challengeLocked'] == true ||
            id is! num ||
            !id.isFinite ||
            id != id.truncate()) {
          continue;
        }
        if (names is List) {
          for (final name in names.whereType<String>()) {
            (models[name] ??= <int>{}).add(id.toInt());
          }
        }
        final key = id.toInt().toString();
        final effect = cooker['nativeEffect'];
        final types = cooker['typeIds'];
        final profile = {
          if (effect is JsonMap)
            for (final field in _nativeCookerFields)
              if (effect.containsKey(field)) field: _effectValue(effect[field]),
          'types': types is List
              ? (types
                    .map(_effectValue)
                    .whereType<int>()
                    .where((id) => id >= 1 && id <= 5)
                    .toSet()
                    .toList()
                  ..sort())
              : const <int>[],
        };
        final previous = profiles[key];
        if (previous == null) {
          profiles[key] = profile;
        } else if (previous.isNotEmpty &&
            canonicalJson(previous) != canonicalJson(profile)) {
          profiles[key] = const {};
        }
      }
    }
    return {
      'rules': rules['signature'],
      'complete': state['placedCookerSnapshotComplete'],
      'models': {
        for (final entry in models.entries)
          entry.key: entry.value.toList()..sort(),
      },
      if (hasNativeEffects) 'profiles': profiles,
    };
  }

  /// 锅类另按集合传递。这些字段来自当前游戏资产，未知附加文字不应使已有展示失效。
  static const _nativeCookerFields = [
    'behavior',
    'baseTimeMultiplier',
    'baseReorderBonus',
    'extraTimeMultiplier',
    'meatTimeMultiplier',
    'extraReorderBonus',
    'meatTagId',
    // 与宿主使用相同的行为字段生成显示上下文，避免核能锅的概率变化后沿用旧方案。
    'fullQteFailureProbability',
  ];

  /// 原生 float 的 1 和 1.0 表示同一倍率。C# 在展示作用域中将整数值编码成整数，
  /// 这里消除 JSON 数字写法的差异，避免客户端把同一组倍率当成新的效果。
  static Object? _effectValue(Object? value) =>
      value is double && value.isFinite && value == value.truncate()
      ? value.toInt()
      : value;

  static BusinessSourceContext fromSnapshot(
    GameSnapshot snapshot,
    DeviceAuthorityState authority,
  ) {
    const fields = [
      'automationSessionId',
      'nightBusinessGeneration',
      'nightBusinessLifecyclePhase',
      'activeSceneName',
      'runtimeLoaded',
      'runtimeDaySceneGeneration',
      'runtimeDaySceneReady',
      'runtimeDataSignature',
    ];
    const specialFields = [
      'active',
      'challengeTypeAvailable',
      'challengeType',
      'phase',
      'foodTargetTags',
      'beverageTargetTags',
      'requiredExtraIngredientIds',
      'yuumaFoodTargetRevision',
      'wackyKoishiShieldBroken',
      'wackyKoishiFoodPreferenceTags',
      'wackyKoishiFoodHateTags',
      'wackyKoishiBeveragePreferenceTags',
      // 与服务端展示作用域同步：原生等级映射及其有效性变化必须撤回旧推荐。
      // 错误说明只用于诊断；不将会变化的说明文字当作新的评分规则。
      'wackyKoishiRulesAvailable',
      'wackyKoishiRuleRevision',
      'wackyKoishiLevelToDamage',
    ];
    final rawSpecial = snapshot.json['specialBusiness'];
    final special = rawSpecial == null ? null : jsonMap(rawSpecial);
    final rawState = snapshot.json['recommendationState'];
    final state = rawState == null ? null : jsonMap(rawState);
    // 与服务端采用同一完整规则边界：顺序及重复项不改变集合语义，任一集合或可用性
    // 改变则撤回旧推荐。旧协议未声明此能力时保持null，不能自行推断已完整读取。
    final popularity = state?.containsKey('popularityTagsAvailable') != true
        ? null
        : <String, Object?>{
            'popularityTagsAvailable': state!['popularityTagsAvailable'],
            for (final field in [
              'popularFoodTags',
              'popularHateFoodTags',
              'popularBeverageTags',
              'popularHateBeverageTags',
            ])
              field: state[field] is List
                  ? ((state[field] as List)
                        .map((tag) => tag is String ? tag : '')
                        .toSet()
                        .toList()
                      ..sort())
                  : state[field],
          };
    return BusinessSourceContext.fromJson({
      'snapshot': {
        for (final field in fields) field: snapshot.json[field],
        'popularity': popularity,
        // 旧版宿主不会发送此字段，保留其原有 canonicalJson 形状以继续匹配旧结果。
        if (state?['nightCookingRules'] case final JsonMap rules)
          'nightCooking': _nightCookingContext(state!, rules),
        'specialBusiness': special == null
            ? null
            : {
                for (final field in specialFields) field: special[field],
                for (final field in ['currentValue', 'maxValue', 'targetValue'])
                  field: special['wackyKoishiShieldBroken'] == true
                      ? special[field]
                      : null,
                'error': special['challengeTypeAvailable'] != true
                    ? special['error']
                    : null,
              },
      },
      'authority': {
        'registryId': authority.registryId,
        'authorityRevision': authority.authorityRevision,
        'activeProfileRevision': authority.activeProfileRevision,
        'activeProfileHash': authority.activeProfileHash,
      },
    });
  }
}

/// 服务端业务计算结果及其来源标识。载荷可以存在但已过期，不能仅凭非空结果执行操作。
/// [currentFor] 同时匹配快照签名和展示上下文；只读保留策略由会话层另行决定。
class BusinessStatus {
  BusinessStatus.fromJson(JsonMap value) : json = jsonMap(value) {
    if (jsonInt(json, 'protocolVersion') != businessProtocolVersion) {
      throw const ApiException('incompatible', '业务协议不兼容，请安装成套客户端和 Mod。');
    }
    jsonBool(json, 'isCurrent');
    jsonBool(json, 'pending');
    if (json['inputVersion'] != null) jsonString(json, 'inputVersion');
  }
  final JsonMap json;
  bool get isCurrent => jsonBool(json, 'isCurrent');
  bool get pending => jsonBool(json, 'pending');
  String? get error => json['error'] == null ? null : jsonString(json, 'error');
  String get sourceSnapshotSignature =>
      jsonString(json, 'sourceSnapshotSignature', fallback: '');
  BusinessSourceContext? get sourceContext => json['sourceContext'] == null
      ? null
      : BusinessSourceContext.fromJson(jsonMap(json['sourceContext']));
  JsonMap? get recommendations =>
      json['recommendations'] == null ? null : jsonMap(json['recommendations']);
  JsonMap? get automation =>
      json['automation'] == null ? null : jsonMap(json['automation']);

  /// 服务端声明、非空快照签名和权威上下文必须共同一致；缺少任一证据均返回 false。
  bool currentFor(GameSnapshot? snapshot, BusinessSourceContext? context) =>
      error == null &&
      isCurrent &&
      snapshot != null &&
      snapshot.signature.isNotEmpty &&
      sourceSnapshotSignature == snapshot.signature &&
      context != null &&
      sourceContext?.key == context.key;
}

/// 页面订阅中的查询意图；同一会话更新时替换原意图，普通与稀客由 kind 区分。
/// 构造器只编码用户条件，不允许上传库存、预算或客户端计算的推荐结果。
class PageQuery {
  PageQuery.normal(String place)
    : json = jsonMap({
        'protocolVersion': businessProtocolVersion,
        'kind': 'normal',
        'selectedPlace': place,
      }) {
    if (place.length > 100) throw const FormatException('地点过长。');
  }
  PageQuery.rare(
    int customerId, {
    String foodTag = '',
    String beverageTag = '',
    bool includeDisplayPlans = false,
  }) : json = jsonMap({
         'protocolVersion': businessProtocolVersion,
         'kind': 'rare',
         'customerId': customerId,
         'foodTag': foodTag,
         'beverageTag': beverageTag,
         // 只有完整方案模式向服务端请求经过配对的结果；旧的两个单品页签保留原查询键。
         if (includeDisplayPlans) 'includeDisplayPlans': true,
       }) {
    if (customerId < 0 || foodTag.length > 100 || beverageTag.length > 100)
      throw const FormatException('稀客查询无效。');
  }
  final JsonMap json;
  String get kind => jsonString(json, 'kind');
  String get key => canonicalJson(json);
}

/// 页面查询的计算状态与只读载荷；重新计算期间可能保留旧载荷。
/// pending、error 和 isCurrent 分别描述等待、错误与当前性，调用者须结合当前查询意图
/// 及来源上下文决定展示，不能将旧载荷当作新查询完成。
class PageResult {
  PageResult.fromJson(JsonMap value) : json = jsonMap(value) {
    if (jsonInt(json, 'protocolVersion') != businessProtocolVersion)
      throw const ApiException('incompatible', '页面推荐协议不兼容。');
    jsonBool(json, 'isCurrent');
    jsonBool(json, 'pending');
  }
  final JsonMap json;
  JsonMap? get result =>
      json['result'] == null ? null : jsonMap(json['result']);
  bool get isCurrent => jsonBool(json, 'isCurrent');
  bool get pending => jsonBool(json, 'pending');
  String? get error => json['error'] == null ? null : jsonString(json, 'error');
  BusinessSourceContext? get sourceContext => json['sourceContext'] == null
      ? null
      : BusinessSourceContext.fromJson(jsonMap(json['sourceContext']));
  String get sourceSnapshotSignature =>
      jsonString(json, 'sourceSnapshotSignature', fallback: '');
}
