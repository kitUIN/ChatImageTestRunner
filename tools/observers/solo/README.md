# Forge 与 NeoForge 原生单人观察器

此目录提供 ChatImage 2.0.1 的单人驱动模板与 [20 个构建锁](sources.json)。[BuildNativeSolo.py](../../BuildNativeSolo.py) 在 Windows x64 上从已核对的离线客户端安装生成独立驱动。构建器不启动 Minecraft，不签发目录，也不修改历史实例。

## 准备与导入

1. 用同一份冻结 CSV 和当前成品生成原生网络客户端清单，见 [MANAGED-DRIVERS.md](../../../docs/MANAGED-DRIVERS.md)。输入包含原生客户端、Java、资源和依赖。每台节点保留独立授权。
2. 编译机需要本机已安装的 Azul JDK 17、21、25，路径位于用户目录的 .jdks 下。旧 Forge 需要 Gradle 缓存中的带名编译库、ForgeAutoRenamingTool 1.0.6 及项目隔离构建的映射，按锁文件核对摘要。运行端 JDK 仍按精确安装执行，Forge 1.16.5 的观察器以 Java 8 为目标。V33 用 1.18.2 编译映射，建世界使用 1.18.1 实际运行库的 RegistryHolder 和 Properties 方法签名，游戏运行仍必须使用 Forge 1.18.1 的 39.1.0 安装。
3. 在 Runner 根目录使用新输出目录。变量 $network 指向已审查的 network.json，$expected 为预先确认的输入清单 SHA-256。

~~~powershell
python -I -B -X utf8 tools/BuildNativeSolo.py --project ..\ChatImage --bundle $network --sha256 $expected --output .local/solo-inputs --jobs 4
~~~

4. 查看返回的 installed 和 missing。用生成的新 network.json 与对应新摘要分别作为 catalog-import 的 --network-bundle 和 --network-sha256。原网络 profile 与 Vxx.single.Vxx 独立存放，两者不共用观察器。不要写入或修补 objects 里的文件，同卷输入可能是硬链接。缺少运行库、版本不符、编译失败的分支保留缺口。

## 验收边界

单人观察器在本次游戏内创建独立的未公开创造世界，通过聊天绑定和真实输入发送消息，旁路观察本地连接上的出站聊天包。图片、动图只在实际命中时请求。游戏内采集主菜单、新世界、聊天内容、悬浮移出与移回、连续 PNG 和时间表。归档由主机重放，复核本轮成品摘要、运行版本、原始数据与缓存、帧标记及连续播放。仅适用于 boot、world、chat、media、gif。离线编译、预检和启动验证均不计入游戏通过。

聚焦回归可在 Runner 根目录运行。

~~~powershell
python -B -X utf8 -m unittest discover -s tests -p test_native_solo.py -v
dotnet test tests/Runner.Tests/Runner.Tests.csproj -c Release --filter "FullyQualifiedName~NativeSoloTests|FullyQualifiedName~ManagedCatalogTests"
~~~
