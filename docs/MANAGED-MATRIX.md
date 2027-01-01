# 托管兼容矩阵的范围和证据

本页适用于 Runner.Cli.exe 的 `plan --csv` 和 `catalog-import`。这两条命令均不连接节点、签名、提交任务或启动 Minecraft。安装清单仅用于选取文件，绝不执行旧测试脚本。命令示例从 Runner 项目根目录运行。

## 全表只读核对

```powershell
$r = '.\artifacts\win-x64\Cli\Runner.Cli.exe'
$p = '..\ChatImage'
$csv = "$p\docs\ChatImage-Compatibility-Plan.csv"
$manifest = "$p\tests\.local\compat-fix-1230\distribution\ChatImage-2.0.0-builds.json"
$history = @('--csv',$csv,'--manifest',$manifest,
    '--history',"$p\outputs\compat-run-20261229-2125\coverage.json",
    '--history',"$p\outputs\compat-v1-20261230\summary.json",
    '--history',"$p\outputs\compat-v1-20261230\retest\summary.json",
    '--k16-final',"$p\outputs\k16-dual-20261230\final-546d554b\summary.json")
$scope = & $r plan @history | ConvertFrom-Json
$scope | Select-Object environments,total,counts,pending,additionalPrerequisites,driverCounts,expandedDriverCounts
$scope.decisions | Where-Object decision -in 'HOLD','REVIEW_REQUIRED','PARTIAL','TARGET_CHANGED'
```

使用当前原表，保留所有同版本客户端引用。曾按某批 K16 选择裁剪过 client_refs 的目录仅适合该批次。每项依次按身份、运行版本、构建、部署、目标、适用用例和实际加载成品判断。完整报告中 `item` 显示本次提供的发行清单，`sources[].products` 显示每次历史实际成品，顺序与 `item.jars` 对应。两者不能混写。

| 字段 | 如何使用 |
| --- | --- |
| counts | 全部独立分项的历史决策。PLAN_BLOCKED 包括计划行受阻和所引用客户端受阻。ARTIFACT_BLOCKED 表示成品检查不合格 |
| pending | 待核对和待测分项合计，包含 REVIEW_REQUIRED，不能当成已经确认需全部重跑的数量 |
| additionalPrerequisites | 真实执行还需在本轮稳定通过的专服前置，按部署去重。旧收据不授权新会话 |
| driverCounts | 对 pending 分类。NOT_IMPLEMENTED 表示缺少对应的托管实现。NOT_INSTALLED 表示有实现但尚未从本次提供的匹配托管目录核实资源。未传 --catalog 时不推测机器安装状态 |
| expandedDriverCounts | 含专服前置的相同分类。传入基于同一 CSV 和成品的新 --catalog 可识别 INVENTORY_ONLY。该项仍需本地预检和游戏证据 |

可传多份明确选取的 `--history <reports/matrix-.../summary.json>`。拒绝无法识别的报告和重复路径。当前支持以下复核级别。

- `VERIFIED` 用于与当前目标完全相同的原矩阵分项。旧版检查冻结计划、流水和原收据，本机驱动另核对既有证据文件，旧远端只限当时回传的收据。内置 Forge 旧断点需要另行复核。托管历史检查原报告、流水、收据、归档和完成事件的重放计数。此命令不会再次运行 Python 画面重放。对原票据执行 `verify` 可以独立重放。
- `HISTORICAL` 单列已核对的历史结果。显式指定的 `--k16-final` 为每个纯插件 K16 组合单独固定已接受的客户端成品，仅在同一插件 SHA 下保留。48 组旧审计检查两个世界、各次方向、分块、源与缓存摘要、帧索引和周期、握手、两个断点和退出，14 组旧矩阵检查断点收据，7 组托管历史另核对完成事件和归档。此举不把其他分支或更新成品算成已测。要比较另一套客户端目标，应移除这个固定索引并按精确矩阵和新清单做比较。
- v1 专服汇总必须与同目录的原始 `evidence.zip` 同时存在。核对冻结计划、目标部署、成品、收据 SHA、两轮启动进程、世界存档、版本、协议、信号和退出。旧版未保存的原始监听器、频道事件、类加载轨迹不能补造。这些结果只限对应的历史专服分项，无法抵扣 K14 三组、单人或联机。NCR 的 `preventsChatReports` 缺失保留 PARTIAL。
- `coverage.json` 仅提供逐项线索。缺少足够收据的标作 REVIEW_REQUIRED。当前尚未导入所有历史手工图形记录、独立协议结果和旧版补测专用格式。NOT_RUN 表示本次提供且可读的证据中没有匹配项。其他资料可能仍需复核。
- 不稳定、部分、环境变化和成品变化分别保留。HOLD 表示原证明无法核验，自动选例不会重跑明确保留的已完成 K16。存在 HOLD 或 ARTIFACT_BLOCKED 时返回 1，禁止写出残缺计划。解析或参数错误返回 2。退出 0 只代表选例结束。

若需保留核对结果，可附加 `--output <新文件>` 写 v2 计划。只允许新文件。计划的 `products` 绑定当前可执行集及其前置需要的全部文件名和 SHA-256，`csvSha256` 绑定原 CSV。一个新计划中的同名文件使用同一目标摘要。多个历史版本可分别保留。存在 REVIEW_REQUIRED 或未实现的驱动时先核对覆盖缺口，勿当成最终执行清单。严格模式拒绝静态受阻的整批提交。

## 正式离线导入

由主节点在确认允许的可信来源上操作。需要现有本机安装盘点 `inventory.json`、当前 CSV、目标发行清单及完整成品。Fabric 导入还需已有 `matrix-drivers.json` 文件锁，及经独立核实 SHA-256 的旧托管目录，后者只供提取已锁定的 Python、Pillow 和 psutil。不会执行旧驱动、读取账户或拷贝 EULA。

```powershell
$pack = '.\.local\matrix-pack'
& $r catalog-import --csv $csv --manifest $manifest --inventory "$pack\inventory.json" --plan $plan --output $newDirectory `
    --observer "$p\tests\.local\compat-2125\hybrid\HyObserver.jar" `
    --client-lock "$pack\matrix-drivers.json" --runtime-catalog $trustedCatalog --runtime-sha256 $trustedDigest
```

`$plan` 指向前一步经核对的计划。输出采用尚不存在的本机目录。仅专服计划可省略客户端三个参数。旧版共享观察器已装在各分支时可省略 --observer。导入会写入新 catalog.json、matrix.csv、release.json、产品、按 SHA-256 去重的 objects 和 import.json。缺少部分驱动或资料时保留精确编号与限制，返回 1。清单有冲突或输入验证错误返回 2。导入不会自动放行任何新增资源。分发按[原资源审核流程](UNATTENDED.md)逐摘要决定，已有已签名目录保持原状。新嵌入适配器需要新签名和相同版本的 Worker。旧 K16 适配器字节和摘要保留供原票据 verify。

### 实现和限制

- L3 使用已有 C# 专服探针。支持原生单装、共装、K14 三组及纯插件 K15。混合服的模组单装、双装、插件单装 K15 分别绑定。七个旧 Forge Arclight 的插件单装单独使用 arclight-plugin.lock.json，原双装和模组单装仍用原收据契约。锁定的 HyObserver 与其他七组使用相同摘要。FeudalKings 全局频道残留保持 PARTIAL。
- 两组 K14 和 server 即使使用相同文件也有不同任务身份。K14 运行三个独立世界，复核三份原始收据与汇总。混合 K16 只依赖插件单装，模组联机要求模组专服，K18 要求模组单装和双装。K13 没有服务端 V2 实现。
- Fabric 0.20.1 的 V01–V30 单人基线使用已有版本观察器。V08、V09、V10 的 K01 使用单独的产品无关观察器，分别启动 G1/G2/G3。验证真实聊天绑定、计数及 V09 实际头像绘制。单人基线验证新世界、聊天与继续输入、HTTP 原始字节、悬浮请求次数和真实帧。双种 GIF 仍要求至少两轮有序播放、300 ms 采样间隔和 1200 ms 停帧上限。控制器按原始事件、命令、缓存、帧及目标模组状态重放。
- 纯插件 Paper、Leaves K16 继续使用原 `ImportK16.py` 的独立托管目录。当前 catalog-import 不把旧 K16 运行环境移植到混合服，也不合并多个托管目录。其他原生 L2、原生及混合服 L4、剩余 K01、K02–K06、K08–K13、K17 和 K18 的专用功能仍需开发。旧 v1 注册能力和基础用例不能替代这些托管驱动。
- 本版新增实现只做离线回归，未据此新增任何 Minecraft 游戏通过结论。
