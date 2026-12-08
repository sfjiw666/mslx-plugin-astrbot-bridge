<div align="center">
  <img src="./Frontend/public/icon.png" width="128" alt="MSLX AstrBot Bridge" />
  <h1>mslx-plugin-astrbot-bridge</h1>
  <p><i>AstrBot x MSLX 联动桥接插件（MSLX 开服器端）</i></p>
</div>

---

AstrBot x MSLX 联动插件（MSLX 开服器端）。为 AstrBot 机器人暴露一套**自带鉴权**的桥接 REST API，
让机器人在聊天中远程执行：实例启停 / 重启 / 强杀、状态与玩家查询、控制台日志与指令、实例创建 / 删除、
生命周期事件轮询等操作。

配套的 AstrBot 端插件为 `astrbot_plugin_mslx`。

## 架构与安全模型

- 桥接 API 挂载于 `api/plugin/mslx-plugin-astrbot-bridge/bridge/*`，使用 `[AllowAnonymous]` 绕过宿主用户体系，
  由插件**自建三层防护**：
  1. **桥接令牌**：首次加载自动生成 256bit 随机串（`X-Bridge-Token` 头），恒定时间比较防时序侧信道；
  2. **IP 白名单**（可选）与 **速率限制**（默认 60 次/分钟）；
  3. **操作审计**：机器人每次操作（含被拒绝的指令）全量记录，面板可查。
- 管理员设置页（面板「AstrBot 联动」菜单）走宿主标准 `x-user-token` 鉴权（仅 admin 角色），与桥接通道完全隔离。
- 高危能力默认关闭：`允许删除实例` 默认关、控制台指令可配置屏蔽规则（如 `op`）。

## 桥接 API 一览

鉴权：请求头 `X-Bridge-Token: <令牌>`（兼容 `?bridge_token=`）。响应统一为 `{code, message, data}`。

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/bridge/ping` | 连通性测试 |
| GET | `/bridge/host` | 宿主概览（实例总数 / 运行数） |
| GET | `/bridge/servers` | 实例列表（含状态摘要） |
| GET | `/bridge/servers/{id}` | 实例详情（状态 / 玩家 / EULA / 内存等） |
| POST | `/bridge/servers/{id}/start` | 启动 `{skip_eula?, wait_seconds?}`（0-180s，等待就绪） |
| POST | `/bridge/servers/{id}/stop` | 优雅停止 `{wait_seconds?}` |
| POST | `/bridge/servers/{id}/kill` | 强制终止 |
| POST | `/bridge/servers/{id}/restart` | 重启 `{wait_seconds?}` |
| GET | `/bridge/servers/{id}/players` | 在线玩家 |
| GET | `/bridge/servers/{id}/logs?lines=50` | 控制台日志尾部（≤500 行） |
| POST | `/bridge/servers/{id}/command` | 控制台指令 `{command}`（受开关与屏蔽规则约束） |
| POST | `/bridge/servers` | 创建实例 `{name, base_dir?, java_path?, core_path?, min_memory_mb?, max_memory_mb?, args?, stop_command?, agree_eula?, auto_start?}` |
| DELETE | `/bridge/servers/{id}?deleteFiles=false` | 删除实例（默认禁用，需面板开启） |
| GET | `/bridge/events?sinceId=0` | 生命周期事件流（AstrBot 轮询推送用） |

示例：

```bash
curl -H "X-Bridge-Token: <令牌>" http://<面板地址>/api/plugin/mslx-plugin-astrbot-bridge/bridge/servers
curl -X POST -H "X-Bridge-Token: <令牌>" -H "Content-Type: application/json" \
     -d '{"wait_seconds": 30}' \
     http://<面板地址>/api/plugin/mslx-plugin-astrbot-bridge/bridge/servers/1001/start
```

## 开发与构建

```bash
# 1) 构建前端（产物输出到 Frontend/dist，随后被嵌入 DLL）
cd Frontend
pnpm install
pnpm build

# 2) 构建后端（Release 会自动 ILRepack 合并为单 DLL）
cd ..
dotnet build -c Release
```

产物为 `bin/Release/net10.0/MSLX.Plugin.AstrBotBridge.dll`，放入 MSLX 的 `AppData/Plugins/` 目录后重启 MSLX。

### 多节点说明

本插件已声明适配多节点（`SupportsMultiNode => Supported`）：在每个节点的插件设置页可独立管理该节点的令牌与审计；
桥接子节点时，AstrBot 端 `mslx_base_url` 填该子节点的访问地址即可。

## 面板设置页

安装后侧边栏新增「AstrBot 联动」：

- **连接信息**：桥接地址一键复制、令牌显示 / 复制 / 重置
- **安全设置**：IP 白名单、速率限制、控制台指令开关与屏蔽规则、删除实例开关、审计开关
- **操作审计**：时间 / 操作 / 实例 / 结果 / 来源 IP / 渠道 / 详情
