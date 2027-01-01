# JSON 计划交接验收

> 本页按验收时的版本记录结果。指向 `.local/` 和 `artifacts/` 的链接仅在保留了对应测试数据的原工作区可用。仓库包含[测试样本](../tests/Fixtures/boot/)和[复测脚本](../tools/Test-RemoteBoot.ps1)。

## 2026-12-31 Forge 1.20.1 发布清单双机验收

Windows x64、Forge 47.4.32、Java 17。按首次执行的用例去重，拯救者完成 24 项，主节点完成 12 项。36 项适用，旧聊天预览和混合服插件透传两项不适用。首轮 33 项通过，R04、R06、R07 在 Runner 侧失败。修正静态 PNG 校验和纹理预算字段读取后，三项及重新执行的 S01、S02 均通过。以上为同一成品跨批次核验结果，最初的中断和失败记录完整保留。

主机数据目录下的 `reports/forge-release-38-20261231/REPORT.md`、`cases.csv` 和 `evidence.json` 分别保存汇总、逐项状态和重放索引。工作区 JAR 的 SHA-256 为 `675f24a87a3d4218432ec0c2026921b680769b4e94abc4fe4ff235d10e3abc67`。核验 31 份通过会话，包含复测时重复执行的两个前置用例。未运行其他版本或第三方兼容性矩阵。

## 2026-12-31 新增驱动抽查

[本轮记录及未测范围](../artifacts/validation/drivers-20261231/REPORT.md) · [首轮报告](../artifacts/validation/drivers-20261231/first.md) · [单项复测](../artifacts/validation/drivers-20261231/recheck.md)

Forge 1.20.1 新增 13 个客户端和 6 个联机驱动。当前 `full` 展开 36 项，`release` 保留两个不适用项。本轮只抽查三项新驱动及两项前置检查。下方旧记录按当时的驱动清单统计。

## 2026-12-31 无人值守基础回归

[本机配置和执行方法](UNATTENDED.md#基础回归) · [提交的计划](../examples/forge-smoke.json) · [脱敏游戏报告](../artifacts/validation/baseline-20261231/report.md)

在一台 Windows x64 电脑上从当前工作区构建 Forge 1.20.1 成品。使用 Forge 47.4.32 和 Java 17。一次 `baseline --plan` 提交后由 Runner 自行执行三个会话，约 4 分 27 秒。单人聊天 `chat`、专服启动 `S01`、原世界重启 `S02`、双客户端入服与双向聊天 `N01` 均首次通过，归档复核 4/4。未测试图片传输、跨机调度、其他版本或第三方兼容性。

- 运行编号 `3c5041fd36a847779cc4e5738d371e1d`，批次 `e7255c5ca620468f8f2ce4b5458c0bd6`。本机使用 `result --run` 读回结果，`verify --batch` 重放独立归档。
- 计划 SHA-256 为 `f387c508ab7af2fb07d420622a67bf2269cc91732a8dd703c918190d63e91fbc`，三次会话使用的成品 SHA-256 均为 `675f24a87a3d4218432ec0c2026921b680769b4e94abc4fe4ff235d10e3abc67`。
- 实机执行使用 Release 构建。发布前补强了进程保护失败时的清理、取消计时器释放和命令参数报错。自包含 CLI 读回同一轮并重放四项证据，另外以空变更计划完成 `--detach` 和 `wait --run` 交接，结果为 `NO_CHANGES`。离线定向回归 86 项，CLI 定向回归 7 项，均通过。

## 2026-12-30 混合计划交接

2026-12-30，Windows x64。[交接指南](TEST-PLAN.md) · [命令行](../artifacts/plan-v1/win-x64/Cli/Runner.Cli.exe) · [桌面端](../artifacts/plan-v1/win-x64/App/Runner.App.exe)

- [混合计划](../examples/mixed.json)实测 [5 项通过](../.local/suite-validation/reports/suite-c340ff200a9b4530ba1a5a825447b608/result.json)。Forge 和 Bukkit 成品各校验一次，Forge 1.20.1 启动通过主菜单截图复核。V09 和 P11 在本机并行执行，分别核验收据摘要、两个进程正常退出和同一世界标记。V09 验证 Styled Chat 加载和重载，P11 验证 K15 插件频道。执行输出与事后 `result --run` 返回的 JSON 一致。
- [模板](../examples/plan.json)通过[独立 Worker 进程](../.local/suite-loopback-10b94f6e/controller/reports/suite-001be366e15e4920bd6bbb0f58ffa7da/result.json)执行。主节点禁用本机参与，使用已配对的 HTTPS 回环连接，批次离线复核通过。这次验证使用同一台电脑。
- [超时验证](../.local/suite-validation/reports/suite-022cddaaee9d436daac4e4fc4f8c23b0/result.json)中未连接 Worker。两秒后批次取消，保留未运行分项和后续未派发任务，整轮返回 1。包含错误用例的计划在创建运行目录前即被拒绝。
- 只读预览展开 `full` 17 项、`release` 38 项、发行清单 45 个目标、兼容表 129 行。本次清单和环境下 87 行可派发，42 行受阻。预览数量不计入通过数。
- Release 构建无警告、无错误。自动化测试通过 298 项，其中包含桌面预览、计划变更后拒跑、批次隔离、取消及命令行结果读回。

# Windows 局域网双机验收

**拯救者作为独立 Worker，修复后共 17/17 项通过。** [双机实测汇总](../artifacts/validation/legion-20261229/report.md) · [脱敏报告包](../artifacts/validation/legion-20261229.zip) · [逐轮摘要和文件核对记录](../artifacts/validation/legion-20261229/summary.json)

主节点关闭本机接单，执行机运行游戏和回环专服。先使用独立测试目录重测单人 8 项，随后在执行机本人确认 EULA 后，使用默认配对执行[专服及联机 9 项](../.local/lan/controller/reports/batch-8cbc0394357f4bc9ab597c6745b93599/report.md)。这是两次独立的 `full` 显式选例，均退出 0，合计覆盖 17 项。首次失败记录保留在下方。两批 7 个会话使用相同成品、核心库、Java 驱动和客户端运行时锁，证据包共 25,654,593 字节。默认 `release` 的 38 项清单仍有缺失的驱动。

| 会话 | 结果 | 复核内容 |
|---|---|---|
| [S01、S02](../.local/lan/controller/reports/ce48cac6ede542aa94282f040791a08d/report.md) | 2 PASS | 两个不同进程先后监听 127.0.0.1 的同一端口。第一次保存的世界摘要与第二次加载前一致，读回记分板标记 121436936。 |
| [N01–N06](../.local/lan/controller/reports/9332f39dc1804b76a2d6b2e1493889e5/report.md) | 6 PASS | 双端同时在线、双向聊天和 7 次传输。最后一次由 A 移走源文件并离线，B 获准首次下载并播放。共 458 张 PNG 采样。 |
| [R01](../.local/lan/controller/reports/a24bebeac1ce401a95b0cc26f7cf1193/report.md) | PASS | 分别检查上传中断和暂扣存储完成确认后断线，重连后各完成一次重发。共 236 张 PNG 采样。 |

9 次传输的发送端文件和接收端缓存逐字节一致。专服首次准备 66 个文件，约 67.3 MiB，两个联机会话均零下载。各进程正常退出、回环端口释放，临时实例授权文件已清理。执行机在双端联机期间最低采样可用内存为 7,097 MiB，20:25:05 恢复至 11,095 MiB。主节点已关闭远程监听。

在保留归档及数据库的主节点上可分别重放这两个批次。

```powershell
$runner = '.\artifacts\win-x64\Cli\Runner.Cli.exe'
& $runner verify --data-dir .local/lan/isolated --batch 7a32c6375fe34688baea940ffd37a020
& $runner verify --data-dir .local/lan/controller --batch 8cbc0394357f4bc9ab597c6745b93599
```

## 作为子节点的实际会话

2026-12-29，主节点以 `--no-local` 禁止本机接单，使用当前已发布成品，执行机沿用首次测试的设备凭据。游戏、世界和测试输入在独立 Windows 电脑上运行。执行期间未改动原 ChatImage 工程。

**首次发现驱动与采集器不匹配。** [首次 8 项报告](../.local/lan/controller/reports/batch-65547f4cebb347c8bc57b271f616b20a/report.md) 保留 4 PASS 和 4 FAIL。图片、GIF、附件和历史记录通过。其余 4 项共用的进程正常退出，但新驱动在聊天设置测试后增加了阶段 17 至 20。原始现场有完整的 `tellraw book show_text confirmation passed` 事件和四幅不同的图像，旧采集器将事件记为 `INVALID`，且未打包新增帧，因此无法复核这组结果。

修复版从经核验的 Java 驱动识别新增检查，并把是否必需写入计划摘要。Worker 保留固定事件和 `tellraw.png`、`book-hover.png`、`book-confirm.png`、`book-text.png`。主节点检查运行编号、步骤顺序和实际帧，拒绝缺失或复用的证据。首轮归档与报告保持原样。修复后 226 项服务测试、3 项桌面集成测试通过，旧版两个 17 项批次可重放。

**修复后在同一台独立 Windows 电脑上重新执行，单人 8/8 通过。** [双机单人验收报告](../.local/lan/isolated/reports/batch-7a32c6375fe34688baea940ffd37a020/report.md) · [脱敏导出](../artifacts/validation/ChatImage-20261229-120336-c9b22a74.zip)。本次为避免与本机授权窗口争用数据目录，新建独立 Worker 数据目录和临时设备凭据。四个会话全部由该 Worker 执行，完成后撤销临时凭据，默认目录配对保留。首次准备 289 个不同摘要的文件（约 258.4 MiB），随后三轮无需再下载。

| 会话报告 | 结果 | 验证内容 |
|---|---|---|
| [boot、world、chat、commands](../.local/lan/isolated/reports/83495c83e03f44cbaeeff9959d350c5d/report.md) | 4 PASS | 主菜单、世界、聊天、命令及新增的[书本确认框实采帧](../.local/lan/isolated/reports/83495c83e03f44cbaeeff9959d350c5d/20261229-120046-27abe2a4/proof/book-confirm.png)，阶段 17–20 完整 |
| [media、gif](../.local/lan/isolated/reports/7b14842a952a480ca76af2dfcd21ed66/report.md) | 2 PASS | 静态图、连续动图采样与再次悬浮 |
| [attachment](../.local/lan/isolated/reports/67f849008bca45e5860b110b523fdd6b/report.md) | PASS | 清缓存后的附件重取 |
| [history](../.local/lan/isolated/reports/01d616c46ff84e259c12f284b992aa95/report.md) | PASS | 历史预览与磁盘恢复 |

两轮的实际成品、嵌入核心库和驱动摘要一致。修复后通过 `Runner.Cli.exe verify --batch 7a32c6375fe34688baea940ffd37a020 --data-dir .local/lan/isolated` 复核，也用旧运行器对脱敏事件、游戏画面和缓存证据做了交叉检查。专服与联机需要在执行机另行确认 EULA，本批没有运行这些用例。

## 首次接入与重启

2026-12-29，在第二台 Windows 11 x64 电脑（RTX 3050 Laptop，1920 × 1080）上运行正式发布的自包含 Worker。主节点使用本项目的 RunnerHost，关闭本机执行，绑定主机局域网 IP。通过临时 HTTPS 分发两个单文件程序，固定证书指纹并核对文件 SHA-256。配对后立即关闭临时分发服务。测试机首次启动前没有应用配置，PATH 中未找到 Java、Git、.NET 或 Gradle，Python 仅有 Windows 执行别名。没有克隆工程、挂载共享盘或安装开发工具。

- [首次启动报告](../.local/lan/controller/reports/76a571f6ee37492f8452ee4d11ffc5e6/report.md)及[实际主菜单帧](../.local/lan/controller/reports/76a571f6ee37492f8452ee4d11ffc5e6/20261229-113418-37a35b67/boot.png)。首次准备 289 个不同摘要的文件，约 258.4 MiB。主节点收到完整证据并判定 PASS，发布版 CLI 和原 Python 主菜单断言分别复核通过。游戏与 Worker 正常退出。
- [第二轮报告](../.local/lan/controller/reports/5227e63148a7401689d2fda3e5e28532/report.md)及[第二轮主菜单帧](../.local/lan/controller/reports/5227e63148a7401689d2fda3e5e28532/20261229-114335-3317a332/boot.png)。主节点进程和执行机 Windows 重启后，使用同一设备凭据、同一计划与制品完成第二次运行。缓存的 503 个文件元数据保持一致，下载量为 0 MiB，游戏和 Worker 均自动退出。两个不同的会话和帧均通过正式版 CLI 及旧运行器主菜单断言。[两轮脱敏报告与事件](../artifacts/validation/ChatImage-20261229-114358-5fb49bb0.zip)不含设备凭据和原始日志。
- 这两轮均只运行 `boot`，未在第二台机器接受专服 EULA。使用当前工程已组装的实际发行包，SHA-256 为 `5330d8ec994c30def6e3b029c414de7ab68616bbf13f047a8c58fb1fb9e5f6aa`，与下文 M3 的隔离源码构建属于不同批次。

# M3–M4 验收记录

2026-12-29，Windows 11 x64，Minecraft 1.20.1、Forge 47.4.32、Java 17。主节点在隔离目录生成并构建了 ChatImage 2.0.0 和完整驱动。为消除独立 Gradle 打包的时间戳差异，第二个主节点复用同一份构建缓存并重新核验输入。两个执行目录互相独立，Worker 启动时清除了开发工具的环境变量，使用现存的本机 ChatImage 工程 EULA 决定，未替用户接受或变更授权。

## 游戏实测

- [本机 full 批次](../.local/m3/controller/reports/batch-f872f09310da4c4291dbfefbebaa21ad/report.md) 和 [独立 Worker 回环 full 批次](../.local/m3/remote/reports/batch-9506a43e763842efb779245bf38c01bc/report.md) 均为 17 PASS、退出 0。分别产生 7 个会话，按用例比较 JSON 的结论、尝试次数和不稳定标识，未发现差异。两批运行编号全部不同。
- 本机证据包合计 25,583,930 字节，回环合计 25,321,286 字节。回环每个会话都重启 Worker，使用持久化凭据与缓存，控制端未参与本机执行。两批均由最终发布的 CLI 重新读取原始收据、清单与文件，独立复核 17 项通过。
- 对外分享可用[本机脱敏报告](../artifacts/validation/ChatImage-20261229-100201-ae111a6e.zip)及[回环脱敏报告](../artifacts/validation/ChatImage-20261229-100206-a3e1a0b2.zip)。每份 17 个条目，含 8 组 JSON 和 Markdown、1 份结构化事件日志。已扫描私有路径、设备号、配对和聊天标记。
- 上述两个完整批次均在同一台物理主机进行。独立 Windows 测试机的结果单列在文首。Linux 尚未验收。原 Python 入口保留。

| 用例 | 本机报告 | 回环报告 | 本轮复核重点 |
|---|---|---|---|
| boot、world、chat、commands | [4 PASS](../.local/m3/controller/reports/1deb7f89de974ffdba81cb7c9cb6afc9/report.md) | [4 PASS](../.local/m3/remote/reports/1b58fd03076e47d2a2bcd4fcda1c55ef/report.md) | 成品与驱动、主菜单、单人世界、聊天、命令响应、输入重置 |
| media、gif | [2 PASS](../.local/m3/controller/reports/cb1f9e1096fa4bf3b1cbccaf8c98a64b/report.md) | [2 PASS](../.local/m3/remote/reports/591d78071f944138aad7084969109d00/report.md) | 图案与水印、4 帧及 16 帧动图连续采样、移开与再次悬浮 |
| attachment | [PASS](../.local/m3/controller/reports/7dcc78f35ca1405d98214a8e57a8f824/report.md) | [PASS](../.local/m3/remote/reports/604b634e416c4d299d0305a8e4e68a65/report.md) | 移走源文件、清空缓存、下载及重新显示 |
| history | [PASS](../.local/m3/controller/reports/9de7c6494c0548d5bfacd963fb808320/report.md) | [PASS](../.local/m3/remote/reports/91b40f70f656414f9a26f612ee026187/report.md) | 图像 A、B、A 的纹理淘汰和磁盘恢复 |
| S01、S02 | [2 PASS](../.local/m3/controller/reports/9ad00b04658347819db09a8179842e85/report.md) | [2 PASS](../.local/m3/remote/reports/540a6bec100d493b93a465a92e6cb804/report.md) | 回环端口归属、状态、正常停服、同一世界和记分板标记。两台逻辑节点分别读回 899226668 和 1032984274 |
| N01–N06 | [6 PASS](../.local/m3/controller/reports/2afd4e11be91495fbd5cf455c9b0c96d/report.md) | [6 PASS](../.local/m3/remote/reports/8b78bd89dd7c46caa78a7c3e0fc668bf/report.md) | 两端同时在线与双向传输。第 7 次传输在发件人离线且移走源文件后才放行下载并播放 |
| R01 | [PASS](../.local/m3/controller/reports/a3050bf77cc84dbead6a1d6665d8a4fe/report.md) | [PASS](../.local/m3/remote/reports/7dde7e818016401dab0c1bf6d25f5167/report.md) | 上传中断、存储后确认前断线、重连、旧草稿和接收端帧 |

## 对照、失败路径与发布

两批共用的 SHA-256 如下。

| 标识 | 摘要 |
|---|---|
| 发布包 | `5b20b31af84d928986d734c523113481a3f9dd72112f1d89ce396b85936c0802` |
| 核心库 | `d6b0a0d014bfb5f209ae4b26384c10b392f525e1c88637e97c9196ba0a2c6f38` |
| 驱动 | `428c5468522221842951f27c604b73f9ee94d24e4e586d55bdb2fcb7b9727278` |

- 对照原版 `incremental.analyze`、`acceptance.case_ids` 和 `exemption`，本机 Git 变更通过 `fast --affected` 选中 17 项，`full` 选中 17 项，`release` 选中 38 项。用例集合与顺序一致。不提供变更来源时，当前程序的 `fast` 保留一键启动基线。
- 两批原始单人现场均经原版主菜单与世界步骤、命令响应、GIF 帧、缓存和附件检查函数交叉复核。C# 素材的编码字节与 Pillow 存在差异。旧报告与旧联机帧另外用于离线兼容性检查，未混作本轮实测。
- 默认发布清单中 19 项缺驱动，另有 `preview`、`R08` 两项不适用。[旧发行包的 release 拦截演练](../.local/controller/reports/batch-a1ab05bce8484c29ae48f1f0154c3d4d/report.md) 使用兼容启动驱动，未启用专服授权，实际为 1 PASS、35 BLOCKED、2 N/A，退出 1。此演练与上述完整驱动的 full 批次分开记录。
- Release 构建无警告、无错误。216 项服务测试和 3 项桌面集成测试通过。Avalonia Headless 与独立 CLI 对照选例、阻塞批次、逐项报告与退出码。Windows 单文件桌面程序启动和关闭实测退出 0。
- 通过真实 HTTPS 回环中断传输、重启主节点和续传，验证撤销、重复提交、迟到结果、错误摘要与混用尝试被拒绝。磁盘不足采用受控容量输入，未填满用户磁盘。单测覆盖取消、队列重启、同批制品漂移、失败后重试成功仍计失败，以及缺失或损坏证据。
- 在独立副本完成 CLI 离线升级、回退和新版本启动失败自动恢复。桌面端核验了更新包暂存和错误摘要处理，没有替换正在使用的桌面程序。自动恢复限于启动初期的失败。
- 未切换原仓库默认测试入口，未把独立新机列为已验收。

## 在本工作区重放

```powershell
$runner = '.\artifacts\win-x64\Cli\Runner.Cli.exe'
& $runner verify --data-dir .local/m3/controller --batch f872f09310da4c4291dbfefbebaa21ad
& $runner verify --data-dir .local/m3/remote --batch 9506a43e763842efb779245bf38c01bc
```

以下为 M2 时点记录，使用当时的旧发行包，保留用于对照。

# M2 Windows x64 启动测试验收记录

2026-12-29，在 Windows 11 x64、NVIDIA GeForce RTX 4070 SUPER 上验证。验收目标为 `forge-1.20`、ChatImage 2.0.0、Minecraft 1.20.1、Forge 47.4.32、Java 17。测试使用隔离实例和驱动读取的游戏帧缓冲。以下路径指向这次工作区中的本机记录，重新构建源码不会生成相同的任务编号。

## 结果

| 场景 | 观察与结论 |
| --- | --- |
| Release 构建与发布 | 14 个项目，构建无警告、无错误。Windows x64 桌面和命令行各输出一个自包含 EXE。启动桌面 EXE 后检测到窗口和数据库，正常关闭，退出 0。 |
| 自动测试 | 130 项库和服务测试、1 项 Avalonia Headless 窗口集成测试通过。无跳过项。 |
| [本机执行](../.local/controller/reports/92858472b7134ed583232a7d16b3d5bb/report.md) | 默认本机 Worker，未打开远程接入。成品启动和 [主菜单帧](../.local/controller/reports/92858472b7134ed583232a7d16b3d5bb/20261229-093229-d4307251/boot.png) 复核均通过。 |
| [回环首次运行](../.local/acceptance/controller/reports/9bc4dfd0f95844faa08c0f8c5b1685e6/report.md) | 主节点禁用本机执行，等待远程接入。新 Worker 经配对领取任务，从主节点获取 289 个不同摘要的文件，约 257.9 MiB，启动和回传通过。 |
| [回环重启复用](../.local/acceptance/controller/reports/4cc61d38b7534ce3985f3e88ae5c65c5/report.md) | 两端均重新启动，沿用主节点证书和 Worker 设备凭据，无需再次配对。缺失 0 个文件，文件数量和最近写入时间不变。[新会话主菜单帧](../.local/acceptance/controller/reports/4cc61d38b7534ce3985f3e88ae5c65c5/20261229-093327-95da4e07/boot.png) 复核通过。 |
| 独立复核 | 三个会话均通过 CLI 的 `verify`。另用旧版 `clients.forge.runtime_marker` 及 `validate_steps` 逐份核对脱敏事件和真实 PNG，三项均通过。 |
| [完整覆盖](../.local/controller/reports/check-180f8c0e0cc24652b1eb5f64b3f2a979/report.md) | `check --mode full` 得到 1 PASS、16 NOT_RUN，按预期退出 1。只读计划默认 fast 为 1 项，full 为 17 项 7 组，release 为 17 项 11 组。 |
| 失败路径 | 测试覆盖错误指纹、过期和重用配对码、撤销在线节点、未允许客户端任务、资源不足、下载中断、坏缓存、越界与链接、丢帧、错误摘要、跨轮证据、重复结果、失联和取消。另用真实 Java 客户端检查取消后本轮进程退出。 |

## 制品对应关系

| 文件或标识 | SHA-256 |
| --- | --- |
| ChatImage-2.0.0+1.20.1+forge.jar | `0b4020bc90471fe66d807620dc7a500755a038fd7addd29786d25a060a03db8b` |
| ChatImageCode | `73942b66b9f9789355931cc52dba51f88275b9d49552f8ba42082bcf50851e4a` |
| 独立驱动 | `2b6b37c09272a8aa88f8edf58fcc754eef506d96840b27e81773fa40ffd92d6a` |
| 运行时锁 | `69fdedb6e101a454d6c5a277cac6e54bd7323f6a2b92bd114e599bbd8f5eed8c` |

当前发布包缺少新版聊天测试引用的配置字段。构建端使用[兼容的启动订阅器](../src/Runner.Build/ChatImageSmoke.java)，保留原发行包校验、主菜单渲染等待和实际帧采集。该驱动只验证启动。[旧版基线](../tests/Fixtures/boot/baseline.json)对应另一份发布包和驱动，仅用于回放和负例测试，未用于这三轮实跑。

## 验收边界

- [回环复测脚本](../tools/Test-RemoteBoot.ps1) 使用独立进程、独立数据目录和收窄后的 Worker 环境变量。宿主系统仍有开发工具和原仓库。未在第二台干净电脑上验证局域网、Windows 防火墙或不同显卡。
- 主节点依赖已准备好的 [Forge 分发目录、Gradle 缓存与 Zulu JDK](../src/Runner.Minecraft/README.md)。目前不支持从零生成整个 ChatImage 发布矩阵。
- 其他单人、专服、联机测试和其他平台尚未迁移。未代用户同意 EULA，未启动专服，未修改原项目的默认入口。运行器的自更新、回退和全部管理页面仍在后续计划中。
