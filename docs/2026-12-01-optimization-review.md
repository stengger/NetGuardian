# NetGuardian 优化评审（2026-12-01）

基线：`master` 5e5e6ee，v1.3.4。评审本身是只读的；之后的修复进度见下一节。

## 修复进度（2026-12-01 更新）

批次 A 已全部提交到本地分支 `fix/batch-a`，尚未合并 `master`、未推送、未递增版本号，也没有发布。

| 编号 | 提交 | 状态 |
|---|---|---|
| A1 | 33a0c07 | 已修复，新增 3 项测试 |
| A2 | 6f8b557 | 已修复，新增 3 项测试；原建议中的读取端改法无效，已更正（见 A2 节末尾） |
| A4 | 3bd459c | 已修复，新增 4 项测试，改写 1 项 |
| A3 | 60b434d | 已修复，新增 5 项界面测试，需在 Windows 上运行 |

验证环境是 Linux 沙箱（.NET SDK 8.0.428）。全解决方案构建 0 错误，只有既有的 WFAC010 警告。Core 测试共 531 项，512 项通过；失败的 19 项与修复前基线（524 项中 19 项失败）的名单完全一致，都依赖 Windows 代码页、DPAPI 或 cmd/powershell。`UnattendedEngineTests.切换预算覆盖原生连接等待且不会下发下一条请求` 是偶发失败：在未修改的基线上同样出现（3 次中 1 次），它是 50 毫秒级的真实时间测试，与本批改动无关，留给 C3 的时间源统一处理。界面测试（含新增的 `StartupWindowPresenterTests`）在 Linux 上缺少 WindowsDesktop 运行时，只编译、未运行。

还需在 Windows 上完成：运行界面测试和四组 PowerShell 脚本测试，真机勾选“启动后最小化到托盘”后重启，确认托盘菜单可用、首次打开窗口时主题正确，然后按 AGENTS.md 递增版本到 1.3.5，构建、签名并发布 GitHub Release。

## 范围与覆盖程度

- **Core 监控与恢复引擎**（Monitoring、Recovery、Connectivity、Network、Wifi、Runtime、Settings、Guardian）：由子代理完整评审，主要条目我已逐条打开源码核对。
- **界面层**（NetGuardian.App）：子代理运行约 2.3 小时后因上游 502 中断，没有产出报告。我补做了针对性检查，深度不如 Core。
- **安全与隐私**（Portal/Edge CDP、本地转发、凭据存储、更新与签名链路、安装与计划任务脚本）：评审被安全策略拦截，没有完成。**这部分不代表没有问题**，建议另开会话单独评审。
- 2026-11-29 已修复的五项（重启服从暂停与维护窗口、诊断包脱敏、告警业务送达、回切验证备用网、按观测计算可用率）不重复列出。
- 已检查、未发现明显问题的部分：`async void` 共 27 处，绝大多数经由 `RunUiActionAsync` 处理异常，App 也注册了 `DispatcherUnhandledException`；列表虚拟化已在 `Themes/Common.xaml:173-177` 统一开启；Linux 侧 `git status` 显示 372 个文件被修改，但 `--ignore-cr-at-eol` 下差异为空，只是换行符差异，工作区实际是干净的。

## 优先级总览

| 编号 | 问题 | 级别 | 主要位置 | 把握度 |
|---|---|---|---|---|
| A1 | 恢复扫描遇到零 BSSID 条目后丢掉后续全部网络 | 高 | `NativeWifiScanner.cs:159-172` | 已确认 |
| A2 | Guardian 写状态文件失败会直接退出 | 高 | `Program.cs:267`、`GuardianRuntime.cs:44-50` | 路径已确认，频率需看日志 |
| A3 | “启动后最小化到托盘”不生效 | 中 | `MainWindow.xaml.cs:227-230`、`App.xaml.cs:59` | 已确认，建议真机复核 |
| A4 | 持久化预算拒绝时仍按“已执行高风险动作”上报和告警 | 中 | `RecoveryBudget.cs:46-47`、`MonitoringEngine.cs:598-631`、`Program.cs:206-225` | 已确认 |
| B1 | 原生连接收尾循环没有上限，检测可能长时间挂起 | 中 | `NativeWifiScanner.Connection.cs:45-59、73` | 循环已确认，触发需真机 |
| B2 | 主网回切在网络稳定时基本不会触发 | 中 | `MonitoringEngine.cs:208、304`、`ConnectivityTester.cs:30-51`、`MonitoringEngine.Failback.cs:97` | 已确认 |
| B3 | 有线探测超时被当成取消，高风险恢复静默跳过 | 中 | `MonitoringEngine.Failback.cs:70-89`、`MonitoringEngine.cs:307-321、548` | 已确认 |
| B4 | Wi-Fi 只是“未连接”时，每轮启动 PowerShell 并尝试启用网卡 | 中 | `WifiClient.cs:51-55`、`NetshWifiClient.cs:136-138`、`RecoveryPlanner.cs:137` | 路径已确认，建议真机核对 |
| C1 | 原生扫描与 netsh 的 SSID 解码不一致 | 中 | `NativeWifiScanner.cs:281-285`、`NetshOutputDecoder.cs:58-59` | 不一致已确认，GBK 场景待确认 |
| C2 | 调度和冷却用墙钟比较，时钟回拨会推迟检测与恢复 | 中 | `MonitoringEngine.cs:200-207`、`RecoveryPlanner.cs:70-74` | 已确认 |
| C3 | 若干低优先级一致性问题 | 低 | 见下文 | 已确认 |
| D | 界面层可维护性 | 低 | `MainWindow*.cs` | 已确认 |
| E | 工程化与仓库卫生 | 低 | 见下文 | 已确认 |
| S | 安全与隐私评审未完成 | 待办 | — | — |

## 建议推进顺序

1. **批次 A（一个补丁版本）**：A1–A4。每项改动都小，影响范围明确，A1 只需改一行。
2. **批次 B（引擎行为）**：B1–B4。这几项会改变恢复时机和外部进程调用，需要补引擎层替身测试。
3. **批次 C**：C1、C2、C3，涉及时间源与事件发布的统一。
4. **D、E** 不影响功能，可以穿插进行。
5. **S** 建议另开会话，单独做安全评审。

---

## A1 恢复扫描遇到零 BSSID 条目后丢掉后续全部网络

**位置**：`src/NetGuardian.Core/Wifi/NativeWifiScanner.cs:159-172`

```csharp
for (var index = 0; index < numberOfItems; index++)
{
    var item = Marshal.PtrToStructure<WlanAvailableNetwork>(current);
    if (requireFresh && item.NumberOfBssids == 0) continue;   // 跳过了下面的指针前移
    ...
    current = IntPtr.Add(current, itemSize);
}
```

**后果**：`continue` 跳过了第 171 行的指针前移，之后每轮循环都在重读同一个零 BSSID 条目，排在它后面的网络全部丢失。只有 `ScanForRecoveryAsync`（`requireFresh: true`）会走这段代码，而备用网切换（`MonitoringEngine.WifiRecovery.cs:59-61`）和回切可见性判断（`MonitoringEngine.Failback.cs:118-119`）都只依据它的结果。扫描状态仍为 Completed，候选被判定为“无合格候选”，切换就不会发生，也没有任何报错。

**建议**：按索引计算地址 `IntPtr.Add(listPointer, 8 + index * itemSize)`，或在循环开头先前移指针。顺手把列表解析提取成 `internal static` 纯函数，方便测试。

**验证**：用 `Marshal.AllocHGlobal` 构造“可见、零 BSSID、可见”三项缓冲区，断言 `requireFresh=true` 时返回第 1 和第 3 项。

## A2 Guardian 写状态文件失败会直接退出

**位置**：`src/NetGuardian.Guardian/Program.cs:267-269、298-303`；`src/NetGuardian.Core/Runtime/GuardianRuntime.cs:44-50`；`src/NetGuardian.App/MainWindow.xaml.cs:192-193、2328`

**机制**：
- App 的 `_countdownTimer` 每秒在 UI 线程调用 `UpdateMonitorStatus`，后者用 `File.ReadAllText` 读取 `guardian-status.json`。`File.ReadAllText` 以 `FileShare.Read` 打开文件，不允许删除或替换。窗口隐藏到托盘时，这个计时器也照样运行。
- Guardian 平时每 5 秒、手动控制时每 250 毫秒执行一次 `File.Move(temp, path, overwrite: true)`。如果正好碰上 App 打开着文件，替换会抛出 `IOException` 或 `UnauthorizedAccessException`。
- 主循环第 267 行的这次写入外面没有 catch，异常落到第 298 行的 `catch (Exception)`，随后 `return 1` 退出。`finally` 里同一个调用反而有 catch。

**后果**：watchdog 会把进程重新拉起，但内存里的恢复冷却、SSID 冷却、失败轮数和设备故障起点全部清零，可能很快再次进入恢复。

**建议**：主循环里每轮的状态写入和控制文件读写，都捕获 `IOException` 和 `UnauthorizedAccessException`，记一条日志，下一轮重试。读取端改用 `FileShare.ReadWrite | FileShare.Delete` 打开。写入端的 `File.Move` 可以加 2-3 次短间隔重试。

**验证**：在 Windows 测试中先以 `FileShare.Read` 打开状态文件，再执行一轮主循环写入，断言进程不会退出。现场可以在 Guardian 日志中搜索“后台异常退出”且提到 guardian-status.json 的记录，确认实际发生频率。

**更正（修复时核实）**：上面“读取端改用 `FileShare.ReadWrite | FileShare.Delete`”的建议无效。`File.Move(overwrite: true)` 在 Windows 上调用 MoveFileEx，只要目标文件被其他进程打开，替换就会被拒绝，与读取端的共享模式无关。只有改用带 `FILE_RENAME_FLAG_POSIX_SEMANTICS` 的 `SetFileInformationByHandle` 才能替换（参见 rust-lang/rust#123985、curl PR #4926）。所以实际修复只改写入端：短暂重试 2 次，仍失败就记一条日志，下一轮再写，进程不再退出。读取端保持 `File.ReadAllText` 不变。

## A3 “启动后最小化到托盘”不生效

**位置**：`src/NetGuardian.App/MainWindow.xaml.cs:227-230`；`src/NetGuardian.App/App.xaml.cs:57-59`

```csharp
// MainWindow 构造函数末尾
if (_settings.StartMinimizedToTray) { HideToTray(); }
// App.OnStartup，构造完成之后
var mainWindow = _services.GetRequiredService<MainWindow>();
MainWindow = mainWindow;
mainWindow.Show();
```

**后果**：构造函数里的 `Hide()` 发生在窗口首次显示之前，随后 `App.OnStartup` 无条件调用 `Show()`，窗口照样弹出。勾选该选项后，登录自启仍会弹出主窗口，和设置说明“启动后直接隐藏到系统托盘”（`Localizer.cs:638`）不符。从 git 历史看，这个问题从 b7c06e5（2026-10-18，App 改由 DI 创建窗口、去掉 `StartupUri`）开始就存在。现有测试只检查复选框的文案，没有覆盖实际行为。

**建议**：由 `App.OnStartup` 读取设置后决定是否显示窗口。修改时要注意两处依赖：
- 第 60 行的注释说明，自动主题需要窗口先有 HWND。不显示窗口时，应先调用 `new WindowInteropHelper(mainWindow).EnsureHandle()` 再启用主题监听。
- `--update-ready` 分支（第 62-71 行）要求 `mainWindow.IsLoaded`。窗口不显示时，这个条件不会成立，更新就绪的握手会失效。需要改为不依赖 `IsLoaded`，或改为在托盘状态下单独处理。

**验证**：补一个界面测试：`StartMinimizedToTray=true` 启动后，断言窗口不可见、托盘图标可见；同时覆盖 `--update-ready` 路径，断言握手信号能被置位。改完后建议在真机上勾选该选项并重启电脑，确认一次。

## A4 持久化预算拒绝时仍按“已执行高风险动作”上报

**位置**：`src/NetGuardian.Core/Recovery/RecoveryBudget.cs:19-29、46-47`；`src/NetGuardian.Core/Monitoring/MonitoringEngine.cs:598-631`；`src/NetGuardian.Guardian/Program.cs:206-225`

**机制**：引擎的高风险冷却 `_lastHighRiskAt`（`MonitoringEngine.cs:43、573`）只保存在内存里。进程重启后（包括 A2 导致的退出），引擎会认为可以执行；持久化预算拒绝执行，返回码 75，但这个返回码被当成一次普通的命令失败。引擎照常等待 8 秒、重新探测，然后发出 `HighRiskActionCompleted`。Guardian 收到后会写入 last-high-risk.json、记入 journal，并发送标题为“NetGuardian 已执行高风险设备恢复”的告警，而这次动作实际没有执行。

另外，`recovery-budget.json` 一旦损坏，每次读取都会抛出 `JsonException`，`TryReserve` 一直返回 false，高风险恢复和整机重启会被永久停用。对外只有“动作仍在持久化冷却期，或无法安全保存恢复记录”这一句提示，无法区分是哪种原因。

**建议**：
- 预算拒绝时返回一个能区分的结果（例如单独的结果类型，或约定的返回码常量）。引擎识别后走 `HighRiskCooldownActive` 分支：不等待，不复测，不发“已执行”告警。
- 预算文件损坏时，把它改名为 `.corrupt` 并记录明确的诊断信息，然后从空记录重新开始。

**验证**：给 `BudgetedRecoveryService` 配一个总是拒绝的预算，断言不会出现 `HighRiskActionCompleted`，也不会发生 `HighRiskSettleDelay` 等待。再用一个损坏的预算文件，断言产生可区分的诊断记录。

---

## B1 原生连接收尾循环没有上限

**位置**：`src/NetGuardian.Core/Wifi/NativeWifiScanner.Connection.cs:45-59、73、106-112`

```csharp
var disconnectResult = WlanDisconnect(handle, ref disconnectGuid, IntPtr.Zero);
while (true)
{
    var state = QueryInterfaceState(handle, interfaceGuid);
    if (state is 0 or 4
        || (disconnectResult != ErrorSuccess && attempt.Completion.IsCompleted && state is 1 or 2)) return;
    await Task.Delay(250).ConfigureAwait(false);
}
```

**机制**：这个循环不检查取消令牌，也没有截止时间。有两种情况会让它一直转下去：
- `QueryInterfaceState` 遇到 1168 以外的错误时返回 null（第 112 行）。WLAN 服务重启后旧句柄失效就会出现这种情况，而这正是本工具要处理的故障场景之一。
- 断开成功后，系统立刻自动连上了别的网络，状态一直停在 1。

外层第 73 行用 `.GetAwaiter().GetResult()` 同步等待它，并且引擎侧对这次连接调用按设计没有包 `WaitAsync`（`MonitoringEngine.cs:653` 附近的注释），所以检测总时限也拦不住。

**后果**：App 中检测会一直停在“检测中”。Guardian 中要等 10 分钟进展检测抛出异常，退出前 `finally` 里的 `while (engine.IsChecking)`（`Program.cs:306-308`）又没有上限，最后只能靠 watchdog 的心跳超时强行结束进程。

**建议**：
- 收尾循环加独立截止时间（例如 15 秒），并限制 null 状态连续出现的次数；超时后返回“结果未知”并记录原因。保留注释里“先确认请求已结束再释放锁”的意图，只是不能无限等待。
- Guardian 的 `finally` 等待加上限（例如 60 秒）。
- 长期来看，把 `TryConnectProfile` 改成真正的异步实现，去掉同步等待。

**验证**：把收尾循环提取成接受 `Func<uint?>` 状态查询和时间源的函数，分别喂入一直返回 null 和一直返回 1 的状态，断言在截止时间内返回。在引擎层用永远不完成的 `ConnectProfileAsync` 替身，断言 `CheckNowAsync` 会在“总时限 + 宽限”内结束。

## B2 主网回切在网络稳定时基本不会触发

**位置**：`MonitoringEngine.cs:208、302-305`；`ConnectivityTester.cs:30-51`；`MonitoringEngine.Failback.cs:97、110`

**机制**：
- 健康状态下的定时检测都走轻量检测（第 208 行 `RunCheckAsync(_lastCheckHealthy && _networkChangeDue is null)`）。
- `RunLightweightCheckAsync` 返回的报告没有给 `CurrentSsid` 赋值。全仓只有完整检测（`ConnectivityTester.cs:226`）和回切自身会设置这个字段。
- 回切入口 `TryPrimaryWifiFailbackIfDueAsync` 第 97 行看到 SSID 为空就直接返回。

**后果**：连上备用网并且网络稳定之后，`PrimaryFailbackIntervalMinutes` 实际不起作用。只有在网络变化或检测失败触发完整检测时，才会碰巧检查一次回切。

**次要风险（待确认）**：回切选择主网时（第 110 行）不检查 `IsSsidCoolingDown`，因主网故障切走时也没有刷新 `_lastPrimaryFailbackAttemptAt`。如果切换后的地址变化事件触发了一次完整检测，并且回切间隔已经过期，可能马上回切到刚失败的主网，失败后再回滚，造成一次额外断网。需要补测试确认。

**建议**：回切到期时单独调用一次 `GetConnectionInfoAsync` 获取当前 SSID，不再依赖报告字段。回切前检查主网冷却状态和 `_previousSwitchFailures`。因主网故障切走时，把 `_lastPrimaryFailbackAttemptAt` 设为当前时间。

**验证**：
- 用 `DrivenClock` 让备用网上的轻量检测持续健康，推进时间超过回切间隔，断言出现 `PrimaryFailbackStarted`。
- 构造“主网故障，切到备用网，随后一次网络变化”的场景，断言冷却期内不会出现 `PrimaryFailbackStarted`。

## B3 有线探测超时被当成取消，高风险恢复静默跳过

**位置**：`MonitoringEngine.Failback.cs:70-89`；`MonitoringEngine.cs:307-321、548-554`

**机制**：`HttpClient.Timeout` 到期时抛出的是 `TaskCanceledException`，第 80 行的 `catch (OperationCanceledException) { throw; }` 会把它原样上抛。`RunCheckAsync` 对“不是调用方发起的取消”只在总时限到期时记 `CheckError`（第 309-319 行），其他情况什么都不记录，高风险恢复就此跳过。

**后果**：如果机器上有一块配了默认网关、但公网不通或很慢的以太网卡（例如扩展坞连着隔离内网），每一轮设备层故障都会静默跳过高风险恢复。另外：
- 有线探测（第 548 行）排在 `EvaluateHighRisk` 检查开关（第 554 行，`RecoveryPlanner.cs:151`）之前。高风险恢复默认关闭，但每次恢复失败后仍会执行有线探测，并可能发出“因有线健康而抑制”的事件。
- 第一块网卡抛出异常后，整个方法直接返回，不会再尝试其余网卡。

**建议**：
- 每块网卡单独 try/catch，把 `OperationCanceledException when (!cancellationToken.IsCancellationRequested)` 当作“这块网卡不健康”，然后继续检查下一块。
- 先用 `EvaluateHighRisk` 判断是否需要执行高风险恢复，需要时才做有线探测。
- `RunCheckAsync` 遇到来源不明的取消时补记一条 `CheckError`。

**验证**：注入一个抛出 `new TaskCanceledException("t", new TimeoutException())` 的有线探测替身，断言出现 `HighRiskActionStarted` 或明确的 `CheckError`。再断言 `EnableHighRiskRecovery=false` 时不会调用有线探测。

## B4 Wi-Fi 只是“未连接”时，每轮启动 PowerShell 并尝试启用网卡

**位置**：`WifiClient.cs:51-55`；`NetshWifiClient.cs:136-138`；`RecoveryPlanner.cs:137`；`WifiDeviceInspector.cs:8、14`

**机制**：`AdapterUp` 的实际含义接近“已关联到网络”：当 `OperationalStatus` 为 Up，或 netsh 显示 connected 时才为 true。网卡已启用、无线电已打开，只是 AP 断电或超出范围时，它也是 false。由此带来两个后果：
- `WifiClient.GetAdapterDiagnosticsAsync` 只要 `AdapterUp` 为 false 就调用 `FindFaultAsync`，启动一次 PowerShell 做 CIM 查询。这和 `WifiDeviceInspector` 的类注释“只在 WLAN 接口缺失时读取 PnP”不一致。
- `ShouldTryEnableWifi` 返回 true，于是执行启用网卡和 autoconfig 命令，等待 2 秒后再读一次诊断，再启动一次 PowerShell。

**后果**：断网期间按失败周期检测，每小时可能启动数百次 PowerShell，日志里每轮都有一条“正在启用适配器/已启用”的误导记录。PowerShell 偶尔变慢时，还会占用完整探测的时限。

**建议**：只在 netsh 没有列出接口（`AdapterPresent=false`）时查询 PnP，并把结果缓存 30-60 秒。`ShouldTryEnableWifi` 只在问题码为 22、软件无线电关闭或接口缺失时返回 true；“接口存在、无线电打开、状态为 disconnected”按 Wi-Fi 未连接处理。

**验证**：用带计数的命令替身构造“接口存在、未连接、无线电打开”的诊断，断言 powershell.exe 调用 0 次，`TryEnableWifiAdapterAsync` 也没有被调用。现有“网卡禁用/软件无线电关闭”的用例应继续通过。

---

## C1 原生扫描与 netsh 的 SSID 解码不一致

**位置**：`NativeWifiScanner.cs:281-285`（直接用 `Encoding.UTF8`，非法字节被替换为 U+FFFD）；`NetshOutputDecoder.cs:58-59`（先用严格 UTF-8 解码，失败后回退到系统代码页）。

**后果**：配置里的 SSID 是通过 netsh 导入的，恢复扫描却用原生 API。对于非 UTF-8 编码的 SSID（例如部分国产路由器的 GBK 中文名），两边得到的字符串不同。按 Ordinal 比较 `visible.Contains(profile.Ssid)` 必然失败，这类网络永远不会成为切换候选，也不会被判定为“主网可见”。

**建议**：原生扫描复用同一套“严格 UTF-8 + 系统代码页回退”的解码。更稳妥的做法是用 `WLAN_AVAILABLE_NETWORK.strProfileName` 匹配配置文件名，完全不依赖 SSID 文本比较。

**验证**：对同一段 GBK 字节分别调用两个解码器，断言结果相同。netsh 对 GBK SSID 的实际输出需要真机确认一次。

## C2 调度和冷却用墙钟比较

**位置**：`MonitoringEngine.cs:200-207`；`RecoveryPlanner.cs:70-74`（`now - lastAttempt < cooldown`）

**机制**：计时器按单调时间触发，但到点后用 `GetLocalNow()` 与 `NextCheckAt` 比较。系统时间往回调了 X 时，下一轮检测会被再推迟约 X，内存中的恢复冷却和高风险冷却也会被延长约 X。常见场景包括 W32Time 大幅校时、虚拟机恢复快照、双系统 RTC 时区不一致导致开机后校正 8 小时。停摆期间 Guardian 的心跳照常写入，watchdog 和 10 分钟进展检测都发现不了。第 203 行的注释说明作者考虑过时钟回拨，但当前处理方式会导致推迟。

**建议**：内部调度和内存中的冷却改用 `_time.GetTimestamp()` 和 `GetElapsedTime` 计算，`NextCheckAt` 只用于界面展示。跨进程持久化的预算仍用墙钟，但把 `now < previous` 当作冷却已过期处理。

**验证**：写一个能回拨的 `TimeProvider`（现有 `DrivenClock` 只能前进，见 `AdaptiveMonitoringTests.cs:289`），启动后回拨 1 小时再触发计时器，断言本轮检测照常执行。

## C3 低优先级一致性问题

- **截止时间起点不一致**：`MonitoringEngine.cs:239` 的总时限从检测开始计时，而第 397 行的 `roundDeadline` 要到探测和 DNS 复测之后才计算，比真实截止时间晚 10-60 秒。门户认证据此分配子时限，给备用切换预留的 30 秒可能已经被用掉。建议在检测开始时算出一次截止时刻，再往下传。
- **恢复成功的发布方式不统一**：DNS、门户、回切成功时会发 `CheckCompleted`；重连当前网、切换备用网、高风险动作成功时不发（例如 `MonitoringEngine.cs:518-523`），计数器也是有的在锁内清零、有的在锁外。App 仪表盘要等下一轮检测才更新，Guardian 只能自己合成报告（`Program.cs:159-160、214`）。另外，事件到日志、告警、门户暂停落盘的映射在 App（`MainWindow.Operations.cs:43-90`）和 Guardian（`Program.cs:108-226`）各写了一份，已经出现差异。建议统一成一个 `PublishRecovered(report)`，并把事件映射提取到 Core 中共用。
- **超时 CTS 绕过注入的时间源**：`MonitoringEngine.cs:239、249、352、434` 等处使用 `new CancellationTokenSource(timeout)`，走的是真实时钟，测试只能把时限设到 20-30 毫秒，靠真实等待来触发。.NET 8 支持 `new CancellationTokenSource(timeout, _time)`，改用它后测试可以用 `DrivenClock.Advance` 精确控制。
- **Guardian 每轮全量重载设置**：`Program.cs:251-264` 每 5 秒（手动控制时每 250 毫秒）反序列化整份 settings.json，并替换掉整个设置对象。引擎在内存中写入的门户认证字段会被覆盖；主文件损坏时，`TryLoad` 静默回退到 .bak，不留任何日志。建议先比较文件的修改时间和长度，有变化才解析；从 .bak 加载时记一条警告。
- **锁内同步启动检测**：`MonitoringEngine.cs:197-209` 在持有 `_lifecycle` 锁时调用 `RunCheckAsync`，它在第一个真正挂起的 await 之前会同步触发 `StateChanged`。目前订阅者都用 `BeginInvoke`，还不会死锁；但只要有订阅者改用同步的 `Dispatcher.Invoke`，就会和 UI 线程上的 `Stop()` 互相等待。建议锁内只做判定和登记，在锁外启动检测和触发事件。

---

## D 界面层可维护性

- `MainWindow` 的分部类合计 5268 行，其中 `MainWindow.xaml.cs` 有 3195 行、171 个方法。`MainWindow.xaml` 中有 405 个 `x:Name`，代码后置直接给 `.Text` 赋值 184 处，整个 App 只有 1 个类实现了 `INotifyPropertyChanged`。
- 已有可沿用的先例：`Views/IncidentTimelineView`、`SpeedTestView` 已经抽成了独立的 UserControl。建议按同样方式每次抽出一个页面（例如诊断工具页、设置页），一个页面一个提交，不引入 MVVM 框架。这项改动只提升可维护性，不改变功能，优先级低。
- `App.OnStartup` 读了三次 `SettingsStore.Load()`（`App.xaml.cs:56、61、138`），可以读一次后复用。这是小问题。
- 每秒一次的同步文件读取发生在 UI 线程（`MainWindow.xaml.cs:2328`），文件很小，耗时可以忽略，主要风险在 A2 所说的文件共享冲突。

## E 工程化与仓库卫生

- **没有 CI**：仓库里没有 `.github/workflows`。1055 项测试和四组 PowerShell 脚本只在本机打包时运行。可以加一个 `windows-latest` 的 GitHub Actions 流程，跑 restore、build、test 和四组脚本。
- **环境相关的测试没有分类**：测试项目中 `[Trait]` 的使用次数为 0。在受限环境下，核心测试有 23 项、界面测试有 1 项因环境原因失败（`docs/2026-11-29-release-1.3.4.md:35、49`），每次都要人工判断是环境问题还是回归。建议给依赖回环 HTTPS（`UpdateLoopbackServer.cs`）、Edge（`EdgeCdpPortalAuthenticatorTests.cs`）和任务计划程序的用例加 `[Trait("Category", "Environment")]`。默认仍然全量运行；在受限环境中，可以用 filter 把这类用例单独列出报告，不跳过任何测试。
- **偶发失败的测试**：`PanelNavigationTests.键盘激活现有面板更新导航选择(key: Space)` 在 1.3.4 打包时偶发失败一次，原因尚未确定（`release-1.3.4.md:53`）。另外，测试中有 24 处 10-99 毫秒级的时限、22 处 `Thread.Sleep`/`Task.Delay`，做完 C3 的时间源统一后可以逐步替换。
- **仓库卫生**：
  - `git worktree list` 中有两个 prunable 条目（`C:/Users/Qiu/.codex/worktrees/reliability-fixes/Net` 和 `.dotnet-home/validation/release-1.2.7/verified-source`）；
  - `stash@{0}` 来自旧分支 `codex/project-optimization`；
  - `dist/` 占 668 MB，已被 `.gitignore` 忽略，只占磁盘空间；
  - `docs/` 根目录有 70 多份验证和发布记录，可以参照 `docs/archive/2026-07` 的先例按月归档。

  以上清理都需要你确认后再执行。

## S 安全与隐私评审（未完成）

本次没有覆盖这些部分：Portal 凭据存储与 Edge CDP 自动登录、本地 HTTP 转发、更新下载与签名校验链路、安装器和计划任务的权限，以及 Webhook 与诊断包的其余泄漏面。这些模块处理密码和自更新，建议另开会话单独评审，结论再补进本文档。
