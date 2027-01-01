# ChatImage Test Runner

ChatImage Test Runner 在 Windows x64 上分配并运行 [ChatImage](https://github.com/kitUIN/ChatImage) 的 Minecraft 自动化测试。主节点读取兼容性 CSV 和发行清单，分配客户端、专服和联机任务，复核执行节点回传的证据并生成报告。也可以单独运行 Forge 1.20.1 的 36 项基线。

## 从源码开始

安装 .NET 10 SDK 和 PowerShell 7，在仓库根目录执行以下命令。预览只展开测试计划，不启动游戏。

```powershell
.\tools\Publish.ps1
.\artifacts\win-x64\Cli\Runner.Cli.exe run --plan .\examples\plan.json --preview
```

发布脚本还会生成桌面程序 `artifacts/win-x64/App/Runner.App.exe`。实际运行游戏前，请按[主节点环境说明](src/Runner.Minecraft/README.md)准备 ChatImage 工程和依赖。发布产物、测试实例和本机验收报告保留在本地。

| 任务 | 入口 |
| --- | --- |
| 构建与测试 Runner | [离线更新与构建](#离线更新与构建) · [验证记录](docs/VALIDATION.md) |
| 运行测试 | [桌面使用指南](src/Runner.App/README.md) · [无人值守 CLI](docs/UNATTENDED.md) · [JSON 测试计划](docs/TEST-PLAN.md) |
| 准备兼容测试 | [兼容矩阵](docs/MATRIX.md) · [第三方专服](docs/COMPAT.md) · [本机驱动](docs/DRIVERS.md) |
| 部署托管环境 | [托管导入](docs/MANAGED-MATRIX.md) · [托管驱动](docs/MANAGED-DRIVERS.md) |

## 无人值守提交

**客户端和专服基础回归**首次按照[本机配置](docs/UNATTENDED.md#基础回归)设置工程和权限。之后只需运行 `.\artifacts\win-x64\Cli\Runner.Cli.exe baseline --plan .\examples\forge-smoke.json`，标准输出只返回最终 JSON。示例仅选择 Forge 1.20.1 的聊天和双端入服，自动补齐专服启动和重启，共 4 项。

[托管 v2 部署和命令](docs/UNATTENDED.md#兼容矩阵) · [独立验收计划](examples/k16-acceptance.json) · [Schema](examples/managed.schema.json)

配置可信资源库后用 `submit` 获取 ticket，`wait` 等待完成，`result` 读取精简报告。`diagnose` 按需读取失败现场，`verify` 在主机重放原始传输和帧。新版 `agent` 处理托管目录。旧 `matrix-worker` 仍用本机登记文件。不要用正式兼容性批次验收 Runner。

## 把测试计划交给 Runner

运行兼容性 CSV 可直接用 `matrix`，省略 `--ids` 自动展开全表。首次部署、授权、图形驱动和远程 Worker 见[无人值守运行指南](docs/MATRIX.md)。需要先校验全部发行包时使用[混合矩阵计划](examples/matrix.json)。只有存在合适执行节点和通过验收的证据，分项才会计为通过。

其他计划可按[模板](examples/plan.json)和 [JSON Schema](examples/plan.schema.json) 编写。桌面主节点可在 **测试计划 → 导入 JSON 测试计划** 中打开它。命令行用一次 `run` 等待整轮结束，直接读取标准输出中的 JSON。

```powershell
$runner = '.\artifacts\win-x64\Cli\Runner.Cli.exe'
& $runner run --plan .\examples\plan.json --preview
$result = & $runner run --plan .\examples\plan.json --project ..\ChatImage | ConvertFrom-Json
$result.status
$result.tasks.items
$result.resultPath
```

[混合计划示例](examples/mixed.json)包含多版本打包校验、游戏启动和两项第三方专服兼容测试。环境清单、权限、Worker 和结果字段见[交接指南](docs/TEST-PLAN.md)。

## 第一次使用

1. 打开桌面程序，选择“主节点”，选择可信的 ChatImage 仓库根目录。首页的“启动测试”用已有发布 JAR 运行一次 `boot`，不需要专服授权。默认不监听网络端口。
2. 打开“构建管理”检查成品和驱动。已有成品需要 `ChatImage-jar/ChatImage-<版本>-builds.json`、相应的 JAR 和 `tests/drivers`。旧发行包可能只支持启动驱动。要测试当前工程，在“测试计划”中勾选“运行前从源码构建”。主节点在独立工作目录运行工程自带的 ModMultiVersion 和 Gradle，核验本机 Maven 核心库、成品及预编译驱动，按输入摘要复用缓存。
3. 主节点需备有 [Forge 分发文件、Gradle 依赖和 Zulu JDK](src/Runner.Minecraft/README.md)。只使用可信的模板、构建脚本和测试模组。Worker 通过固定证书的 HTTPS 按摘要获取所需文件，不需要项目副本、共享盘、Git、Python、Java 或 .NET SDK。
4. 若要运行全部 36 项，在实际执行的机器上阅读 [Minecraft EULA](https://www.minecraft.net/eula)，自行决定是否确认并允许专服和联机。将该机内存预算调至至少 5,632 MiB，例如 8,192 MiB。主节点的选择不会发送给其他机器。
5. 选择 `full`，先预览再运行。到“任务队列”和“实时监控”查看进度。可取消批次、重试失败会话，在“测试报告”打开记录、复核证据或脱敏导出。

| 会话 | 覆盖范围 | 准入要求 |
|---|---|---|
| 单人 | boot、world、chat、commands、media、gif、attachment、history | 交互式桌面，1 个图形槽，3,072 MiB |
| 专服 | S01、S02 | 专服授权，1 个专服槽，2,048 MiB，读回同一世界的标记 |
| 联机 | N01–N06、R01 | 联机授权、S02 通过，同机预留 2 个图形槽和 1 个专服槽，5,632 MiB |

内存预算用于接单检查，客户端和专服的 Java 堆分别限制为 2,048 和 1,536 MiB，进程另有原生内存。联机要求至少 4 GiB 可用磁盘，建议为历史实例和证据预留更多空间。游戏端口始终限于 `127.0.0.1`。

## 第三方兼容批次

在桌面端 **构建管理 → 第三方专服兼容测试** 或 CLI 的 `compat` 入口，按 ChatImage 项目中的兼容计划自动排队、启动、复启和写报告。Runner 根据 CPU、内存和磁盘动态控制并行数，支持取消、续测和保留失败历史。该入口只验收列出的本机专服分项。

[准备环境清单、命令行示例和验收范围](docs/COMPAT.md)

<a id="local-compat"></a>

## 多版本打包校验与本地专服复测

在“构建管理”中选择“校验多版本发行清单”，打开本地 `ChatImage-<版本>-builds.json`。发行清单旁应有以版本号命名的目录，目录内放对应的 JAR。此检查读取清单列出的目标，校验 SHA-256、加载器入口、核心类与依赖声明。它不会启动游戏，也不能证明缺少的版本已经通过。

```powershell
$runner = '.\artifacts\win-x64\Cli\Runner.Cli.exe'
$project = '..\ChatImage'
$manifest = Join-Path $project 'ChatImage-jar\ChatImage-2.0.0-builds.json'
& $runner inspect --manifest $manifest
& $runner inspect --manifest $manifest --target forge-1.18.2
```

本地 `server-check` 使用你明确指定的可信服务端、Java 和发行包，读取本机已有的专服授权。只复制必要依赖到新建的独立目录，不复用现有世界、配置、模组列表或启动脚本。每次启动核对加载器、回环监听进程、协议和 ChatImage 类的来源。第二次检查同一个世界的文件摘要和记分板标记。输出路径指向实例内的 `server-check.json`。此入口不接收远程 Worker 任务，不计入固定目标的 `full` 或 `release`。

下面的例子使用 1.18.2 成品在 1.18.1 上验证，`--minecraft` 指定实际游戏版本，省略时采用清单中的版本。只有本机 ChatImage 工程已有授权时才使用 `--consent-project`，也可直接使用 Runner 本机授权。

```powershell
& $runner server-check --manifest $manifest --target forge-1.18.2 --minecraft 1.18.1 `
    --loader-version 39.1.0 --runtime D:\Servers\Forge-1.18.1 --java-home $env:JAVA_17_HOME `
    --allow-server --consent-project $project
```

| 运行环境 | 安装目录要求 |
| --- | --- |
| Forge、NeoForge | 由对应服务端安装器生成的 `libraries`，包含匹配版本的 `win_args.txt` |
| Fabric | `server.jar`、`libraries` 和可选的 `fabric-server-launch.jar`。直接使用 Knot 时，把 Loader、Intermediary、Mixin、ASM 放在 `libraries` 顶层。需要 Fabric API 时放置 `fabric-api.jar` 在安装根目录 |
| Forge 版 Arclight | 使用 `--arclight`，把已准备好的核心放在 `server.jar`，保留 `libraries`。`--loader-version` 写内置 Forge 版本。加 `--with-plugin` 时，还会根据同一清单安装 Bukkit 版 ChatImage 并检查插件自动停用 |

当前登记的状态协议包括 1.18 至 1.21.10 及 26.1.2、26.2、26.3、26.4、26.4.1，实际支持还取决于 Java、服务端启动方式和版本日志格式。26.x 使用 Java 25，1.20.5 至 1.21.10 用 Java 21，更早使用 Java 17。每个具体组合需实际运行确认。不要使用来源不明的安装目录或清单。

## Windows 防火墙

主节点和 Worker 都可以在 **设置 → Windows 防火墙 → 一键配置防火墙** 中为当前数据目录的测试 Java 和 Runner 补齐入站规则。仅限专用网络的本地子网。首次测试前即可配置，详见[使用指南](src/Runner.App/README.md#一键配置-windows-防火墙)。

## 远程接入

主节点在“节点管理”选择局域网 IP，启用远程接入，点击“添加 Worker”。同机验证才使用默认回环地址。Worker 运行同一个桌面文件，粘贴包含指纹的地址，核对身份后单独输入 5 分钟有效的一次性配对码。设备凭据由 Windows 当前用户保护。可以暂停接单、停止本轮任务、更换主节点、撤销设备或最小化到托盘。

首次客户端准备约 258 MiB，首次专服约 67 MiB。每次开跑前检查锁定摘要，中断后续传，损坏时重新获取。节点只执行内置适配器允许的操作。仅与可信主节点配对，测试模组以本机用户权限运行。

关闭“参与本机测试”后，任务会等待合适的远程节点。当前仅本机执行且本机没有所需授权或预算配置不足时，显示 `BLOCKED`。暂时性内存不足保留任务。未领取分配 15 秒超时，运行中每 2 秒续租，60 秒过期。失联后须由原节点确认清理，过期或其他轮次的回传无法覆盖结果。

## 选例和报告

| 模式 | 默认范围 | 行为 |
|---|---|---|
| fast | 不提供变更时为 boot | 可根据 Git 变更或路径列表选取受影响的用例 |
| full | 36 项 | 26 个完整会话，单人按兼容驱动分组 |
| release | 原发布清单 38 项 | 30 个可执行会话，单人逐项隔离。preview、R08 在该环境不适用 |

尚未进行整份清单的实机验收。只有明确选择用例时才缩小范围，程序自动补全前置条件。缺驱动记为 `BLOCKED`，必测但无记录记为 `NOT_RUN`。同一用例先失败后成功仍计为失败，并标记不稳定。只有所选必测项全部通过或没有相关改动时返回 0。

默认数据目录为 `%LOCALAPPDATA%\ChatImageTestRunner`。单个目录只允许一个服务进程写入，同机多开请分别传入 `--data-dir`。只读状态和复核可同时运行。

- `reports/batch-<批次号>/` 和 `reports/<任务号>/` 保存 JSON 与 Markdown 报告。多项会话保留 `result.json`、`proof.zip` 和解包的 `proof/`。单独的启动任务保留主菜单 PNG、事件日志和会话清单。复核时会比对 SQLite 中的原始收据并重新执行断言。
- `instances/` 是执行机的原始现场，可能含个人路径。对外分享请使用脱敏导出。它只包含重新生成的公开报告和结构化事件，排除凭据、原日志、聊天和游戏画面。清理资源缓存不删除历史与配对。
- GIF 报告区分采样间隔超过 300 毫秒和单帧持续超过 1,200 毫秒。记录首个异常的采样编号与实测时长。可结合游戏目录中的 `pauses.log` 排查 JVM 停顿。单项复核只把播放时序归给实际负责该段动画的用例，仍检查其他用例所需的素材、像素与传输证据。整批失败不会因单项通过而被清除。
- `runner.db` 保存批次、任务和尝试，`network/` 保存本机受保护凭据。重启主节点后会恢复未完成会话，远程监听须重新启用。制品或依赖变化会阻止混用。若原节点一直无法回来，检查旧现场后可取消和重试。

## 跨批次共享运行文件

在 Windows 上，位于同一 `.local` 目录树下的测试批次会自动共享运行文件。例如 `.local/a/state` 和 `.local/b/state` 可以各自作为 `--data-dir`，不需要为每一轮配置缓存。Runner 以当前用户和 SHA-256 区分文件，在最近一层 `.local/shared-runtime-v1/<用户 SID>/` 保存受写保护的副本，通过 NTFS 硬链接保留各批次的路径。

- 新导入的环境库、托管客户端和专服的 `objects/`、本机补入的资源、基线 `cache/runtime/` 共享至少 64 KiB 的文件。专服原有的依赖 JAR 共享也会优先使用这个目录。安装源、游戏实例内的待测模组、配置、世界、日志和证据保持独立。
- 同一个文件可能出现在很多路径下。资源管理器按目录相加会重复计算，查看卷的剩余空间更直观。清理一个批次的缓存只移除该批次的文件名。共享目录保留每种内容的一份副本，供后续使用。
- 只在写入新缓存时共享，不扫描或改写历史批次。共享失败时沿用独立副本。不要原地修改共享文件或解除写保护。需要单独调试时，复制到新文件再替换该路径。

数据目录在 `.local` 之外时，默认沿用原缓存布局。可在启动 Runner 的环境中将 `CHATIMAGE_RUNNER_SHARED_CACHE` 设为同卷的本机绝对目录，让多次启动共用该目录下的 `shared-runtime-v1`。设为 `off` 可关闭跨批次共享。这项设置不改变远端文件分发权限。

## 控制文件准备时的 CPU 占用

缓存校验、补齐文件和托管实例复制默认每个阶段最多同时处理 2 个文件，单逻辑处理器默认处理 1 个。大文件按 128 KiB 分块计算 SHA-256，命中缓存仍会逐项校验，游戏工作区保留独立副本。

在启动 CLI 或 Worker 的 PowerShell 窗口中设置 `$env:CHATIMAGE_RUNNER_FILE_PARALLELISM = '1'` 可以进一步降低峰值。可选范围为 1 到 6，超出范围或未设置时使用默认值。设置只影响新启动的进程。多个进程或任务各有自己的上限，游戏 JVM 的 CPU 用量由游戏负载决定。

## PowerShell 示例

```powershell
$runner = '.\artifacts\win-x64\Cli\Runner.Cli.exe'
& $runner plan --mode full
& $runner plan --mode release
& $runner plan --mode fast --project ..\ChatImage --affected --base HEAD
& $runner plan --mode fast --changed .\changed-paths.txt
& $runner boot --project ..\ChatImage
& $runner build --project ..\ChatImage --build
& $runner check --project ..\ChatImage --mode full --build --cases boot,world,chat,commands
& $runner status
```

`--affected` 在主节点只读查询 Git，包含未跟踪的非忽略文件。`--changed` 接收每行一个仓库相对路径。只读计划不创建运行目录、不下载依赖、不运行游戏。`build` 不带 `--build` 时检查既有成品，按需生成测试驱动。CLI 的 `eula` 显示本机决定，只有用户明确选择 `--accept` 或 `--revoke` 才更新该目录的记录。也可用 `--consent-project` 在当前进程内读取这个本机 ChatImage 工程已有的明确授权，不复制授权。

```powershell
& $runner eula
$batch = & $runner check --project ..\ChatImage --build --mode full --allow-server --allow-network --memory 8192 --consent-project ..\ChatImage | ConvertFrom-Json
& $runner verify --batch $batch.id
& $runner resume --batch $batch.id --allow-server --allow-network --memory 8192 --consent-project ..\ChatImage
& $runner export --output .\artifacts\validation
```

`verify --job <编号>` 可单独复核已通过的任务。`retry --job <编号>` 重试失败、取消或受阻的会话。重启后使用 `resume` 继续观察批次，保留已经完成的工作。命令行诊断走标准错误。以下示例在两台机器上分别执行，首次配对码从标准输入读取，请勿将主节点输出的临时配对码存入公开日志。

```powershell
& $runner boot --project ..\ChatImage --no-local --listen https://192.168.1.10:7443
$pin = Read-Host '主节点证书 SHA256 指纹'
& $runner worker --address https://192.168.1.10:7443 --fingerprint $pin --name Test-PC --once
```

省略 `--once` 持续接单。重连直接使用 `worker`。每个节点独立配置执行权限。`serve --listen <地址>` 可恢复已有队列并保持监听。

## 离线更新与构建

桌面“设置”或 CLI 的 `update --file <本地单文件> --sha256 <已核对的摘要>` 支持离线升级。只使用来自可信渠道的同产品 Windows x64 单文件。旧文件会留作回退，必要时执行 `rollback`。替换失败或重启后两秒内非零退出会尝试恢复原版，更晚的故障需要手动回退。

开发机使用 .NET 10 SDK 与 PowerShell 7。从本项目根目录执行以下命令。

```powershell
dotnet build ChatImageTestRunner.slnx -c Release
dotnet test ChatImageTestRunner.slnx -c Release --no-build
.\tools\Publish.ps1
```

上述发布命令更新 `artifacts/win-x64`。需要保留旧版供已有批次续测时，用 `.\tools\Publish.ps1 -OutputRoot .\artifacts\plan-v1\win-x64` 单独发布支持 JSON 计划的版本。

[启动回环脚本](tools/Test-RemoteBoot.ps1) 实跑两轮客户端检查凭据和缓存复用。[完整回环脚本](tools/Test-RemoteSuite.ps1) 至少传入 `-Project`、`-Controller` 和 `-Worker`，后两者是独立数据目录。默认执行完整 36 项，需本机原项目已有专服授权。它会启动真实游戏和回环专服。两个脚本均不代替独立新机验收。原项目 Python 入口仍保留用于迁移对照。
