# 托管专项的离线开发与接续

以下步骤在 Runner 项目根目录进行。只允许导入可信本机资源，所有输出指定新目录。不得用驱动构建、素材检查和模型化的反例替代 Minecraft 实测。旧版资料与原目录应原样保留。

## 选择成品

使用正式导入器按工作区报告校验已选修复摘要，已有未变分支继续使用指定发行清单。示例在 PowerShell 7 下运行，使用本机受信 Python 3.10 以上、Pillow 和 psutil。

```powershell
$p = '..\ChatImage'
$r = '.\artifacts\win-x64\Cli\Runner.Cli.exe'
$base = "$p\tests\.local\compat-fix-1230\distribution\ChatImage-2.0.0-builds.json"
$k16 = "$p\outputs\k16-dual-20261230\final-546d554b\summary.json"
$source = @('--select-release','--project',$p,'--manifest',$base,'--adopt-fixes',$k16,'--reports-root',"$p\tests\.local\reports")
python -I -B -X utf8 tools/ImportK16.py @source --read-only
```

`--adopt-fixes` 只提取最终索引中相对原成品有变化的客户端 SHA-256 和该批 Bukkit 摘要。当前索引对应 V31、V33、V34、V35、V37、V44、V46，V33/V34 共用一个文件。可用 `--artifacts` 添加或单独指定 V 编号到小写摘要的映射，或使用 `--patch` 指定兼容的发行清单。只从原清单、补丁清单和完整校验的工作区构建报告中匹配目标，不接受未完成构建。将 `--read-only` 换为 `--output <新目录>` 生成完整 release.json、selection.json 和对应成品。未执行任何游戏。

## 范围核对

```powershell
$csv = "$p\docs\ChatImage-Compatibility-Plan.csv"
$h = "$p\outputs\compat-run-20261229-2125"
$compare = @('--csv',$csv,'--manifest',$manifest,
    '--history',"$h\coverage.json",'--history',"$h\network\review.json",
    '--history',"$h\neo\index.json",
    '--history',"$p\outputs\compat-v1-20261230\summary.json",
    '--history',"$p\outputs\compat-v1-20261230\retest\summary.json",
    '--k16-final',$k16)
$view = & $r plan @compare | ConvertFrom-Json
$view | Select-Object counts,pending,additionalPrerequisites,driverCounts,expandedDriverCounts
$view.decisions | Where-Object driver -Like 'NOT_IMPLEMENTED *' | Select-Object driver
```

`$manifest` 取已核对的新发行清单路径。历史图形索引读取旧原始记录，按来源核对 V09 原生、V16A/V41A/V50A 各三项。检查核心、类加载器、客户端、插件、传输次数和方向、源与缓存原始字节、帧清单、播放指标、握手与退出。K16 需 N05 和独立 R01，K18 需同一客户端摘要的模组单装与双装。V16A 双装首轮采样失败保留，不得宣称稳定。历史摘要匹配只记 HISTORICAL，SHA-256 变化记 TARGET_CHANGED。旧版报告没有保存的字段不可补造。历史归并不启动 Python、游戏或节点。

可加 `--output <新文件>` 生成待核对的 v2 计划。REVIEW_REQUIRED 仍需复核，不代表自动授权重跑。缺少具体驱动、合法安装、资源许可或历史证据的完整批次保持暂停。无匹配目录时 NOT_INSTALLED 表示尚未确认安装。为避免混入过期 client_refs，仅对相同原表和发行清单生成的新目录使用 `--catalog`。

## 开发工具及导入边界

- `tools/BuildControls.py` 按受信 Java 输入和锁定的 Loom、TinyRemapper、JDK 构建独立的 Chat Patches K01，以及 V23 Mod Menu、V24 Sodium、V25 Iris/Sodium 控制观察器。参数为 `--project <ChatImage> --client-lock <matrix-drivers.json> --output <新目录>`。使用新目录下的 matrix-drivers.json 接续。旧版登记文件中的 Python 脚本绝不启动。V03 缺 Cloth Config，V13/V15/V17 的旧 YACL 与实际运行版本冲突，其他依赖变体必须另列。
- `tools/BuildHistoryControls.py` 在上述清单的基础上添加 V09 K08。随后用 `tools/BuildControls.py --history` 编译经过核验的 V06/V07、V11–V22 搜索、清空、重启、重排与 A/B/A 观察器。V02–V05 未发现相同搜索控件，不能自动豁免。
- `tools/BuildPartner.py` 和 `tools/BuildLegacyClient.py` 构建聊天插件观察器。锁定输入包括本机历史 Java 源、Mojang 命名 API、Forge 映射、客户端库及测试驱动。1.20.1 的历史收据没有独立进服帧，新观察器逐次采集。游戏版本与加载器按现场校验。
- `tools/BuildNcrControls.py` 构建独立 G2 文字客户端，产物不得包含 ChatImage 类引用。状态字段、消息转换分别判定，不验证在线签名。V04 和 V37 的原始配置要求客户端也安装 NCR，不能在服务端单装计划中自行取消该要求。
- `tools/BuildStyle.py` 为 Styled Chat 编译目标单装与带图观察器。按客户端精确版本校验分段、两个图片位置、两次开关、颜色与点击目标。只接受目标真实产生的分段，不用 tellraw 代替。
- `tools/observers/NeutralV25` 为本轮自制的中性最终着色通道，预设固定，不改写材质和颜色。ZIP 为 8b7e4c4a66d3e841d8a6ab1e1c815bdd1c6b68112682050e73f27582b6d39220。必须核实分发许可。不能用 V41 的历史光影结果认可 V25。

双端依赖由正式的 `python -I -B -X utf8 tools/ImportK16.py --network-inputs --project <ChatImage> --plan <v2> --client-lock <完整客户端锁> --output <新目录>` 读取。它按当前完整 CSV、精确 MC/加载器与观察器版本进行选择。返回 1 时将未安装项记录在 network.json 的 missing 中，不加载相邻版本。将 `--network-bundle <network.json> --network-sha256 <上一步摘要>` 传给 [catalog-import](MANAGED-MATRIX.md)，使用已审核来源；L2 和原生专服仍用原导入参数。资源审核、签名、发现、预检、提交和原始重放均通过 [UNATTENDED.md](UNATTENDED.md) 的托管命令。不得自动把新目录授权扩展到新资源，也不要在有能力缺口时提交部分计划。

## 证据和限制

- 真实会话仍由单个节点启动独立回环专服与两个图形客户端。原生 network 和混合 network 使用模组。混合 K16 单装插件，执行 N01–N05 和独立 R01。K18 分别执行模组和双装，要求只有模组响应、插件自停、无重复握手、消息、GET 或图像。观察器按各 MC 与加载器精确匹配，能导入 Java 驱动仍不保证实机运行。
- P11 两种加载器、P25 和 L25 有独立前缀与无频道观察器。EssentialsX 在保留链接权限的隔离配置下测试；SweetChat 的 HTTP 转换规则单独关闭，Leaves 内建协议分别测试开关。V41A 的两种 K17 提供方使用 TrChat 2.5.2 和 PlaceholderAPI 2.12.3，关闭 shareUrl 与 glowIP，检查拒绝、恢复和前缀。这些配置不替代其他权限和默认配置的历史限制。
- 测试程序只提交真实观察所得的收据和帧。G1/G2/G3 的图形对照、K14 三组、混合服分项彼此独立。控制器重放需原始环境的脚本、原始 PNG、事件、输入、缓存和精确版本。NOT_IMPLEMENTED、NOT_INSTALLED、PREPARED 和 LAUNCH_VERIFIED 均不是游戏通过。
