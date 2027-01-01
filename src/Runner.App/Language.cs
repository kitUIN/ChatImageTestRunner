namespace Runner.App;

internal static class Language
{
    public static void Apply(bool english)
    {
        var resources = Avalonia.Application.Current!.Resources;
        resources["UILanguage"] = english ? "简体中文" : "English";
        resources["UIGitChanges"] = english ? "Load Git changes" : "读取 Git 变更";
        resources["UIIntro"] = english ? "Choose a role for this computer. You can switch roles in Settings." : "选择这台电脑的角色。稍后可在设置中切换。";
        resources["UIController"] = english ? "Controller" : "主节点  Controller";
        resources["UIIntroControl"] = english ? "Select a project, run tests locally or remotely and review reports." : "选择项目、安排测试并查看报告。默认在本机执行。";
        resources["UIWorker"] = english ? "Worker" : "子节点  Worker";
        resources["UIIntroWorker"] = english ? "Pair with a controller to prepare the runtime and run approved tests." : "与主节点配对，自动准备环境并运行已允许的测试。";
        resources["UIOverview"] = english ? "Home" : "主页";
        resources["UINodes"] = english ? "Workers" : "节点管理";
        resources["UIJobs"] = english ? "Queue" : "任务队列";
        resources["UIHistory"] = english ? "Execution history" : "执行历史";
        resources["UIStorage"] = english ? "Resources" : "资源管理";
        resources["UILogs"] = english ? "Logs" : "运行日志";
        resources["UISettings"] = english ? "Settings" : "设置";
        resources["UIBoot"] = english ? "Client boot test" : "客户端启动测试";
        resources["UIProject"] = english ? "ChatImage project root" : "ChatImage 项目根目录";
        resources["UIBrowse"] = english ? "Browse" : "选择项目";
        resources["UIQueue"] = english ? "Run test" : "启动测试";
        resources["UILocal"] = english ? "Run tests on this computer" : "参与本机测试";
        resources["UILocalInfo"] = english ? "When off, only connected workers receive new jobs." : "关闭后只向已连接的 Worker 分配新任务。";
        resources["UIOn"] = english ? "On" : "开";
        resources["UIOff"] = english ? "Off" : "关";
        resources["UIPairHeading"] = english ? "Connect to a controller" : "连接主节点";
        resources["UIPairInfo"] = english ? "Verify the SHA-256 fingerprint with the operator. Only pair with a trusted controller because it can supply executable test mods." : "请向主节点管理者核对 SHA-256 指纹。仅连接受信任的主节点，它可以下发并执行测试模组。";
        resources["UIFingerprint"] = english ? "Controller certificate SHA-256 fingerprint" : "主节点证书 SHA-256 指纹";
        resources["UIName"] = english ? "Device name" : "设备名称";
        resources["UICode"] = english ? "Pairing code" : "一次性配对码";
        resources["UIPair"] = english ? "Pair and connect" : "配对并连接";
        resources["UIStop"] = english ? "Stop current job" : "停止当前任务";
        resources["UIChangeRemote"] = english ? "Change controller" : "更换主节点";
        resources["UIAccept"] = english ? "Accept new jobs" : "接收新任务";
        resources["UIPauseInfo"] = english ? "Turn off to pause new jobs. The current job continues." : "关闭可暂停接单，正在运行的任务会继续。";
        resources["UIMemory"] = english ? "Memory limit (MiB)" : "内存上限 (MiB)";
        resources["UIMemoryInfo"] = english ? "Minimum MiB · Single player 3,072 / server 2,048 / multiplayer 5,632" : "最低需求 · 单人 3,072 / 专服 2,048 / 联机 5,632 MiB";
        resources["UIRecent"] = english ? "Recent jobs" : "最近任务";
        resources["UIEmptyJobs"] = english ? "No matching jobs." : "暂无符合条件的任务。";
        resources["UICancel"] = english ? "Cancel job" : "取消任务";
        resources["UIReport"] = english ? "Report" : "报告";
        resources["UIEvidence"] = english ? "Evidence" : "证据";
        resources["UIAccess"] = english ? "Remote access" : "远程接入";
        resources["UIBindInfo"] = english ? "Choose this PC’s LAN address or enter an HTTPS binding. 127.0.0.1 only accepts local connections." : "选择这台电脑的局域网地址，或填写 HTTPS 监听地址。127.0.0.1 仅允许本机连接。";
        resources["UIEnable"] = english ? "Enable remote access" : "启用远程接入";
        resources["UIAddress"] = english ? "Controller address" : "连接地址";
        resources["UICopyInvite"] = english ? "Copy address with fingerprint" : "复制地址和指纹";
        resources["UILifetime"] = english ? "Single-use code · valid for 5 minutes" : "一次性配对码 · 5 分钟内有效";
        resources["UIAdd"] = english ? "Add worker" : "添加 Worker";
        resources["UIDisable"] = english ? "Stop listening" : "关闭远程接入";
        resources["UIDevices"] = english ? "Paired devices" : "已配对的设备";
        resources["UINoDevices"] = english ? "No paired devices found. Enable remote access to add a worker." : "暂未发现已配对的设备。启用远程接入后可添加 Worker。";
        resources["UIRevoke"] = english ? "Revoke" : "撤销配对";
        resources["UIEnvironment"] = english ? "Local environment" : "本机环境";
        resources["UICache"] = english ? "Local cache size by path" : "本机缓存大小（按路径统计）";
        resources["UISharedRuntime"] = english
            ? "Matching runtime files can share disk space across batches. The size above includes shared files."
            : "已开启跨批次共享。上方数值包含共享文件，多个批次的大小不能直接相加。";
        resources["UIOpenData"] = english ? "Open data folder" : "打开数据目录";
        resources["UIClear"] = english ? "Clear cache" : "清理缓存";
        resources["UILastLogs"] = english ? "Last 200 entries, newest first" : "最近 200 条记录，最新在前";
        resources["UITheme"] = english ? "Theme" : "应用主题";
        resources["UISystem"] = english ? "System" : "跟随系统";
        resources["UILight"] = english ? "Light" : "浅色";
        resources["UIDark"] = english ? "Dark" : "深色";
        resources["UIAccent"] = english ? "Accent color" : "强调色";
        resources["UIMotion"] = english ? "Reduce motion" : "减少动画";
        resources["UISearch"] = english ? "Filter by case, ID, status, worker or step" : "搜索用例、编号、状态、节点或步骤";
        resources["UIBlue"] = english ? "Blue" : "海蓝";
        resources["UIGreen"] = english ? "Teal" : "青绿";
        resources["UIPurple"] = english ? "Violet" : "紫罗兰";
        resources["UISwitch"] = english ? "Switch role" : "切换角色";
        resources["UIProjects"] = english ? "Projects" : "项目管理";
        resources["UIBuilds"] = english ? "Builds" : "构建管理";
        resources["UIPlan"] = english ? "Test plan" : "测试计划";
        resources["UIMonitor"] = english ? "Live activity" : "实时监控";
        resources["UIReports"] = english ? "Reports" : "测试报告";
        resources["UIBatches"] = english ? "Test runs" : "测试批次";
        resources["UICancelBatch"] = english ? "Cancel run" : "取消批次";
        resources["UIRetry"] = english ? "Retry" : "重试";
        resources["UIExport"] = english ? "Export redacted ZIP" : "脱敏导出";
        resources["UIExportHint"] = english ? "Choose a folder for a ZIP containing redacted reports and diagnostics." : "导出脱敏后的报告与诊断日志。选择保存目录后会生成 ZIP 文件。";
        resources["UIPermissions"] = english ? "Local test permissions" : "本机测试权限";
        resources["UIPermissionHint"] = english ? "Accept only selected test types. Servers and multiplayer require local acceptance of the Minecraft EULA." : "只接收勾选的测试类型。专服和联机需要在本机确认 Minecraft EULA。";
        resources["UIClient"] = english ? "Single player" : "单人";
        resources["UIServer"] = english ? "Dedicated server" : "专服";
        resources["UINetwork"] = english ? "Multiplayer *" : "联机 *";
        resources["UINetworkHint"] = english ? "* Multiplayer needs 5,632 MiB or more to run two clients and a loopback-only server on this computer." : "* 联机至少需要 5,632 MiB 内存。本机将同时运行两个客户端与一个只监听回环地址的专服。";
        resources["UIRemember"] = english ? "Remember" : "加入历史";
        resources["UIRecentProjects"] = english ? "Recent projects" : "最近项目";
        resources["UIProjectsHint"] = english ? "Removing a project here only clears it from this list." : "移除记录仅清除本机历史，不会修改项目文件。";
        resources["UIUse"] = english ? "Select" : "使用";
        resources["UIForget"] = english ? "Forget" : "移除";
        resources["UIBuildInfo"] = english ? "Verify the release JAR and core library and compile the test driver if needed. For a full test run, build from trusted sources." : "校验发布包与驱动会检查现有 JAR 和核心库，并按需编译测试驱动。完整测试推荐从可信项目源码构建。";
        resources["UIVerify"] = english ? "Check artifacts and driver" : "核验制品与驱动";
        resources["UICompile"] = english ? "Build from source" : "从源码构建";
        resources["UIInspectReleases"] = english ? "Inspect multi-loader manifest" : "校验多版本发行清单";
        resources["UICompatTitle"] = english ? "Third-party server compatibility" : "第三方专服兼容测试";
        resources["UICompatHint"] = english
            ? "Runs trusted installations locally using the project CSV. Concurrency adapts to CPU, free memory, disk and the local budget. No client checks. New starts stop after 150 minutes."
            : "按项目 CSV 在本机运行可信专服，根据 CPU、空闲内存、磁盘和本机预算调整并行数。仅检查服端，150 分钟后停止派发。";
        resources["UICompatManifest"] = english ? "Release manifest" : "选择发行清单";
        resources["UICompatInventory"] = english ? "Runtime inventory" : "选择环境清单";
        resources["UICompatIds"] = english ? "IDs, e.g. V09,L11 (blank for all)" : "计划编号，如 V09,L11，留空选全部";
        resources["UICompatLimit"] = english ? "Parallel limit" : "并行上限";
        resources["UICompatRun"] = english ? "Start new run" : "新建并运行";
        resources["UICompatResume"] = english ? "Resume run" : "继续原批次";
        resources["UICompatBatchId"] = english ? "Original batch ID, same inputs and selection" : "原批次编号，须使用相同输入和选项";
        resources["UICompatRetry"] = english ? "Also retry failures and partial results" : "同时重试失败和部分通过项";
        resources["UICompatOpen"] = english ? "Open report folder" : "打开报告目录";
        resources["UIStopBuild"] = english ? "Stop build" : "停止构建";
        resources["UIFromSource"] = english ? "Build from source before running" : "运行前从源码构建";
        resources["UIMode"] = english ? "Mode" : "执行模式";
        resources["UISelection"] = english ? "Selection" : "选例方式";
        resources["UIDefaultCases"] = english ? "Mode defaults" : "按模式自动选择";
        resources["UIExplicitCases"] = english ? "Choose cases" : "手动指定用例";
        resources["UIByChanges"] = english ? "Changed files" : "按变更文件选择";
        resources["UIModeHint"] = english ? "fast defaults to boot or selects by changed paths. full runs the 36 supported checks. release checks 38 entries and isolates each single-player case." : "fast 默认运行 boot，可读取 Git 变更选例。full 运行 36 项。release 核对发布清单的 38 项，单人用例分别启动。";
        resources["UISelectAll"] = english ? "Select all" : "全选";
        resources["UIDeselect"] = english ? "Deselect all" : "全不选";
        resources["UIChangedPaths"] = english ? "One project-relative path per line" : "每行一个相对于项目根目录的文件路径";
        resources["UIImportPaths"] = english ? "Import paths" : "导入路径列表";
        resources["UIPreview"] = english ? "Preview plan" : "只读预览";
        resources["UIRunPlan"] = english ? "Run test plan" : "运行整批测试";
        resources["UISuiteTitle"] = english ? "Run a JSON test plan" : "导入 JSON 测试计划";
        resources["UISuiteHint"] = english
            ? "Preview the tasks before running. Game tests use the project and build option above. Packaging and compatibility checks use the files selected in Builds."
            : "先预览任务范围，再运行计划。游戏测试沿用上方的项目和源码构建选项，打包校验与兼容测试使用“构建管理”中的清单。";
        resources["UISuiteChoose"] = english ? "Choose plan" : "选择计划";
        resources["UIMatrixDrivers"] = english ? "Choose drivers" : "选择驱动登记文件";
        resources["UIMatrixDriverHint"] = english ? "Optional local drivers for matrix tasks" : "matrix 任务可选，填写本机 drivers.json";
        resources["UISuiteTemplate"] = english ? "Save template" : "保存模板";
        resources["UISuiteRun"] = english ? "Run JSON plan" : "运行 JSON 计划";
        resources["UISuiteCancel"] = english ? "Cancel JSON plan" : "取消 JSON 计划";
        resources["UIReadOnly"] = english ? "Preview includes prerequisites. It requires no project, downloads or game launch." : "预览会自动补齐前置用例。无需选择项目，不下载资源或启动游戏。";
        resources["UIFirewall"] = english ? "Windows Firewall" : "Windows 防火墙";
        resources["UIFirewallCheck"] = english ? "Check again" : "重新检查";
        resources["UIFirewallConfigure"] = english ? "Configure firewall" : "一键配置防火墙";
        resources["UIFirewallHint"] = english
            ? "Allow inbound traffic to Runner and test Java from the local subnet on private networks. Only adding rules requires administrator approval."
            : "仅允许专用网络中本地子网对 Runner 和测试 Java 的入站访问。添加规则时需要管理员权限。";
        resources["UIFirewallDetails"] = english ? "Programs and rules" : "程序路径与规则";
        resources["UIUpdate"] = english ? "Offline updates and rollback" : "离线更新与回退";
        resources["UIUpdateHint"] = english ? "Choose a trusted single-file release and enter its published SHA-256. After verification and confirmation, the app restarts." : "选择来自可信来源的单文件程序，填写发布方提供的 SHA-256 摘要。验证通过并确认后，应用会退出并重启。";
        resources["UIBrowseUpdate"] = english ? "Browse" : "选择程序";
        resources["UIInstall"] = english ? "Verify and update" : "校验并更新";
        resources["UIRollback"] = english ? "Roll back" : "回退上一版本";
    }
}
