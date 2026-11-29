# 网络恢复与运维可信度修复实施计划

> 执行说明：2026-11-29 两批修复已实施，正式发布 v1.3.2 和 v1.3.3。逐项核对源码、回归、构建、发布及更新客户端下载结果后更新状态；验证边界见末尾执行核验。未派生子代理。

**目标：** 修复五项已复现的问题，使恢复限制、导出脱敏、告警送达、回切状态和可用率与证据一致。

**架构：** 前四项在既有判定和状态机内最小修改；第五项在现有月日志内增加观测记录，通过独立增量读取器提供统计覆盖。保留Core、WPF界面、Guardian后台和更新格式。

**技术栈：** C#、.NET 8、WPF、xUnit、PowerShell 7、Inno Setup、GitHub Release。

**设计依据：** docs/superpowers/specs/2026-11-29-reliability-fixes-design.md。执行前同时阅读该文件和AGENTS.md。

## 全局约束

- 说明、注释、提交和发布文案使用中文；保留软件既有中英文界面支持。
- 不增加第三方依赖，不做无关重构；不操作正式软件、后台或真实网络。
- 每个验证通过的修复单元及时提交；每批代码完成后递增正式版本，构建、校验、推送代码和标签并发布正式Release。
- 计划制定阶段只提交设计和计划；用户授权开始修复后，两批正式版本已核实并分别发布为1.3.2和1.3.3。
- 同一问题连续失败3次后停止该问题尝试，保存完整错误与退出码，说明原因及下一步。

## 任务0：准备执行

- [x] 检查git status --short --branch、git diff和最近提交，核对基线及无关改动。
- [x] 按using-git-worktrees技能及应用附件规则判断是否隔离；需要时复用合适工作树或建立codex/reliability-fixes分支，不覆盖其他修改。
- [x] 使用scripts/resolve-dotnet.ps1核实SDK，DOTNET_CLI_HOME指向当前工作树.dotnet-home，日志放独立批次目录。
- [x] 重跑基线测试；本地HTTPS、Edge、任务计划程序用例遇到沙箱限制时按权限规则在沙箱外重试，不改期望值。

## 第一批：四项行为修复，暂定1.3.2

### 任务1：整机重启服从暂停和维护窗口

**文件：** 修改src/NetGuardian.Core/Recovery/RecoveryBudget.cs、src/NetGuardian.Guardian/Program.cs；测试tests/NetGuardian.Tests/RecoveryBudgetTests.cs、RecoveryEscalationSafetyTests.cs及tests/Test-GuardianScripts.ps1。

**接口：** 保留配置版ComputerRestartPlanner.ShouldRestart(AppSettings, NetworkState, DateTimeOffset?, DateTimeOffset, bool)，在既有条件前检查Policy.IsRecoverySuppressed；纯布尔重载不负责策略校验，Guardian只能调用配置版。

- [x] 新增暂停生效/过期、普通/跨夜窗口、起止边界、UTC转本地测试，先确认失败。

```csharp
[Fact]
public void 暂停恢复时即使完成设备恢复也不得重启()
{
    var now = DateTimeOffset.UtcNow;
    var settings = new AppSettings { EnableComputerRestart = true };
    settings.Policy.EnableHighRiskRecovery = true;
    settings.Policy.PauseRecoveryUntilUtc = now.AddMinutes(30);
    Assert.False(ComputerRestartPlanner.ShouldRestart(settings, NetworkState.AdapterFault,
        now.AddHours(-1), now, recoveryAttemptsCompleted: true));
}
```

- [x] 配置版判定用now.ToLocalTime()检查维护/暂停；保留原故障时长和授权条件。
- [x] Guardian在最新配置和设备复核后使用该判定，最终命令前再次检查时间和授权；读取失败不调用shutdown.exe。
- [x] 以替身覆盖复核期间新增暂停、跨入维护窗口；保留故障预算、授权撤销和两种动作证据测试。
- [x] 定向验证通过，检查Git差异，只暂存相关文件，提交“修复暂停与维护窗口未约束整机重启的问题”。

### 任务2：诊断包统一脱敏

**文件：** 新增src/NetGuardian.Core/Logging/DiagnosticTextRedactor.cs、tests/NetGuardian.Tests/DiagnosticRedactionTests.cs；修改DiagnosticBundleExporter.cs、tests/NetGuardian.Tests/NotificationAndBundleTests.cs。

**接口：** DiagnosticTextRedactor.Redact(string text, IReadOnlyCollection<string> knownSecrets)返回清洗副本，不修改输入文件。

- [x] 新增PAC token、userinfo、敏感查询参数、URL编码、大小写、JSON/日志字段测试；先确认红灯。

```csharp
var text = DiagnosticTextRedactor.Redact(
    "https://example.invalid/proxy.pac?token=FAKE_PAC_SECRET_456", Array.Empty<string>());
Assert.DoesNotContain("FAKE_PAC_SECRET_456", text);
Assert.Contains("example.invalid/proxy.pac", text);
```

- [x] 实现URL和结构化字段优先、已知秘密替换兜底的脱敏器，保留排障地址。
- [x] 代理快照、配置、运行文件、队列和日志统一接入；日志先限长、丢弃残缺首行再清洗。
- [x] 解压遍历全部文本条目，搜索模拟秘密；断言门户凭据未入包、原文件字节不变；覆盖中文UTF-8、大日志、缺失或锁定文件。
- [x] 定向验证通过并检查差异，提交“补全诊断包各类内容的导出脱敏”。

### 任务3：按业务响应确认告警

**文件：** 修改src/NetGuardian.Core/Notifications/AlertNotificationService.cs；新增NotificationResponseValidator.cs和tests/NetGuardian.Tests/NotificationResponseTests.cs；补充NotificationAndBundleTests.cs。

**接口：** NotificationResponseValidator.Validate(NotificationChannelType channel, string responseBody)返回(bool Ok, string? Error)；真实HTTP路径传入渠道，保留现有transport注入接口表示最终发送结果。

- [x] 核对三个渠道可访问的官方响应资料并保留文档差异，固定数字码及飞书历史字段的脱敏替身样例；通用Webhook保留2xx空正文成功。真实发送回包未采集，详见通知契约核验。
- [x] HttpMessageHandler替身覆盖HTTP200业务拒绝、成功、缺少字段、错误JSON、空正文、非2xx、超时、取消；先确认新增用例失败。

```csharp
var result = NotificationResponseValidator.Validate(
    NotificationChannelType.WeCom, "{\"errcode\":93000,\"errmsg\":\"模拟拒绝\"}");
Assert.False(result.Ok);
```

- [x] 实现64KiB正文上限和渠道判定，测试发送、实时通知、离线补发共用；不打印完整响应正文或Webhook。
- [x] 验证“失败入队→HTTP200业务拒绝仍保留→业务成功才删除”；取消不算送达，补发快照不覆盖并发新消息。
- [x] 定向验证通过并检查差异，提交“修复告警业务失败被误判成功并清理队列的问题”。

### 任务4：回滚必须验证备用网

**文件：** 修改src/NetGuardian.Core/Monitoring/MonitoringEngine.Failback.cs、EngineEvents.cs、Logging/EventJournal.Incidents.cs、Localization/Localizer.cs、src/NetGuardian.App/MainWindow.Operations.cs；核对Guardian/Program.cs最新报告。测试OpsControlAndFailbackTests.cs、IncidentTimelineTests.cs、tests/NetGuardian.App.Tests/OperationsAndObservabilityUiTests.cs。

**接口：** EngineEventKind末尾新增PrimaryFailbackRollbackFailed，参数顺序主网SSID、备用网SSID，不重排旧枚举。

- [x] 增加主网成功、主网失败但备用网成功、两者失败、停止/取消、验证期间网络变化测试；断言健康状态和事件，先确认红灯。

```csharp
Assert.DoesNotContain(events, e => e.Kind == EngineEventKind.PrimaryFailbackRolledBack);
Assert.Contains(events, e => e.Kind == EngineEventKind.PrimaryFailbackRollbackFailed);
```

- [x] 保存回滚校验返回值，仅true发已回滚；失败发新事件并清除旧健康状态，当前轮结束后按失败周期调度，不递归检查。
- [x] 前后台最近报告、日志和故障时间线一致；新事件补中英文呈现，取消不伪造成功。
- [x] 定向及界面测试通过并检查差异，提交“修复主网回切失败后错误报告已回滚的问题”。
- [x] 完成下文整批验证和正式发布，再进入第二批，避免统计工作延误前四项交付。

## 第二批：观测覆盖与SLA，暂定1.3.3

### 任务5A：增加观测记录及增量读取

**文件：** 新增src/NetGuardian.Core/Models/NetworkObservation.cs、Logging/ObservationHistoryReader.cs及tests/NetGuardian.Tests/ObservationHistoryReaderTests.cs；修改EventJournal.cs、EventJournal.Incidents.cs、Monitoring/MonitoringEngine.Incidents.cs；补IncidentTimelineTests.cs。

**接口：** NetworkObservation包含Id、Session、At、State和MaxSilenceSeconds；ObservationHistoryReader(IEnumerable<string> directories).Read()返回IReadOnlyList<NetworkObservation>，Errors保留读取错误。

- [x] 先补失败测试：真实健康/故障/未知结果、恢复复测、开始停止、重启会话、完整行、截断/替换/删除、多目录重复。
- [x] JournalRecord增加可选Observation字段，通过现有锁和Append写type=observation；旧日志保持只读，保留90天策略。
- [x] 在IncidentObserved路径、PublicVerified去重之前记观测；只接受实际证据。开始/停止记Boundary，每次启动新会话，后台心跳导入不重复写入。
- [x] 健康预算使用配置周期，失败预算使用快检周期；测试90秒、5分钟、1小时配置，避免复用失败专用预算。
- [x] 独立读取器按文件游标增量消费；验证二次Read只处理新增字节，保留窗口之前的相邻点。
- [x] 测试通过并检查差异，提交“增加网络观测覆盖记录与增量读取”。

### 任务5B：修正统计与展示

**文件：** 新增tests/NetGuardian.Tests/ObservationCoverageTests.cs；修改src/NetGuardian.Core/Logging/NetworkObservabilityAnalyzer.cs、src/NetGuardian.App/MainWindow.Operations.cs、Views/IncidentTimelineView.xaml及代码；补必要本地化、ObservabilityAndBaselineTests.cs和OperationsAndObservabilityUiTests.cs。

**接口：** ComputeSla保留前三个参数，末尾增加可选IReadOnlyList<NetworkObservation>? observations=null；NetworkSlaSummary.AvailabilityPercent改为double?，增加ObservedSeconds、UnknownSeconds、CoveragePercent。

- [x] 先补无观测、仅旧历史、单点、全健康/断网、状态切换、跨会话、长缺口、乱序/重复/冲突、窗口裁剪测试。

```csharp
var summary = NetworkObservabilityAnalyzer.ComputeSla([], 7);
Assert.Null(summary.AvailabilityPercent);
Assert.Equal(0, summary.CoveragePercent);
```

- [x] 实现设计规定的相邻点有效区间、合并和冲突裁剪，再计算已观测可用率和覆盖率；无分母返回null。
- [x] 接入真实观测读取，界面显示“已观测时段可用率”、覆盖率或“暂无足够数据”；保留旧故障列表和质量趋势。
- [x] MTTR排除观测缺口，最长中断来自已知连续断网段，结果未知单独显示。
- [x] 原统计算术测试改为提供明确覆盖输入继续验证，不删除；新增历史降级和中英文呈现测试。
- [x] 测试与读取性能检查通过并检查差异，提交“按有效观测修正网络可用率与恢复指标”，随后执行第二批发布。

## 每批统一验证、版本与发布

**文件：** Directory.Build.props、README.md、对应日期及版本的发布验证记录。

- [x] 源码完成先跑定向/全量测试、构建、四组脚本、git diff --check，保留完整输出和退出码。
- [x] 核对远端版本和标签后选择下一正式版，递增版本，写中文说明并重新验证程序集版本一致。
- [x] 检查git status和git diff，仅提交已验证文件；有其他修改时隔离目标提交构建，禁止混包。
- [x] 通过现有build-installer.ps1生成自包含Setup和.sha256；沿用受信任ECDSA P-256密钥生成stable.json，发行序号高于现网，不擅自换密钥。
- [x] 核对文件名、内嵌版本、包长、哈希、签名和有效期；排除配置、日志、凭据、测试产物。
- [x] 推送验证提交和标签，发布正式GitHub Release，上传Setup、.sha256、stable.json和中文说明；核实非草稿、非预发布。
- [x] 用生产UpdateClient.CreateOfficial从上一版本发现更新，下载并验签/比对SHA-256，不启动安装器；记录各源可用性和同版本一致性。
- [x] 提交发布核验记录，报告提交、Release、附件哈希、客户端发现结果和剩余工作区状态；用户自行安装。

## 验证命令

以下在执行工作树根目录运行；每条单独检查退出码，失败即停止依赖该结果的下一步。SDK路径以Resolve-DotNetSdk实际验证为准。

```powershell
$env:DOTNET_CLI_HOME = Join-Path (Get-Location) '.dotnet-home'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:NETGUARDIAN_DOTNET = 'E:/Environment/dotnet-sdk-8.0/dotnet.exe'
. ./scripts/resolve-dotnet.ps1
$dotnet = Resolve-DotNetSdk
& $dotnet restore NetGuardian.sln --configfile NuGet.Config
& $dotnet test tests/NetGuardian.Tests/NetGuardian.Tests.csproj -c Release --no-restore --filter 'FullyQualifiedName~RecoveryBudgetTests|FullyQualifiedName~RecoveryEscalationSafetyTests|FullyQualifiedName~DiagnosticRedactionTests|FullyQualifiedName~NotificationResponseTests|FullyQualifiedName~NotificationAndBundleTests|FullyQualifiedName~OpsControlAndFailbackTests|FullyQualifiedName~ObservationCoverageTests|FullyQualifiedName~ObservationHistoryReaderTests|FullyQualifiedName~ObservabilityAndBaselineTests|FullyQualifiedName~IncidentTimelineTests'
& $dotnet test NetGuardian.sln -c Release --no-restore --blame-hang-timeout 120s
& $dotnet build NetGuardian.sln -c Release --no-restore
pwsh -NoProfile -File tests/Test-GuardianScripts.ps1
pwsh -NoProfile -File tests/Test-InstallerScripts.ps1
pwsh -NoProfile -File tests/Test-SignedUpdateManifest.ps1
pwsh -NoProfile -File tests/Test-UpdateScripts.ps1
git diff --check
```

打包调用scripts/build-installer.ps1 -Version，版本使用核实后的正式号码；Inno Setup通过NETGUARDIAN_ISCC指定并先验证实际路径。记录首次失败及重试结果，不能只报最后成功。

## 自查

- [x] 五项问题均对应任务、失败场景和验收；SLA包含新增依据与历史兼容。
- [x] 前后台、日志、队列、界面、安装和更新均有集成检查。
- [x] 未把审查时998项通过当成本次修复证明，实施必须重跑。
- [x] 未授权不派生子代理，不执行真实切网、重启或本机安装。
- [x] 两批均包含正式发布，发布核验另行文档提交；安装由用户在软件内自行决定。

## 执行核验（2026-11-29）

- 第一批：`bc2b492` 重启限制、`f2eb358` 导出脱敏、`6f2ac4e` 业务送达确认、`f02fc58` 备用网验证。`645485d` 发布 v1.3.2，完整测试核心 499 项、界面 528 项通过；正式客户端从 1.3.1 发现并下载验证。
- 第二批：`2a075aa` 观测及增量读取、`0c984a2` 统计与展示、`861a66a` 并发取消/出口变化/多周期边界。`0876bde` 发布 v1.3.3，完整测试核心 521 项、界面 530 项通过；正式客户端从 1.3.2 发现、下载、验签并匹配长度与哈希，同版本返回无更新。
- 任务1的设备复核和预算期间变更使用发布源码真实重启命令块、可控时钟及生产判定器验证：10 项全部通过。对照旧命令块出现 5 项错误执行，退出码 1，证明该验证能识别命令前缺少复核的问题；此项不是完整 Guardian 进程的端到端测试。
- 任务3按数字业务码与飞书历史字段验证。钉钉网页示例与字段类型不一致、企业微信页面中的零码例子属于上传接口，均已在 `docs/2026-11-29-notification-contract-verification.md` 记录；未假称真实机器人已送达。
- 所有系统命令、网络切换和任务计划程序修改均使用替身；生产更新验证只下载，不安装。不重启用户软件和后台。
- 先前失败的完整输出、退出码、纠正结果、最终哈希及验证边界见 `docs/2026-11-29-release-1.3.2.md` 和 `docs/2026-11-29-release-1.3.3.md`；没有删除、跳过或降低测试期望来获得通过。
- 剩余可选验证为真实通知渠道端到端送达、真实环境长期观测及完整 Guardian 进程的故障注入。当前未授权执行真实切网、重启或本机安装。
