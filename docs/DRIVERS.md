# 兼容矩阵的本机驱动

当前托管入口的版本、独立对照组、导入命令和未实现范围见[全表核对与托管导入](MANAGED-MATRIX.md)。下文登记方式用于旧式本机运行，不能代替新版驱动验收。

## 内置 K16 适配器

[导入器](../tools/ImportK16.py) 在主机一次性迁移已有安装，按计划导出独立资源库。程序内嵌 [驱动](../tools/k16/driver.py)、[客户端与传输](../tools/k16/session.py)、[回环服务端](../tools/k16/server.py)、[事件检查](../tools/k16/network_evidence.py) 和 [控制器重放](../tools/k16/replay.py)。Java 观察器以构建产物导入，未包含通用的重新编译链。先验证资源、JDK 和解释器，再检查回环监听、插件独占频道、两端 WELCOME 和普通聊天。启动验证不能抵扣游戏通过。

新部署见[资源与信任方式](UNATTENDED.md)。下文的本机登记适配器继续作为兼容入口，不需要在新计划中执行旧 suite.py、补丁脚本或队列。


控制端和执行端用同一份 CSV 与发行清单展开分项。每台执行机可用 `--drivers <JSON>` 登记自己的驱动。驱动只在登记它的机器上运行。控制端没有对应程序也能复核收据。没有驱动、成品不符、缺少授权的分项保留为未覆盖。

## 导入已安装的 K16 双客户端套件

已有 ChatImage 2.0.0 本机测试环境时，可用下列命令登记 Fabric 和 Forge、NeoForge 的纯插件分支。注册只读取文件和计算摘要，不启动游戏，不覆盖现有登记文件。

```powershell
$project = '..\ChatImage'
$manifest = "$project\tests\.local\compat-fix-1230\distribution\ChatImage-2.0.0-builds.json"
python -I -B -X utf8 .\tools\MatrixK16.py register --project $project --manifest $manifest --output .\.local\k16-drivers.json
```

用 `--ids L05,P05` 缩小登记范围。默认发行清单位于 `ChatImage-jar/ChatImage-2.0.0-builds.json`，默认计划是 `docs/ChatImage-Compatibility-Plan.csv`。使用其他文件时，登记命令与矩阵命令的 `--manifest`、`--csv` 应指向同一批输入。登记程序按清单版本、文件名和 SHA-256 锁定发行目录中的实际 JAR。

运行矩阵时将 `--drivers .\.local\k16-drivers.json` 加在实际执行游戏的主机或 Worker 命令中。只在可信环境中登记。需要有图形桌面、足够的内存、客户端与专服及联机许可，以及 ChatImage 工程已有的本机专服授权。Python 环境须已安装 Pillow、psutil 和套件所需依赖。

这个适配器面向现有 2.0.0 套件的磁盘布局，使用工程下列输入。

- 驱动按 CSV 中的 `client_refs` 以及本机已安装的观察器生成支持分支，启动时在内存中提供给原有安装模块。无需原队列的待测列表。也可用 `--index <路径>` 提供 JSON 数组，每项含 `id` 和 `client`，例如 `[{"id":"P10","client":"V08"}]`。旧 Forge、NeoForge 安装模块还会验证完整构建索引的 17 个客户端和 28 个分支，节点只预装部分环境时可用完整索引登记，再用 `--ids` 缩小运行范围。
- `outputs/compat-run-20261229-2125/snapshot.json`、原成品目录及套件自带的构建输入仅用于复核观察器和已有安装。运行实例从指定发行目录安装客户端，游戏内再次比对实际加载的 SHA-256。会话的 `matrix_release` 分开记录观察器的编译期输入和本轮成品，重放检查本轮实际文件。旧 K15 核心环境要求锁定的 Bukkit 插件摘要不变。插件变更或缺少受支持的驱动时该分支不会登记。
- `tests/.local/cluster-fabric-1230/` 和 `tests/.local/cluster-forge-1230/` 中的 `suite.py`、实机观察器与客户端安装，以及对应 JDK、游戏缓存、`tests/.local/compat-2125/` 的已校验 K15 核心、插件和场景代码。每台节点单独预配并生成登记文件。重新安装、更换套件或成品后需另建登记文件和批次。

每次按新租约创建隔离目录，直接启动全新的 N01–N05 与 R01 两组会话，在同一台执行机使用独立客户端 A、B 和回环专服。套件复核原始帧、监听频道、玩家名单、事件序列、缓存字节与退出状态。主节点另外核对两组世界 UUID、收发方向、6+2 次传输的源文件和接收缓存摘要、播放循环、握手、停服及端口释放。程序不会调用旧队列、读取待分配信号或复用旧会话。纯插件 K16 不覆盖 K17、混合服或第三方客户端交互。

## 导入 Fabric 单人基线

在同一命令中加 `--with-single` 可同时登记 Fabric 单人基线，或者用 `--single-only` 单独导入。下例只登记需要的服务器和客户端。

```powershell
python -I -B -X utf8 .\tools\MatrixK16.py register --project $project --manifest $manifest --output .\.local\game-drivers.json --with-single --ids V03,V09,V26,L05
```

[Fabric 适配器](../tools/MatrixFabric.py) 使用工程的 `tests/.local/compat-2125/history/cross`、`compat-next-1230/l2` 中已有的运行清单与 Java 游戏内观察器。V09 读取同一缓存的 `history/single` 观察器和 `forge-dist/client-1.20.1-47.4.32` 中的原版游戏文件。还需要选版缓存、Fabric API、本机依赖和用户目录 `.jdks` 中对应的 Zulu Java 17、21 或 25。

每次新建独立存档，只安装对应成品、Fabric API 与观察器。驱动核对绑定键打开聊天、发言次数和继续输入，对本地回环 HTTP 服务上的 PNG、4 帧 GIF 和 16 帧 GIF 逐一验证首次悬浮取图、请求次数、缓存原始字节及游戏内截图和播放顺序，退出后还核对存档与崩溃目录。该结果只计入 `single`，单装基线不会抵扣 K01 或其他第三方组合。

## 登记 K01 三组对照

给登记命令加 `--with-history` 可为 V08、V09、V10 尝试构建 K01 所需的独立观察器。需要已有的 Fabric Loom、TinyRemapper、JDK 17、测试观察器源码和对应的第三方模组缓存。观察器存放在与登记文件同名的 `.history` 目录中。编译时会检查观察器不引用 ChatImage 类，以便在只装第三方模组时独立运行。

同一节点依次创建三个隔离客户端，按实际绑定键打开聊天界面，核对普通消息、继续输入、重复计数、声明的模组版本与配置。V09 还需确认头像已绘制。K01 不验收 K08 的搜索、跨世界历史恢复和悬浮取证。缺少观察手段的分项仍需单独实现。

## 接入其他驱动

驱动是受信任的本机可执行代码，拥有运行账号权限。文件锁与摘要可防止误用其他版本，无法把任意程序变成安全沙箱。只登记经过检查的本机程序和依赖，并由驱动自行校验实际游戏、加载器、测试模组和配置。使用 `Get-FileHash -Algorithm SHA256` 计算文件摘要并转为小写。登记文件示意如下，需换成分项要求的文件及真实摘要。

```json
{
  "version": 1,
  "drivers": [
    {
      "items": ["V03.K01.V03"],
      "executable": { "path": "tools/GameDriver.exe", "sha256": "<64 位小写摘要>" },
      "inputs": {
        "ChatImage-2.0.0+1.19+fabric.jar": {
          "path": "jars/ChatImage-2.0.0+1.19+fabric.jar",
          "sha256": "<成品摘要>"
        },
        "observer": { "path": "tools/observer.jar", "sha256": "<观察器摘要>" }
      },
      "timeoutSeconds": 1800
    }
  ]
}
```

- `items` 逐项列出矩阵预览中的编号，禁止重复登记。路径为本机绝对路径或相对于登记文件的路径。`inputs` 必须用实际文件名登记该分项的每个成品，也可按自定义名称登记其他依赖。缺失和摘要错误只影响相应登记项。指纹包括版本、程序、脚本及按名称排序的依赖摘要。登记路径和键顺序对指纹无影响。
- 原生程序的唯一参数是本轮 `request.json` 的绝对路径。Python 驱动将 `executable` 指向解释器，额外填写与其同结构的 `pythonScript`。Runner 固定使用 `-I -B -X utf8`，随后传入脚本路径和请求路径。计划和网络消息不能提供可执行文件或启动参数。
- `timeoutSeconds` 可省略，默认 1800，允许 1–86400。矩阵单项时限也生效。进程由 Windows 作业对象管理。取消、超时和父进程退出时关闭驱动及其子进程。

## 请求与收据

工作目录为执行机数据目录中的 `instances/driver-<challenge>/`。请求包含 `binding`、`item` 和 `inputs`。其中 `item` 是包含 MC 版本、构建、客户端、安装方式、成品、断言及对照组的分项，`inputs` 为本机文件路径表。程序应在工作目录内完成所有对照、停止全部游戏进程，并以退出码 0 交付不超过 256 KiB 的 UTF-8 `receipt.json`。失败返回非零。输出保存在执行机的 `stdout.log` 和 `stderr.log`，各保留开头 8 MiB。收据和摘要由控制端归档，原始证据保留在执行机。

| 字段 | 校验规则 |
| --- | --- |
| `binding` | 原样回传请求中的对象。包含任务编号、分项摘要、本次随机 challenge 与本机驱动指纹 |
| `jarHashes` | 实际加载的成品摘要，顺序与 `item.jarHashes` 相同 |
| `status` | 仅允许 `PASS` 和 `PARTIAL`。后者要求已有部分有效断言，其他项有缺口 |
| `checks` 和 `controls` | 只列出已实测并复核通过的检查和对照组，不得重复。通过要求完整覆盖 `item.checks`、`item.controls` |
| `evidence` | 必须包含 `environment`、`events`、`exit` 和每个已完成检查及对照组的同名键。L2 和 L4 另需 `frame`。每个值均为 `{"file":"相对文件路径","sha256":"小写摘要"}` |
| `sessions` | 仅 K16 提供。参照 [适配器](../tools/MatrixK16.py) 的 `run_session` 和 [校验器](../src/Runner.Services/Compatibility/MatrixDriverReceipt.cs)。另需 `verified-N05`，完成重连时还需 `verified-R01` 证据 |

证据路径使用工作目录内以 `/` 分隔的相对路径，限英文字母、数字和 `_+-.`，每段不能以点开头或结尾。禁止链接和上级目录。Worker 核对非空文件与 SHA-256，解码图形样本 PNG，控制端复核收据结构、分项范围与摘要。不同对照组应各有独立证据。自定义驱动负责实施用例规定的语义断言，不能仅凭模组已安装或消息已出现返回通过。

## 离线自检

下面的测试使用临时目录和测试数据，无需启动 Minecraft。第一条检查发行选择、分支发现和客户端安装摘要。第二条检查登记指纹、进程树清理、证据完整性及 K16 反例。进程相关测试需要 Windows 与 PATH 中可用的 Python。

```powershell
python -I -B -X utf8 tests/test_matrix_drivers.py
dotnet test tests/Runner.Tests/Runner.Tests.csproj --filter FullyQualifiedName~MatrixDriverTests
```
