import { useEffect, useMemo, useRef, useState } from 'react';
import {
  buildWebRecommendationRequest,
  buildWebRequestId,
} from '@/companion/bridge/v1-request';
import type { V1RecommendationRequest } from '@/companion/bridge/v1-request';
import {
  evaluateWebRecommendationResult,
  type WebMealView,
} from '@/companion/bridge/v1-result';
import type { WebRecommendationController } from '@/companion/features/bridge/useRecommendationBridge';
import type { CompanionPreferences } from '@/companion/preferences';
import type { RecommendationStateSnapshot, RuntimeSets } from '@/companion/types';
import type { RareCustomerCatalogItem } from '@/lib/catalog-types';
import type { RecommendationDataSet } from '@/lib/recommendation-data';

export interface WebRareRecommendationState {
  meals: WebMealView[];
  pending: boolean;
  error: string;
  /** 请求可发送但语义不完整的提示（例如双流行趋势无法表达）。 */
  warning: string;
}

const EMPTY_STATE: WebRareRecommendationState = { meals: [], pending: false, error: '', warning: '' };

/**
 * 稀客推荐页的网页请求编排。
 *
 * 只在“网页来源 + 已连接 + 普通稀客 + 选择完整”时发请求；上下文变化时取消在途请求，
 * 并用 generation 丢弃迟到响应（旧响应不会覆盖新选择）。结果只用于展示，不写回内置主方案。
 */
export function useWebRareRecommendations({
  enabled,
  connected,
  request,
  cancel,
  customer,
  foodTag,
  beverageTag,
  runtime,
  runtimeSets,
  data,
  preferences,
}: {
  enabled: boolean;
  connected: boolean;
  request: WebRecommendationController['request'];
  cancel: WebRecommendationController['cancel'];
  customer: RareCustomerCatalogItem | null;
  foodTag: string;
  beverageTag: string;
  runtime: RecommendationStateSnapshot | null;
  runtimeSets: RuntimeSets | null;
  data: RecommendationDataSet;
  preferences: CompanionPreferences;
}): WebRareRecommendationState {
  const [state, setState] = useState<WebRareRecommendationState>(EMPTY_STATE);
  const generationRef = useRef(0);
  const activeRequestIdRef = useRef<string | null>(null);
  const sequenceRef = useRef(0);
  // 轮询会重建快照对象；只有语义变化才取消请求，库存数量与厨具状态也必须纳入。
  const contextSignature = JSON.stringify(
    { customer, runtime, runtimeSets, data, preferences },
    (_key, value: unknown) => value instanceof Set ? [...value].sort() : value,
  );
  const context = useMemo(
    () => ({ customer, runtime, runtimeSets, data, preferences }),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [contextSignature],
  );

  useEffect(() => {
    const { customer, runtime, runtimeSets, data, preferences } = context;
    const generation = generationRef.current + 1;
    generationRef.current = generation;

    if (activeRequestIdRef.current !== null) {
      cancel(activeRequestIdRef.current);
      activeRequestIdRef.current = null;
    }

    if (!enabled || !connected || !customer || !runtime || !runtimeSets) {
      // 异步写入，避免在 effect 体内同步 setState 触发级联渲染。
      queueMicrotask(() => {
        if (generationRef.current === generation) setState(EMPTY_STATE);
      });
      return undefined;
    }

    sequenceRef.current += 1;
    const requestId = buildWebRequestId(sequenceRef.current);
    const built = buildWebRecommendationRequest({
      requestId,
      customer,
      foodTag,
      beverageTag,
      runtime,
      data,
      preferences,
    });
    if (!built.ok) {
      const reason = built.reason;
      queueMicrotask(() => {
        if (generationRef.current === generation) {
          setState({ meals: [], pending: false, error: reason, warning: '' });
        }
      });
      return undefined;
    }

    const message: V1RecommendationRequest = built.request;
    const warning = built.warnings.join(' ');
    activeRequestIdRef.current = requestId;
    queueMicrotask(() => {
      if (generationRef.current === generation) {
        setState({ meals: [], pending: true, error: '', warning });
      }
    });

    void request(message).then((response) => {
      // 只有当前 generation 的响应可以写入状态。
      if (generationRef.current !== generation) return;
      if (activeRequestIdRef.current === requestId) {
        activeRequestIdRef.current = null;
      }
      if (response.kind === 'result') {
        const meals = evaluateWebRecommendationResult(response.message, {
          data,
          runtime,
          runtimeSets,
          preferences,
        });
        setState({ meals, pending: false, error: '', warning });
        return;
      }
      if (response.kind === 'cancelled' || response.kind === 'disconnected') {
        setState(EMPTY_STATE);
        return;
      }
      setState({
        meals: [],
        pending: false,
        error: describeRecommendationError(response.code, response.reason),
        warning: '',
      });
    });

    return () => {
      if (generationRef.current === generation) {
        generationRef.current += 1;
      }
      if (activeRequestIdRef.current === requestId) {
        cancel(requestId);
        activeRequestIdRef.current = null;
      }
    };
  }, [beverageTag, cancel, connected, context, enabled, foodTag, request]);

  return state;
}

export function describeRecommendationError(code: string, reason?: string): string {
  switch (code) {
    case 'invalid-request':
      return `网页拒绝了该请求${reason ? `（${reason}）` : ''}`;
    case 'busy':
      return '网页并发已满，请稍后重试';
    case 'recommendation-failed':
      return '网页推荐计算失败';
    case 'send-failed':
      return reason || '请求没有发送到网页';
    case 'unsupported':
      return '当前运行环境不支持网页桥接';
    default:
      return `网页返回错误：${code}${reason ? `（${reason}）` : ''}`;
  }
}