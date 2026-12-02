import { Badge, Button, InfoLine, ListPanel } from '@/components/ui-kit';
import type { WebRecommendationController } from '@/companion/features/bridge/useRecommendationBridge';

export function OnlineRecommendationSettings({
  source,
  bridge,
  specialBusinessActive,
  onSourceChange,
}: {
  source: 'builtin' | 'web';
  bridge: WebRecommendationController;
  specialBusinessActive: boolean;
  onSourceChange: (source: 'builtin' | 'web') => void;
}) {
  const state = bridge.status?.state ?? 'stopped';
  const connected = state === 'connected';
  return (
    <ListPanel title="在线精确推荐">
      <div className="space-y-3">
        <div className="space-y-1 text-sm">
          <div className="font-medium">稀客推荐来源</div>
          <div className="flex flex-wrap gap-2">
            <Button type="button" size="sm" variant={source === 'builtin' ? 'default' : 'outline'} onClick={() => onSourceChange('builtin')}>
              内置精确算法
            </Button>
            <Button type="button" size="sm" variant={source === 'web' ? 'default' : 'outline'} onClick={() => onSourceChange('web')}>
              在线助手（后台运行）
            </Button>
          </div>
          <p className="text-xs text-muted-foreground">
            在线助手只需在应用内登录授权，成功后授权窗口自动隐藏，无需打开或保留浏览器网页。
            登录状态保存在本机，下次自动尝试后台连接；失效后可重新授权。
          </p>
        </div>

        <InfoLine label="在线助手状态" value={<Badge variant={connected ? 'secondary' : 'outline'}>{describeState(state)}</Badge>} />
        {bridge.supported && source === 'web' && (
          <div className="flex flex-wrap gap-2">
            {!connected && (
              <Button type="button" size="sm" disabled={bridge.busy !== null} onClick={() => void bridge.launch()}>
                登录 / 授权
              </Button>
            )}
            <Button type="button" size="sm" variant="outline" disabled={bridge.busy !== null} onClick={() => void bridge.openPage()}>
              重新连接
            </Button>
            <Button type="button" size="sm" variant="outline" disabled={bridge.busy !== null || state === 'stopped'} onClick={() => void bridge.stop()}>
              停止后台连接
            </Button>
          </div>
        )}
        {source === 'web' && !connected && (
          <p className="text-xs text-muted-foreground">
            首次使用请点击“登录 / 授权”，在官方页面完成登录及本地连接授权。若已有登录状态，请稍候或点击“重新连接”。
          </p>
        )}
        {!bridge.supported && <p className="text-sm text-destructive">当前环境不支持后台在线推荐，请使用桌面版。</p>}
        {bridge.status?.relaunchPending && <p className="text-sm text-muted-foreground">在线助手已更新，正在后台恢复连接。</p>}
        {bridge.error && <div className="border border-destructive/30 px-3 py-2 text-sm text-destructive">{bridge.error}</div>}
        {bridge.status?.error && <div className="border border-destructive/30 px-3 py-2 text-sm text-destructive">{bridge.status.error.message}</div>}
        {specialBusinessActive && <p className="text-sm text-muted-foreground">特殊经营只支持内置算法，在线助手仅用于普通稀客套餐。</p>}
        <p className="text-xs text-muted-foreground">
          在线结果仅在“推荐料理 · 稀客”页作为完整套餐供手动参考，按食材成本优先排序。
          经营中与自动化始终使用内置算法。账号登录由 izakaya.cc 官方页面处理。
        </p>
      </div>
    </ListPanel>
  );
}

function describeState(state: string): string {
  switch (state) {
    case 'starting': return '正在连接';
    case 'listening': return '等待登录授权或连接';
    case 'waiting-browser': return '正在授权连接';
    case 'connected': return '后台已连接';
    case 'error': return '连接出错';
    default: return '未连接';
  }
}
