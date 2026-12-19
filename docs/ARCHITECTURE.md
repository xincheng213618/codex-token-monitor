# Codex Token Monitor 架构说明

本文面向想了解或修改本项目的开发者。文档中的类名均为源码中的实际命名，便于对照阅读。

2026-09-12 的职责拆分、查询/并发契约与后续优先级见 [架构基线与迭代路线](ARCHITECTURE-REVIEW.md)。本文继续保留各子系统的实现说明。

## 1. 项目分层

```text
CodexTokenMonitor.slnx
├─ src/
│  ├─ CodexTokenMonitor.Core/        # 无 UI 的核心逻辑（net10.0）
│  │   ├─ 日志读取：CodexUsageReader、ClaudeUsageReader、ZCodeUsageReader、
│  │   │            WorkBuddyUsageReader、DshUsageReader、LiveFileTailReader
│  │   │            KimiUsageReader、QoderUsageReader、GeminiUsageReader（共用 DailyUsageEventReader）
│  │   ├─ 额度读取：CodexAppServerQuotaReader、CodexCliLocator
│  │   ├─ 额度分析：CodexQuotaCycle、QuotaEstimateCalculator、QuotaPace、
│  │   │            QuotaTimelineSnapshots、QuotaSnapshotLookup、QuotaFreshness、QuotaCostCurveCalculator
│  │   ├─ 查询运行：UsageQueryService、QuotaCycleAnalysisQueryService、
│  │   │            MonitorRuntime、AnalysisQuerySession
│  │   ├─ 来源注册：UsageSourceRegistry（来源顺序、标题、价格组、延迟 Reader 工厂）
│  │   │            UsageSourceCapabilities（缓存查询、扫描查询、维护能力）
│  │   ├─ 统计聚合：UsageSourceReader、UsageQueryModels、UsageBreakdownBuilder、
│  │   │            UsageModels（TokenUsageBucket/Summary/Event）
│  │   ├─ 设置存储：PriceSettings、SubscriptionPlans、SubscriptionPlanImporter、
│  │   │            ResetOpportunities、MonitorSettingsTable、QuotaModelCapacityCalibrationStore
│  │   ├─ 缓存存储：UsageCacheStore、QuotaSnapshotCacheStore、UsageLogScanning
│  │   └─ 数据交换：CodexDataTransferService、CodexDataSharingServer/Client
│  └─ CodexTokenMonitor.Wpf/        # 原生 WPF 界面与设置窗口（net10.0-windows10.0.19041.0）
│      ├─ MainWindow、MainWindow.DataTransfer、MainWindow.DataSharing、MainWindow.Settings
│      ├─ UsageDisplayViewModel（统计快照、空/错误状态、复制可用性）
│      ├─ UsageSourceModule（每来源页面选择、周期状态、显示 LRU 与每窗工厂）
│      ├─ QuotaEstimateWindow、QuotaCostCurveWindow、CacheDetailsWindow
│      ├─ WpfTokenTimelineControl、QuotaCostCurveControl
│      ├─ BackgroundCacheWarmer、LastDisplayStore、WeekWindowPicker
│      ├─ PriceSettingsWindow、PricePresetEditorWindow
│      ├─ ResetOpportunityWindow、SubscriptionPlanWindow
│      └─ Themes/MonitorTheme.xaml、CostCardControl
└─ tests/
   ├─ CodexTokenMonitor.Core.Tests/     # xUnit 核心回归测试
   └─ CodexTokenMonitor.Wpf.Probes/    # 独立进程桌面回归
```

依赖关系：`Wpf → Core`。主界面和设置窗口均使用 WPF，已移除旧 WinForms 窗体的直接编译引用及 `UseWindowsForms`。

局域网共享使用 `Microsoft.AspNetCore.App` 中的 Kestrel，显式监听 IPv4 端口（默认 36666），由主窗口持有服务生命周期。启动时按保存的 `AutoStart` 设置开启监听，默认开启；`DataSharingWindow` 提供该选项、手动启停和客户端同步操作。程序不会定时主动发起跨电脑同步。所有请求使用 `X-Codex-Sharing-Key` 请求头鉴权，不启用 CORS，不接受客户端给定的文件路径。`GET /api/health` 返回协议版本与设备名，`GET /api/week` 导出最近 8 个北京时间日期的 v2 JSON 数据包，`POST /api/week` 接收原始 JSON 数据包并返回新增/已有事件与快照数。下载包含服务器已合并的其他设备数据。

网络读写使用独立临时文件和流式传输；包上限 256 MB，每次传输限时 3 分钟，单个服务器同时只处理一个数据包，多余传输返回 409。`MainWindow.DataSharing.cs` 在已有 `usageQueryGate` 内调用导出/导入，导入先验证整包属于最近 8 个北京时间日期，再通过现有稳定键合并。网络成功返回与 UI 刷新分离，UI 刷新通过 Dispatcher 排队，避免缓存锁与主线程相互等待。共享配置位于 `%LOCALAPPDATA%\CodexTokenMonitor\data-sharing-v1.json`；自包含发布携带网络运行时，Lite 发布要求另装 ASP.NET Core 10 Runtime。

## 2. 数据源与读取

### 2.1 八种来源

`UsageSource` 枚举：`Codex`、`ClaudeCode`、`ZCode`、`WorkBuddy`、`Dsh`、`Kimi`、`Qoder`、`Gemini`。`UsageSourceRegistry` 统一来源元数据及延迟工厂。每种来源由 `IUsageSourceReader` 包装，它组合 `IUsageCacheQuery`、`IUsageQuery`、`IUsageCacheMaintenance`；查询服务不再持有清理/预热方法，后台维护显式取得维护能力。`UsageSourceReaders.For(source)` 保留按来源取单例的入口，Registry 的窄接口视图指向同一个 Reader。

Kimi、Qoder 和 Gemini 由 `DailyUsageEventReader` 统一处理范围查询、缓存命中与按日回补。各来源实现 `ScanEvents`，负责文件发现、事件解析及扫描完整性。Gemini 另行处理账号、节奏统计和内存缓存失效。

速度分析使用独立的 `AgentSpeedMonitor` / `AgentSpeedHub`，按原生日志读取请求起止及用量，交给 `AgentSpeedEngine` 做来源隔离的响应更新、归属去重、区间加权、在途估算和会话层次计算，不占主统计 `SharedIoGate`。`FileSystemWatcher` 将创建、修改、删除、重命名事件放入有界队列，由采样线程增量维护文件目录；一秒轮询仅读取候选日志的新增内容，正常监听时每五分钟校验一次完整目录。根目录迟到、监听不可用时只对该根做五秒发现兜底；监听错误或事件队列溢出触发补扫，跨日重建目录。目录移动只重查对应子树，保留 DSH 最高代次选择及 Qoder 跨段状态。`ZstdJsonlTailReader` 只提交完整压缩帧，保留跨帧 UTF-8 与半行。ZCode 用 `AgentSqliteReadOnly` 读取原库，缺失 SHM 的离线 WAL 在私有临时副本中重建。

`AgentSpeedHistoryIndexer` 复用同一批解析器，`AgentSpeedHistoryStore` 将文件签名、请求归属哈希和每日/来源/模型/模式汇总保存到独立 SQLite。原生请求行只在索引事务的 TEMP 表中聚合，不持久化对话或逐请求行；变化文件在同一来源事务内释放、重新分配归属。文件删除不删除已有贡献，部分写入保留旧贡献或索引新文件的完整前缀，取消回滚当前来源事务。CSV 导出当前汇总，来源峰值独立保存，不将不同来源的历史峰值相加。

主窗口顶部去掉品牌图标，只保留左侧来源切换和右侧工具入口的一行布局，速度分析入口与数据管理同排，缓存状态位于底部。`UsageDetailsPanel` 是整体 Grid，上方 `UsageTrendPanel` 独立承载用量趋势。分隔条下方为同一白色 `DetailsCard`，在原“用量明细”标题行放置“用量明细 / 实时数据”页签，替代重复标题与卡片外的页签行；切换仅作用于该标题行下的原列表区域，两个页面占据同一 Rect，不移动趋势、分隔条或模块位置。`DetailsCard` 保留自然的 12,10 内边距，里面两个页面及 Tab 内容的 `Padding` / `Margin` 为 0，不增加独立框。

`MainWindow.Speed` 管理主状态栏采样和单一 `speedWindow`。`AgentSpeedStatusMonitor` 持续为左下角提供当前来源的实时并行输出速度，遵守自动刷新开关和来源变化，不依赖明细页签选择。`AgentSpeedSnapshotOptions` 区分轻量速度、页面详情与峰值计算；隐藏实时页时跳过 300 点曲线、会话树、模型表和详情统计，仅每 30 秒为持久历史请求一次峰值。`RealtimeDataView` 不另开读盘线程；选中实时数据页才请求完整快照并 `Apply`，即使自动刷新暂停也在切入时更新一次。页面/来源变化递增版本并取消旧任务，不将轻量快照送入详情页，不发布迟到的旧页面结果。主窗口关闭取消并排空采样任务。

`RealtimeDataView` 从五项速度指标开始呈现，指标条在各可用高度下保持可见。页面内部采用左右布局：左侧主要空间显示指标与曲线，最右约 240 px 的 `RecentSessionsPanel` 显示紧凑会话列表，不在曲线下方叠放会话。

`AgentSpeedView` 是完整分析 UserControl，`AgentSpeedWindow` 是窗口宿主，集中展示曲线、模型/模式和会话明细。历史与导出在该分析视图内切换到 `AgentSpeedHistoryView`，支持返回实时；`AgentSpeedHistoryWindow` 仍可作为独立历史宿主。该分析窗口的采样生命周期与主实时数据页独立，历史视图统一索引、查询和 CSV 导出，采样与历史任务均随所属窗口关停。

测速来源与指标切换采用版本号抑制过期发布，表格复用行对象以保持选择和滚动。计算方法、范围及证据见 [Agent Speed 验收](AGENT-SPEED-ADOPTION.md)。

`SupportsQuota` 标识 Codex 额度估算能力。Claude Code、Gemini、ZCode 和 DSH 的额度或余额面板由各自的页面模块管理。

### 2.2 Codex 日志读取（CodexUsageReader）

输入是 `~/.codex/sessions`、`~/.codex/archived_sessions` 下的 JSONL 会话文件，从中提取 `token_count` 事件（时间戳、input、cached input、cache write input、output、reasoning output、total）。`CodexUsageReader` 是实例类：尾读器游标、子代理过滤器与额度历史缓存随实例持有；进程级共享实例经 `UsageSourceReaders.Codex` 暴露（Registry 适配器注入同一实例），需要隔离的测试可构造独立实例。

要点：

- **增量读取**：`LiveFileTailReader` 为每个文件维护读取游标，只读上次之后追加的完整行；文件被截断/替换时游标失效并回退到开头。`ReadNewLinesWhile` 支持“某行被拒绝则整批不提交”，供依赖顺序的事件处理重试；取消发生在缓冲区中途时也不会提交半行游标。Codex 进入实时读取前会按同一日级回看边界裁剪长期未更新或已删除文件的游标及子代理过滤器，避免会话数量增长导致进程内状态无限累积。
- **子代理过滤**：`SubagentReplayFilter` 识别 `thread_source=subagent` 或带 `forked_from_id + parent_thread_id` 的子任务会话文件；其开头的“父任务时间戳重放”段不产生 token_count，过滤直到出现协作引导标记后的 `task_started`/`inter_agent_communication_metadata` 或时间戳跳跃（≥1 秒）才认为进入子任务自身流量。
- **事件去重**：`UsageEventMerger` 以“事件自带 key 或 时间+各 token 数组合”为稳定键去重，多次扫描同一事件不会重复计数；跨电脑导入也复用同一稳定键。
- **长上下文**：单事件 input > 272,000 token（`UsageTelemetryRules.OpenAiLongContextThresholdTokens`）计入 `LongContext*` 统计。
- **特殊额度 ID**：`codex_bengalfox`（GPT-5.3-Codex-Spark）按 Spark 上下文窗口上限 128k 单独处理。

### 2.3 Claude Code / ZCode / WorkBuddy / DSH

Claude Code / ZCode / WorkBuddy 结构类似：各自读取本地日志目录，解析出与 Codex 相同的 `TokenUsageEvent` 字段（input/cached/cache write/output/reasoning/total），复用同一套聚合与缓存。Claude 的 `cache_creation_input_tokens` 映射为 cache write。ZCode 的 `model_io` 记录携带 `model.modelId`（如 `GLM-5.3-Flash`），读取时进入 `TokenUsageEvent.ModelId` 参与实际模型计价（价格组为智谱/Z.AI，人民币档）；旧缓存中无模型的 zcode 事件由一次性 `zcode-model-context-v1` 维护迁移标记对应日重扫。WorkBuddy 的会话 JSONL 在 usage 行上同根携带 `providerData.model`（如 `hy3`、腾讯云端点 ID `ep-…`），同样进入 `ModelId` 参与实际模型计价（价格组为 WorkBuddy；`hy3` 命中腾讯混元档，端点 ID 无公开单价保持 0x 待填）；无模型的 workbuddy 事件由一次性 `workbuddy-model-context-v1` 维护迁移标记对应日重扫。

DSH（DeepSeek Harness，`DshUsageReader`）比较特殊：

- 输入是 `~/.dsh/sessions/--<normalized-cwd>--/<session-id>/session.<vN.>jsonl[.zstd]`：**zstd 多帧拼接**的 JSONL（一个 header 帧 + 每批追加一个帧，帧内行不跨帧）；`compression: 'none'` 时同名的裸 JSONL 行。物理文件名带会话格式代次（已发布的 v0–v2 为 `session.jsonl.zstd`、v3 为 `session.v3.jsonl.zstd`、当前 v4 为 `session.v4.jsonl.zstd`），运行时取**代次最高**的那一份：迁移会保留被取代的旧代次文件（同名不同名并存），把它们一起读会重复计数。裸 JSONL 由 `ReadRawTranscript` 按块解码。
- 用 `ZstdSharp.Port`（纯托管，适合单文件发布）解压：按帧 magic（`28 B5 2F FD`）流式切分并逐帧、逐行消费，**容忍不完整尾帧**（写入中的帧失败时保留已解码前缀），不会把整份压缩文件和完整解压文本同时载入内存。压缩与裸文本按文件头 magic 区分（`IsZstandardTranscript`）。
- 每个模型调用对应一条结算记录：当前格式（v4）把 token 账目放在 `assistant/message.data.usage`，与 harness 自身 tokenUsage 投影读的是同一份样本；已发布的 v0–v3 放在 `assistant/chunk { "type": "usage" }`。两者字段一致：`inputTokens`（未缓存）、`cacheReadTokens`、`cacheWriteTokens`、`outputTokens`，旧格式额外带 `reasoningTokens`；顶层 `time` 为毫秒时间戳。
- 字段映射：`InputTokens = inputTokens + cacheReadTokens + cacheWriteTokens`、`CachedInputTokens = cacheReadTokens`、`CacheWriteInputTokens = cacheWriteTokens`、`UncachedInputTokens = inputTokens`、`OutputTokens = outputTokens`、`ReasoningOutputTokens = reasoningTokens`（v4 无此字段，记 0）、`TotalTokens = input + output`。
- 稳定 key 为 `(会话 id, seq)`，重复扫描/导入不重复计数；模型归属优先取结算记录自带的 `message.source.model`（v4 的 `assistant/message` 每步都写），无该字段时回退到最近的 `request/context` / `request/header` 的 `model`/`header.config.model`。
- 价格组映射到 DSH 组（默认首选 DeepSeek V4.1 Flash 峰谷合并档），每条事件按北京时间工作日峰谷规则进入子汇总，后台预热会自动覆盖该来源。

DSH 页的账号余额面板（`DshBalanceReader`）读的是 DeepSeek 平台账号状态，和用量日志无关：

- 数据来自 dsh 桌面端“账号与余额”同一份数据：`GET {platformOrigin}/api/v0/users/get_user_summary`，token 放在 `x-dsh-auth-token` 请求头；`platformOrigin` 默认 `https://platform.deepseek.com`，可用 `DSH_PLATFORM_ORIGIN` 覆盖（与 dsh 自身配置同源）。
- token 只来自 dsh 的凭据文档 `$DSH_HOME/.credentials.yaml`（默认 `~/.dsh/.credentials.yaml`）中 owner 为 `deepseek-account-platform/default` 的 grant；该文档是“只有凭据”的小型 YAML（`version`/`refs`/`records`），因此只解析这一个记录需要的两个标量，不引入 YAML 依赖。token 仅在内存中使用，不落盘、不进日志。
- 签发方（`issuer`）与配置的平台地址不一致时不发请求，按解析失败上报——与 dsh 自身“启动时删除签发方不匹配的 grant”策略一致，避免把凭据发到别的源。
- 钱包口径：`normal_wallets` 是充值余额、`bonus_wallets` 是赠金，两者**分开显示不合并**；`total_costs` 是该账号的累计消费，只作为余额的上下文，不代表所选区间的消费。余额（金额字符串）按 `decimal` 解析，容忍 `0E-16` 这类平台 Web 端也会接受的十进制写法；解析不出的钱包被跳过而不是记 0。
- 缓存与失败分类：成功缓存 5 分钟、失败 30 秒，请求限时 15 秒（与 ZCode 额度读取一致），429/网络故障不会清空上次余额；401 与业务码 `40003` 按“未登录”上报。该来源的 `SupportsQuota` 仍为 false——面板走的是 `ShouldRefreshQuota` 里的显式分支，`UsageQueryService` 的额度管线不受影响。

## 3. 缓存与统计管线

```text
日志文件 ──(增量读取)──> TokenUsageEvent ──(去重合并)──> SQLite 缓存
                                                          │
  读取范围 ──> ReadRange/ReadDetailRows ──> TokenUsageSummary / TokenUsageBucket 明细
                                                          │
        UsageBreakdownBuilder：按 RangeMode 决定明细粒度
        （Day=原始明细 / Week、Cycle=固定间隔桶 / Month=每日桶）
```

- **SQLite 缓存**（`UsageCacheStore`）：按“日”为单位，存每日汇总（`CachedDayRecord`）和明细事件（`CachedUsageEvent`）；`IsComplete` 标记完整日，且明细事件数量必须覆盖汇总事件数，否则会整日重扫并替换明细。文件扫描会同步传播完整性状态。普通文件异常或 DSH 截断 zstd 尾帧产生的可读前缀不会被永久标记为 complete，后续读取仍会补扫。读取缓存记录时会校验并归一化非负计数、缓存读取/创建输入上限、派生字段和长上下文/峰时子计数；发现损坏记录会拒绝缓存命中并回到补扫路径。新增缓存创建列时会把旧日标记为 incomplete，让后台从仍保留的源日志重建。整日范围的缓存快速读取同样要求 `IsComplete` 且明细覆盖汇总，遇到不完整日会从已落盘明细重建，避免缓存汇总绕过完整性状态。完整历史日直接读缓存，今天（未完整日）按请求叠加实时读取。用量与额度快照的缓存命中读取和可取消扫描都接受生命周期令牌；写入事务在提交前检查取消并回滚当前日，不会留下半写入缓存。事件、额度快照和导入稳定键在批量写入时复用参数化命令，减少历史预热与数据包导入的短生命周期分配。
- Kimi、Qoder、Gemini 的前台查询和 `HistoricalUsageBatchWarmer` 都通过 `UsageCacheStore.MergeScannedDay` 合并已有明细与扫描结果。如果某天只剩汇总且合并后仍无明细，保留汇总并继续标为待补。查询不会凭空生成明细。手动清除或刷新日缓存仍按原流程先清理再读取。
- **时间边界**：所有来源读取器的实时汇总/明细入口先将输入范围转换为北京时间（UTC+8），再进行自然日切分、缓存命中和结果元数据填充；缓存层的范围查询使用同一规则，避免跨午夜输入造成漏日或多日。
- **显示缓存**：WPF 的 `UsageSourceModule` 内维护容量 8 的 LRU 显示缓存（`DisplayCacheKey = 起止时间 + 模式 + 自定义起点`），快速来回切换历史窗口。每个窗口为每个来源创建独立的页面状态；模块仅复制来源元数据，不持有 Reader，Core 注册表也不再依赖页面工厂。
- **Coding Time**：`UsageBreakdownBuilder.EstimateCodingTime` 把相邻事件间隔 ≤10 分钟的视为同一活跃会话，累加会话时长。
- **后台预热**：`BackgroundCacheWarmer` 每 120 秒检查一次，按 7 天一批从 2026-01-01 回填 Codex 用量、quota 快照、quota 时间线三类缓存；状态通过 `CacheWarmStatus` 暴露给“缓存详情”窗口，可暂停/恢复。未完成日期预检先统一到北京时间，实时读取、时间线物化都绑定同一取消令牌，并在 SQLite 事务提交前检查；每个任务结束后还会回查持久化 incomplete 状态，只有真正完成的日期才计入 UI 进度，若本轮仍有待补扫项则明确显示待重试数量。
- **I/O 闸门**：后台预热与前台刷新共用闸门，避免同时扫描同一批文件。
- **查询服务**：`UsageQueryService.ExecuteCached` 接收只含 `IUsageCacheQuery` 的 `UsageCacheQueryRequest`，普通 `Execute` 请求使用 `IUsageQuery`。缓存查询不扫描原始来源日志；应用自有额度历史缓存继续参与回退及额度锚点物化。服务查询、价格补充与周期完整性判定共用同一个 I/O 临界区，只有已完成的内存显示缓存命中直接返回。旧 `Execute(CacheOnly: true)` 委托缓存入口。
- **故障状态**：用量与额度 SQLite store 通过 `CacheOperationDiagnostics` 收集操作级故障，`UsageQueryResult.CacheWarnings` 返回给调用方。主窗口保留成功显示或提示统计暂不可用，有警告的结果不进入显示/LRU 缓存；下一次操作可重新初始化同一 store。严格写入及导入导出失败会抛出异常，不自动删除数据库。

## 4. 额度读取（实时）

`CodexAppServerQuotaReader.ReadCurrent()`：

1. 用 `CodexCliLocator.FindAll()` 发现可运行的 Codex CLI，候选顺序：
   - `~/.codex/plugins/.plugin-appserver/codex.exe`（Codex Desktop 维护的可启动副本，优先）
   - `%APPDATA%\npm\codex.cmd`（npm 独立安装）
   - PATH 中每个目录下的 `codex.exe` / `codex.cmd` / `codex.bat` / `codex`
2. 以 `codex app-server --stdio` 启动，走 JSON-RPC：`initialize`（experimentalApi: true）→ `initialized` → `account/rateLimits/read`。
3. 解析响应中的 `rateLimitsByLimitId.codex`（或回退 `rateLimits`），读取 primary/secondary 窗口的 `usedPercent`、`windowDurationMins`、`resetsAt`，按窗口时长归类 5h / 7d；老版本缺 `windowDurationMins` 时按 primary=5h / secondary=7d 的传统布局，并用“距重置 1~8 天”判断单窗口是否为周窗口。
4. 结果带 20 秒成功 / 10 秒失败内存缓存；当前选中命令失败后自动切换到下一个候选（多版本 Codex 并存时容错）。
5. 全部失败时，回退到本机会话日志中捕获到的额度记录（`CodexUsageReader` 的 quota 解析路径）。

读取超时或协议失败时会关闭 stdin，并在必要时终止临时 helper 的整个进程树，避免 `.cmd` 启动链留下常驻 app-server 子进程。

## 5. 额度历史、周期识别与估算

- **额度快照**：每次读取到的 5h/7d 百分比、重置时间、limitId 作为 `CodexQuotaSnapshot` 存入快照缓存（SQLite + `quota-history-v2.jsonl`）；写入和读取会丢弃清洗后没有任何可用窗口的快照，旧缓存即使错误标记为完成也会在完整性预检时触发补扫；额度日志暂时不可读时，扫描状态也会阻止历史日冻结为 complete。`QuotaSnapshotLookup` 把一条排序后的额度时间线复用到明细表所有行（按行时间锚点就近取快照）。事件行按事件时间匹配；周/周期的 10 分钟聚合行按自身桶宽匹配和预取，避免把下一段的快照显示到当前行。历史 JSONL 的内部读取缓存使用只读值类型保存快照和窗口，避免长期运行时为每条记录分配多个对象。
- `QuotaTimelineSnapshots.FilterAndMark` 统一明细展示和历史插值的快照过滤。当 5 小时和周用量同时为零、前后 10 分钟内有非零读数且任一对应重置时间相差不超过 10 分钟时，过滤该零点。明细保留异常标记，插值排除异常点。
- **异常快照剔除**：`CodexQuotaCycleReader.MarkTransientResetOutliers` 检测“短暂重置段”（≤5 个快照或 ≤3 分钟的孤立 reset run，且其周用量峰值 ≤5%）并标记 `IsAnomaly`，周期与曲线计算会忽略它们。
- **7d 周期识别**（`CodexQuotaCycleReader.ReadWeeklyCycles`）：把快照按周 reset 时间聚类成周期；`StartsNewQuotaCycle` 判断新周期开始的信号：用量硬性回落到 ≤2%（且之前 ≥10%）、reset 时间前移、或 reset 变化且用量明显回落。周期起点用 `resetAt - 7d` 锚定；周期边界按额度窗口身份缓存 2 分钟，当前周期范围仍在界面查询时实时截断到现在。
- 周期对象只保留周期边界、reset、快照数量和最大周用量百分比，不把几十万条历史快照继续挂在 UI 模块和周期缓存上；需要逐条快照的曲线/明细路径仍从 SQLite/历史源按范围读取。
- **周期分段分析**（`QuotaCycleAnalysisCalculator`）：把周期内模型记录与额度时间线对齐，按 5% 额度带聚合模型构成、等价费用和 100% 外推；当前周期补入起点与末次额度变化后的用量，结果再供容量标定、消耗时间线和预测复用。
- **模型容量标定**（`RobustQuotaModelCapacityEstimator`）：同套餐、同模型的全部往期标定先在对数容量上按时间衰减与样本量加权，并用 Huber 权重降低离群周期影响；本期采用线性关系 `额度下降 = Σ(模型等价费用 / 模型容量)` 对所有可计价分段联合回归。历史范围决定先验强度，低占比或不可辨识模型不会被少量本期数据大幅拉动；无可用回归输入时保留旧的混合段比例校正作为兼容后备。
- 所有 Codex 模型共用上述拟合流程。无先验的混用拟合要求该模型在至少两个有效分段中出现，且拟合贡献累计超过 0.5 个百分点。只有单个混用段时，可依据其他模型的已知容量和剩余额度推算，并展示推算来源与范围。旧版 GPT-6.2 Astra 的单独校准表不再读写。
- **重置评估**（`QuotaPaceAnalyzer`）：对每个 5h/7d 窗口比较“已用 % vs 按时间线性推进的应耗 %”，输出预计耗尽时间、自然重置前剩余、重置浪费评估和评级（`QuotaPaceReport`）。
- **周期分析查询**：`QuotaCycleAnalysisQueryService` 组合原周期范围判定、分析及校准；当前周期会读取实时明细，历史分析也可能写模型校准，两者均通过 `AnalysisQuerySession` 获取共享 I/O 闸门。缓存警告阻止后续校准及界面结果替换，周期列表的失败结果也不会进入两分钟内存缓存。

## 6. 跨电脑数据交换

`CodexDataTransferService`：

- 导出范围：`All` / `Today` / `ThisWeek`（今天、本周均按北京时间，本周从周一 00:00 起）。
- 数据包为 JSON：`format = codex-token-monitor-transfer`、`version = 1`、`packageId`、`sourceDeviceId`（首次生成并持久化）、`sourceDeviceName`、`exportedAtLocal`、usageEvents（含稳定 key）、quotaSnapshots。
- 导入幂等：事件按 `UsageEventMerger.GetStableKey` 合并，快照按键合并，重复/重叠导入不重复计数。
- 导入先从文件流完整校验所有包，JSON 反序列化接收生命周期取消令牌；token 事件与额度快照会在稳定键合并前做计数和可用窗口校验，无窗口的额度快照直接拒绝。导入阶段对用量/额度缓存写入传播失败，避免报告未落盘的新增数量；导出从 SQLite 游标直接写入唯一临时文件，完成后再替换目标路径。
- 扩展名 `.codex.json`（兼容旧 `.codex-data.json`）。

## 7. 设置存储

所有本地状态位于 `%LOCALAPPDATA%\CodexTokenMonitor\`，主要用 SQLite：

| 内容 | 存储 | 说明 |
| --- | --- | --- |
| 用量缓存 | SQLite | 每日汇总 + 明细事件 |
| 额度快照 | SQLite + quota-history-v2.jsonl | 历史额度时间线 |
| 价格 | SQLite | `PriceSettings`：三档快速价格 + 按来源分组的 `PricePreset` 列表 |
| 套餐 | SQLite | `SubscriptionPlanRecord`（起止、名称、金额），默认 5 月 Plus、自 6 月起每月 2 日 Pro 20x / ¥1,380，保存在独立 monitor-settings.sqlite3 |
| 重置机会 | SQLite | `ResetOpportunityRecord`（获得/过期/已用/备注） |
| 上次显示 | `wpf-last-display-v5.json` | `LastDisplayStore` 防抖落盘，启动时恢复 |

- 套餐导入：`SubscriptionPlanImporter` 从本地 Codex sqlite 数据库尝试识别套餐记录。
- 重置卡同步：`ResetOpportunityStore.SyncFromCodexAsync` 读取 `~/.codex/auth.json` 的 access_token，GET `https://chatgpt.com/backend-api/wham/rate-limit-reset-credits`，把返回的 credits 写入本地。主窗口首轮用量刷新后会静默同步，用户也可在重置设置中手动同步；成功同步立即持久化，取消设置窗口不会撤销已同步结果。

## 8. UI 结构（MainWindow）

```text
├─ 单行顶栏：来源 Tab｜数据管理 / 速度分析 / 设置 / 检查更新
├─ 按来源显示额度或余额面板
├─ 范围选择条：模式（天/周/月/周期）｜<｜日期 或 周期下拉｜选7天｜>｜今天｜从当前算｜刷新日
├─ 汇总卡：TOTAL TOKENS + 按价格预设横向排列的费用卡（Codex/ZCode/WorkBuddy 首张为"实际模型 · 标准 API 等价"，非 Codex 来源按各自价格组计价）
├─ 单行九项指标：Input / Cached / Cache Write / Uncached / Output / Reasoning / Cache Ratio / Events / Coding Time
├─ UsageDetailsPanel（整体 Grid）
│  ├─ 用量趋势（UsageTrendPanel，ScottPlot）
│  ├─ 可拖拽分隔条
│  └─ DetailsCard（白色卡片，12,10 内边距）
│     ├─ 标题行：用量明细 / 实时数据页签
│     └─ 原列表区域（两页同 Rect，页面/Tab 内容零额外边距、无独立框）
│        ├─ 用量明细（DataGrid）
│        └─ 实时数据：左侧始终显示的五指标/曲线 + 最右约 240 px 紧凑会话栏
└─ 底部状态栏：持续采样的实时并行速度｜刷新状态｜缓存状态入口｜自动刷新 / 复制摘要
```

- 每来源模块（`UsageSourceModule` 子类）保存自己的模式、选中日期、自定义起点和显示缓存；切换 Tab 时恢复各自状态。
- 程序化控件赋值（构造、`UpdateRangeControls` 的范围镜像、周期列表、自定义起点、上次显示恢复）通过 `UiEventSuppressor.Begin()` 计数作用域抑制事件处理器入口，`using` 释放保证异常时不会把刷新入口永久卡死；用户操作不受影响。
- 查询结果的全量 `DetailRows` 只在当前查询期间供时间轴使用；模块的上次显示结果和周期 LRU 缓存只保留汇总/分桶，避免长期持有大范围事件明细。
- `UsageTimelineBuilder` 在送入 WPF 图表前按分钟/10 分钟/小时预聚合事件，图表控件不再长期保存全量明细行。
- `UsageSummaryBuilder` 从已有分桶重建区间汇总时使用 `MergeFrom`，会保留长上下文与 DeepSeek 峰时子计数，不把聚合桶误当成单条事件。
- 自动刷新开关控制前台定时刷新；所有结束于当前时刻的范围（天/周/月/当前周期/自定义起点）都会叠加当天实时日志，完整历史日可复用缓存，Codex 顶部实时额度仍独立刷新，后台预热独立运行并只回填历史日。
- 当前天/周/月范围会保存“跟随当前时间”标记；跨过午夜后自动滚动到新的当天/周/月，用户主动选择的历史范围不会被自动改写。
- 时间轴“总 Token/缓存输入”柱状图 + “累计总 Token”右轴折线，`TimelineRow` 高度可拖拽调节。
- 历史查询发现每日汇总与事件明细数量不一致时，允许扫描的查询会从当天起补扫并合并已有明细；本次返回结果与回填后的缓存同步重建，避免首轮刷新仍显示旧汇总。缓存层统一将时间边界归一到北京时间，避免不同 `DateTimeOffset` 偏移导致自然日错配。
- `Themes/MonitorTheme.xaml` 统一窗口底色、文字、强调色、按钮、输入框和表格样式；重置机会和套餐设置已使用原生 WPF 窗口并绑定主窗口 owner。
- `CostCardControl.xaml/.xaml.cs` 封装费用卡片展示，调用方仍负责费用计算和格式化。
- `MainWindow.DataTransfer.cs` 收纳导入导出、拖放和当前明细 CSV 构建；它是主窗口的 partial，仍共享其状态，属于分文件整理。CSV 由 WPF 层组装展示分桶、费用和额度列，Core 层 `CsvWriter` 负责统一处理逗号、引号和换行转义。

## 9. 线程模型

- 主窗口用量/额度查询和预热通过后台任务执行文件扫描与 SQLite 访问，UI 线程负责输入快照与展示；分析页及设置仍有独立入口，需要按入口检查其调度约束。
- `MonitorRuntime` 持有共用 I/O 闸门与生命周期令牌，登记主窗口、缓存预热、共享及导入导出任务。`Closing` 暂缓关闭、停止定时器并关闭所属窗口，登记最后保存和服务停止后拒绝新任务并取消已有工作；使用一个 3 秒总等待预算，期间保持 UI 消息泵。超时后仍在使用的锁延迟至已登记任务和取消回调结束后释放。
- 最近数据与历史数据 HTTP 存储操作均登记到运行时；历史请求将请求取消与运行时取消链接，等待 I/O 闸门也可取消。三个分析窗口的 `AnalysisQuerySession` 同时登记到窗口自身与父运行时；单窗口关闭只取消自身任务，应用关停则等待分析工作退出。缓存读取不等闸门，扫描或校准写入等待共享闸门。
- `LiveFileTailReader` 每文件一把锁；额度读取有 `SyncRoot` 锁 + 20s/10s 缓存。
- 用量读取器会把窗口生命周期取消令牌传入 JSONL/Zstd 文件扫描、尾读和后台预热；关闭会取消读取。被新选择替代的查询在取得 I/O 锁后检查版本并可跳过扫描；已经开始的扫描允许完成，其旧结果不会发布到界面。
- 主窗口额度刷新也在后台读取缓存额度和实时额度，并复用用量 I/O 闸门；缓存快照/估算读取、app-server 的标准输入/输出等待和额度明细扫描接收同一个生命周期令牌，窗口关闭后会结束临时额度进程并丢弃尚未回到 UI 的结果。
- 主界面“额度估算”打开 `QuotaEstimateWindow`，加载当前 5h / 7d 额度与历史汇总。点击“打开额度曲线”后创建 `QuotaCostCurveWindow` 并计算曲线。历史表的“分析所选周期”打开 `QuotaCycleAnalysisWindow`，并复用已加载的周期及其上一周期。
- `LastDisplayStore` 使用防抖写（`SemaphoreSlim` 写闸门 + 版本号，取消过期保存），关停调用 `FlushAsync`。存储 await 不捕获 UI 上下文，取得写锁后读取最新待保存状态，避免同步兼容入口死锁或较旧保存覆盖较新状态；保持 v5 内容格式。
- 用量和额度各用一个 `LatestRequestRunner`，各自串行处理请求。用量刷新按版本丢弃过期结果。额度刷新复用同来源正在执行的读取，跨来源只保留最后一个等待请求，执行前再确认页面。Gemini 换号和 Codex 导入可触发同来源重读。关闭窗口时两个队列都随运行时取消并等待结束。

## 10. 测试

[桌面回归](DESKTOP-REGRESSION.md)覆盖真实 WPF 窗口、切页与关停。`tests/CodexTokenMonitor.Core.Tests` 使用 xUnit，运行 `dotnet test -c Release` 可验证以下功能。

- 各来源读取器与增量读取（`LiveFileTailReaderTests`、`UsageSourceModuleTests`、`DshUsageReaderTests`：zstd 多帧样例、稳定 key 去重、时间过滤、截断尾帧容错）
- app-server 额度响应解析（`CodexAppServerQuotaReaderTests`）、CLI 发现（`CodexCliLocatorTests`）
- 数据包导入/导出与幂等（`CodexDataTransferServiceTests`）
- 查询策略与调度（`UsageQueryServiceTests`、`LatestRequestRunnerTests`）：用 fake reader 和受控任务覆盖缓存边界、历史修复、请求合并与取消，不依赖真实来源日志。
- 故障恢复与关停（`CacheOperationDiagnosticsTests`、`MonitorRuntimeTests`、`CodexHistorySharingLifetimeTests`、`LastDisplayStoreTests`）：真实临时 SQLite 锁定/损坏及同实例恢复、作用域隔离、总等待预算与延迟释放、共享等锁取消、显示保存上下文与版本竞争。
- 分析会话与只读投影（`AnalysisQuerySessionTests`、`QuotaCycleAnalysisQueryServiceTests`、`QuotaCachedQueryTests`）：窗口独立取消与父运行时排空、只读查询绕过预热、警告阻止校准、缓存投影一致且不写锚点、周期缓存恢复与跨目录隔离。
- 缓存一致性、实时范围策略、分桶汇总、价格、额度查询、用量模型、时间轴预聚合与子代理过滤（`UsageCacheStoreTests`、`ReaderCacheConsistencyTests`、`UsageRangePolicyTests`、`UsageSummaryBuilderTests`、`PriceSettingsTests`、`QuotaSnapshotLookupTests`、`UsageModelTests`、`UsageTimelineBuilderTests`、`SubagentReplayFilterTests`）

GitHub Actions 在每次 push / PR 中先构建解决方案，再执行这组 Core 回归测试。


## Codex 模型归因与费用（2026-09-05）

`CodexModelContext` 按文件维护 `turn_context` / `thread_settings_applied` 中的模型上下文，Token 记录自身的模型优先。增量游标回到文件开头时一并重置模型上下文。`TokenUsageEvent.ModelId` 进入 SQLite 明细、日汇总 `ModelUsage`、显示快照与 v2 交换数据包，所有聚合使用事件/桶合并方法保留模型维度。Codex 从新的 v4 缓存重新统计，不读取或迁移旧统计缓存。

`CodexModelCost` 根据完整 Codex 价格库解析模型 ID，与对比卡显示顺序独立。已识别且配置价格的事件相加为 API 等价费用，未计价部分显式计数，新模型暂按 0x 参与折算，并标记待填写。`EstimateCost(profile)` 保留为同 Token 的目标模型换算；官方百分比不由任一种费用反算或相加。固定 Token 容量停止输出。

共享前扫描最近 8 日期的本机用量与额度快照，“双向同步最近 8 天”依次上传、下载；双方以相同稳定键合并，模型字段不进入事件身份。v3 握手要求双方升级，传输文件保持 v2。最近 8 日期覆盖任意当前 7d 窗口，避免按周一切割漏掉前一自然周的用量。

“同步全部历史”单独手动触发：`GET /api/history/dates` 查询用量与额度表日期并集，客户端合并两边日期，拆成最多 7 个自然日一批；`POST/GET /api/history?start=yyyy-MM-dd&end=yyyy-MM-dd` 按半开区间上传、下载并合并。服务端先校验日期范围及整包事件，再写缓存。沿用请求头鉴权、单传输闸门、单包 256 MB 与每请求 3 分钟限制；总历史不受单包大小限制，可取消并安全重复合并已完成批次。历史日期与数据只查询 SQLite，不重扫原日志，依赖双方先完成后台统计。历史导入只失效显示缓存，最终最近用量同步再刷新界面，避免每批触发整段额度曲线重算。

实现参考：[CC Switch session_usage_codex.rs](https://github.com/farion1231/cc-switch/blob/db41d701879592b8eca938cbe5c5ac28dd732b9f/src-tauri/src/services/session_usage_codex.rs) 的逐记录模型上下文与用量归因思路；未复制其源码。Astra 标准档来源：[OpenAI 模型文档](https://developers.openai.com/api/docs/models/gpt-6-astra)。费用仍按用户当前价格库估算。

### 历史补扫与配置隔离

额度快照与 Token 历史各按待补日期合并成一个范围，只读一遍源文件，再按日落库；已完成历史不重扫，失败或取消不会把尚未完整扫描的天标成完成。历史扫描以记录时间筛选，文件 mtime 只用于当天尾读候选，避免跨日追加和复制日志漏统计。快照时间索引在一个范围内复用，邻近查找使用二分搜索；曲线窗口基于已统计缓存，不等待后台 I/O 闸门。

套餐和重置卡属于用户配置，使用 monitor-settings.sqlite3，与 token-cache-v4.sqlite3 的生命周期分开。无需迁移旧统计；用户当前机器的已购套餐可从仍保留的旧表一次性恢复。完整历史账本可用“同步全部历史”或导出全部/导入交换已统计事件，日常网络共享保持最近 8 天并按稳定键合并。
