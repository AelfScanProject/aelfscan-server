# Elasticsearch 8 安全连接 / Secure Elasticsearch 8 connectivity

## 范围与设计 / Scope and design

升级 `AElf.EntityMapping`、`AElf.EntityMapping.Elasticsearch` 至 1.4.1，统一 NEST / Elasticsearch.Net / NEST.JsonNetSerializer 至 7.17.5。保留旧 Indexing 0.0.16、默认 NEST serializer、现有 repository、实体映射及索引命名。验证目标为 ES 8.17.10；NEST 7 使用 `compatible-with=7` 请求头。没有升级 Kafka，也不修改 AeFinder 托管索引应用或生产集群。

Upgrade EntityMapping and its Elasticsearch provider to 1.4.1, with NEST / Elasticsearch.Net / NEST.JsonNetSerializer 7.17.5. Keep legacy Indexing 0.0.16, default NEST serialization, repositories, entity mappings and index names. The acceptance target is ES 8.17.10, using NEST 7 compatibility headers. Kafka, AeFinder-hosted indexer apps and production infrastructure are outside this change.

`ScanElasticsearchModule` 在原 HttpApi ES 模块位置加载，不对仅依赖 Common 的 Silo 新增 ES 启动要求。`SecureElasticsearchClient` 适配两个 provider 接口，业务服务和 NFT 插件通过 DI 共享同一个客户端。连接资源由单例 owner 统一释放。Worker 在 ConfigureServices 中创建索引的顺序不变，使用同一连接实现的短生命周期实例，避免改变 `max_result_window`。配置错误包含 TraceId（无 Activity 时生成独立关联 ID），不回显密码或地址。

The secure module replaces the existing HttpApi ES dependency without introducing ES initialization into Silo. A single owner adapts both provider interfaces; business services and the NFT plugin receive the shared client through DI. The owner disposes transport resources. Worker index creation remains in ConfigureServices using short-lived instances of the same implementation, preserving initialization order and `max_result_window`. Configuration failures include a trace/correlation ID without echoing secrets or endpoint values.

## 部署配置 / Deployment configuration

规范配置如下；示例地址与账号为占位值。密码必须从部署 secret 注入，不写入仓库。所有节点必须使用 HTTPS。URI 内嵌凭据、query、fragment、空地址、缺少账号密码均拒绝。没有跳过 TLS 的开关。

Use the following canonical configuration with deployment-specific values. Inject the password through deployment secrets; never commit it. Every node must use HTTPS. Embedded credentials, query strings, fragments, empty endpoints and missing credentials are rejected. There is no TLS bypass option.

```json
{
  "Elasticsearch": {
    "Uris": ["https://es.internal.example:9200"],
    "Username": "aelfscan-app",
    "RequestTimeoutSeconds": 30,
    "MaxRetryTimeoutSeconds": 60
  }
}
```

环境变量使用 `Elasticsearch__Uris__0`、`Elasticsearch__Username`、`Elasticsearch__Password`。密码按原值使用，不 trim。单次请求和总重试超时必须为正数、最多 300 秒，总重试超时不得小于单次请求。连接配置在首次解析时固定；地址、密码及 CA 轮换后应滚动重启 API/Worker。

Environment variable names are `Elasticsearch__Uris__0`, `Elasticsearch__Username` and `Elasticsearch__Password`. Passwords are not trimmed. Request and retry timeouts must be positive and at most 300 seconds; the retry budget must cover the request timeout. Connection configuration is fixed when first resolved. Roll API/Worker instances after endpoint, password or CA rotation.

端点优先级为 `Elasticsearch:Uris` > `Elasticsearch:Url` > `ElasticUris:Uris`。显式空的规范端点配置会失败，不会退回旧地址。系统读取新 options 对象，覆盖依赖库默认 localhost。该规则只处理不同配置键之间的优先级：多个 Configuration provider 对同一个数组仍按下标合并；缩短数组时必须从低优先级源删除多余下标。清理旧 HTTP 默认值，并确认 Apollo/secrets/env 最终合并结果；不要在日志中输出完整配置。

Endpoint precedence is `Elasticsearch:Uris` > `Elasticsearch:Url` > `ElasticUris:Uris`. An explicitly empty canonical value fails rather than falling back. Fresh options replace dependency defaults such as localhost. This precedence applies across different keys: .NET configuration providers still merge the same array by index. Remove surplus entries from lower-priority sources when shortening an array. Remove legacy HTTP defaults and verify the effective Apollo/secrets/environment configuration without logging credentials.

客户端使用操作系统 CA 信任库和标准域名校验。将集群 CA 加入容器/宿主的系统信任库（Debian 镜像可放入 `/usr/local/share/ca-certificates/*.crt` 后运行 `update-ca-certificates`）。证书 SAN 必须匹配配置中的 DNS 名称；应用不需要服务器私钥。生产镜像应在启动应用前完成信任库安装。

The client uses the operating-system CA store and normal hostname validation. Install the cluster CA into the container/host trust store; Debian images can use `/usr/local/share/ca-certificates/*.crt` followed by `update-ca-certificates`. The certificate SAN must match the configured DNS name. Applications do not need the server private key. Install trust before starting the application.

API Host 的 Build/Publish 会重建并复制 NFT 插件，从 `AppContext.BaseDirectory/Plugins` 加载。部署完整 publish 目录，不要将源码中旧 NFT DLL 覆盖到发布目录。Portkey 插件保持原有二进制。#254 的 SignalR 生命周期变更是独立 PR；合并顺序变化时需核对 Hub 构造函数仍注入 `IElasticClient`。

API Host Build/Publish rebuilds and copies the NFT plugin and loads plugins from `AppContext.BaseDirectory/Plugins`. Deploy the complete publish directory; do not overwrite it with the old source-tree NFT DLL. The Portkey binary is unchanged. SignalR lifecycle PR #254 is independent; preserve `IElasticClient` injection when resolving any Hub constructor conflict.

## 索引与权限 / Indices and privileges

Worker 显式初始化 `transactionindex`（窗口 200000），以及每条配置链的小写 `<chain>_address`、`<chain>_transaction`、`<chain>_logevent`；链交易窗口继续来自 `BlockChain:TransactionListMaxCount`。业务还使用 `<chain>_token`、`<chain>_block_extra` 等命名。EntityMapping 从 Common 模块的 `IEntityMappingEntity` 类型创建索引；默认名称为类型小写，已有 `AElfEntityMapping:CollectionPrefix` 或分片配置继续生效。旧库的 `IndexSetting:IndexPrefix` 也保持不变。上线前以实际集群索引/alias 清单和部署配置确定授权范围，不能只给测试索引授权，也不能更改 prefix 来绕过已有数据。

Worker explicitly initializes `transactionindex` (window 200000) and lowercase `<chain>_address`, `<chain>_transaction`, `<chain>_logevent`. Chain transaction windows retain `BlockChain:TransactionListMaxCount`. Business code also uses names such as `<chain>_token` and `<chain>_block_extra`. EntityMapping creates indices for Common module `IEntityMappingEntity` types using lowercase type names and existing prefix/sharding configuration. Legacy `IndexSetting:IndexPrefix` is unchanged. Build the production role from actual cluster indices/aliases and deployment configuration; do not substitute test names or change prefixes to bypass existing data.

测试角色使用集群 `monitor`，对指定业务索引授予 `read`、`write`、`create_index`、`view_index_metadata`，不授予 `all`、`manage`、`delete_index`。生产若启用了分片模板，模板安装应由受控迁移账号完成；如应用启动仍需创建模板，应单独评估模板权限。删除索引、snapshot/restore、迁移和账户管理使用独立运维身份。不要向应用下发 `elastic` 管理员账号。

The tested role grants cluster `monitor` and index `read`, `write`, `create_index`, `view_index_metadata` for explicit names, without `all`, `manage` or `delete_index`. If production uses sharding templates, install them through a controlled migration identity or separately assess template privileges needed at startup. Index deletion, snapshots/restores, migration and user management belong to a separate operator identity. Do not give the application the `elastic` superuser.

## 验证 / Verification

```bash
dotnet restore AElfScanServer.sln
dotnet build AElfScanServer.sln --no-restore -c Release -p:GeneratePackageOnBuild=false
dotnet test AElfScanServer.sln --no-restore --no-build -c Release
dotnet publish test/AElfScanServer.Elasticsearch.Smoke/AElfScanServer.Elasticsearch.Smoke.csproj --no-restore --no-build -c Release -o artifacts/smoke
dotnet publish src/AElfScanServer.HttpApi.Host/AElfScanServer.HttpApi.Host.csproj --no-restore --no-build -c Release -o artifacts/host
cmp plugins/AElfScan.Plugin.NFT/bin/Release/net8.0/AElfScan.Plugin.NFT.dll artifacts/host/Plugins/AElfScan.Plugin.NFT.dll
docker pull docker.elastic.co/elasticsearch/elasticsearch:8.17.10
docker pull mcr.microsoft.com/dotnet/aspnet:8.0
docker pull python:3.11-slim
python3 scripts/es8/run.py --publish artifacts/smoke --output artifacts/es-evidence
```

输出目录必须尚不存在。runner 使用随机名称、随机凭据、internal Docker network，无宿主端口和生产配置；保留源码/产物 hash、镜像 digest 和脱敏结果，最终仅清理自身容器、网络和临时凭据并核验删除。需要 Docker、Python 3、OpenSSL 和 .NET 8；ES 内存上限 2 GB。测试包含正式 ABP/Autofac DI、两套 repository/直接客户端互通、CRUD/bulk/LINQ/分页排序/聚合、字段语义、Worker 初始化/名称更新、401/403、坏节点切换、未知 CA 和域名不匹配。负例的域名测试先验证相同进程信任正确地址。

The evidence directory must not exist. The runner uses random resource names and credentials on an internal Docker network, with no published ports or production configuration. It records source/artifact hashes, image digests and redacted results, then removes and verifies absence of only its own containers, network and temporary secrets. Requirements: Docker, Python 3, OpenSSL and .NET 8; the ES memory limit is 2 GB. Checks cover formal ABP/Autofac DI, both repositories and direct-client interoperability, CRUD/bulk/LINQ/pagination/sorting/aggregation, field semantics, Worker initialization/name updates, 401/403, node failover, unknown CA and hostname mismatch. The hostname negative first proves that the same process trusts the valid hostname.

这不是完整生产 Host 启动或生产数据迁移验收。MongoDB、Redis、Orleans、Apollo、链节点与 AeFinder 未在该 smoke 中启动；分片模板、生产数据兼容性、容量和延迟需 staging 验收。EntityMapping 1.4.1 的 `DeleteAsync(id, collectionName)` 上游实现忽略 collectionName；本次保留现有 repository，smoke 使用默认索引按 id 删除。需要显式索引删除时使用实体重载并单独验证。

This does not certify full production Host startup or production-data migration. MongoDB, Redis, Orleans, Apollo, chain nodes and AeFinder are not started by this smoke. Sharding templates, production data compatibility, capacity and latency require staging validation. Upstream EntityMapping 1.4.1 ignores collectionName in `DeleteAsync(id, collectionName)`; the existing repository is retained and the smoke exercises default-index ID deletion. Use and validate the entity overload when an explicit index is required.

## 上线与回滚 / Rollout and rollback

1. 记录当前 ES 版本、索引/alias、prefix、mapping、文档数和同步高度，创建并实际验证可恢复的 snapshot。ES 7 升 ES 8 必须遵循集群支持的升级路径，处理旧索引兼容问题；本 PR 不执行集群升级。
2. 在 staging 恢复代表性数据，部署受限账号、CA 和完整新产物；核对 API 查询、写入、后台同步续跑、401/403、错误率及延迟，确认无意外新索引或数据缺失。
3. 先小流量验证 API，再按同步去重/锁规则切换 Worker。保留原产物、配置和恢复点；认证失败或索引/数据差异时停止推进。
4. 应用回滚必须使用已验证可连接目标安全集群的旧产物；原无认证版本不能直接回滚到要求 HTTPS/认证的集群。ES 大版本不能原地降级，应恢复到独立兼容集群并切换已验证配置，同时核对切换期间写入和同步高度。不要通过关闭安全机制回滚。

1. Inventory ES version, indices/aliases, prefixes, mappings, document counts and sync heights; take and restore-test a snapshot. Follow the supported cluster upgrade path from ES 7 to ES 8 and address old-index compatibility. This PR does not upgrade the cluster.
2. Restore representative data in staging, configure the restricted account and CA, and deploy complete new artifacts. Verify API reads/writes, worker resumption, authentication/authorization, error rate and latency; check for unexpected indices or missing data.
3. Canary API traffic, then switch workers under their existing deduplication/locking rules. Retain prior artifacts, configuration and recovery points; halt on authentication failures or data/index differences.
4. Application rollback needs an artifact already verified against the secured target cluster. The original unauthenticated build cannot simply reconnect to a cluster requiring HTTPS/authentication. ES major versions cannot be downgraded in place: restore into a separate compatible cluster, switch validated configuration, and reconcile writes/sync heights across the cutover. Do not disable security as a rollback mechanism.
