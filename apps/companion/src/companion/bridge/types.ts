/**
 * 本地 WSS 网页桥接的前端类型。
 *
 * 这些类型只描述 Tauri 后端（`apps/companion/src-tauri/src/bridge/`）暴露的状态与消息外壳；
 * V1 推荐消息本体由 `v1-request.ts` 和 `v1-result.ts` 负责。
 */

export type BridgeConnectionState =
  | 'stopped'
  | 'starting'
  | 'listening'
  | 'waiting-browser'
  | 'connected'
  | 'error';

export interface BridgeErrorView {
  code: string;
  message: string;
}

export interface BridgeClientView {
  name: string;
  version: string;
}

/** `bridge_status` / `bridge-status-changed` 的稳定结构。 */
export interface BridgeStatus {
  state: BridgeConnectionState;
  endpoint: string | null;
  instanceId: string | null;
  protocolVersion: number;
  maxInFlight: number | null;
  heartbeatIntervalMs: number | null;
  port: number | null;
  loopbackOnly: boolean;
  allowedOrigin: string;
  browserAuthorized: boolean;
  /** 网页上报升级后，后端已准备新的启动地址；需要用户点击重新打开。 */
  relaunchPending: boolean;
  client: BridgeClientView | null;
  error: BridgeErrorView | null;
}

/**
 * `bridge_start` 的返回。
 *
 * `launchUrl` 与 `pairingToken` 含一次性配对密钥，前端不得记录、持久化或展示。
 */
export interface BridgeLaunch {
  endpoint: string;
  instanceId: string;
  pairingToken: string;
  protocolVersion: number;
  launchUrl: string;
  port: number;
  allowedOrigin: string;
  reused: boolean;
}

export type BridgeRequestOutcome = 'result' | 'error' | 'cancelled' | 'disconnected';

export interface BridgeRequestSettledEvent {
  requestId: string;
  outcome: BridgeRequestOutcome;
}

export interface BridgeMessageEvent {
  direction: 'inbound';
  message: unknown;
}

/** 网页返回的推荐结果消息（已通过前端结构校验）。 */
export interface V1MealResult {
  beverage_id: number;
  price: number;
  rating: WebMealRating;
  food: {
    recipe_id: number;
    extra_ingredient_ids: number[];
  };
}

export type WebMealRating = 'exbad' | 'bad' | 'norm' | 'good' | 'exgood';

export interface V1ResultMessage {
  type: 'recommendation.result';
  request_id: string;
  meals: V1MealResult[];
}

export interface V1RequestErrorMessage {
  type: 'recommendation.error';
  request_id: string;
  code: string;
  details?: {
    path?: string;
    reason?: string;
  };
}

export interface V1CancelledMessage {
  type: 'recommendation.cancelled';
  request_id: string;
}

export type V1InboundRecommendationMessage =
  | V1ResultMessage
  | V1RequestErrorMessage
  | V1CancelledMessage;

/** 稀客推荐页发起来源选择（与 `CompanionPreferences.recommendationSource` 对应）。 */
export type RecommendationSourceChoice = 'builtin' | 'web';