import { useCallback, useEffect, useRef, useState } from 'react';
import {
  cancelBridgeRequest,
  describeBridgeError,
  openBridgePage,
  readBridgeStatus,
  sendBridgeRequest,
  startBridge,
  stopBridge,
  subscribeBridgeEvents,
} from '@/companion/bridge/service';
import type {
  BridgeRequestOutcome,
  BridgeStatus,
  V1InboundRecommendationMessage,
} from '@/companion/bridge/types';
import type { V1RecommendationRequest } from '@/companion/bridge/v1-request';
import { parseInboundRecommendationMessage } from '@/companion/bridge/v1-result';

/**
 * 网页桥接的前端生命周期。
 *
 * Hook 只负责 Tauri 命令/事件、状态与请求关联；请求参数映射和结果校验分别在
 * `bridge/v1-request.ts`、`bridge/v1-result.ts` 中完成。
 */

export type WebBridgeResponse =
  | { kind: 'result'; message: Extract<V1InboundRecommendationMessage, { type: 'recommendation.result' }> }
  | { kind: 'error'; code: string; path?: string; reason?: string }
  | { kind: 'cancelled' }
  | { kind: 'disconnected' };

export type BridgeAction = 'launch' | 'open' | 'stop';

export interface WebRecommendationController {
  supported: boolean;
  status: BridgeStatus | null;
  error: string;
  busy: BridgeAction | null;
  /** 用户主动登录：加载内置授权页，连接成功后由后端隐藏。 */
  launch: () => Promise<void>;
  openPage: () => Promise<void>;
  stop: () => Promise<void>;
  request: (request: V1RecommendationRequest) => Promise<WebBridgeResponse>;
  cancel: (requestId: string) => void;
}

interface PendingRequest {
  resolve: (response: WebBridgeResponse) => void;
}

const STATUS_POLL_INTERVAL_MS = 5000;

export function useRecommendationBridge({ supported, enabled }: { supported: boolean; enabled: boolean }): WebRecommendationController {
  const [status, setStatus] = useState<BridgeStatus | null>(null);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState<BridgeAction | null>(null);
  const pendingRef = useRef(new Map<string, PendingRequest>());
  const sequenceRef = useRef(0);
  // 后端已为 client-update 准备新启动地址时，重新打开不应再轮换令牌。
  const relaunchPendingRef = useRef(false);

  const settle = useCallback((requestId: string, response: WebBridgeResponse) => {
    const pending = pendingRef.current.get(requestId);
    if (!pending) return;
    pendingRef.current.delete(requestId);
    pending.resolve(response);
  }, []);

  const settleAll = useCallback((response: WebBridgeResponse) => {
    for (const [requestId, pending] of pendingRef.current) {
      pendingRef.current.delete(requestId);
      pending.resolve(response);
    }
  }, []);

  useEffect(() => {
    if (!supported) return undefined;
    let disposed = false;

    void readBridgeStatus()
      .then((next) => {
        if (disposed) return;
        relaunchPendingRef.current = next.relaunchPending;
        setStatus(next);
      })
      .catch((cause) => {
        if (!disposed) setError(describeBridgeError(cause));
      });

    const unsubscribe = subscribeBridgeEvents({
      onStatus: (next) => {
        if (disposed) return;
        relaunchPendingRef.current = next.relaunchPending;
        setStatus(next);
        if (next.state !== 'connected') {
          // 断线后所有在途请求都不会再有结果；后端也会发送 settled/disconnected，
          // 这里兜底避免请求 Promise 悬挂。
          settleAll({ kind: 'disconnected' });
        }
      },
      onMessage: (event) => {
        if (disposed) return;
        const parsed = parseInboundRecommendationMessage(event.message);
        if (!parsed.ok) return;
        const message = parsed.message;
        if (message.type === 'recommendation.result') {
          settle(message.request_id, { kind: 'result', message });
          return;
        }
        if (message.type === 'recommendation.cancelled') {
          settle(message.request_id, { kind: 'cancelled' });
          return;
        }
        settle(message.request_id, {
          kind: 'error',
          code: message.code,
          ...(message.details?.path ? { path: message.details.path } : {}),
          ...(message.details?.reason ? { reason: message.details.reason } : {}),
        });
      },
      onSettled: (event) => {
        if (disposed) return;
        const outcome: BridgeRequestOutcome = event.outcome;
        if (outcome === 'cancelled') {
          settle(event.requestId, { kind: 'cancelled' });
        } else if (outcome === 'disconnected') {
          settle(event.requestId, { kind: 'disconnected' });
        } else if (outcome === 'error') {
          settle(event.requestId, { kind: 'error', code: 'recommendation-failed' });
        }
        // `result` 由 bridge-message 携带完整结果后自行结算。
      },
      onError: (event) => {
        if (disposed) return;
        setError(event.message || event.code);
      },
    });

    const poll = setInterval(() => {
      void readBridgeStatus()
        .then((next) => {
          if (!disposed) setStatus(next);
        })
        .catch(() => {
          // 轮询失败不覆盖最后一次有效状态；事件仍是主通道。
        });
    }, STATUS_POLL_INTERVAL_MS);

    return () => {
      disposed = true;
      clearInterval(poll);
      unsubscribe();
      settleAll({ kind: 'disconnected' });
    };
  }, [settle, settleAll, supported]);

  useEffect(() => {
    if (!supported) return undefined;
    let disposed = false;
    void (async () => {
      try {
        if (!enabled) {
          const next = await stopBridge();
          if (!disposed) setStatus(next);
          return;
        }
        const current = await readBridgeStatus();
        if (disposed) return;
        if (current.state === 'connected') {
          setStatus(current);
          return;
        }
        setBusy('launch');
        setError('');
        if (current.state === 'stopped' || current.state === 'error') await startBridge();
        if (disposed) return;
        await openBridgePage();
        const next = await readBridgeStatus();
        if (!disposed) {
          relaunchPendingRef.current = next.relaunchPending;
          setStatus(next);
        }
      } catch (cause) {
        if (!disposed) setError(describeBridgeError(cause));
      } finally {
        if (!disposed) setBusy(null);
      }
    })();
    return () => { disposed = true; };
  }, [enabled, supported]);

  const launch = useCallback(async () => {
    if (!supported || busy) return;
    setBusy('launch');
    setError('');
    try {
      await startBridge();
      await openBridgePage(true);
      const next = await readBridgeStatus();
      relaunchPendingRef.current = next.relaunchPending;
      setStatus(next);
    } catch (cause) {
      setError(describeBridgeError(cause));
    } finally {
      setBusy(null);
    }
  }, [busy, supported]);

  const openPage = useCallback(async () => {
    if (!supported || busy) return;
    setBusy('open');
    setError('');
    try {
      // 普通“重新打开”必须轮换页面令牌；后端已为 client-update 准备好新地址时直接打开。
      if (!relaunchPendingRef.current) {
        await startBridge();
      }
      await openBridgePage();
    } catch (cause) {
      setError(describeBridgeError(cause));
    } finally {
      setBusy(null);
    }
  }, [busy, supported]);

  const stop = useCallback(async () => {
    if (!supported || busy) return;
    setBusy('stop');
    setError('');
    try {
      const next = await stopBridge();
      relaunchPendingRef.current = next.relaunchPending;
      setStatus(next);
      settleAll({ kind: 'disconnected' });
    } catch (cause) {
      setError(describeBridgeError(cause));
    } finally {
      setBusy(null);
    }
  }, [busy, settleAll, supported]);

  const request = useCallback(async (payload: V1RecommendationRequest): Promise<WebBridgeResponse> => {
    if (!supported) return { kind: 'error', code: 'unsupported' };
    sequenceRef.current += 1;
    const requestId = payload.request_id;
    const promise = new Promise<WebBridgeResponse>((resolve) => {
      pendingRef.current.set(requestId, { resolve });
    });
    try {
      await sendBridgeRequest(payload);
    } catch (cause) {
      pendingRef.current.delete(requestId);
      const message = describeBridgeError(cause);
      setError(message);
      return { kind: 'error', code: 'send-failed', reason: message };
    }
    return promise;
  }, [supported]);

  const cancel = useCallback((requestId: string) => {
    if (!supported) return;
    void cancelBridgeRequest(requestId).catch(() => {
      // 连接已断开时取消命令会失败；请求已由断线兜底结算。
    });
  }, [supported]);

  return {
    supported,
    status,
    error,
    busy,
    launch,
    openPage,
    stop,
    request,
    cancel,
  };
}