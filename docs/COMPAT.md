# 用 Runner 跑第三方专服兼容测试

本页说明原有 `compat` 入口和本机专服环境的准备方法。全量兼容性计划、远程分发、图形会话和故障恢复请用[兼容矩阵](MATRIX.md)。`matrix --server-only` 可将下述专服基线分配到多台机器。

## 本机快速开始

已有环境清单时直接使用。下面以本机修复后的 2.0.0 成品为例。在 Runner 根目录用 PowerShell 7 执行，换版本时替换发行清单，并确保 CSV 所列 JAR 名称和新清单一致。

```powershell
$runner = '.\artifacts\matrix\win-x64\Cli\Runner.Cli.exe'
$project = '..\ChatImage'
$manifest = "$project\tests\.local\compat-fix-1230\distribution\ChatImage-2.0.0-builds.json"
$options = @('compat', '--project', $project, '--manifest', $manifest,
             '--inventory', '.local\compat-runtime\inventory.json', '--data-dir', '.local\compat-auto',
             '--ids', 'V09,V42,V50,P11')
& $runner @options --preview
$batch = & $runner @options --allow-server --consent-project $project | ConvertFrom-Json
$batch.reportPath
```

省略 `--ids` 会选中全表。用 `--plan <csv>` 指定其他计划。只读预览不会创建实例，也不需要专服授权。运行需要 `--allow-server` 和执行机已有的明确授权。仅当本机 ChatImage 工程已获授权时使用 `--consent-project`，使用 Runner 本机授权时省略该选项。同一数据目录同时只允许一个写入进程。

## 环境清单

从上轮本机缓存重新生成清单时执行以下一次性导入，默认输出到 `.local/compat-runtime/inventory.json`。

```powershell
$project = '..\ChatImage'
.\tools\New-CompatInventory.ps1 -Project $project -Cache "$project\tests\.local\compat-2125" `
    -References "$project\tests\.local\compat-plan-20261229\balanced.json"
```

导入脚本使用本机已有的 Zulu JDK、安装文件和模组，按当前计划和旧索引核对共装目标、版本及 SHA-512。只复制 Fabric、Paper 和 Leaves 需要的文件，引用原生及混合服的现成安装目录和共装模组。请保留引用的文件。缓存更新时用 `-Output` 选择新目录，JDK 目录可用 `-Jdks` 指定。旧记录不会成为新批次的通过证据。

项目中的 `docs/ChatImage-Compatibility-Addons.json` 可为旧索引中选版有误的行指定替换包。按 `native/cache/mods/<versionId>/<file>` 放入缓存。导入时检查 MC、加载器、计划中的目标版本和 SHA-512，校验失败的行不会回退到旧版本。其他行仍使用原索引。

也可手工编写 JSON。键是 CSV 的计划编号，路径为本机绝对路径或相对于清单所在目录的路径。只选择可信的清单、JDK、运行库和第三方 JAR。

```json
{
  "V33": {
    "server": "Forge", "minecraft": "1.18.1", "build": "39.1.0",
    "runtime": "servers/V33", "javaHome": "jdk/17"
  }
}
```

- 原生服与 Arclight 采用[本机安装布局](../README.md#local-compat)。Fabric 批次需要 `fabric-api.jar`。共装行增加与 CSV 的 `server_target` 一致的 `target`、第三方 JAR 路径 `addon` 及其小写 SHA-256 `addonHash`。
- Paper 和 Leaves 增加 `coreHash`、`upstreamHash`，分别为 `server.jar` 和 `cache/mojang_<MC>.jar` 的小写 SHA-256。安装根目录还需要原 K15 使用的固定版本 `CIChannelAudit.jar`。缺少依赖或摘要不符将阻止执行。
- 每次预检按 CSV 的 `server_jar` 选包，按 `runtime_mc`、核心和构建号启动。例如 V33 用 Forge 1.18.2 成品在 MC 1.18.1 上验证。预检通过仅代表文件和驱动满足开跑条件。

## 调度和恢复

每 3 秒采一次 CPU、可用物理内存和实例盘剩余空间，最多新开一个 JVM。保留 4 GiB 内存和 4 GiB 磁盘，每路估算 2,560 MiB 内存、1 GiB 磁盘和 3 个逻辑处理器。CPU 达到 85% 或容量不足时暂缓新任务，空闲后继续。已有任务不会因上限下调被终止。CLI 的 `--max-parallel` 默认是 8，桌面端还受本机内存预算限制。

`--timeout` 是本轮派发窗口秒数，默认 9,000。到时让已启动项收尾，待测项保留为 `NOT_RUN`。Ctrl+C 或桌面取消会停止本轮进程。续跑时保持相同的数据目录、计划、编号选择、环境清单和成品，允许调整并行上限和派发窗口。

```powershell
& $runner @options --allow-server --consent-project $project --resume $batch.batch --timeout 1800
```

默认续跑待测和中断项。追加 `--retry-failed` 可重试失败、部分通过和执行时授权受阻的项。原始尝试保留，先失败后通过标为不稳定。续跑会重新核对输入和原通过收据的摘要。若输入变化，请另建批次。若进程被强行结束，续跑前先核对旧实例是否仍有 JVM 在运行。

## 报告如何判读

每个分项均核对回环端口和 PID、状态协议、两次正常退出、世界存档摘要及随机记分板标记。每行只验收下表所列分项。

| 环境 | 附加证据 |
| --- | --- |
| Fabric、Forge、NeoForge | ChatImage 类来源。共装时另查 Styled Chat 重载、Fuji 的 chat.style 或 No Chat Reports 的 preventsChatReports 响应 |
| Paper、Leaves | 纯插件 K15。核对 ChatImage 来源、世界 UUID、V2 收发各注册一次、停服后清零 |
| Forge 版 Arclight | 模组与 Bukkit 双装。核对模组来源与插件自停 |

此入口未覆盖客户端画面、真实双端传输、断线重连、聊天改写和未列出的单装对照。新版导入器也支持 1.16.5 的 Fabric、Forge、Paper 环境，以及[锁定清单](../src/Runner.Minecraft/hybrid.lock.json)中的七种 Arclight 和 CatServer 组合。后者使用加载器注册表、唯一安装清单和 HyObserver 按启停阶段验收。批次不改写原计划或旧报告。

报告目录为 `reports/compat-<批次号>/`。实时更新 `REPORT.md` 和 `summary.json`，保存 `plan.json` 输入快照、`results.jsonl` 尝试流水和 `load.jsonl` 资源采样。原始现场在 `instances/`。这些本地文件可能包含路径及错误信息，不在常规批次的脱敏导出范围内。

预览有可运行项即返回 0。执行仅在所有选中分项稳定通过时返回 0。缺模组信号为 `PARTIAL`，预检受阻为 `BLOCKED`，有缺口或失败返回 1。参数或输入错误返回 2，用户取消返回 130。
