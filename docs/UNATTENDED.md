# 基础回归、托管矩阵与无人值守 CLI

## 基础回归

基础回归使用 Windows x64、Forge 47.4.32、Minecraft 1.20.1 和 Java 17。只接收 [v1 计划](TEST-PLAN.md)中的 `check` 任务。[小范围示例](../examples/forge-smoke.json)选择单人聊天 `chat` 和双客户端入服互发消息 `N01`，Runner 自动补齐专服启动 `S01` 和重启读档 `S02`。三次会话共四项，不涉及第三方兼容性。其他计划可以显式列出用例。省略 `cases` 时 `full` 会选中全部 36 项。

### 新驱动的证据

- `parse`、`confirm`、`layout`、`settings`、`reload`、`recovery`、`rejoin` 使用独立回环素材。报告结合 HTTP 请求顺序、实采帧中的素材标记、预览坐标和配置值。设置用例要求两个客户端进程使用同一实例目录。
- `drop`、`paste-text`、`paste-image`、`draft`、`multi`、`cancel` 由游戏内输入驱动执行。粘贴仅在两个粘贴场景替换剪贴板数据来源，不接触桌面剪贴板。操作系统原生交互仍需单独验证。
- `R02` 到 `R07` 每项独立启动专服和两个客户端，先自动完成 `S01`、`S02`。分别检查并发、单端 RAW、无模组专服、下载中重启、引用过期和缓存写入失败。过期用例仅向隔离专服的清理逻辑传入未来时间，磁盘故障只发生在测试实例内。

执行前请更新主机和执行节点的 Runner，并使用包含本批驱动源码的 ChatImage 工程。计划能选中某个用例只表明驱动已登记，实际通过情况以当次报告和证据为准。

### 主机一次性配置

在 Runner 根目录用 PowerShell 7 运行。先按[运行环境说明](../src/Runner.Minecraft/README.md)准备锁定的 JDK、游戏文件、图形桌面及构建依赖。以下示例仅适用于工程已有本机专服授权、允许本机运行专服和联机的情况。仅做单人测试可省略三个权限相关参数。

```powershell
$r = '.\artifacts\win-x64\Cli\Runner.Cli.exe'
& $r baseline-config --project ..\ChatImage --build --memory 8192 --timeout 1800 `
    --allow-server --allow-network --consent-project ..\ChatImage
```

配置保存在当前用户数据目录的 `baseline.json`。重新配置会整份替换，已提交的轮次保留原配置和计划快照。配置只记录已有授权的位置，运行时重查授权，不接受计划提供的权限、路径或命令。保留 `--build` 时按工作区源码在隔离目录构建，省略时读取工程已有成品。默认预算 8192 MiB，整轮默认限时 7200 秒。使用已配对的普通 Worker 可加 `--listen <https://IP:端口>`，仅远端运行再加 `--no-local`。执行机分别负责本机授权和资源。无可用节点时整轮限时仍然有效。

### 首选执行节点与主机补位

需要把主要游戏负载放到另一台电脑时，主节点可以使用现有的配对身份和发布者授权。两端需要支持基础回归的同一版 CLI。执行节点运行已信任该发布者的常驻 `agent`，各节点仍需有效的本机授权。仅固定旧兼容目录的节点不会接收此类任务。以下变量由主节点的本机配置提供，不能写入 AI 提交的计划。

```powershell
& $r baseline-config --project ..\ChatImage --build --memory 8192 --timeout 7200 `
    --allow-server --allow-network --consent-project ..\ChatImage `
    --listen $address --identity-dir $pairedController --publisher-dir $publisherData `
    --prefer-node $deviceId
& $r baseline-node --timeout 60
```

`baseline-node` 只检查已配对的指定节点能否接收基础回归任务，不启动游戏。主节点读取现有发布者密钥，为每次领取的具体任务签名。执行节点独立验证发布者、设备、当次请求、运行编号、制品和驱动。兼容矩阵的目录和任务与基础回归分开。

默认先等首选节点就绪，首次连接超时会返回受阻报告，避免全部任务悄悄落在主机。两端都能执行时，首选节点先领两个会话，主机在它忙碌时补一个，目标比例约为二比一。遇到资源缺口或后续离线，主机可领取尚未派出的工作。网络会话的专服和两个客户端留在同一台机器上，未确认清理的租约不会转交。设置 `--no-local` 可以关闭主机补位。主机负责构建、汇总和证据复核，游戏实例与缓存放在各执行机的数据目录中。

如需两机按空闲能力接单，可在上面的 `baseline-config` 命令末尾加 `--work-conserving`。该选项需要指定首选节点并允许本机执行。主机校验配对和发布者密钥并开启监听后立即开始工作，首选节点稍后连接时可领取尚未派出的会话，两端不按固定比例分配。若首选节点始终离线，本机可能执行全部会话，请根据最终报告的 `tasks[].items[].node` 核对实际分工。`baseline-node` 仍会等待真实连接。

### 日常执行

AI 或 CI 只传入计划，等待一份最终 JSON。Runner 在后台完成分组、构建、调度、停服、证据复核和报告发布。无需轮询进度、读取游戏日志或控制桌面。

```powershell
& .\artifacts\win-x64\Cli\Runner.Cli.exe baseline --plan .\examples\forge-smoke.json
```

只读查看范围可加 `--preview`。需要关闭提交窗口时用下列方式，保留 `runId` 即可在另一进程等待。不要重复提交同一轮。CLI 和桌面主节点同时使用时，为 CLI 选独立的 `--data-dir`，在配置、执行和读取时使用同一路径。

```powershell
$job = & $r baseline --plan .\examples\forge-smoke.json --detach | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { throw $job.error }
& $r wait --run $job.runId
```

- `wait --run <编号> --timeout <秒>` 限制本次等待。等待超时或 Ctrl+C 只结束等待，返回编号供重新连接。`cancel --run <编号>` 才会请求停止并等待收尾。`result --run <编号>` 读取已完成的原报告。
- 最终文件 `reports/suite-<编号>/result.json` 原子发布。先看 `status`、`counts`、`tasks[].verifiedCases`。通过批次会从主节点记录、归档证据和游戏画面重新验证，复核失败标为 `INCONCLUSIVE`。各项保留成品摘要、任务和证据路径，批次的 `report.json` 旁有 `report.md`。本机报告包含绝对路径，分享前请脱敏。
- 退出码 0 表示 `PASS` 或 `NO_CHANGES`，后者没有游戏覆盖。1 表示未通过、受阻或超时，2 表示输入或控制器错误，130 表示取消。执行器意外退出时监护进程发布中断报告。若监护进程也被强制结束，下次 `wait` 会核实进程身份并记录中断。不会自动重跑失败用例，也不会恢复其他批次。

## 纯净原生回归与 ChatImage Bukkit 单装

`native-plan` 读取显式 v2 分项。先解析部署、原始 CSV 和发行包摘要，再选择精确安装。遇到第三方单项、混合服、模组共装、旧票据或摘要漂移会拒绝。仅凭原表的 native 分类不能保证纯净。请使用带 `products` 与 `csvSha256` 的原范围文件。示例使用 PowerShell 7 和预先准备的本机路径变量。

~~~powershell
& $r native-plan --plan $scope --manifest $manifest --csv $csv --extend --output $candidates
& $r native-plan --plan $candidates --manifest $manifest --csv $csv --catalog $catalog --output $queue
~~~

首步仅筛选候选。第二步在完成可信资源导入后执行，核查已安装分项和专服前置。未传 `--extend` 时保留原用例。启用时，原生 Fabric 的 single 之前插入独立 single-minimal，原生 network 替换为 network-full，原有第三方专项不会自动加入。network-full 的证据要求 N01–N06 加独立 R01，尚不包括 R02–R07。受阻行留在 deferred，缺失前置的联机项不会进入输出。返回 1 表示有缺口，必须检查清单与差异。返回 2 表示输入错误。输出只写新文件，空选择不产生文件。两个阶段均不启动游戏。

单人锁和编译步骤见 [Forge 与 NeoForge 单人观察器](../tools/observers/solo/README.md)。[联机客户端导入](MANAGED-DRIVERS.md)同时传入正确的 --csv、--manifest 及升级后的候选计划。新增的 Fabric 联机观察器用 tools/BuildNativeFabric.py 和 tools/BuildNativeV16.py 按相应输入离线构建，NeoForge 1.21.5 客户端由 tools/BuildNativeV54.py 准备。客户端安装包与单人观察器合并后，由 catalog-import 的 --network-bundle 与 --network-sha256 两个选项导入。Fabric 单人同时需要 --client-lock、--runtime-catalog 和 --runtime-sha256。仅使用已核对的本机安装和解释器。维护旧票据时保留其对应发布程序、目录及签名。

可选调度参数 `--strategy pipeline` 先考虑空闲图形槽，在图形任务运行时优先补独立专服。专服候选按关联的待测联机任务数排序，再参考时间和缓存。节点的 CPU、内存、磁盘、显存、租约与前置检查仍然有效。原 balanced 和 fifo 不变。

本机已准备好 handoff.json 时，用 `tools/Invoke-Native.ps1 -Package <目录> -Scope native -Action Plan` 核对。bukkit 使用独立票据。首次运行前需按下文完成授权和签名盘点。通过 Preflight、Discover 后，Submit 以双机严格模式提交，Wait 可断开重连，Result 读结果，Verify 复核证据。Pause、Diagnose 和 Resume 只针对本目录保存的票据。已终结失败必须显式传 -RetryFailed。工具不会代签资源、代接受 EULA 或自动开启远端更新。

## 兼容矩阵

[CLI 交接回归](../tools/Test-ManagedHandoff.ps1) · [同机多进程实机验收](../tools/Test-ManagedLoopback.cs) · [强杀控制器与授权清理验收](../tools/Test-ManagedRecovery.ps1)

入口是 Windows x64 的 `artifacts/win-x64/Cli/Runner.Cli.exe`。从源码发布用 `./tools/Publish.ps1 -Project Cli`。先备份正在使用的旧版本。通用参数 `--data-dir` 默认是当前用户的本地 ChatImageTestRunner 数据目录。不同主节点和 Worker 进程使用不同目录。本文示例从 Runner 项目根目录执行。

双物理机验收记录和复核命令保存在原验收工作区的 `artifacts/validation/unattended-20261230/REPORT.md`。

## 适用范围

v2 使用原有 MatrixCoordinator、SignalR、固定证书的 HTTPS 下载和断点上传，新增托管资源目录。纯插件 Paper、Leaves 的 K15 和 K16 已有独立实机验收。新增的[全表核对与托管导入](MANAGED-MATRIX.md)涵盖原生与混合专服、K14 三组、Fabric 单人和三组指定 K01，已完成离线回归，尚待游戏验收。其他组合缺托管驱动时显示受阻。现有 [v1 套件](TEST-PLAN.md)、[完整矩阵](MATRIX.md)、[本机专服](COMPAT.md)、[驱动登记](DRIVERS.md) 和 Forge 1.20.1 的 36 项基线仍可用。v2 不会自动构建产品源码或推测未实现的专项。

### AI 日常使用

先由操作者在本机配置可信资源库、允许的节点权限和监听范围。日常只传 [计划](../examples/k16-acceptance.json)，一次提交，一次等待，一次读结果。下面的示例是一个独立的真实游戏验收，选择已安装的 P07 和 V37。不要把旧正式批次目录或编号传给恢复命令。

```powershell
$r = '.\artifacts\win-x64\Cli\Runner.Cli.exe'
$data = '.\.local\managed\daily'
$plan = '.\examples\k16-acceptance.json'
$catalog = '.\.local\managed\catalog\catalog.json'
$inputArgs = @('--plan',$plan,'--catalog',$catalog)
$node = @('--data-dir',$data,'--allow-server','--allow-network','--consent-project','..\ChatImage','--memory','8192')
$t = & $r submit @inputArgs @node --strict | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { throw $t.error }
& $r wait --ticket $t.ticket --data-dir $data
& $r result --ticket $t.ticket --data-dir $data
```

`wait` 不接收游戏日志，可以关掉后重新调用。等待进程的 Ctrl+C 只中断等待。完成时原子发布 `managed/<ticket>/completed.json`，包含状态、退出码和精简报告路径，可由文件监视器、CI 或外部编排器订阅。Runner 没有对外部 AI 平台注册唤醒回调。调用方需要自行支持长任务完成通知。

## 首次准备

### 从已校验的本机安装导入

```powershell
python -I -B -X utf8 tools/ImportK16.py --project ..\ChatImage --plan examples/k16-acceptance.json --output .local/managed/catalog
& $r plan @inputArgs
& $r preflight @inputArgs @node
& $r preflight @inputArgs @node --launch --fresh
```

前两条不启动游戏。导入器读取以前已安装的运行库、核心和观察器，不执行历史脚本。默认读取项目的兼容 CSV、ChatImage-jar 发行清单、tests/.local 已安装缓存、用户 JDK 和执行导入的 Python 3.10+（带 Pillow、psutil）。可覆盖 `--csv`、`--manifest`、`--source`（缓存根）、重复的 `--jdk 17=<目录>` 和 `--patch <另一发行清单>`。补丁清单需要同一版本、协议、核心和文件名，按计划中各目标 sha256 选择。每次发布使用独立输出目录，保留旧库供复核。导入器是旧版安装布局的一次性迁移工具，不能从零编译任意新版本的观察器。需要可信的已安装来源。安装完成后主节点只使用导出目录，Worker 无需仓库、Gradle、开发用 SDK 或系统 Python。版本和核心信息来自发行清单，不再从工作树读取 version.txt、code_version.txt。

导出根目录含 matrix.csv、release.json、所选发行 JAR、catalog.json 和 objects。每个分项的清单按相对路径保存字节数和 SHA-256。完整收录安装的 Forge JAR 树、FML 组件、原生库、Java 运行文件、Python 依赖、非音频资产、服务器上游包、只读插件和游戏内驱动。对有确定资源包格式的旧 Forge 观察器补齐缺失的 pack.mcmeta，作为独立的新摘要。不会改变产品。内容哈希负责完整性，不能证明未知程序可信。

### 导入工作区构建报告

若同一份计划同时使用冻结发行包、修复清单和工作区构建，可额外传入一次 `--reports-root`。导入器只读取本机已有的构建快照，不执行报告中的命令，不重新构建。使用一份新目录导出，再用正式 CLI 复核发行包结构和计划。

```powershell
$project = '..\ChatImage'
$plan = '.\remaining.json'
$output = '.\.local\managed\new-catalog'
python -I -B -X utf8 tools/ImportK16.py --project $project --plan $plan --reports-root "$project\tests\.local\reports" --output $output
if ($LASTEXITCODE -ne 0) { throw '工作区成品或资源导入失败' }
& $r plan --plan $plan --catalog "$output\catalog.json"
```

实际使用时仍可设置 `--manifest`、`--csv` 和多个 `--patch`。先按计划指定的目标和 SHA-256 匹配发行包与补丁，缺失的摘要再从报告根目录下各一级子目录的 `artifacts.json` 查找。未指定摘要的成品沿用发行清单。同一 JAR 对应多个客户端时，指定的摘要必须一致。

构建快照需包含同目录的 `report.json` 和 `jars/<发行文件名>`。导入器核验格式 1 的清单指纹，确认构建成功、来源为工作区，核对目标、构建 MC、模组和核心版本、核心摘要、基础提交、输入指纹、成品字节数和 SHA-256。与计划对应的运行 MC 可与构建 MC 不同。导出结果的 `workspaceReports` 标明实际使用的构建目录。报告提供的是当次冻结输入，计划应指定已确认的成品哈希，导入器不会推测当前源码对应的构建。

找不到有效成品时，诊断包含分项编号、目标、所需摘要和候选构建被拒绝的原因。导入器不会替换成同名旧包。导入完成后仍需执行 `plan` 和 `preflight`，并按执行节点的实际授权、资源与信任策略决定后续运行。

### 托管 Java 路径

Windows 上的托管 L2、L3 和 L4 在当前用户的 %LOCALAPPDATA%\ChatImageTestRunner\jdk-v1\<SHA-256> 运行私有 JDK。摘要覆盖该 JDK 在环境清单中的全部相对路径、大小和文件 SHA-256，按相对路径排序。相同内容的 j17、server-jdk 等别名共享一个目录。每台机器独立生成和复核，发布时采用独立副本，运行期间持有只读句柄。目录中出现额外文件、重解析点、硬链接、缺失或摘要不符会中止准备。确认没有运行中的任务后，可移走对应摘要目录，再从受信对象重新准备。

每次尝试的游戏目录、临时文件、权限和证据仍然独立。若完整摘要路径过长，改用该次尝试的短路径，可能再次提示。固定路径只能减少相同 JDK 因路径改变引起的重复提示。不同机器或新 JDK 仍可能收到 Windows 提示，Runner 不代答提示，也不更改防火墙。

本次适配器有新摘要，双方同步更新后用新目录签发。上版签名只可离线复核，保留当时的 CLI 和票据以复核更早版本。原始证据重放无需准备 JDK。

### K16 的 JDK 版本校验

准备环境时，驱动会分别执行客户端与专服所用的 `java.exe -version`。例如 P01.K16.V31 客户端使用 JDK 8，专服使用 JDK 16。Java 8 的 `1.8.0_422` 识别为主版本 8，现代 JDK 的 `16.0.2` 识别为 16。若进程失败、缺少唯一的版本行、版本格式无效或主版本不符，预检会阻塞。遇到 `JDK version mismatch` 时查看诊断中的期望主版本和实际输出。

这段校验包含在 CLI 的内嵌适配器中。发布修复后两端需使用相同的适配器摘要。即使资源清单摘要不变，也应重新执行预检，并按已有的信任策略核对执行机版本。

### 资源许可与信任

只在有权使用的机器上安装。按 [Minecraft EULA](https://www.minecraft.net/en-us/eula) 和第三方条款核实使用与分发权限。Runner 不代签。可在执行机运行 `eula` 查看本机决定。只有用户自行决定后才可执行 `eula --accept` 或 `eula --revoke`。已有 ChatImage 本机记录用 `--consent-project <工程>` 只读引用，不传给其他节点。测试实例的临时 eula.txt 仅在有效本机授权下生成。正常退出时删除，强制中断时根据本机专用标记在下次启动清理。

- 主机在本机回环上可向同机的已配对测试进程提供目录内资源。跨机默认只传受信清单，文件内容逐哈希放行。没有跨机许可的文件请在执行机自行从合法来源安装，再通过 `--seed-dir` 指向本机缓存。首选只指定专用测试目录，多个目录以分号分隔。
- 只从已审核的主机登记目录。Worker 用 `--trust-catalog <catalog.json 的 SHA-256>` 固定一版，或一次性固定 `--trust-publisher <发布者公钥摘要>`。计划不能指定下载源、程序、命令、授权或路径。程序和游戏代码拥有执行账户权限，应使用独立测试账户。严禁把来历不明的安装树签为可信。
- 每次签发用 `catalog-sign --catalog <catalog.json> --data-dir <主节点数据> --generation <递增正整数>`。Windows 当前用户的 CNG 签名密钥保留在主机。输出的公钥摘要须独立核对。带程序升级时用拟发布的同一自包含 CLI 追加 `--update-file <该 CLI 文件>`。签名绑定目录、适配器摘要、协议代次、发行序号和更新包。仅显式开启 `--auto-update` 的已安装发布者信任模式 Worker 在空闲接单前自动获取、校验、替换、重启。失败排查 updates 和 worker-error.txt，手动回退用 `rollback --data-dir <本机目录>`。仅固定目录摘要的节点不自动换版。现有离线 `update --file <exe> --sha256 <摘要>` 仍可用。

### 首次配对与常驻

把校验过的单文件程序放在 Worker 固定安装目录，用同一 Windows 用户和交互式图形会话。首次在主机专用数据目录运行 `serve --no-local --listen https://<主机专网IP>:7443 --data-dir <主机目录>`。使用全新目录时仅处理新配对。已有配对无需运行 serve。指纹由独立通道确认，一次性码只从 Worker 标准输入读取。首次配对后停止 serve，再用同一身份运行 submit。不要将临时码写入参数、日志、文档或测试计划。

```powershell
# Worker 操作者按实际路径设置。若已有 Runner 本机同意记录，省略 --consent-project
$w = @('--data-dir',$workerData,'--trust-catalog',$catalogSha,
       '--allow-server','--allow-network','--memory','8192','--max-parallel','2',
       '--seed-dir',$localCache,'--consent-project',$authorizedProject)
& $r agent @w --address $address --fingerprint $pin --name 'game-02' --install-startup
& $r agent-start --data-dir $workerData
```

`agent` 省略 `--install-startup` 直接常驻，省略 address、fingerprint、name 复用配对。`--once` 完成一次尝试后退出，仅用于诊断。`--install-startup` 显式保存本机设置并注册当前用户登录启动，返回后本次登录可用 agent-start 启动。图形测试不使用无桌面的系统服务。`agent-remove --data-dir <目录>` 移除登录启动及启动配置，保留本机配对、缓存和历史，不停止已运行进程。仅将已有配对放在独立目录时，两端各自在本机加 `--identity-dir <旧数据根目录>` 引用该机已配对的 network 存储。不能同时指定已有配对目录并要求新配对。

### 已配对节点发现与连接诊断

已配对机器使用 `discover`。它在既有主机身份和指定地址上限时监听，等待常驻 Worker 主动重连。不会开启安装下载、发放配对码、派发游戏任务或传输游戏文件。使用单独的数据目录保存本轮结果，`--identity-dir` 指向原主机数据根目录。若配对身份已在本轮数据目录中，可省略此参数。

```powershell
$audit = '.\.local\managed\audit-new'
$probe = @('--plan',$plan,'--catalog',$catalog,'--listen',$address,'--identity-dir',$identity,'--data-dir',$audit)
& $r discover @probe --timeout 150
```

默认等待 90 秒，范围 1–3600 秒。收到全部已配对节点的明确结果后可以提前结束。每次在数据目录生成 `discovery.json` 和按节点编号分组的 `discovery-missing.json`。只有 `ready` 大于零时返回 0，未发现可用节点返回 1，参数、监听或本地资源配置错误返回 2。使用 `--distribution` 可以核对已有的逐摘要分发许可，盘点阶段仍只提供清单和清单索引。缺少的对象将在正式运行时按现有权限与租约处理。

| 信号 | 解释与处理 |
|---|---|
| `NO_CONTROLLER_IDENTITY` / `NO_PAIRED_NODES` | 找不到既有主机身份或未登记设备。核对数据目录。 |
| `NO_CONTACT` / `TLS_NOT_ESTABLISHED` / `NO_AUTHENTICATED_CONTROL` / `AUTHENTICATION_REJECTED` | 核对 Worker 是否运行、主机地址、TLS 指纹和配对记录。TCP、TLS、认证失败次数属于整个监听窗口，不能归因到某台未认证设备。 |
| `LEGACY_NO_DIAGNOSTICS` / `CATALOG_OFFERED` | 收到目录请求但没有盘点结果。旧端对不信任的目录或不同适配器只在本机记录错误。主机不能据此判定具体原因，也不能替离线 Worker 启动进程。 |
| `LEGACY_INVENTORY_ONLY` | 旧端回传了资源缺口，未报告接单条件。只计在线。 |
| `CATALOG_MISMATCH` / `ADAPTER_MISMATCH` / `SIGNATURE_REJECTED` | 新端报告的信任或适配器阻塞。固定目录只授权该摘要，需按实际授权范围部署。 |
| `MISSING_RESOURCES` / `PERMISSION_REQUIRED` / `GRAPHICS_REQUIRED` / `CAPACITY_UNAVAILABLE` | 核对缺口、执行机自己的许可、图形会话和实时资源。 |
| `READY` | 该机已认证，目录和适配器已匹配，缺少的对象均有现成分发许可，当前可接单。正式环境和游戏证据仍需按流程验证。 |

要求远端实际参与的正式提交加 `--listen $address --identity-dir $identity --require-remote --strict`。新批次在匹配的远端接受首份租约之前不向本机派发。发现期内未满足此条件时会暂停并报告 `REMOTE_REQUIRED`。普通本机计划不受影响。

已参与的 Worker 每次有效上报都会刷新 60 秒在线期限，包括仅有专服容量、暂时没有可用槽位的采样，以及有效任务的开始、续约与完成消息。资源上报不会延长正在执行的任务租约。无可用图形槽或内存不足时保留正在运行的任务，等待后续资源采样。在没有活动任务且达到 `--idle-timeout` 时，资源不足项会标记为 `RESOURCE_LIMIT`。仍需派发或有远端任务在途时，若所有已参与的 Worker 均超过在线期限，主机会暂停并报告 `REMOTE_LOST`。

使用相同数据目录和原票据执行 `resume` 时，控制器会重验冻结计划、环境和收据，保留稳定分项并为中断项创建新租约。若本批次已有远端实际完成且稳定复核通过的分项，同一设备重新认证并再次上报与该分项一致的能力后，控制器承认其本批次参与记录。即使该设备目前只能承接专服，主机也可在预算内接手双客户端。不同设备、跨批次复用、未重新上线或环境不匹配都不能凭旧成绩解除远端参与条件。

### 已授权 Worker 的升级和重连

有升级需求时，使用已有可信发布者、递增代次以及与签发 CLI 相同的更新包。只在已获准发布版本时执行上一节所述的 `catalog-sign`。附带更新包的签名目录用于节点盘点时，必须明确传入 `--offer-update`。

```powershell
& $r discover @probe --offer-update --timeout 600
```

Worker 需已在本机固定发布者，当前进程和已安装的重启配置都明确启用 `--auto-update` 并固定相同发布者。它验证签名、目录、协议、适配器、发行代次和程序摘要，空闲时才允许替换。对相同签发内容，每次运行最多自动尝试两次。正式更新助手负责备份、替换与重启，启动失败时沿用原有回退机制。主节点观察到升级开始或签名程序请求后，须等同一节点重新认证、上报匹配的 CLI 与适配器摘要并完成盘点，才报告 `upgradeObserved=true`。检查 `status` 和 `ready` 再判断资源及授权是否满足条件。

配对凭据不能授予升级权限。仅固定目录的 Worker 不能自动接受新的目录或程序。旧端没有升级反馈时，主机只报告可观察的请求和重连状态。没有有效配置、授权或在线进程的机器不能靠主机单方面完成升级。

### 已配对设备部署与资源审核

主机可用内置 `provision @inputArgs --listen $address --peer <执行机IP> --data-dir $data --timeout 600` 做限时首次安装和盘点。只向指定地址提供当前自包含 CLI。核实输出的 TLS 公钥指纹和完整文件 SHA-256 后再安装。已有设备正常启动 agent 即可自动盘点，程序只哈希候选文件，不执行旧脚本。收到第一台已配对节点的盘点结果后服务退出，缺口在主机数据目录的 missing.json。首次未配对的机器先用经过独立核实的本地发行包按上节配对。不要擅自开放公网或修改防火墙。

```powershell
python -I -B -X utf8 tools/ResourceReview.py --catalog $catalog --missing "$data/missing.json" --report review.json
# 审核完具体文件的分发权后，仅填写批准的摘要或组。未指定时全部拒绝
python -I -B -X utf8 tools/ResourceReview.py --catalog $catalog --missing "$data/missing.json" --allow test-driver --output approved.txt
& $r submit @inputArgs @node --listen $address --distribution approved.txt --strict
```

允许文件每行一个小写 SHA-256。不能把 missing.json 视为许可。只为活跃租约内的分项提供获批内容。相同文件按摘要去重，中断用 .part 和 HTTP Range 续传，缓存逐次重验，实例从已验证的本机缓存复制。若源库也损坏，须从可信安装重新导入。主机使用 `--no-local` 才禁用本机执行，此时需要监听。多个 agent 使用独立本机账户、数据目录和设备配对。每个完整双端会话只落一台机器。

为每轮任务新建 `--data-dir` 时，可以把各轮放在同一 `.local` 下，让 `catalog-import`、`--seed-dir` 和执行节点的新增缓存[跨批次共享运行文件](../README.md#跨批次共享运行文件)。本机目录命中时仍校验来源和共享文件。远端传输仍需原有许可并完成校验，盘点不会因为共享目录中存在同名文件就认定已安装。工作区的 `env/` 仍独立复制，预检需要为它预留空间。

预检和执行都会校验缓存、复制实例并检查副本。文件准备的并发数独立于 `--max-parallel`，默认每阶段最多 2 个文件。需要降低峰值时，在执行机启动进程前设置 [`CHATIMAGE_RUNNER_FILE_PARALLELISM`](../README.md#控制文件准备时的-cpu-占用) 为 `1`。`--cpu-limit` 用于决定是否接收新工作，不能限制已运行进程的 CPU 占用。

## 计划与控制

[Schema](../examples/managed.schema.json) 和 [独立验收计划](../examples/k16-acceptance.json) 记录 v2 输入。items 里的裸专服编号只选专服，精确联机编号自动补同一专服前置。一个计划内按编号去重，缺少稳定的 K15 时不启动对应 K16。artifacts 是目标编号到小写 SHA-256 的映射。reuseBatch 只引用当前数据目录下可重新核验证据的稳定历史项。原始计划省略该字段。分项指纹包含实际目标、成品、适配器和环境清单。无关目标变动不会使独立前置失效。

| 命令 | 作用 |
|---|---|
| `plan --plan <v2> --catalog <目录文件>` | 展开精确分项、版本、成品和静态阻塞。INVENTORY_ONLY 不能视为可启动 |
| `plan --from <summary.json 或队列> [--failed] [--catalog <目录文件>] [--output <新文件>]` | 导入 K16 历史 id/client、旧矩阵、套件结果和未完成队列。默认取未稳定通过，--failed 取失败、部分、超时和不稳定。同一数据目录的已完成矩阵报告加 --catalog 可自动找出成品或环境已变化的分项。无待测项返回 NO_CHANGES。历史摘要仅供选例 |
| `preflight @inputArgs @node [--launch] [--fresh]` | 本机授权、实时容量、回环端口、哈希、实际复制、最长路径、解释器与加载器依赖。--launch 还跑专服复启、客户端入服、观察器握手和双向普通聊天。--fresh 强制重做启动 |
| `submit @inputArgs @node` | 后台执行，返回 ticket、完成事件路径。每个数据目录只允许一个活动控制进程 |
| `wait --ticket <id> [--timeout 秒]` | 等待完成事件，可重连。WAIT_TIMEOUT 只结束本次等待 |
| `result --ticket <id>` | 读取精简结论、计数、按原因聚合的建议、证据索引 |
| `diagnose --ticket <id> --id P07.K16.V37` | 指定分项、尝试编号、错误链和有限日志摘录 |
| `nodes --ticket <id>` | 最近节点采样、资源、授权布尔值、配置和不可用原因。expires 过期后不视为在线 |
| `pause --ticket <id>` / `cancel --ticket <id>` | 停止派发，取消本轮实例，等待清理或租约失效，发布 PAUSED / CANCELLED |
| `resume --ticket <id> [--retry-failed]` | 同计划同目录同环境恢复受阻、未执行、中断项。显式追加 --retry-failed 才重试已终结失败 |
| `recover --data-dir <主机目录>` | 主机系统重启后恢复一个未发布完成事件的 v2 提交。已完成或已暂停的提交不自动恢复 |
| `verify --ticket <id>` | 比对冻结计划、流水、归档及收据，重放通过的 K16 原始事件、素材和帧。保留原始资源目录供复核。复核成功不代表受阻项通过 |

各命令使用同一个 `--data-dir`。后台进程崩溃由独立监督进程限次重启。主机断电后可在 Windows 登录任务里调用 recover。手动暂停完成后不触发自动恢复。若监督和控制进程都被终止，读取或等待时会检查进程身份并将失效状态标成 INTERRUPTED。恢复使用追加流水和租约围栏，过期回传不能覆盖新结果。

### 只读复核旧版矩阵断点

旧版控制器可能在写入 `CANCELLED` 流水后退出，最后一次发布的快照仍显示 `RUNNING`。先确认原批次已停止。使用原主节点数据目录，仅检查该批次，不会启动节点、恢复任务、修改旧报告或截断流水。

```powershell
$old = 'D:\history\controller'
$batch = '0123456789abcdef0123456789abcdef'
$summary = "$old\reports\matrix-$batch\summary.json"
& $r matrix-result --verify --checkpoint --data-dir $old --batch $batch
& $r plan --from $summary --output .\remaining.json
```

断点返回 `CHECKPOINT`、原始状态 `snapshotStatus`、逐项流水状态、成品摘要、稳定分项 `verifiedStable` 和待处理分项 `retest`。退出码 0 表示成功读取断点，不能作为批次最终通过。快照须与已提交流水的某个完整前缀吻合。尾行未提交、租约错位或冻结计划不匹配时拒绝导入。若仅某个收据或其原始证据未通过核验，该分项标为 `UNVERIFIED`，断点命令返回 2，增量计划保留此项。裸 `matrix-result --verify` 仍仅用于最终报告。

复用旧版收据验证逻辑。K16 会核对成品、驱动、两会话的方向与传输、画面采样计数、握手及退出，本机驱动还会核对原收据、引用文件和 PNG。远端旧版只复核已回传的收据，执行机保留的全部原始帧不会重传。内置 Forge 基线验证需解包，断点读取将其列为待复核。托管 v2 仍用 `verify --ticket` 重放。旧版的 `plan --from` 只从原数据目录读取完整矩阵报告，不设置 `reuseBatch`。传入托管 `--catalog` 做环境比较时，旧版没有同一托管归档，不能沿用旧环境。

多个旧版 K16 补测批次可以按原始队列和目标成品一起筛选。逐次指定各份原始 `summary.json`，允许不同数据目录，避免扫描混入验收批次。队列采用旧版 `remaining-clients.json` 格式，每项包含 id、client、mc、server、build、loader、version、sha256 和 cases（N05、R01）。`pins.json` 是目标名到小写 SHA-256 的 JSON 对象，必须提供 `Bukkit`。需要换包的客户端使用 V 编号覆盖，如同一修复包对应的 `V33` 和 `V34` 应分别指定。其他客户端保留原队列摘要。

```powershell
& $r plan --from .\remaining-clients.json --artifacts .\pins.json --history $summary --history $anotherSummary --output .\delta.json
```

输入批次必须来自同一兼容计划和发行版本。对完全匹配的服务端、客户端、版本、检查项和两份成品摘要，采用最近一次匹配记录。若该记录证据缺失或不稳定，不会退回更早的通过结果。更换成品的旧收据仍保留原结论。输出计划只含待测 K16 和对应成品摘要，运行时自动补齐前置专服。指定 `--output` 时另返回逐项 `decisions`，输出文件须为新路径。没有待测项时返回 `NO_CHANGES`。

### 资源与失败选项

| 参数 | 默认 | 语义 |
|---|---:|---|
| --max-parallel | 8 | 主机全局并发及本机上限，Worker 独立配置，1–256 |
| --memory | 8192 | 本机任务预算 MiB，范围 1024–65536 |
| --reserve-memory / --reserve-disk / --reserve-vram | 4096 / 4096 / 1024 | 预留 MiB |
| --cpu-limit / --gpu-limit | 85 / 80 | 负载达到百分比时停止增加相应任务 |
| --graphics | 1 | 每机图形会话上限 0–8。没有实时显存读数时最多一组 |
| --strategy | balanced | 结合历史耗时、节点内存变化和缓存优先级，fifo 按队列 |
| --discovery / --idle-timeout | 45 / 300 | 发现远端和等待资源秒数 |
| --job-timeout / --timeout | 3600 / 无 | 单次尝试和整轮执行秒数 |
| --retries / --circuit | 1 / 3 | 最多额外尝试数、同类根因累计熔断次数 |
| --strict | 关 | 无法恢复的驱动、基础设施或证据问题暂停整轮。已确认产品失败单列 |

CPU、可用内存、磁盘按节点采样。NVIDIA 设备使用系统自带 nvidia-smi 读取利用率和显存。其他适配器尽可能从注册表读取型号及容量，未知实时指标保留为空。L3 / L2 / L4 预算分别为 2560 / 3072 / 5632 MiB。双端整体占一个图形会话。构建仍由原有主机构建入口串行处理。繁忙时暂停接新任务，保留已运行的游戏。

FILES_VERIFIED 是文件及实例副本核对。PREPARED 是环境和驱动初始化。LAUNCH_VERIFIED 要求真实启动。GAME_PASSED 另需完整收据。日常执行把启动验证融入首个真实用例，不额外启动一轮。缓存只跳过独立预检的重复启动，不跳过授权、文件哈希和实例复制。游戏 PASS 后再复核，失败后重试通过仍标记不稳定。PRODUCT_FAILURE、DRIVER_FAILURE、ENVIRONMENT_FAILURE、INFRASTRUCTURE_FAILURE、RESOURCE_LIMIT、NETWORK_FAILURE、BLOCKED、INCONCLUSIVE 和 CANCELLED 分开报告。未知原因保留待判定。

控制器只在提交和终态打印精简 JSON。退出码 0 是相应操作成功，1 是非稳定通过、暂停或等待超时，2 是输入、控制器或复核错误，130 是取消。reports/matrix-<ticket>/ 下有 ai.json、summary.json、REPORT.md、remaining.json、results.jsonl、load.jsonl、nodes.json、diagnostics、receipts 和 evidence.json。matrix-proof 下按 challenge 保存 ZIP。原始日志可能包含用户路径、游戏内聊天及截图，仅在受信任的节点间传递，不公开发布。失败现场留在执行节点的短路径工作区，成功实例在归档后清理。
