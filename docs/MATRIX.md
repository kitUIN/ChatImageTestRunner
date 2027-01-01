# 无人值守兼容矩阵

## 托管分项

用 [plan --csv 和 catalog-import](MANAGED-MATRIX.md) 从完整兼容计划逐项核对历史证据并生成独立目录。原始选版阻塞、缺少驱动和未安装分别统计。

新版 [无人值守入口](UNATTENDED.md) 按摘要安装环境，支持 `P07.K16.V37` 等精确编号及自动补专服前置。`plan` 只展开清单，`preflight` 实际落盘，`preflight --launch` 检查启动，真正通过仍需原始双世界证据。下文是经典流程，`--ids` 也接受完整分项编号。localReady 只计文件匹配。

首次克隆或更换机器、成品后，请从[一次性准备](#一次性准备)开始。以下命令仅适用于已生成本机启动脚本的工作区。对应的预检快照在 `.local/matrix-pack/full-preview.json`，实测记录在 `artifacts/validation/matrix-20261230/REPORT.md`。

```powershell
.\.local\matrix-pack\Run.ps1 -Preview
.\.local\matrix-pack\Run.ps1 -AllowServer -AllowNetwork -Resume auto
```

在 Windows x64 上使用 PowerShell 7。主节点一次读取整张 CSV，按真实游戏版本、加载器、核心、构建号、部署方式和客户端引用展开。每个分项从接单到退出都在同一台机器上完成。节点不需要 AI、共享盘、临时分组脚本或人工轮询。无人值守指从已授权并配好执行环境的节点开始。

## 一次性准备

仓库提供 [完整 JSON 计划](../examples/matrix.json)、[驱动接入说明](DRIVERS.md)和[本机专服清单格式](COMPAT.md)。如需自行构建，安装 .NET 10 SDK 后执行以下命令。

```powershell
.\tools\Publish.ps1 -OutputRoot .\artifacts\matrix\win-x64
$runner = '.\artifacts\matrix\win-x64\Cli\Runner.Cli.exe'
$project = '..\ChatImage'
$manifest = "$project\tests\.local\compat-fix-1230\distribution\ChatImage-2.0.0-builds.json"
```

示例选用本机修复版 2.0.0。每次测试选定一份发行清单及其匹配的成品目录。每台节点自行准备同一 CSV、同一发行清单及所用 JAR，环境和驱动可按分工只安装部分。路径允许不同。专服需要执行机已确认的 [Minecraft EULA](https://www.minecraft.net/eula)。运行器不会代为确认、改写项目授权或把授权下发到其他机器。

对本机现有 ChatImage 缓存，可在有需要的执行机一次性导入。选择新的输出目录，保留清单引用的文件和原始缓存。其他安装布局可自行提供同格式的清单。

```powershell
$pack = '.\.local\my-matrix'
.\tools\New-CompatInventory.ps1 -Project $project -Cache "$project\tests\.local\compat-2125" `
    -References "$project\tests\.local\compat-plan-20261229\balanced.json" -Output $pack
python -I -B -X utf8 .\tools\MatrixK16.py register --project $project --manifest $manifest `
    --with-single --with-history --output "$pack\drivers.json"
```

第二条命令用于已有图形套件，Python 需要 Pillow、psutil 以及套件依赖。可省略需要本机编译观察器的 `--with-history`。只做专服时可完全省去 Python 和 `--drivers`。注册器会检查已安装的版本、成品和观察器。内建 Forge 客户端基线需要本机的 [Forge 环境](../src/Runner.Minecraft/README.md)和可信的 ChatImage 工程。仅用 `--csv` 指定计划时不会编译工程驱动。

## 直接运行

```powershell
$opts = @('--project',$project,'--manifest',$manifest,'--inventory',"$pack\inventory.json",
          '--drivers',"$pack\drivers.json",'--data-dir','.\.local\matrix-controller')
$preview = & $runner matrix @opts --preview | ConvertFrom-Json
if ($LASTEXITCODE) { throw '输入错误' }
$preview | Select-Object selected,total,staticBlocked,localReady
$preview.localMissing

# 仅在执行机已授权且允许这些测试时添加相应开关
$permissions = @('--allow-server','--allow-network','--consent-project',$project,'--memory','8192')
$result = & $runner matrix @opts @permissions --max-parallel 4 --retries 1 | ConvertFrom-Json
$code = $LASTEXITCODE
$result | Select-Object batch,scope,status,counts,stableRows,planRows,unstable,reportPath
$result.rows | Where-Object { $_.status -ne 'PASS' -or $_.unstable }
```

- 默认选全表。`--ids V09,P11` 选择 CSV 行，并解析其全部同版本客户端引用。`--server-only` 只执行每行原有专服分项，报告标记为 `server-only`。不带此开关才会派发单装对照、客户端、双端和 K 专项。
- `--preview` 只读，不创建数据目录和游戏实例。`staticBlocked` 来自计划或成品校验。`localReady` 表示存在匹配的本机驱动和文件，未检查实时负载和执行权限。`localMissing` 的键是完整分项编号，匹配的远端仍可补位。静态受阻项不会下发。
- `--consent-project` 仅读取已授权的本机工程。若改用 Runner 本机已有的授权，省略此参数。L2 需要允许客户端和交互式图形会话，L3 需要专服开关和有效授权。L4 还需联机开关与图形会话。两名玩家和专服固定在同一节点，通过本机回环通信。图形节点须保持可用桌面。
- 如需同时校验打包，可执行 `& $runner run --plan .\examples\matrix.json @opts @permissions`。桌面主节点可导入同一份 JSON，在构建管理里选择发行清单和环境清单，在计划区域选择驱动登记文件。计划不能指定程序、命令、路径、凭证、节点或授权。

## 多机部署

首次使用可启动 `serve --no-local` 显示证书指纹和单次配对码。执行机通过标准输入输入配对码，随后复用原数据目录内的凭据。不要把配对码写入计划或命令行。示例地址需替换为主节点实际网卡的 IP。首次配对后停止 `serve`，让 `matrix` 使用相同数据目录和监听地址。长期运行的 Worker 自动重连。

```powershell
# 主节点首次配对
& $runner serve --data-dir .\.local\matrix-controller --listen https://192.168.1.10:8443 --no-local

# 执行机使用自己的本机路径、运行库和数据目录。后续启动省略 address、fingerprint 和 name
$worker = @('--project',$project,'--manifest',$manifest,'--inventory',"$pack\inventory.json",
            '--drivers',"$pack\drivers.json",'--data-dir','.\.local\matrix-worker')
& $runner matrix-worker @worker @permissions --address https://192.168.1.10:8443 `
    --fingerprint (Read-Host '核对主节点证书指纹') --name 'win-gpu-1'

# 主节点派发。省略 --no-local 并提供本机清单和权限即可一起参与
& $runner matrix --project $project --manifest $manifest --data-dir .\.local\matrix-controller `
    --listen https://192.168.1.10:8443 --no-local --discovery 180 --max-parallel 8
```

使用已配对设备和固定证书的 HTTPS 连接。网络只交换任务标识、资源、摘要、租约和收据，不下发可执行脚本。主节点已配置同一分项时，运行指纹必须一致。若只做调度，可传 `--csv` 与 `--manifest` 并省去主节点的库存与驱动。首个执行节点锁定该分项的运行指纹，重试不能换用另一种环境。`matrix-worker` 常驻接单，`--once` 处理一次回传后退出。原有 `worker` 处理 `check` 会话。每个 Runner 进程独占一个数据目录。

## 自动调度、恢复和复核

执行节点每 3 秒采样一次，每次最多增加一个会话。CPU 达 85% 时暂停接单，保留 4 GiB 内存与 4 GiB 磁盘。L2、L3、L4 分别预算 3072、2560、5632 MiB 内存和 2、1、4 GiB 磁盘。每台机器同时最多一个图形会话，已有任务不会因为负载升高被杀掉。建议先启动图形节点。整表预检会读取大量 JAR，须给启动较慢的节点留出发现时间。

| 选项 | 默认值 | 行为 |
| --- | ---: | --- |
| `--max-parallel` | 8 | 主节点限制全局并发，Worker 限制本机并发 |
| `--retries` | 1 | 失败、超时、执行中受阻或部分通过后退避重试。首次失败后通过记为不稳定 |
| `--discovery` | 45 秒 | 启用监听时，无活动任务也无新进展超过此时间后将缺少能力的分项标为受阻 |
| `--idle-timeout` | 300 秒 | 资源持续不足时，空闲等待到期后保留阻塞原因 |
| `--job-timeout` | 3600 秒 | 每次尝试的总时限，驱动可有更短的本机时限 |
| `--timeout` | 无 | 限制整轮调度时间，结束时标记未派发和中断项 |

主节点先写租约再派发。执行机确认后才启动，约每 3 秒续约，连续 35 秒未获确认会取消本机任务。租约最长 60 秒未更新即失效。回传先落盘，收到确认或过期通知后才清除。过期、跨节点或跨尝试的收据无法更新结果。Windows 作业对象保护游戏和外部驱动进程树。

```powershell
# 读取实时结果。最终结果加 --verify 可复核流水与收据
& $runner matrix-result --data-dir .\.local\matrix-controller --batch $result.batch --verify
# 保持输入和数据目录一致，续跑中断项、受阻项和未派发项
& $runner matrix @opts @permissions --resume $result.batch
# 允许重试已有失败和部分结果，保留历史
& $runner matrix @opts @permissions --resume $result.batch --retry-failed
```

`--resume auto` 读取同一展开计划的最近批次号，不存在时新建。它也会读回已结束的批次。需要全新测试时省略此选项。成品、选择范围、本机运行指纹或驱动改变时应新建批次。停止后再次运行矩阵不会更改已有 JSON 套件的最终结论。

在 CI 或任务计划程序中，可直接调用[监督脚本](../tools/Invoke-Matrix.ps1)。异常进程退出时自动退避并恢复，默认最多 3 次。正常测试失败、配置错误和用户取消均不触发进程重启。脚本不会自动配对或变更授权。机器重启后需由外部进程管理器重新启动，原批次可用 `-Resume auto` 继续。

```powershell
.\tools\Invoke-Matrix.ps1 -Project $project -Manifest $manifest -DataDir .\.local\matrix-controller `
    -Inventory "$pack\inventory.json" -Drivers "$pack\drivers.json" -MaxParallel 4 `
    -ConsentProject $project -AllowServer -AllowNetwork -Resume auto
```

## 读报告

标准错误为进度，标准输出是唯一 JSON 结果。0 表示选定范围全部稳定通过，1 表示有缺口、失败或超时，2 表示输入、配置或复核错误，130 表示用户中止。只读预览返回 0 仅表示成功展开。`scope` 标明专服基线或完整矩阵。`stableRows` 按所选范围整行统计，`counts` 按分项计数。`PASS` 且 `unstable=true` 仍阻止整轮通过。

每个批次在 `reports/matrix-<batch>/` 保存冻结计划、原子更新的 `summary.json` 与 `REPORT.md`、尝试流水 `results.jsonl`、资源采样 `load.jsonl`、收据目录 `receipts/` 和待处理分项 `remaining.json`。主节点复核版本、成品、环境指纹、本次租约以及收据内容。本机外部驱动还会核对证据文件与 PNG，Forge 会话重放证据包。跨机回传包含收据和摘要，完整原始帧、世界与运行日志保留在执行机。远端失败可按本次 challenge 到对应节点的 `matrix-errors/` 查找详细诊断。不要直接公开包含本机路径的日志和原始证据。

## 覆盖边界

- 原生专服和混合服分别跑单装与计划部署。K14 另外在同一节点分别跑 ChatImage 单装、第三方单装、共装，三份新世界都要完成复启与对应信号检查。
- Paper 和 Leaves 的 K15 由专服分项一次验收。带锁定 HyObserver 的混合服另跑插件单装 K15。双装自停不抵扣 K18 的双端验证。
- Forge 1.20.1 的 47.4.32 内建单人及网络基线使用已锁定运行时。Fabric 单人、K01 与插件 K16 取决于本机已部署的专项套件。K16 每个引用独立验收 N01–N05、另一个世界的 R01、两个方向的 8 次传输与帧证据。
- 其余组合需按[驱动契约](DRIVERS.md)接入具体功能驱动。未安装、无稳定版本、成品不符、预检阻塞、缺少有效授权或证据的分项不会被算作通过。外部代码只允许从可信本机登记，不能把旧通过记录、其他版本或基础会话当作专项证据。
