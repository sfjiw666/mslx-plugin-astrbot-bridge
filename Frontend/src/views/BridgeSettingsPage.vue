<script setup lang="ts">
import { ref, computed, onMounted } from 'vue';
import { MessagePlugin } from 'tdesign-vue-next';
import {
  ChatIcon,
  RefreshIcon,
  CopyIcon,
  BrowseIcon,
  BrowseOffIcon,
  DeleteIcon,
  LockOnIcon,
  ApiIcon
} from 'tdesign-icons-vue-next';

interface BridgeConfig {
  token: string;
  bridgeEndpoint: string;
  allowIps: string[];
  enableAuditLog: boolean;
  maxAuditEntries: number;
  rateLimitPerMinute: number;
  allowDeleteServer: boolean;
  allowConsoleCommand: boolean;
  blockedCommandPatterns: string[];
  pluginVersion: string;
}

interface AuditEntry {
  time: string;
  action: string;
  instanceId: string;
  success: boolean;
  sourceIp: string;
  via: string;
  detail: string;
}

// ============ 节点上下文（多节点自适应请求） ============
const nodeCtx = (window as any).MSLX_NodeContext?.use();

async function apiGet(url: string): Promise<any> {
  if (nodeCtx?.request) return await nodeCtx.request.get({ url });
  const req = (window as any).mslxRequest;
  if (!req) throw new Error('未检测到宿主请求实例');
  return await req.get({ url });
}

async function apiPost(url: string, data?: any): Promise<any> {
  if (nodeCtx?.request) return await nodeCtx.request.post({ url, data });
  const req = (window as any).mslxRequest;
  if (!req) throw new Error('未检测到宿主请求实例');
  return await req.post({ url, data });
}

async function apiDelete(url: string): Promise<any> {
  if (nodeCtx?.request) return await nodeCtx.request.delete({ url });
  const req = (window as any).mslxRequest;
  if (!req) throw new Error('未检测到宿主请求实例');
  return await req.delete({ url });
}

// ============ 状态 ============
const loading = ref(false);
const saving = ref(false);
const auditLoading = ref(false);

const config = ref<BridgeConfig>({
  token: '',
  bridgeEndpoint: '/api/plugin/mslx-plugin-astrbot-bridge/bridge',
  allowIps: [],
  enableAuditLog: true,
  maxAuditEntries: 200,
  rateLimitPerMinute: 60,
  allowDeleteServer: false,
  allowConsoleCommand: true,
  blockedCommandPatterns: [],
  pluginVersion: ''
});

const allowIpsText = ref('');
const blockedPatternsText = ref('');

const tokenVisible = ref(false);
const auditEntries = ref<AuditEntry[]>([]);

const bridgeFullUrl = computed(() => `${window.location.origin}${config.value.bridgeEndpoint || ''}`);

const maskedToken = computed(() => {
  if (!config.value.token) return '尚未生成';
  return tokenVisible.value ? config.value.token : '•'.repeat(Math.min(40, config.value.token.length));
});

// ============ 数据加载 ============
const loadConfig = async () => {
  loading.value = true;
  try {
    const data = await apiGet('/api/plugin/mslx-plugin-astrbot-bridge/panel/config');
    if (data) {
      config.value = { ...config.value, ...data };
      allowIpsText.value = (data.allowIps || []).join('\n');
      blockedPatternsText.value = (data.blockedCommandPatterns || []).join('\n');
    }
  } catch (err: any) {
    MessagePlugin.error(`加载桥接配置失败: ${err?.message || err}`);
  } finally {
    loading.value = false;
  }
};

const loadAudit = async () => {
  auditLoading.value = true;
  try {
    const data = await apiGet('/api/plugin/mslx-plugin-astrbot-bridge/panel/audit?limit=100');
    auditEntries.value = Array.isArray(data) ? data : [];
  } catch (err: any) {
    MessagePlugin.error(`加载审计日志失败: ${err?.message || err}`);
  } finally {
    auditLoading.value = false;
  }
};

// ============ 保存 ============
const parseLines = (text: string): string[] =>
  text
    .split(/\n+/)
    .map((s) => s.trim())
    .filter((s) => s.length > 0);

const saveConfig = async () => {
  saving.value = true;
  try {
    const data = await apiPost('/api/plugin/mslx-plugin-astrbot-bridge/panel/config', {
      allow_ips: parseLines(allowIpsText.value),
      enable_audit_log: config.value.enableAuditLog,
      max_audit_entries: config.value.maxAuditEntries,
      rate_limit_per_minute: config.value.rateLimitPerMinute,
      allow_delete_server: config.value.allowDeleteServer,
      allow_console_command: config.value.allowConsoleCommand,
      blocked_command_patterns: parseLines(blockedPatternsText.value)
    });
    if (data) {
      config.value = { ...config.value, ...data };
      allowIpsText.value = (data.allowIps || []).join('\n');
      blockedPatternsText.value = (data.blockedCommandPatterns || []).join('\n');
    }
    MessagePlugin.success('桥接配置已保存');
    await loadAudit();
  } catch (err: any) {
    MessagePlugin.error(`保存失败: ${err?.message || err}`);
  } finally {
    saving.value = false;
  }
};

// ============ 令牌操作 ============
// 经典 execCommand 复制降级方案：MSLX 面板常通过局域网 HTTP 访问，
// 此时 navigator.clipboard（Clipboard API）仅在安全上下文（HTTPS/localhost）存在，会直接 undefined。
function legacyCopy(text: string): boolean {
  const ta = document.createElement('textarea');
  ta.value = text;
  ta.setAttribute('readonly', '');
  ta.style.position = 'fixed';
  ta.style.left = '-9999px';
  ta.style.top = '0';
  ta.style.opacity = '0';
  document.body.appendChild(ta);
  ta.focus();
  ta.select();
  try {
    ta.setSelectionRange(0, text.length);
  } catch {
    // 部分环境不支持 setSelectionRange，select() 已足够
  }
  let ok = false;
  try {
    ok = document.execCommand('copy');
  } catch {
    ok = false;
  }
  document.body.removeChild(ta);
  return ok;
}

const copyText = async (text: string, label: string) => {
  if (!text) {
    MessagePlugin.warning(`${label}为空`);
    return;
  }
  // 1) 优先 Clipboard API（安全上下文）
  if (navigator.clipboard && window.isSecureContext) {
    try {
      await navigator.clipboard.writeText(text);
      MessagePlugin.success(`${label}已复制到剪贴板`);
      return;
    } catch {
      // 权限被拒等场景，落入降级方案
    }
  }
  // 2) execCommand 降级（HTTP / 旧浏览器）
  if (legacyCopy(text)) {
    MessagePlugin.success(`${label}已复制到剪贴板`);
    return;
  }
  MessagePlugin.error('当前浏览器环境无法自动复制，请手动选中文本复制');
};

const regenerateDialogVisible = ref(false);
const confirmRegenerate = async () => {
  regenerateDialogVisible.value = false;
  try {
    const data = await apiPost('/api/plugin/mslx-plugin-astrbot-bridge/panel/token/regenerate');
    if (data?.token) {
      config.value.token = data.token;
      tokenVisible.value = true;
      MessagePlugin.success('桥接令牌已重置，请同步更新 AstrBot 插件配置');
    }
  } catch (err: any) {
    MessagePlugin.error(`重置令牌失败: ${err?.message || err}`);
  }
};

// ============ 审计 ============
const clearAuditDialogVisible = ref(false);
const confirmClearAudit = async () => {
  clearAuditDialogVisible.value = false;
  try {
    await apiDelete('/api/plugin/mslx-plugin-astrbot-bridge/panel/audit');
    MessagePlugin.success('审计日志已清空');
    await loadAudit();
  } catch (err: any) {
    MessagePlugin.error(`清空失败: ${err?.message || err}`);
  }
};

const viaLabel = (via: string): string => {
  switch (via) {
    case 'bridge':
      return '机器人';
    case 'panel':
      return '面板';
    case 'event':
      return '事件';
    default:
      return via;
  }
};

onMounted(() => {
  loadConfig();
  loadAudit();
});
</script>

<template>
  <div
    class="design-card relative flex flex-col rounded-2xl border border-[var(--td-component-border)] shadow-sm p-5 sm:p-6 gap-6"
  >
    <!-- ============ 头部 ============ -->
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4">
      <div class="flex items-center gap-3">
        <div
          class="w-1.5 h-5 bg-[var(--color-primary)] rounded-full shadow-[0_0_8px_var(--color-primary-light)] opacity-90"
        ></div>
        <div class="flex flex-col">
          <h2 class="text-lg font-bold text-[var(--td-text-color-primary)] m-0 flex items-center gap-2">
            <chat-icon class="text-[var(--color-primary)]" />
            AstrBot 联动桥接
          </h2>
          <span class="text-xs text-[var(--td-text-color-secondary)] mt-1">
            让机器人通过自然语言远程管理本节点的服务器实例
          </span>
        </div>
      </div>
      <div class="flex items-center gap-2 shrink-0">
        <t-tag v-if="config.pluginVersion" theme="primary" variant="light" size="small" shape="round">
          v{{ config.pluginVersion }}
        </t-tag>
        <t-button variant="outline" size="small" shape="round" :loading="loading" @click="loadConfig">
          <template #icon><refresh-icon /></template>
          刷新
        </t-button>
      </div>
    </div>

    <!-- ============ 连接信息 ============ -->
    <section class="flex flex-col gap-4">
      <div class="flex items-center gap-2">
        <div class="w-1 h-4 bg-[var(--color-primary)] rounded-full opacity-90"></div>
        <h3 class="text-sm font-bold text-[var(--td-text-color-primary)] m-0">连接信息</h3>
        <span class="text-xs text-[var(--td-text-color-secondary)]">将以下信息填入 AstrBot 插件配置即可完成对接</span>
      </div>

      <div class="flex flex-col gap-3">
        <div class="flex flex-col sm:flex-row sm:items-center gap-2">
          <span class="text-xs font-bold text-[var(--td-text-color-secondary)] w-24 shrink-0">桥接地址</span>
          <div
            class="flex-1 flex items-center gap-2 bg-[var(--td-bg-color-secondarycontainer)] border border-[var(--td-component-border)] rounded-lg px-3 py-2 min-w-0"
          >
            <api-icon class="text-[var(--color-primary)] shrink-0" />
            <code class="text-xs font-mono text-[var(--td-text-color-primary)] truncate">{{ bridgeFullUrl }}</code>
            <t-button variant="text" size="small" @click="copyText(bridgeFullUrl, '桥接地址')">
              <template #icon><copy-icon /></template>
            </t-button>
          </div>
        </div>

        <div class="flex flex-col sm:flex-row sm:items-center gap-2">
          <span class="text-xs font-bold text-[var(--td-text-color-secondary)] w-24 shrink-0">桥接令牌</span>
          <div
            class="flex-1 flex flex-wrap items-center gap-2 bg-[var(--td-bg-color-secondarycontainer)] border border-[var(--td-component-border)] rounded-lg px-3 py-2 min-w-0"
          >
            <lock-on-icon class="text-[var(--color-warning)] shrink-0" />
            <code class="text-xs font-mono text-[var(--td-text-color-primary)] break-all flex-1 min-w-0">
              {{ maskedToken }}
            </code>
            <div class="flex items-center gap-1 shrink-0">
              <t-button variant="text" size="small" @click="copyText(config.token, '桥接令牌')">
                <template #icon><copy-icon /></template>
              </t-button>
              <t-button variant="text" size="small" @click="tokenVisible = !tokenVisible">
                <template #icon>
                  <browse-icon v-if="!tokenVisible" />
                  <browse-off-icon v-else />
                </template>
              </t-button>
              <t-button variant="text" size="small" theme="danger" @click="regenerateDialogVisible = true">
                <template #icon><refresh-icon /></template>
                重置
              </t-button>
            </div>
          </div>
        </div>

        <p class="text-xs text-[var(--td-text-color-secondary)] m-0 leading-relaxed">
          令牌仅保存在本节点的插件配置中，请勿泄露；若怀疑泄露请立即重置并在 AstrBot 端同步更新。
          若桥接子节点，请使用该节点的访问地址作为桥接地址。
        </p>
      </div>
    </section>

    <!-- ============ 安全设置 ============ -->
    <section class="flex flex-col gap-4">
      <div class="flex items-center gap-2">
        <div class="w-1 h-4 bg-[var(--color-warning)] rounded-full opacity-90"></div>
        <h3 class="text-sm font-bold text-[var(--td-text-color-primary)] m-0">安全设置</h3>
        <span class="text-xs text-[var(--td-text-color-secondary)]">控制机器人可执行的操作边界</span>
      </div>

      <div class="grid grid-cols-1 lg:grid-cols-2 gap-4">
        <div class="flex flex-col gap-2">
          <span class="text-xs font-bold text-[var(--td-text-color-primary)]">IP 白名单</span>
          <t-textarea
            v-model="allowIpsText"
            :autosize="{ minRows: 3, maxRows: 6 }"
            placeholder="每行一个 IP，例如：&#10;192.168.1.10&#10;10.0.0.5&#10;留空表示不限制来源"
        />
          <span class="text-xs text-[var(--td-text-color-secondary)]">限制调用桥接 API 的来源 IP，留空不限制。</span>
        </div>

        <div class="flex flex-col gap-2">
          <span class="text-xs font-bold text-[var(--td-text-color-primary)]">控制台指令屏蔽规则</span>
          <t-textarea
            v-model="blockedPatternsText"
            :autosize="{ minRows: 3, maxRows: 6 }"
            placeholder="每行一个关键词，机器人发送的控制台指令包含关键词时将被拒绝，例如：&#10;op &#10;whitelist remove"
          />
          <span class="text-xs text-[var(--td-text-color-secondary)]">子串匹配、不区分大小写。</span>
        </div>
      </div>

      <div class="grid grid-cols-1 sm:grid-cols-3 gap-4">
        <div
          class="flex items-center justify-between gap-2 bg-[var(--td-bg-color-secondarycontainer)] border border-[var(--td-component-border)] rounded-xl px-4 py-3"
        >
          <div class="flex flex-col">
            <span class="text-xs font-bold text-[var(--td-text-color-primary)]">允许控制台指令</span>
            <span class="text-xs text-[var(--td-text-color-secondary)]">关闭后机器人无法发指令</span>
          </div>
          <t-switch v-model="config.allowConsoleCommand" />
        </div>

        <div
          class="flex items-center justify-between gap-2 bg-[var(--td-bg-color-secondarycontainer)] border border-[var(--td-component-border)] rounded-xl px-4 py-3"
        >
          <div class="flex flex-col">
            <span class="text-xs font-bold text-[var(--td-text-color-primary)]">允许删除实例</span>
            <span class="text-xs text-[var(--td-text-color-secondary)]">默认关闭的高危操作</span>
          </div>
          <t-switch v-model="config.allowDeleteServer" />
        </div>

        <div
          class="flex items-center justify-between gap-2 bg-[var(--td-bg-color-secondarycontainer)] border border-[var(--td-component-border)] rounded-xl px-4 py-3"
        >
          <div class="flex flex-col">
            <span class="text-xs font-bold text-[var(--td-text-color-primary)]">记录审计日志</span>
            <span class="text-xs text-[var(--td-text-color-secondary)]">记录机器人每次操作</span>
          </div>
          <t-switch v-model="config.enableAuditLog" />
        </div>
      </div>

      <div class="flex flex-col sm:flex-row sm:items-center gap-3">
        <span class="text-xs font-bold text-[var(--td-text-color-primary)] shrink-0">速率限制</span>
        <div class="flex-1 flex items-center gap-3 min-w-0">
          <t-slider
            v-model="config.rateLimitPerMinute"
            :min="0"
            :max="600"
            :step="10"
            class="flex-1"
            :label="false"
          />
          <t-tag theme="primary" variant="light" size="small" shape="round" class="shrink-0">
            {{ config.rateLimitPerMinute }} 次/分钟（0 = 不限）
          </t-tag>
        </div>
      </div>

      <div class="flex justify-end">
        <t-button theme="primary" :loading="saving" @click="saveConfig">保存安全设置</t-button>
      </div>
    </section>

    <!-- ============ 审计日志 ============ -->
    <section class="flex flex-col gap-4">
      <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-2">
        <div class="flex items-center gap-2">
          <div class="w-1 h-4 bg-[var(--color-success)] rounded-full opacity-90"></div>
          <h3 class="text-sm font-bold text-[var(--td-text-color-primary)] m-0">操作审计</h3>
          <span class="text-xs text-[var(--td-text-color-secondary)]">最近 {{ auditEntries.length }} 条</span>
        </div>
        <div class="flex items-center gap-2">
          <t-button variant="outline" size="small" shape="round" :loading="auditLoading" @click="loadAudit">
            <template #icon><refresh-icon /></template>
            刷新
          </t-button>
          <t-button variant="outline" size="small" shape="round" theme="danger" @click="clearAuditDialogVisible = true">
            <template #icon><delete-icon /></template>
            清空
          </t-button>
        </div>
      </div>

      <div class="overflow-x-auto rounded-xl border border-[var(--td-component-border)]">
        <table class="w-full text-xs border-collapse min-w-[640px]">
          <thead>
            <tr class="bg-[var(--td-bg-color-secondarycontainer)]">
              <th class="text-left px-3 py-2 font-bold text-[var(--td-text-color-secondary)] whitespace-nowrap">时间</th>
              <th class="text-left px-3 py-2 font-bold text-[var(--td-text-color-secondary)] whitespace-nowrap">操作</th>
              <th class="text-left px-3 py-2 font-bold text-[var(--td-text-color-secondary)] whitespace-nowrap">实例</th>
              <th class="text-left px-3 py-2 font-bold text-[var(--td-text-color-secondary)] whitespace-nowrap">结果</th>
              <th class="text-left px-3 py-2 font-bold text-[var(--td-text-color-secondary)] whitespace-nowrap">来源</th>
              <th class="text-left px-3 py-2 font-bold text-[var(--td-text-color-secondary)] whitespace-nowrap">渠道</th>
              <th class="text-left px-3 py-2 font-bold text-[var(--td-text-color-secondary)]">详情</th>
            </tr>
          </thead>
          <tbody>
            <tr
              v-for="(e, i) in auditEntries"
              :key="i"
              class="border-t border-[var(--td-component-border)] hover:bg-[var(--td-bg-color-secondarycontainer)]"
            >
              <td class="px-3 py-2 text-[var(--td-text-color-secondary)] whitespace-nowrap font-mono">{{ e.time }}</td>
              <td class="px-3 py-2 text-[var(--td-text-color-primary)] whitespace-nowrap font-mono">{{ e.action }}</td>
              <td class="px-3 py-2 text-[var(--td-text-color-primary)] whitespace-nowrap">{{ e.instanceId || '-' }}</td>
              <td class="px-3 py-2 whitespace-nowrap">
                <t-tag :theme="e.success ? 'success' : 'danger'" variant="light" size="small">
                  {{ e.success ? '成功' : '失败' }}
                </t-tag>
              </td>
              <td class="px-3 py-2 text-[var(--td-text-color-secondary)] whitespace-nowrap font-mono">
                {{ e.sourceIp }}
              </td>
              <td class="px-3 py-2 whitespace-nowrap">
                <t-tag theme="default" variant="outline" size="small">{{ viaLabel(e.via) }}</t-tag>
              </td>
              <td class="px-3 py-2 text-[var(--td-text-color-primary)] break-all">{{ e.detail }}</td>
            </tr>
            <tr v-if="auditEntries.length === 0">
              <td colspan="7" class="px-3 py-8 text-center text-[var(--td-text-color-secondary)]">
                {{ auditLoading ? '加载中...' : '暂无审计记录' }}
              </td>
            </tr>
          </tbody>
        </table>
      </div>
    </section>

    <!-- ============ 弹窗 ============ -->
    <t-dialog
      v-model:visible="regenerateDialogVisible"
      attach="body"
      header="重置桥接令牌"
      width="min(580px, 92vw)"
      :footer="true"
      confirm-btn="确认重置"
      cancel-btn="取消"
      theme="danger"
      @confirm="confirmRegenerate"
    >
      <div class="text-sm text-[var(--td-text-color-primary)] leading-relaxed">
        重置后旧令牌将立即失效，所有已配置的机器人连接会断开，需要同步更新 AstrBot 端配置。确认继续吗？
      </div>
    </t-dialog>

    <t-dialog
      v-model:visible="clearAuditDialogVisible"
      attach="body"
      header="清空审计日志"
      width="min(580px, 92vw)"
      confirm-btn="确认清空"
      cancel-btn="取消"
      theme="warning"
      @confirm="confirmClearAudit"
    >
      <div class="text-sm text-[var(--td-text-color-primary)] leading-relaxed">
        将删除当前节点上全部审计记录，该操作不可恢复。确认继续吗？
      </div>
    </t-dialog>
  </div>
</template>

<style scoped>
@unocss;
</style>
