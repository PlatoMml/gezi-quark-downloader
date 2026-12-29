# 记忆索引 —— 30,000 行开发记忆怎么用

> 原始记忆**不在仓库里**：`C:\Users\dove\Desktop\测试\记忆\`（91 份专题 + 归档，约 2.2 MB）
> 与 `C:\Users\dove\Desktop\GeZi\AGENTS.md`（2,202 行，旧工作区红线版）。本文件只是索引。
> 索引目的：接手的 AI 不必读 30,000 行，也不必相信它们写下的"当前状态"。

## 使用规矩

1. **先读 `REDLINES.md` 和 `STATE.md`**，那两份是活的；记忆是档案。
2. 记忆里的**状态列、"未做"清单、"已修"标记一律不可信** —— 已核实至少 4 处互相矛盾（见下表「已过期」列）。
3. 记忆里**实测数据可信、结论可信，时间点必须带上**。同一个参数在不同日期可能是别的值（`MaxRealConcurrency` 从 512 变 4096，部署文件数从 45 变 31 再变 50）。
4. 遇到记忆与代码冲突：**以代码为准**，然后把差异补进 `ROUNDS.md`。

## 主题索引

| 编号 | 文件 | 讲什么 | 时效性 |
|---|---|---|---|
| 2 | `2-重构与架构.md` | 五层架构落地：命名空间、Core 里必须留的 6 组类型、MainWindow 拆 14 个 partial、引擎拆 11 个 partial | **仍有效**（架构没再变） |
| 3 | `3-网盘接入细节.md` | 迅雷取链要带加速参数组、`client_id` 取自 JWT `aud`、captcha 必须与 token 同体系、WebView2 抓登录 | 有效，细节最全 |
| 4 | `4-融合引擎与落盘.md` | 融合引擎重试/退避/慢连接看门狗、`HttpChunkTransport` 的 64 连接上限、moov 优先取盒头方案 | 部分过期：顺序写在后续被停用 |
| 5 | `5-转存副本生命周期.md` | 转存副本什么时候能删、迅雷并发 16、阿里转存要轮询 | 有效 |
| 6 | `6-多账号与登录页.md` | 账号按网盘分目录、稳定指纹查重（不能用整串哈希）、`IsPrimary ≠ 正在使用` | 有效 |
| 7 | `7-文案与报错规范.md` | 弹窗只写"发生了什么+下一步"、不把 `ex.Message` 给用户、超时不许说"已取消" | 有效，是文案红线 |
| 8 | `8-界面细节.md` | 自绘标题栏（不补 40px 会挤掉按钮）、文件类型图标、`PrintWindow` 抓 WPF 下半截空白 | 有效 |
| 9–11 | `9-全面缺陷审计` / `10-完整任务清单` / `11-优先级报告` | 2026-10-25 的全量静态审计与执行路线 | **状态列全部过时**，只留"为什么这么改"的理由 |
| 12–15 | `12-删除自研老引擎` / `13-取链提速` / `14-四网盘接入现状` / `15-登录页去AI味` | 删老引擎的迁移清单、取链令牌桶与队列水位、四网盘能力边界、登录页视觉去模板味 | 12 的迁移清单仍是删代码前的必读 |
| 16–30 | `16`~`30`（2026-11-01） | 末段补片 `TryRefillTail`、XAML 自毁事故、UC 目录 64KB 截断、布局死循环、分组重构方案 | 事故复盘有价值，结论要按新代码复核 |
| 31–47 | `31`~`47`（2026-11-02） | 续传三根因、分组与直链收敛、UC 403 真因（判据必须 `PanKind==2\|\|3`）、UI 多次重做 | 31 已被 41 推翻；以 41/47 为准 |
| 48–57 | `48`~`57`（2026-11-03/04） | 设置页两列对齐、大小单位统一 1000→1024、UC 续传 403 与源文件指纹、发布打包与隐私审计 | 布局以 53/54 为准 |
| 58–64 | `58`~`64`（2026-11-05） | 移植 YunX 四项机制、整体限速与慢启动、客户端身份伪装、兼容优先迁移（含引擎分片/尾部/收尾的全部推翻记录） | **64 是引擎参数最全的一份**，内部自己推翻过 §14/§26/§27/§29 |
| 65–81 | `65`~`81`（2026-11-14/15） | 尾部掉速与 99% 卡住、机械盘写盘、失败永不判死、账号指纹续传、校验可切换、风控参谋、收藏夹、就地重命名 | **最接近今天**，优先级最高 |
| 82–85 | `82-发布流程` / `83-检查更新` / `84-v2.4.4发布与仓库改名` / `85-发布包结构` | 发布全流程、仓库改名（旧名 301）、顶层 `GeZi/` 目录决定 | **必读**：发版前照它做 |
| 86–88 | `86-4.4.5第一批修复` / `87-68条任务台账与剩余` / `88-4.4.5第二批修复-W0W1` | 4.4.5 两批修复的改法、坑与未验证清单；87 是 68 条台账的结论版 | **必读**：接手续传先看 87/88，明细看仓库 `LEDGER.md` |
| 细节 4 份 | `MEMORY-DETAIL.md` / `bezzad-融合引擎-细节.md` / `moov优先-边下边看-细节.md` / `慢片重连-写合并-细节.md` / `落盘层-阶段4.md` | 专题细节全文 | 落盘层那份描述的顺序写已被停用 |
| 旧档案 | `旧项目-GeZi/`（红线版、细节版、2 份 HANDOFF、14 份 10-01~10-18 日报） | 旧工作区时期的全量日志 | **基本过期**：`GeZi.exe`→`GeZi-download.exe`、内置 CPython 已删、检查更新已换 GitHub Releases |
| 用户级 | `用户级/MEMORY-用户规矩.md` | 跨项目铁律（难做的交用户、分析必须出表格） | 有效，已并入 `REDLINES.md` §七 |

## 被证实已过期 / 互相矛盾的条目（不要照抄）

> 2026-12-04（T58）按代码逐条重核：以下 11 条是**记忆与代码直接冲突**（照记忆动手会改坏），
> 不是措辞问题。定位一律写「类名.方法名」，不写行号（行号会漂）。

| # | 记忆里的说法（原位置） | 现在的事实（以代码为准） | 严重度 |
|---|---|---|---|
| D1 | `MEMORY-DETAIL.md:43`「写盘只走独立分片边合并，`SharedFile` 架空保留枚举值」 | **完全反转**：`DiskMedia.StorageModeForPath` 恒返回 `Shared`；顺序写（`SequentialFileStorage`/`FragmentMergeStorage`）实现保留、产品不调用 | 🔴 照记忆改会换掉落盘方式 |
| D2 | `12-…`/`10-…`「`MaxRealConcurrency = 512`（唯一权威）」 | `ChunkSplitter.MaxRealConcurrency` = **2048**（2026-12-28 单任务最高 2048） | 🔴 照记忆改会砍到 1/4 并发 |
| D3 | `MEMORY-DETAIL.md:72`「已在 `NetworkConfig.Apply(512)` 设掉」 | `App.xaml.cs` 调 `Apply(ThreadAllocator.DefaultBudget)`，`DefaultBudget` = 2048；数值与调用形态都过期 | 🔴 同上 |
| D4 | `11-…:150`「`StorageMode` 是 int，默认 1，`WriteMode` 已物理删除」 | `Settings.StorageModeText` 是**字符串**序列化面（兼容老枚举名），`StorageMode` 默认 **2** | 🟡 结论不倒，记载不精确 |
| D5 | `83-…:74`「`GitHubReleaseChecker.RepoName` 保持 `gezi-quark-downloader`」 | 常量已是 `GeZi-downloader`（84 号记忆同一天就改了）——记忆内部自相矛盾 | 🔴 照 83 改会指回旧仓库 |
| D6 | `83-…:33`「`UpdatePromptWindow` 只有旧关于窗调用」 | 主流程 `MainWindow.Misc.ShowUpdatePrompt` 与 `AboutWindow` 两处都调；该句描述的是修复前 | 🟡 单读该行会得出反结论 |
| D7 | `83-…:36`「旧关于窗已废弃」 | 仍可达（`MainWindow.Misc` 里 `new AboutWindow`），只是不再是主入口 | 🟡 「废弃」≠「不可达」 |
| D8 | `65-…:233`「UC 与夸克同协议族，哈希不可信」 | `DownloadSizing.TrustsExpectedHash` 只对 Quark(0) 返回 false，UC(1) 返回 true——代码与纠正后的结论一致 | 🟢 防误读 |
| D9 | `76-…:36`「`MainWindow.Favorites.cs` 554 行」 | 实际 836 行 | 🟢 只影响规模直觉 |
| D10 | `11-…:85`「网页登录昵称恒为『迅雷用户』」 | 短信登录路线已取 `login.nickName`；只有网页扫码仍拿不到 | 🟢 措辞过时 |
| D11 | `8-…:25`「`ApplyDarkTitleBar` 无其它调用点」 | `DialogChrome` 有活跃调用，是深色标题栏的唯一修复点 | 🔴 照记忆删会毁深色弹窗标题栏 |
| D12 | 旧记忆「H2 固定 48 连接、512 路封顶、每连接 24 流」/「基础连接 ceil(流/64)、6 秒试探、60 秒冷却、H2 起始 128 / h1 起始 64」 | 2026-12-29 起每任务独立全实测自适应：H2 初始流用用户上限、h1/单连接从 1 起步；流/连接/每连接上限按实测基线+标准差、样本数、指数退避加倍/二分/乘性调整；限速时流/TCP/每连接上限同步降、限速期冻结加码、解除后恢复并清冷却；多直链按 pool 分摊 TCP；用户档位最高 2048 | 🔴 照旧固定值会压死每 TCP 限速或限速期继续加码 |
| D13 | 旧记忆「取链首块 8、之后每块 30、最多提前取约 38 个」 | 2026-12-28 起改为取链批次上限 = 同时下载任务数（1/2/3），已取链未完成始终 <= 并发数，空几个槽补几个；普通分享/续传/直链弹窗统一 | 🟡 照旧值会恢复提前预取 |
| D14 | 旧实现「检查更新夸克下载直接 GetShareDownloadAsync 免转存」 | 2026-12-28 起与正常夸克下载一致：已登录先转存 GeZi 中转目录→用转存 fid 取直链→终态清理；容量不足/转存失败自动降级免转存；只改过程，不加新日志/提示文案 | 🟡 照旧实现会绕过转存与清理 |
| D15 | 旧实现「H2 只查 resp.Headers 读 Content-Range；进度帧 Total=0 直接覆盖 item.Total」 | 2026-12-29 起 H2 同时查 resp.Headers 与 resp.Content.Headers；Request 响应头大小写不敏感；OnJobUpdate 只在 Total>0 时更新总大小 | 🔴 照旧实现会全部分片 StartMismatch、0 字节且界面显示 0 B |
| D16 | 旧实现「限速只降流不降 TCP；按网盘写死 8/16KB/s 慢速阈值、30 秒/60 秒/5 分钟/25% 降幅/6 秒试探/60 秒冷却」 | 2026-12-29 起限速时流/TCP/每连接上限同步降，降 TCP 先清 0 在途连接、仍有在途的标记收缩中停止分派新流、归零释放，解除后恢复并继续试探；整体限速用实测基线/方差，不按网盘写死 KB/s 与固定时长 | 🔴 照旧实现会限速期继续加码或降流不降 TCP |
| D17 | 旧实现「启动期阈值 0 B/s 就判整体限速；限速 2 样本就判无效；每连接流上限无上限倍增到 439 路/TCP；TCP 试探用瞬时峰值比较」 | 2026-12-29 实测后改为：先建基线、连续 2 轮偏慢才进入、连续 2 轮回基线才退出；限速至少观察 3 轮，失败计数跨轮指数退避；H2 学习 PerConnCeiling，压力限频减半，连接级错误/达到失败阈值立即软退役（不再等繁忙连接在途归零），读失败计入失败，取消不记错误；TCP 容量试探按容量推导并允许容量保留 | 🔴 照旧实现会启动 5 秒误判、反复升降、单连接过载出错 |
| D18 | 旧实现「每个 worker 每次取槽都跑周期控制；满载固定 50ms 轮询；同批失败分片同一毫秒重试」 | 2026-12-29 起 H2 周期控制每 200ms 最多一次，满载等待 50→100→200→400→500ms 指数退避，`StreamsPerConnectionNow` 无锁读，`NoteSuccess`/压力快路径；重试退避按分片号加确定性抖动（最多 +25%，封顶 5000ms） | 🔴 照旧实现会在 2048 档产生轮询/锁竞争/重试风暴 |
| D19 | 旧实现「每连接流上限可自由倍增到 1024/2048；容量不足还要等 3 秒 TCP 试探」 | 2026-12-29 起 H2 每连接流上限受协议安全硬上限 96 约束，`LimitPerConn` 从 96 起步；容量不足直接按 `TcpTargetForStreams` 扩容（每次最多翻倍），按 96 推导 512→6 TCP、1024→11、2048→22；压力学习可降，恢复试探回 96 | 🔴 照旧实现会让 2048 档单连接塞 1024/2048 路或爬坡过慢 |
| D20 | 旧实现「96 硬上限同时锁死 TCP 数；按 TCP 限速的网盘只有 6/11/22 TCP」 | 2026-12-29 起去掉运行时 96 硬上限：初始 TCP 数按 `InitialTcpCount(maxConnections, streams)` 推导（基础 `sqrt(maxConnections)*2`，再按 `ceil(streams/maxConnections)` 补足，夹到 streams/maxConnections），初始每连接流上限按 `InitialPerConnLimit(streams, MaxConnections)` 反推，`SetTargetStreams` 首次初始化同时设 `DesiredConnections`，流目标上升时同步补足 TCP 目标；错误反馈学习 `PerConnCeiling`，未学习上限时 `NoteSuccess` 不倍增；TCP 数与流容量解耦，容量不足直接扩容（不受压力冷却阻塞），容量够但峰值时按 `cur + max(1,cur/2)` 做 3 秒带宽试探，成功保留、失败回退并指数退避，连续 2 次失败记住 `TcpScaleCeiling`；试探期间冻结每连接流上限 | 🔴 照旧实现会按 TCP 限速的网盘被 TCP 数限死或单连接过载 |
| D21 | 旧实现「繁忙连接不立即退役；NoteSuccess 可把每连接流上限从 171 倍增到 342/684；容量不足也被压力冷却挡住；读失败不标记连接」 | 2026-12-29 分片错误修复后：连接级 `HttpRequestException` 立即软退役，累计失败达阈值即退役（不再等 `InFlight<=1`）；`H2BodyStream.Read/ReadAsync` 非取消/非 `ObjectDisposedException` 异常调用 `NoteReadFailure` 计入失败；初始 TCP 按 `sqrt(max)*2`，初始每连接上限由流数/初始 TCP 反推；未学习 `PerConnCeiling` 时 `NoteSuccess` 不倍增；容量不足直接扩 TCP 不受压力冷却阻塞 | 🔴 照旧实现会让繁忙连接继续接新流反复报错、单连接过载 |
| D22 | 旧实现「下载有 H2/h1/OpenSSL/HttpClient 四条通道，H2 可关」 | 2026-12-29 用户确认软件不会关 H2：删除旧 h1/OpenSSL/HttpClient 传输类、`BlockingIoPool`、`H2Switch`、`DownloadJob.UseH2/UseOpenSsl`、`Settings.UseH2`、`DownloadUseOpenSslFor`；`FusionDownloader`/`DownloadConfiguration`/`ChunkDownloader` 固定 H2 优先；`H2Bench` 只保留 H2；`OpenSslTls` 保留给 API/登录，只删分片流式代码；`PanClientProfile.UseOpenSsl` 仍用于 API 客户端；H1-only host 的最小 H1 路线只在 `H2ChunkTransport` 内部按 host 分支实现，不恢复旧传输类 | 🔴 照旧实现会保留死代码/回退路径 |
| D23 | 旧实现「按网盘写死 H2 或 H1；H1 走旧传输类/固定 TCP；H2 零吞吐 3 秒/失败 3 次写死」 | 2026-12-29 起按 host 识别协议（缓存键含 host+port+代理路由），H2 优先，H1-only 走 `H2ChunkTransport` 内部最小 H1 路线：每连接 1 请求、TCP 目标=流目标 1:1、初始按 2√N 推导、自适应试探/退避、禁用 H2 每连接上限/看门狗/整池降级；H1/H2 混合多链按 pool 分别计算；限速流与 TCP 同步；H2 零吞吐采样/失败退役阈值按基线/每连接流数推导；八家通用，115 `c` 等 provider 上限仍生效 | 🔴 照旧实现会按网盘写死协议或让 H1 套 H2 参数 |
| D24 | 旧实现「H1 连接失败只退役单连接不降目标；空闲 TCP 不收缩；重试退避在 worker 内睡；读超时 OCE 记致命让 worker 退出；在途分布按连接数打印」 | 2026-12-29 起 H1 连接失败按窗口累计、阈值按当前 TCP 目标 sqrt 推导，达到阈值降 TCP 并指数退避，trial 期间失败达阈值立即回退；`H1ActiveStreams` + 滞回空闲收缩（活跃不足目标一半、持续按基线样本 log2 推导的窗口、保留 1.5x 活跃且一次最多减半）；`ContinueWithDelay` 队列路径改为 `Chunk.MarkCooldownMs` + 回队，worker 不睡退避；`OperationCanceledException` 按读超时重试，worker 不因非取消 OCE 退出；`MaybeReportPool` 只打摘要；Unknown 标 `[?]`，调试行用 `ChunkResponse.Protocol` 实际协议；H2 共享 worker/重试/日志/OCE 修复，H2 空闲收缩未改 | 🔴 照旧实现会 512 空闲 TCP 不降、错误风暴、worker 退出、日志膨胀 |

### 另外：行号已大面积漂移（12 条）

`memory-audit` 抽样 72 条里 12 条属「结论对、行号/数值/路径变」。典型：

| 记忆写法 | 现在 |
|---|---|
| `src/GeZi.Core/Api/XunleiLogin.cs:449` | 路径已迁到 `src/GeZi.Providers/Xunlei/XunleiLogin.cs`，行号 +4 |
| 各处 `文件:行` 引用 | 换版本后整体位移 |
| 「部署 45 / 31 / 11 文件」 | 口径随版本变，不能当校验基线 |
| 「零 NuGet」 | WebView2 是唯一 NuGet 依赖（2026-10-14 起） |
| 「收尾降并发 `UpdateEndgameCap` 已生效」 | 调用点已被整段注释关闭 |
| 「设置页单列 `MaxWidth=760`」 | 最终两列 + 无 MaxWidth |
| 「账号昵称头像必须走 Python 桥」 | 已改 P/Invoke OpenSSL（`PanAccountBridge`） |

**规矩（写进 REDLINES 之外的记忆纪律）**：引用代码一律「类名.方法名」或「文件名 + 符号」，
写完当轮 grep 一次确认存在；只写行号的记忆视为过期。

## 索引的维护

新增一轮记忆后，只需在 `ROUNDS.md` 追加该轮的 15 行摘要；本索引按"主题 + 时效性"更新，不逐份罗列。
| D25 | 旧实现「`[h2]` 在诊断前缀里被界面隐藏；协议未识别时先打 `[?]` 摘要；连接级发送失败每条记 `[错误]`」 | 2026-12-29 起 `TracePrefixes` 移除 `[h2]`、加入 `[?]`；`MaybeReportPool` 协议 Unknown 直接返回；`[h1]/[h2]` 协议识别与摘要进详细视图；`ChunkDownloader` 对 `HttpRequestException`/`SocketException` 自动重试改记 `[信息]` 并带内层 HResult，其他 momentum 错误仍 `[错误]`；透明重试未做 | 🔴 照旧实现会看到 `[?]` 却看不到 h2、连接中断刷错误 |
| D26 | 旧实现「`BuildCrumbs` 用 `maxDepth = chain.Count - 1` 截断、`Fid = chain[i + 1]` 无兜底」 | 2026-12-29 起 `_fidStack` 只存祖先 fid，`_pathList` 存目录名；截断上限改 `chain.Count`，最后一层 `Fid` 用 `_curFid` 兜底；保留 `sameDir` 防重复加载；子目录面包屑不再退回根目录/父目录，`CurrentShareRelDir` 不再被多截一层 | 🔴 照旧实现会让子目录显示根目录、下载相对路径丢失 |
| D27 | 旧实现「任务页只显示已取到直链的任务，未轮到取链的文件完全不可见；上千任务一次性 AddTaskRows 卡界面」 | 2026-12-29 起新增 `JobState.WaitingLink` 占位行，先流式铺全部待取链文件（每 40 条 `AddTaskRows` 后 `Dispatcher.Yield(Background)`），取链/准备时 `TaskItem.AttachJob` 原地接真实任务，未取得直链/本地已存在标 `Skipped`，取消/异常清理剩余占位行；占位行不可暂停/定位/播放/删除本地（落盘与 Dest 要求见 D28）；「进行中」筛选与底部状态栏包含 WaitingLink；版本号 2.5.1 | 🔴 照旧实现会让用户以为任务丢了，上千任务会卡死任务页 |
| D28 | 旧实现「下载/取链阶段用灵动岛显示『下载中 N · 直链准备 X/Y』；占位行 `SkipPersist=true`、`Dest=""`，不进入未完成记录，续传只认已取链的 3 个任务」 | 2026-12-29 起只移除取链阶段进度（`SetIslandChainProgress`/`ClearIslandChainProgress` 及与 `ShowIsland` 组合出的「下载中 N · 直链准备 X/Y」）；下载阶段 `ShowIsland`、统计阶段 `SetIslandStage`、登录/更新/续期等 `ShowIslandNotice` 全部保留；占位行创建时用 `ResolveEnqueueDest` 预留真实 `Dest` 并写入 `Pending.Dest`，去掉 `SkipPersist=true`；`SyncPendingCore` 持久化 WaitingLink、轻量指纹含 WaitingLink、Skipped 算终态；流式铺完占位行后 `FlushPendingNow` 强制落盘；`BuildJobs`/`StartDownloadFromItems` 复用占位 Dest；`CommitResumedJobs` 把 WaitingLink 占位行原地 `AttachJob`；占位行 `IsPlaceholder` 不定位/播放/删除本地 | 🔴 照旧实现会看不到「未完成」、只能续传 3 个任务，或把占位行当活跃任务跳过；删错灵动岛阶段会误删下载/统计提示 |
| D29 | 旧实现「续传只按并发槽位建 3 条真实任务行，其余待续传任务不显示；每条续传任务各自 `NewTaskGroupRef()`，分成下载任务1/2/3」 | 2026-12-29 起续传开始先用 `AddResumePlaceholdersAsync` 把全部待续传任务铺成 WaitingLink 占位行（每 40 条让 UI），`ResolveResumeGroup` 统一一个任务组（当前会话已有同路径任务则沿用其组），`CommitResumedJobs` 用同一 `resumeGroup` 建新行并原地接回占位行，失败任务标 Skipped，异常/结束清理剩余占位行 | 🔴 照旧实现续传后只看到正在下载的 3 条、其余任务消失且被拆成多个任务组 |
