import type {
  BridgeLaunch,
  BridgeMessageEvent,
  BridgeRequestSettledEvent,
  BridgeStatus,
} from '@/companion/bridge/types';
import { isTauriRuntime } from '@/lib/tauri-runtime';

/**
 * Tauri 侧桥接服务适配。
 *
 * 后端的命令、事件与校验由 `apps/companion/src-tauri/src/bridge/` 负责；这里只做命令名、
 * 参数和错误的薄封装。令牌与启动地址绝不写入日志或持久化。
 *
 * Tauri API 使用动态导入，避免浏览器预览下把桌面依赖并入主 chunk。
 */

export const BRIDGE_STATUS_EVENT = 'bridge-status-changed';
export const BRIDGE_MESSAGE_EVENT = 'bridge-message';
export const BRIDGE_REQUEST_SETTLED_EVENT = 'bridge-request-settled';
export const BRIDGE_ERROR_EVENT = 'bridge-error';

/** 浏览器开发模式没有 Tauri 桥接后端。 */
export function isBridgeSupported(): boolean {
  return isTauriRuntime();
}

/** 把后端 `bridge:<code>:<message>` 错误转成可展示的短中文原因。 */
export function describeBridgeError(error: unknown): string {
  const raw = error instanceof Error ? error.message : String(error ?? '');
  const match = /^bridge:([a-z-]+):(.*)$/u.exec(raw.trim());
  if (!match) return raw.trim() || '网页桥接调用失败';
  const [, code, detail] = match;
  const known: Record<string, string> = {
    bind: '本地端口无法监听',
    busy: '网页并发已满，请稍后重试',
    entropy: '系统随机源不可用',
    internal: '桥接内部错误',
    'invalid-request': '请求被网页桥接拒绝',
    'no-pending-launch': '请先启动网页',
    'not-connected': '网页尚未连接',
    'not-running': '桥接服务未启动',
    'open-failed': '无法加载后台推荐服务或登录授权窗口',
    tls: '本地 TLS 证书不可用',
    unsupported: '当前平台不支持网页桥接',
  };
  const reason = known[code] ?? '桥接调用失败';
  return detail ? `${reason}（${detail}）` : reason;
}

export async function readBridgeStatus(): Promise<BridgeStatus> {
  const { invoke } = await import('@tauri-apps/api/core');
  return invoke<BridgeStatus>('bridge_status');
}

/**
 * 启动或复用监听服务并生成一次页面启动令牌。
 *
 * 返回值含启动地址，只允许原样交给 `openBridgePage`，不得记录或持久化。
 */
export async function startBridge(): Promise<BridgeLaunch> {
  const { invoke } = await import('@tauri-apps/api/core');
  return invoke<BridgeLaunch>('bridge_start');
}

/** 默认在后台连接；只有用户点击登录时才显示官方授权页面。 */
export async function openBridgePage(authorize = false): Promise<void> {
  const { invoke } = await import('@tauri-apps/api/core');
  await invoke('bridge_open', { authorize });
}

export async function stopBridge(): Promise<BridgeStatus> {
  const { invoke } = await import('@tauri-apps/api/core');
  return invoke<BridgeStatus>('bridge_stop');
}

export async function sendBridgeRequest(request: unknown): Promise<{ requestId: string; inFlight: number }> {
  const { invoke } = await import('@tauri-apps/api/core');
  return invoke<{ requestId: string; inFlight: number }>('bridge_request', { request });
}

export async function cancelBridgeRequest(requestId: string): Promise<void> {
  const { invoke } = await import('@tauri-apps/api/core');
  await invoke('bridge_cancel', { requestId });
}

/**
 * 订阅后端事件；浏览器开发模式下静默返回空清理函数。
 *
 * @param handlers 事件回调集合。
 * @returns 取消全部订阅的函数。
 */
export function subscribeBridgeEvents(handlers: {
  onStatus: (status: BridgeStatus) => void;
  onMessage: (event: BridgeMessageEvent) => void;
  onSettled: (event: BridgeRequestSettledEvent) => void;
  onError: (error: { code: string; message: string }) => void;
}): () => void {
  if (!isBridgeSupported()) return () => {};

  let disposed = false;
  const unlisten: Array<() => void> = [];

  void import('@tauri-apps/api/event')
    .then(({ listen }) => {
      if (disposed) return;
      const register = <T,>(event: string, handler: (payload: T) => void) => {
        void listen<T>(event, (payload) => {
          if (!disposed) handler(payload.payload);
        })
          .then((next) => {
            if (disposed) {
              next();
              return;
            }
            unlisten.push(next);
          })
          .catch(() => {
            // 后端未注册该事件时保持静默：设置页仍可通过 bridge_status 读取状态。
          });
      };

      register<BridgeStatus>(BRIDGE_STATUS_EVENT, handlers.onStatus);
      register<BridgeMessageEvent>(BRIDGE_MESSAGE_EVENT, handlers.onMessage);
      register<BridgeRequestSettledEvent>(BRIDGE_REQUEST_SETTLED_EVENT, handlers.onSettled);
      register<{ code: string; message: string }>(BRIDGE_ERROR_EVENT, handlers.onError);
    })
    .catch(() => {
      // 浏览器预览没有事件通道。
    });

  return () => {
    disposed = true;
    for (const stop of unlisten) stop();
    unlisten.length = 0;
  };
}