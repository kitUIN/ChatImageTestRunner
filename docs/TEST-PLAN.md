# JSON 测试计划 v1

只含 `check` 的客户端与专服计划可使用[无人值守基础回归](UNATTENDED.md#基础回归)。用 `baseline --plan <文件>` 一次提交并等待最终报告，或用 `--detach` 分离提交与等待。两种方式都会在发布通过结论前复核本轮证据。原来的 `run` 仍支持下方四类任务。

## 托管计划 v2

用于精确兼容分项、无人值守部署与跨会话控制的 v2 输入见[命令指南](UNATTENDED.md)和[小计划](../examples/k16-acceptance.json)。`items`、`artifacts` 和 `reuseBatch` 分别指定分项、成品摘要和可复核来源。计划不能配置执行环境、授权或命令。下文 v1 的 matrix.ids 现也接受完整分项号。两个入口的结果分别使用 `--ticket` 和 `--run`。


Runner 校验 UTF-8 JSON，分组、执行并保存结果。可直接使用[完整兼容性计划](../examples/matrix.json)。单独运行 CSV 和跨进程续跑可用[矩阵入口](MATRIX.md)。全程无需拆分批次、指定节点或轮询单项任务。

## 生成模板和执行

在 Runner 根目录使用 PowerShell 7。第一次可以生成新文件，已有文件不会被覆盖。省略 `--output` 时直接输出 JSON。

```powershell
$runner = '.\artifacts\win-x64\Cli\Runner.Cli.exe'
& $runner template --output .\test-plan.json
& $runner template --schema --output .\test-plan.schema.json
```

可按 [Schema](../examples/plan.schema.json) 选择测试范围。下面的计划会让 Runner 自动补齐联机前置项。只想做启动验证时直接使用[默认模板](../examples/plan.json)。

```json
{
  "version": 1,
  "name": "聊天与首次下载",
  "tasks": [
    { "id": "chat", "kind": "check", "mode": "full", "cases": ["world", "chat", "N03"] }
  ]
}
```

命令行先预览再提交。预览只读，展示展开后的用例、会话和前置条件。游戏执行时使用本机的工程和权限设置。示例的专服与联机部分要求执行机已有授权。

```powershell
$options = @('run', '--plan', '.\test-plan.json', '--project', '..\ChatImage',
             '--data-dir', '.\.local\plans')
& $runner @options --preview
if ($LASTEXITCODE -ne 0) { throw '计划预检失败' }
$result = & $runner @options --memory 8192 --allow-server --allow-network | ConvertFrom-Json
$code = $LASTEXITCODE
$result | Select-Object runId, status, counts, resultPath
$result.tasks | ForEach-Object {
    $task = $_.id
    $_.items | Where-Object status -NotIn 'PASS','N/A' |
        Select-Object @{Name='task';Expression={$task}}, id, status, detail, evidencePath
}
```

也可使用[桌面主节点](../src/Runner.App/README.md#导入-json-测试计划)。桌面与 CLI 共用同一套格式、调度和最终报告。一个数据目录同时只允许一个写入进程。

## 计划字段

顶层必须有整数 `version`（固定为 1）、非空 `name` 和 1 至 128 项的 `tasks`。文件最大 1 MiB。任务必须有 `id` 和 `kind`。编号以英文字母或数字开头，最长 64 个字符，可包含英文字母、数字、点、连字符和下划线。整份计划中的编号忽略大小写后仍须唯一。

| kind | 选取范围 | Runner 如何执行 |
| --- | --- | --- |
| `check` | 必填 `mode`。可选 `cases` 或 `changedPaths` | Forge 1.20.1 游戏会话。主节点按前置条件和节点能力分配给本机或已配对 Worker |
| `inspect` | 可选 `targets`，例如 `["forge-1.20","bukkit-1.16.5"]`。省略时选择整个发行清单 | 主节点校验成品摘要、类与打包结构，不启动游戏 |
| `compat` | 可选 `ids`，例如 `["V09","P11"]`。省略时选择整个 CSV | [本机兼容调度](COMPAT.md)按 CPU、内存、磁盘控制并发，只验收对应的专服分项 |
| `matrix` | 可选 `ids`，省略时逐行展开整个 CSV | 分布式派发专服、单人、联机、各客户端引用及 K 专项，按分项记录独立证据，未覆盖项阻止通过 |

- `fast` 默认只跑 `boot`。`full` 默认跑 36 项。`release` 默认按完整发布清单验收，缺少驱动的项仍为 `BLOCKED`。显式指定 `cases` 会缩小验收范围。用 `plan --mode full` 查看可指定的用例和说明。
- 仅 `fast` 接受 `changedPaths`。填写仓库相对路径，如 `["tests/frames.py"]`，不能与 `cases` 同时填写。空数组或没有相关改动时返回 `NO_CHANGES`。
- 其余选择数组都不得为空。拒绝重复项、显式 null、重复字段、未知字段和未知编号。整份计划先行校验。缺少某个兼容环境会保留该行的受阻原因，其他可执行项继续。
- 一个任务内的相同依赖只补一次。把需要共享专服前置的用例放在同一 `check` 里。相邻的 `check` 任务会作为独立批次一起排队，允许多个 Worker 分工。遇到其他类型时先等当前批次结束，再按计划顺序继续。任务失败不会跳过后续任务。

## 主节点配置

工程、发行和环境清单、可用内存、授权、网络监听与构建选项由本机提供。JSON 不能指定命令、脚本、凭据或授权。使用可信的工程和清单。

```powershell
$project = '..\ChatImage'
$options = @('run', '--plan', '.\examples\mixed.json', '--project', $project,
             '--manifest', "$project\ChatImage-jar\ChatImage-2.0.0-builds.json",
             '--inventory', '.\.local\compat-runtime\inventory.json',
             '--data-dir', '.\.local\plans', '--memory', '8192', '--max-parallel', '3')
& $runner @options --preview
if ($LASTEXITCODE -ne 0) { throw '计划预检失败' }
$result = & $runner @options --allow-server | ConvertFrom-Json
```

- `check` 读取 `--project` 的成品，附加 `--build` 才从源码构建。`inspect` 和 `compat` 始终使用 `--manifest` 指向的成品。需要核对同一成品时比较结果中的 `releaseSha256`。
- `compat` 另需 `--inventory` 与项目中的 `docs/ChatImage-Compatibility-Plan.csv`，可用 `--csv` 指定其他文件。并行数还受内存预算约束，每路 2,560 MiB。默认 `--memory 4096`，`--max-parallel 8`。
- 专服、联机需要执行机原有授权和对应运行开关。本机工程已有明确授权时可指定 `--consent-project <工程目录>`。计划不能修改授权。预览不代表执行机已授权或所有测试已通过。
- `matrix` 使用 `--manifest` 和 `--csv` 或 `--project`。可提供 `--inventory` 与 `--drivers`。本机和远端各自按授权与资源接单。建议给联机执行机分配 `--memory 8192`。全局并行上限、自动重试与超时见[兼容矩阵](MATRIX.md)。
- `--listen <https://IP:端口>` 允许已配对节点领取会话。`worker` 处理 `check`，`matrix-worker` 处理 `matrix`。配合 `--no-local` 可只由远端执行，此时旧版 `compat` 将受阻。没有合适的普通 Worker 时 `check` 会等待，可用 `--timeout <秒>` 限制整轮时间。

## 读取结果

进度走标准错误。执行阶段正常结束、测试失败、超时或取消时，标准输出提供一个最终 JSON 对象。数据目录下的 `reports/suite-<runId>/` 保存原始 `plan.json` 和最终 `result.json`。后者在所有任务收尾后一次性发布。只读查询不启动调度器。

```powershell
$saved = & $runner result --run $result.runId --data-dir .\.local\plans | ConvertFrom-Json
$saved.tasks.items
# 也可以直接读 $result.resultPath
Get-Content -Raw -LiteralPath $result.resultPath | ConvertFrom-Json
```

| 字段 | 读取方法 |
| --- | --- |
| `runId`、`planSha256`、`startedAt`、`finishedAt` | 核对运行轮次、输入文件原始字节的 SHA-256 和时间 |
| `status`、`exitCode`、`counts` | 先看总状态。计数单位为各任务展开后的分项，含补齐的前置项，同一用例在不同任务中分别计数 |
| `tasks[]` | 按输入顺序保留 `id`、`kind`、`status` 和 `items`。有批次时附 `batchId` 和对应 JSON 的 `reportPath` |
| `items[]` | 用任务编号和分项 `id` 联合定位。查看 `status`、`detail`、`attempts`、`unstable`。有记录时提供验收范围、节点、任务号、成品摘要和证据路径。游戏节点别名在各批次内有效 |

`run` 和 `result` 返回相同的结果退出码。0 表示通过或无相关变更，1 表示存在未通过项或超时，130 表示用户中止。输入、配置或读取错误返回 2，诊断写到标准错误。不要把 `BLOCKED`、`PARTIAL`、`NOT_RUN`、`CANCELLED` 或 `TIMEOUT` 当作通过。进程被强行结束时可能只有计划快照。独立重试或续测某个批次不会改写已发布的整轮结论。本机报告含路径和原始诊断，分享前请脱敏。
