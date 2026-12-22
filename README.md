<div align="center">
  <img src="./Frontend/public/icon.png" width="128" alt="MSLX AstrBot Bridge" />
  <h1>mslx-plugin-astrbot-bridge</h1>
  <p><i>AstrBot x MSLX 联动桥接插件（MSLX 开服器端）</i></p>
</div>

---

AstrBot x MSLX 联动插件（MSLX 开服器端）。为 AstrBot 机器人暴露一套**自带鉴权**的桥接 REST API，
让机器人在聊天中远程执行：实例启停 / 重启 / 强杀、状态与玩家查询、控制台日志与指令、实例创建 / 删除、
隧道管理信息（FRP 隧道列表 / 运行状态 / 公网连接地址）查询、生命周期事件轮询、玩家聊天消息拉取、
创世神（WorldEdit/FAWE）建筑命令执行等操作。

**开发商**：梦创 ｜ **QQ 交流群**：167017318（问题反馈、功能建议、交流围观均可）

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
| GET | `/bridge/host` | 宿主概览（实例总数 / 运行数 / 隧道总数 / 运行中隧道数） |
| GET | `/bridge/servers` | 实例列表（含状态摘要与已绑定的公网地址 `publicAddresses`） |
| GET | `/bridge/servers/{id}` | 实例详情（状态 / 玩家 / EULA / 内存 / 绑定隧道 `tunnels` / 连接地址 `addresses` / `publicAddresses` 等） |
| GET | `/bridge/tunnels` | 隧道管理列表（隧道名称 / 提供者 / 运行状态 / 标签 / 代理与公网连接地址） |
| GET | `/bridge/tunnels/{id}` | 单个隧道详情（含 `proxies` 与 `publicAddresses`） |
| POST | `/bridge/servers/{id}/start` | 启动 `{skip_eula?, wait_seconds?}`（0-180s，等待就绪） |
| POST | `/bridge/servers/{id}/stop` | 优雅停止 `{wait_seconds?}` |
| POST | `/bridge/servers/{id}/kill` | 强制终止 |
| POST | `/bridge/servers/{id}/restart` | 重启 `{wait_seconds?}` |
| GET | `/bridge/servers/{id}/players` | 在线玩家 |
| GET | `/bridge/servers/{id}/logs?lines=50` | 控制台日志尾部（≤500 行） |
| POST | `/bridge/servers/{id}/command` | 控制台指令 `{command}`（受开关与屏蔽规则约束） |
| POST | `/bridge/servers/{id}/chat` | 将群聊消息发到实例游戏内聊天 `{sender?, message}`（固定生成 `say [群聊] 发送者: 内容`） |
| POST | `/bridge/servers` | 创建实例 `{name, base_dir?, java_path?, core_path?, min_memory_mb?, max_memory_mb?, args?, stop_command?, agree_eula?, auto_start?}` |
| DELETE | `/bridge/servers/{id}?deleteFiles=false` | 删除实例（默认禁用，需面板开启） |
| GET | `/bridge/events?sinceId=0` | 生命周期事件流（AstrBot 轮询推送用） |
| GET | `/bridge/chat?sinceId=0&limit=200` | 玩家聊天消息流（AstrBot 轮询转发到群聊用） |
| GET | `/bridge/servers/{id}/worldedit` | 创世神联动信息（运行状态 / 默认世界 / WorldEdit 插件检测） |
| POST | `/bridge/servers/{id}/worldedit/exec` | 执行创世神命令序列 `{commands, world?, delay_ms?, wait_ms?}`（命令必须以 `//` 开头） |

### 隧道与连接地址说明

- MSLX 上的服务器通常没有独立公网 IP，对外连接依赖「隧道管理」中的内网穿透隧道（FRP）。
  隧道数据直接读取宿主 SDK（`FrpList` 配置 + 隧道进程状态），并解析 `Configs/Frpc/{id}/frpc.toml`
  得到与 MSLX「隧道管理」页面一致的连接地址：`remoteAddressMain`（主地址 / xtcp 房间密钥）、
  `remoteAddressBackup`（备用地址）、`localAddress`（本地映射地址）。
- 实例的隧道关联规则：
  1. 优先使用实例配置的 `BindFrpId`（逗号分隔的隧道 ID），对应条目 `matchedBy: "bind"`；
  2. 若未绑定隧道（或绑定隧道解析不到可用地址），则按实例本地端口自动匹配隧道代理的 `localAddress` 端口
     （读取 `server.properties` 的 `server-port` / `query.port`，Docker 实例同时读取 `DockerPorts` 宿主机映射端口，
     都缺失时兜底 25565），对应条目 `matchedBy: "port"`。
- `addresses` 为逐代理明细（含 `tunnelName` / `tunnelRunning` / `matchedBy` / `isP2P`），
  `publicAddresses` 为非 P2P 代理的主连接地址列表。
- 目前仅解析 TOML 格式配置（`ini`/`cmd` 隧道返回提示信息，与宿主隧道管理页行为一致）；
  P2P（xtcp）隧道的 `remoteAddressMain` 为房间密钥而非可拨号地址。

### 玩家聊天消息流说明

- 插件订阅宿主 `OnServerLogReceived` 控制台日志事件，从中解析标准玩家聊天格式 `<玩家昵称> 消息`
  （兼容时间戳/线程/级别/`[Not Secure]` 等日志前缀，以及 ANSI 颜色转义序列）。
- 解析结果**原样保留玩家昵称与消息内容**（仅去掉日志前缀与 ANSI 控制序列，不做裁剪或改写），
  写入内存聊天流（最多保留最近 1000 条）；由 AstrBot 端通过 `GET /bridge/chat` 轮询拉取，
  **是否转发到群聊以及转发到哪个群聊由 AstrBot 端的开关与路由配置决定**。
- `/bridge/chat` 返回 `{ streamId, currentId, latestId, messages: [{ id, time, instanceId, instanceName, player, message }] }`；
  `streamId` 在桥接/宿主重启后会变化，客户端据此重置游标。
- 只解析标准玩家聊天，不包含服务器公告（`/say`、`[Server]`）与进退服等普通日志。

### 群聊消息发送到游戏内

- 接口 `POST /bridge/servers/{id}/chat`，请求体 `{ "sender": "群昵称", "message": "消息内容" }`。
- 插件仅生成固定格式的 `say [群聊] 发送者: 内容` 控制台指令（不会接受任意控制台指令），
  换行/制表符替换为空格、其余控制字符移除，防止控制台指令注入；发送时记录审计动作 `chat_to_server`。
- 实例未运行时返回 409；`say` 广播在控制台日志中形如 `[Server] [群聊] ...`，不会被玩家聊天解析器再次识别，因此不会形成转发回环。

### 创世神（WorldEdit）联动说明

- `POST /bridge/servers/{id}/worldedit/exec` 只接受以 `//` 开头的 WorldEdit 命令（最多 30 条、单条 ≤ 500 字符、禁止换行/控制字符），
  执行前自动插入 `//world <世界名>`（世界名优先取请求 `world`，否则读取实例 `server.properties` 的 `level-name`）。
- 在 AstrBot 端以绝对坐标显式设置 `//pos1` / `//pos2` 选区与 `//placement pos1` 放置点，因此控制台无需玩家在线也可执行选区/形状/粘贴等命令。
- 插件通过 `OnServerLogReceived` 维护按实例分组的最近控制台日志缓冲（`ConsoleLogBuffer`），命令执行后增量读取输出并清洗颜色代码返回，
  便于机器人判断成功/失败；同一实例的创世神操作使用互斥锁串行执行。
- **权限控制由 AstrBot 端严格校验管理员（`admin_ids` 必须配置）**；桥接端负责命令范围与格式校验、实例运行状态检查与审计（`worldedit_exec`）。
- `//schem load` 为异步命令，必要时可适当增大请求的 `wait_ms` 或稍后重试 `//paste`。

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
