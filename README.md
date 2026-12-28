# Codex 子代理并行模式

**v1.2.1** · Windows x64 · [richaoche-sketch](https://github.com/richaoche-sketch) · [安装与使用](#安装与使用)

这是面向本机 Codex 对话的第三方工具，可在输入栏切换子代理并行策略。

在 ChatGPT 桌面端切到本机 Codex 对话。输入框底部的**模型选择器左侧**有一个带分支图标和下拉箭头的按钮，显示当前档位。点击后选中一档，勾号表示已选择。菜单通常向上展开，按 Esc 或点空白处收起。切换后自动保存，建议新建对话使用新档位，已有对话可能沿用原来的工具配置。

![模拟输入栏中的三档菜单](docs/composer.png)

| 档位 | 本机新对话的行为 |
| --- | --- |
| 关闭 | 恢复 Codex 官方标准行为。撤销本插件额外设置的并发上限和主动委派要求，保留安装前的用户配置。Codex 仍可按标准规则使用子代理。 |
| 自动追求多发 | 由系统判断是否拆分、如何分配。最多同时 128 个子代理。 |
| 强制追求多发 | 要求尽可能用满允许的名额，允许冗余验证，完全不考虑 Token 消耗。用量可能很高。 |

128 是子代理上限，主线程另计。强制档属于调度指令，实际并行度仍受客户端、模型、项目、权限和额度限制。三个档位都不改变 Persistent 自身的开关。

## 安装与使用

适用于 Windows x64，需要 .NET Framework 4.8、PowerShell 7、可从命令行调用的 `codex.exe` 和 Codex 桌面端随附的 Python 3.11 或更高版本。请先打开一次本机 Codex，确保主目录已经创建。按钮使用 `%USERPROFILE%\.cache\codex-runtimes\codex-primary-runtime\dependencies\python\python.exe`。

> [!IMPORTANT]
> 首次安装且尚未设置档位时，插件默认启用 **自动追求多发**，会更新本机 Codex 的全局指令和并发配置。安装前的已有文件会备份到 Codex 主目录的 `backups\parallel-mode-install`。**强制追求多发** 可能显著增加用量。要恢复原有并发配置，请先将档位切换为 **关闭**。

[下载 ZIP](https://github.com/richaoche-sketch/codex-parallel-mode-richaoche-sketch-v1.2.1/archive/refs/heads/main.zip) 后解压整个目录，保留 `.agents` 文件夹。在包含 `install.ps1` 的目录中打开 PowerShell 7，检查脚本后运行以下命令。

```powershell
& .\install.ps1
```

安装完成后，在 ChatGPT 桌面端新建本机 Codex 对话，点击模型选择器左侧的下拉按钮。若刚安装后未显示，请检查插件是否已启用并重启桌面端。升级时使用同一条安装命令，已设置的档位会保留。安装器会清理旧版本创建并指向原程序的桌面快捷方式。

仓库包含 Windows x64 预编译程序，也可以先运行 `& .\build.ps1` 从源码构建。安装器在程序缺失或 C# 源码较新时会自动构建。仓库所附 `plugins/parallel-mode/ParallelMode.exe` 的 SHA-256 如下，本地重新编译后的哈希可能不同。

```text
4214e48925b9a36e41fb02c90ca76a20385c6112af21cc13b97cfa13d61099be
```

## 入口与显示条件

这是本机 Windows 贴靠按钮，只有输入栏这一处入口。插件使用 Windows 提供的控件位置，在模型选择器和状态指示器左边显示下拉框。它会跟随前台聊天窗口，切到其他应用或输入栏不再可见时自动隐藏。不再使用设置页、桌面快捷方式或系统托盘图标。

模型选择器、听写或发送按钮需要向 Windows 提供可用位置。窗口太窄、多个输入框无法区分或应用没有提供位置时，插件会隐藏按钮，避免挡住其他控件。重新切到有输入框的本机聊天窗口即可重新检测。插件没有修改 ChatGPT 安装包，不向 ChatGPT 发送点击或按键，不读取输入内容，不采集屏幕图像。

从 1.1.1 起，菜单关闭时若 Windows 暂时没有返回前台窗口，按钮会短暂保留原位。模型位置偶尔读取失败时，只要原窗口仍在前台且位置和大小未变，插件会在原位快速复查约 1.15 秒。菜单开闭前发出的过期查询不能再更新按钮。切到其他应用、窗口最小化或已确认空间不足时不等待复查。

1.2.1 对超过 2.2 秒还没有返回的定位查询也采用同一段复查时间。持续卡住时会隐藏旧按钮。定位优先使用 Windows 原生辅助功能接口，逐次释放控件引用。在同一窗口、边界和控件计数都未变化时，兼容接口探测失败后会暂停 15 秒再试，原生定位照常进行。

## 子代理结束后的资源释放

从 1.2.0 起，插件支持 [MCP 的无状态发现请求](https://modelcontextprotocol.io/specification/2026-07-28/schema#discoverresult)。本机支持共享连接的 Codex 宿主可让同一配置、账号和启动参数的线程复用[同一个标准输入输出连接](https://github.com/openai/codex/blob/main/codex-rs/codex-mcp/src/connection_pool.rs)。子代理无需各自保留界面进程。其他独立宿主在等待按钮所有权时也不加载 WPF 渲染器。

同时到达的状态请求共用正在进行的读取。返回后释放这批请求的编号和配置助手，下一次查询重新读配置。插件没有为各个子代理保存会话状态。最后一个子任务完成后，桌面宿主仍可保留一个服务进程，用于显示按钮和接收后续请求。关闭共享管道后，服务会退出。读取侧关闭但输出端不再接收回复时，插件为收尾设置了时间上限。

旧版客户端、未开启连接共享的宿主，或不同的宿主进程仍可各自建立连接。旧版握手仍然可用。安装器在升级时保护运行中旧版本的配置助手，避免中断尚未结束的对话。旧连接通常在原宿主退出时一并释放。不要按进程名批量结束插件。

## 读写和超时

1.1.2 将配置助手的标准输入与插件的消息管道分开。读取和保存都在后台执行。菜单显示“正在保存…”时不能重复提交。保存完成后，之前发出的读取请求不会覆盖新档位。

单次读写仍以 15 秒为限。超时后插件会终止本次配置助手并确认它已退出。若写入回执超时，插件只重新读取一次实际档位，不自动重复写入。两份配置的新内容都先写入临时文件并刷新到磁盘，再逐个替换目标文件。原有备份和写入异常回滚机制保留。

## 文件与恢复

- 优先使用当前进程的 `CODEX_HOME`。若插件宿主过滤掉该变量，插件使用其本地安装缓存所在的 Codex 主目录。默认路径为 `%USERPROFILE%\.codex`。
- 同级非空 `AGENTS.override.md` 优先级最高，否则使用 `AGENTS.md`。插件仅更新两个 `codex-parallel` 标记之间的段落。请把手工指令写在标记外。区内文字被手工修改时，程序停止更新以保护内容。
- 只调整 `[agents]` 的 `enabled` 和 `max_concurrent_threads_per_session`，已有 `max_threads` 旧键时沿用。关闭时按首次备份还原这两项，其余设置不变。切档前的副本存放在 `backups\parallel-mode\日期时间`。安装插件前的副本存放在 `backups\parallel-mode-install`。
- 本机插件名为 `parallel-mode@local-parallel`。它提供一个只读的 `parallel_mode_status` 工具，通过本地标准输入输出工作。插件随宿主加载，不注册计划任务、开机启动或网络服务。同一配置下的多个宿主共享一个按钮。
- 如需停用，先切为 **关闭**，再在插件列表停用 **子代理并行模式**。若需完全移除附加说明，在全局指令文件中仅移除两条标记及其之间的内容。建议对照备份，避免覆盖之后的编辑。

## 本机验收

安装回执和诊断输出可能包含本机路径。公开排查记录前，请遮盖用户名、目录和其他个人信息。

`docs/composer.png` 是合成输入栏上的真实按钮与菜单渲染。运行中的配套进程支持只读的 `--diagnose` 参数，输出本机内存中的定位状态。仅当前台按钮已显示、且 Windows 确认中心点可接收点击时，诊断中的 `clickable` 才为真。`standby` 表示后台已定位，`prepared` 是预计显示范围，`lastVisible` 记录本次运行上一次通过命中检查的位置。退出后这些内存数据会释放。

`shows` 与 `hides` 分别记录本次进程显示和隐藏按钮的次数。`lastHide` 记录最近的隐藏原因，`retained` 是保持原位的复查次数，`menus` 是菜单交互次数。持续使用同一个前台输入栏时，偶尔增加的 `retained` 不应使 `hides` 增加。

`reads` 和 `readErrors` 分别统计界面读取配置成功和失败的次数。`lastReadMs` 是最近一次读取耗时，单位为毫秒。`lastReadError` 只记录异常类型。`selections` 是已经核对档位的菜单选择次数。

## 本机构建与测试

Windows 需有 .NET Framework 4.8、PowerShell 7、Codex CLI，以及 Codex 本机运行环境自带的 Python 3.11 或更新版本。在此目录运行以下命令。测试使用临时配置和独立的模拟输入栏窗口，不发起模型对话。

```powershell
$py = "$HOME\.cache\codex-runtimes\codex-primary-runtime\dependencies\python\python.exe"
& .\build.ps1
& .\build.ps1 -Test -Preview
& .\build.ps1 -Test -Memory
& .\out\StabilityTests.exe --soak
& $py -I -B -X utf8 -m unittest discover -s tests -v
& {
    $previous = $env:CODEX_PARALLEL_TEST_THREADS
    try {
        $env:CODEX_PARALLEL_TEST_THREADS = '128'
        & $py -I -B -X utf8 tests\test_pool.py -v
    } finally {
        $env:CODEX_PARALLEL_TEST_THREADS = $previous
    }
}
```

内存测试会在独立的透明 WPF 窗口上检查预热后的 180 次定位。连接池测试使用隔离的临时配置和真实 Codex app-server，逐一创建线程、读取档位、退订其余线程、复查最后一路，最后确认测试宿主结束后插件进程归零。可在测试进程环境中用 `CODEX_PARALLEL_CODEX_EXE` 指定桌面版 `app\resources\codex.exe` 的绝对路径。

首次安装或升级运行 `& .\install.ps1`。本机应用目录为 `%LOCALAPPDATA%\CodexParallelMode`。插件的 Windows 配套程序、Python 配置工具及本地插件清单在 `plugins\parallel-mode`，C# 源码在 `src`，测试位于 `tests`，构建与预览输出位于 `out`。

[Codex 全局指令发现规则](https://learn.chatgpt.com/docs/agent-configuration/agents-md) · [子代理设置](https://learn.chatgpt.com/docs/agent-configuration/subagents) · [插件打包](https://developers.openai.com/plugins/build/plugins)
