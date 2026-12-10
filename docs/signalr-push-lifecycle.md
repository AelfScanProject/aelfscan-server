# SignalR 推送生命周期 / SignalR push lifecycle

## 目标与范围 / Goal and scope

修复 ExploreHub 的后台推送任务累积，覆盖区块概览、BP、合并区块/交易和每分钟交易图表。原来的异常拦截器 Finally 会在去重失败的正常返回后删除其它调用持有的标记。新的任务所有者不依赖该清理机制。HTTP 资产接口、数据恢复和部署凭据不在本次修改范围。

Fix accumulating ExploreHub publishers for overview, BP, merged blocks/transactions and transaction charts. The old exception interceptor's Finally callback could remove another invocation's running marker after an ordinary early return. Task ownership no longer depends on that callback. HTTP asset behavior, data recovery and deployment credentials are outside this change.

## 设计与兼容 / Design and compatibility

ExploreHub 只适配连接和既有方法；ExplorePushService 是同时注册为 IHostedService 的单例，按进程内的主题和链管理订阅集合及任务；ExplorePushPublisher 在受控 DI scope 中取数并使用 IHubContext 发给订阅组。这使用统一任务协调器和发布器接口，便于独立测试，无需为四类数据建立四套调度器。现有数据策略和首页服务的注册生命周期保持原状。

ExploreHub adapts connections and existing methods. ExplorePushService is one singleton also registered as IHostedService, owning local subscription sets and tasks keyed by topic and chain. ExplorePushPublisher reads within a controlled DI scope and uses IHubContext to broadcast. One coordinator and a publisher interface allow isolated tests without four independent schedulers. Existing data strategy and home-service lifetimes are retained.

重复订阅不增加引用计数。连接内的订退操作串行，断连立即撤销该连接全部订阅；慢首包完成后不能重新登记已断开的连接。最后一个订阅退出时取消任务，任务及其取消回调真正结束前保留所有权；期间重订阅在旧任务结束后启动替代任务。只在短锁内改变状态，不在锁内运行外部 I/O 或取消回调。

Repeated subscriptions do not increase reference counts. Changes are serialized per connection; disconnect removes all its subscriptions immediately, and a late initial read cannot resurrect a closed connection. The last unsubscribe cancels the task. Ownership remains until its actual operation and cancellation callbacks finish; re-subscriptions start a replacement afterward. Short locks only protect state, never external I/O or cancellation callbacks.

订阅方法仍立即发首次数据；overview、BP、merge 默认每 2 秒推送，chart 默认每 60 秒。事件名、DTO、三点图表截尾规则保持兼容。空 chainId 继续代表合并视图，BP 要求具体链。merge 的订阅和退订统一使用合并分组。合并 chart 的周期推送现使用整个订阅组。旧公开 Push/Finally/合并辅助方法标记 Obsolete 并映射为当前连接的订退操作，无法清理其它连接的任务；合并辅助方法也会建立受控订阅。

Subscriptions still send an immediate snapshot. Overview, BP and merge default to two seconds; charts default to sixty seconds. Event names, DTOs and the three-point chart trimming remain compatible. Empty chainId means the merged view, except BP requires a concrete chain. Merge subscribe/unsubscribe use the same aggregate group. Periodic merged charts reach the whole group. Legacy public Push/Finally/merge helpers are obsolete aliases affecting only the caller's subscription; merge helpers now also establish a managed subscription.

## 配置、错误与指标 / Configuration, errors and metrics

合法链集合来自启动时的 BlockChain:ChainIds、BlockChain:SideChainId 和协议主链 AELF；任意其它链及未知主题在取数前被拒绝。配置变更需要重启应用。N 条合法链时，最多有 3N+3 个周期任务。它是每个进程的上限，不能用跨 Pod 全局锁代替；当前源码未配置 SignalR backplane。订阅首包读取不属于周期任务计数。

Allowed chains come from startup BlockChain:ChainIds, BlockChain:SideChainId and the protocol main chain AELF. Other chains and unknown topics are rejected before reads. Configuration changes require an application restart. For N allowed chains, there are at most 3N+3 periodic tasks per process. Do not replace this with a cluster-wide lock; the current source has no SignalR backplane. Initial snapshot reads are not counted as periodic tasks.

可选 ExplorePush 配置：IntervalSeconds=2、ChartIntervalSeconds=60、MaxRetryDelaySeconds=60。值必须为正有限数，最大退避不小于两个间隔且不超过 3600 秒。周期操作失败后指数退避至上限，成功后恢复正常间隔；取消可中断等待。日志记录主题、链及 TraceId，不使用连接 ID 作为指标标签。配置缺省时不需要修改生产配置。

Optional ExplorePush settings default to IntervalSeconds=2, ChartIntervalSeconds=60 and MaxRetryDelaySeconds=60. Values must be positive and finite; maximum backoff must cover both intervals and cannot exceed 3600 seconds. Periodic failures back off exponentially to the cap; success resets the interval and cancellation interrupts waits. Logs carry topic, chain and TraceId, without connection IDs in metric labels. Defaults require no production configuration change.

Meter AElfScanServer.ExplorePush 已追加到现有 OpenTelemetry provider，沿用现有 exporter。指标为 explore.push.active_tasks、explore.push.subscriptions、explore.push.failures 和 explore.push.duration（秒），标签只有 topic、chain。合法键即使没有任务也明确报告零值。部署端仍需确认现有 OTLP 配置、采集和仪表盘实际收到数据。

Meter AElfScanServer.ExplorePush is added to the existing OpenTelemetry provider and exporter. Instruments are explore.push.active_tasks, explore.push.subscriptions, explore.push.failures and explore.push.duration (seconds), with topic and chain labels only. Legal keys explicitly report zero when idle. Deployment acceptance must confirm the existing OTLP configuration, ingestion and dashboards receive them.

现有部分数据源没有 CancellationToken，不能通过放弃 await 假装已取消。服务会等实际调用返回，并在发送前检查取消；因此慢或挂起的下游调用会延迟任务退出。Host 停止等待超时会记录警告，任务仍保留所有权且不会启动替代任务；生产应保留合理的下游超时及 terminationGracePeriodSeconds。滚动替换后客户端必须重新连接并重发订阅，现有 web 的重连回调不会自动重发。

Some existing providers do not accept CancellationToken. Abandoning an await is not cancellation. The service waits for the actual call and checks cancellation before sending, so slow or stuck providers delay exit. Host shutdown timeout is logged; ownership remains and no replacement is started. Keep bounded downstream timeouts and an appropriate terminationGracePeriodSeconds. Clients must reconnect and re-subscribe after replacement; the current web reconnect callback does not automatically re-subscribe.

## 验证 / Verification

测试使用真实协调器、发布器、OpenTelemetry reader 和进程内 TestServer，外部数据源使用替身。覆盖重复/共享订阅、退订/断线、取消中的重订阅、异步取消回调、发送失败、异常退避、关闭、链和配置校验、指标归零、事件/DTO/分组兼容，以及真实 SignalR 握手下首包和同进程 HTTP 资产路由。它不代替生产数据正确性、长时间容量或跨 Pod 部署验收。

Tests use the real coordinator, publisher, OpenTelemetry reader and in-process TestServer with fake external data. Coverage includes duplicate/shared subscriptions, unsubscribe/disconnect, re-subscription while stopping, async cancellation callbacks, send failures, retry backoff, shutdown, validation, zero metrics, event/DTO/group compatibility, and a real SignalR handshake alongside the HTTP asset route. This does not replace production data, sustained capacity or multi-Pod deployment acceptance.

```sh
dotnet restore test/AElfScanServer.HttpApi.Tests/AElfScanServer.HttpApi.Tests.csproj
dotnet test test/AElfScanServer.HttpApi.Tests/AElfScanServer.HttpApi.Tests.csproj --no-restore --configuration Release --settings CodeCoverage.runsettings --collect:"XPlat Code Coverage"
dotnet build src/AElfScanServer.HttpApi.Host/AElfScanServer.HttpApi.Host.csproj --configuration Release
```

旧 AElf.Indexing.Elasticsearch 0.0.16 依赖 AElf MyGet 源；全新构建环境需要访问仓库 NuGet.Config 中对应源。SignalR lifecycle workflow 针对 HTTP API 测试单独执行，不启动 ES、Redis、Apollo 或 Orleans。原有 coverage workflow 所引用的 runsettings 现已补齐。

The legacy AElf.Indexing.Elasticsearch 0.0.16 package requires the AElf MyGet feed from NuGet.Config in a fresh build environment. The SignalR lifecycle workflow targets HTTP API tests without starting ES, Redis, Apollo or Orleans. The runsettings referenced by the existing coverage workflow are now supplied.

## 发布、验收与回滚 / Deployment, acceptance and rollback

PR 不包含生产发布。发布前固定镜像 digest/commit，确认网关粘性会话或实际 backplane、探针、关闭宽限期和依赖超时。小范围滚动替换旧实例，确认同一 Pod 同一 topic/chain 的 active_tasks 不超过 1、最后退订后归零，随后观察 CPU、内存、GC 和 address/tokens 的 P95/P99、EOA 超时率，再逐步扩大。

The PR does not deploy production. Pin image digest/commit and verify gateway affinity or the actual backplane, probes, shutdown grace and downstream timeouts. Roll out to a small subset; confirm active_tasks is at most one per topic/chain per Pod and returns to zero after the last unsubscribe. Observe CPU, memory, GC, address/tokens P95/P99 and EOA timeouts before expanding.

只更新前端维护页不能清除旧 Pod 中已泄漏的循环，必须替换旧进程。失败时停止扩大发布并保留诊断；若退回旧镜像，需要同步限制 SignalR 入口并清理旧进程，不能将带原缺陷的镜像重新开放给全部订阅流量。API 和索引服务的路由应独立保留。

A frontend maintenance page cannot clear loops already leaked in old Pods; old processes must be replaced. Halt expansion and retain diagnostics on failure. Reverting to the old image requires restricting SignalR ingress and clearing old processes before reopening traffic, because that image retains the defect. Preserve API and indexing routes independently.
