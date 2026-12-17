# Agent 能力核对记录（阶段 0）

核对日期：2026-12-13，本机 Windows 11 家庭中文版 26300，主屏 2560×1440，缩放 150%。
方法：只读。查看进程树（Win32_Process 的路径、父进程、命令行开头）、安装目录、配置文件里的键名和版本号。没有修改任何 Agent 配置，也没有读取会话正文、提示词或密钥。

标记说明：**已验证**＝本机实测通过；**仅模拟**＝只用模拟模式走通；**待验证**＝还没在本机确认。

## 阶段 2 结果（2026-12-13 更新）

| Agent | 接入方式 | 状态 |
| --- | --- | --- |
| Claude Code | 用户级 `~/.claude/settings.json` 里的 11 个异步 command hook → `AgentPetHook.exe` | **已验证**：这次开发会话（Claude 桌面应用的 Code 标签）里的 PreToolUse/PostToolUse 实时驱动了 Claude 角色，事件按进程链匹配到主 PID 102928。写入后不用重启，文件监视器会自动加载 |
| GPT Codex | `~/.codex/hooks.json` 里的 8 个异步 hook → `AgentPetHook.exe` | 已写入，你已在 Codex 里审核信任（20:55 Codex 日志里能看到 hooks 列表请求）。**待验证**：之后 Codex 里还没有运行过任务，所以还没收到真实事件。Codex 没有报错事件，所以 Codex 角色不会显示“出错” |
| DeepSeek Harness | desktop profile 插件 `agent-desktop-pet`（订阅 `session/event`，用命名管道发送） | 已安装并登记到 bundles。插件逻辑已用 Node 测试（映射、去重、子 Agent 忽略、不外发内容）。**已验证**：你重启 DSH 后，20:56 起收到真实的 turn/start → 思考、turn/end → 完成，都匹配到主进程 20040 |
| Gemini 桌面应用 | 无 | 仍然只显示通用“程序运行中”，不影响其他 Agent |

退出收起：你在 20:22–20:23 关闭和重开 Gemini，日志显示角色正确地收起、出现、再收起，其他角色没受影响。现在四种 Agent 的进程召唤和收起都算**已验证**（Codex 在 20:48 被检测到并召唤）。

**状态匹配规则**：hook 程序启动时记下自己的进程链（PID 和启动时间）。桌宠只把事件交给同类型、并且主 PID 在这条链上的实例；启动时间不一致（PID 被复用）的不算。找不到就只记一条日志，不会转给其他角色。所以在 Codex 终端里运行的 Claude Code CLI，不会让 Codex 角色动起来。

**传送的字段**：来源、事件类型（工作/思考/等待/完成/报错/空闲/会话开始/结束）、原始事件名（如 `PreToolUse`）、会话 ID、进程链、时间。hook 程序会读入 stdin 的 JSON，但只取 `hook_event_name`、`session_id`、`notification_type` 三个字段，提示词、工具参数、路径都不会发出，也不会写入日志（有自动测试检查）。

**顺序**：Claude/Codex 的每个 hook 都是一个独立的异步进程，到达顺序可能乱。桌宠用 hook 进程的启动时间排序，比当前状态更早的事件直接丢掉；已结束的会话不会因为迟到的事件“复活”。DSH 插件用一条持续连接发送，本身就保证顺序。

## 总览（阶段 0 记录）

| Agent | 本机产品形态与版本 | 主进程识别规则 | 进程召唤/收起 | 状态事件接口 |
| --- | --- | --- | --- | --- |
| Claude Code | Claude 桌面应用 19.9903.1.0（MSIX，`WindowsApps\Claude_…\app\Claude.exe`），内置 Claude Code 2.1.345 | `Claude.exe`，路径含 `\WindowsApps\Claude_`（或 `\AnthropicClaude\`），命令行不含 `--type=`，且父进程链上没有同类进程 | 启动发现**已验证**；退出收起**待验证** | Claude Code hooks（`~/.claude/settings.json`），**待验证**（阶段 2） |
| GPT Codex | Codex 桌面应用（MSIX 包 `OpenAI.Codex_26.1209.2770.0`），主程序名是 `ChatGPT.exe`，内置 codex-cli 0.177.1 | `ChatGPT.exe`，路径含 `\OpenAI.Codex_`，无 `--type=`，父链无同类 | 规则已用本机实测进程树验证（核对时 Codex 在运行，只得出 1 个实例）；之后 Codex 被关掉了，桌宠运行时它不在，所以召唤和收起都**待验证** | Codex hooks（`~/.codex/hooks.json`，已审核信任），**待验证**（还没在 Codex 里跑过任务） |
| DeepSeek Harness | `@deepseek-ai/dsh-desktop` 0.2.1-rc.3，Electron 44.7.0，装在 `D:\dafeiyu\` | `DeepSeek Harness.exe`，无 `--type=`，父链无同类（host、runner、插件桥接子进程同名且**没有** `--type`，只能靠父链归并） | 启动发现**已验证**；退出收起**待验证** | DSH 插件（`dsh plugin --profile desktop add`），**已验证**（思考、完成） |
| Gemini 桌面应用 | Gemini 1.27.4（`%LOCALAPPDATA%\Google\Gemini\app-1.27.4\Gemini.exe`） | `Gemini.exe`，路径含 `\Google\Gemini\`，无 `--type=`，父链无同类；`GeminiAppLauncher.exe` 不算实例 | 启动发现**已验证**；退出收起**待验证** | 没有找到公开的本地状态接口，首版只显示“程序运行中”。没有安装 Gemini CLI，也不用 CLI hooks 代表桌面端 |

“退出收起待验证”的原因：退出检测用的代码和启动检测相同（每 2 秒比较一次主进程集合，PID 加启动时间作为实例键）。这条代码路径已经用真实进程（cmd.exe→ping.exe）在自动测试里验证过出现、归并和退出。但我在工作期间没有关闭你的 Agent 应用，所以“关掉某个真实 Agent，对应角色收起”还需要你实测一次（步骤见 README）。

## 本机进程树（摘录）

```
Claude.exe 102928（主，父 explorer）
 ├─ Claude.exe --type=crashpad-handler / gpu-process / renderer / utility …
 └─ Claude.exe --type=utility (NodeService) 102352
     └─ claude.exe 102796（内置 Claude Code CLI，路径在 Claude-Data\claude-code\2.1.345）
ChatGPT.exe 21512（主，OpenAI.Codex 包）
 ├─ ChatGPT.exe --type=…（gpu / renderer / utility …）
 └─ ChatGPT.exe --type=utility (NodeService) 88340
     └─ codex.exe app-server 86028
DeepSeek Harness.exe 22980（主）
 ├─ DeepSeek Harness.exe --type=gpu-process / renderer / utility
 └─ DeepSeek Harness.exe（无 --type，dsh-desktop-host）95056
     └─ DeepSeek Harness.exe（无 --type，subprocess runner）83920
         └─ DeepSeek Harness.exe（无 --type，插件桥接脚本）24464
Gemini.exe 91396（主，父进程已不存在）
 └─ Gemini.exe --type=crashpad-handler / gpu-process / renderer / utility
GeminiAppLauncher.exe 91312（启动器，不算实例）
```

结论：只按名字数进程会得到 Claude 9 个、Codex 9 个、DSH 7 个、Gemini 6 个，必须用“排除 `--type=` + 父进程链归并”。现在的规则在本机每个 Agent 都只得出 1 个实例，主 PID 与上表一致。

## 实例与去重规则

- 实例键 = Agent 类型 + 主进程 PID + 进程启动时间，所以 PID 被系统回收复用时不会误认为同一实例。
- 父进程链只认“启动时间不晚于子进程”的父进程，防止 PID 复用造成错误归并。
- 同一主进程里的多个会话（Claude 的多个 Code 会话、Codex 多个线程、DSH 多个会话）只算一个角色。
- 第二个独立主进程会得到第二个角色（用 DSH 双实例的测试数据验证）。
- 只对规则里列出的程序名做详细查询；其他进程只看 PID 和名字是否变化，不读取、不记录。
- 规则保存在设置文件 `Rules` 里，可以改。`claude-cli`、`codex-cli` 两条“终端独立 CLI”规则默认关闭，因为本机没有发现独立安装的 CLI。打开后，桌面应用内置的 CLI 子进程仍会被归并进桌面应用。

## 状态事件接口（阶段 2 再接入，本阶段只做调查）

### Claude Code（Claude 桌面应用内置 2.1.345）
- `~/.claude/` 下目前**没有** `settings.json`，也就是还没有用户级 hooks。
- 计划：在用户级 settings.json 里加 hooks（SessionStart / UserPromptSubmit / PreToolUse / Notification / Stop 等）。hook 进程会继承 Claude 的进程链，可以回溯父进程链找到 `Claude.exe` 主 PID，从而精确对应角色。
- 待验证：桌面应用的 Code 标签是否加载用户级 hooks、Windows 下 hook 命令怎么执行、触发频率。写入前先备份并保留已有条目。

### GPT Codex（codex-cli 0.177.1，桌面版内置）
- `~/.codex/config.toml` 已经有 `notify`，桌面应用把它用在内置 computer-use 的 `turn-ended` 上。**不能覆盖**这一项，否则会破坏 Codex 自带功能。
- 计划：用 `~/.codex/hooks.json`（大肥鱼也用这个方式），用户需要在 Codex 里运行 `/hooks` 审核信任。参考资料说 Codex 没有报错事件，报错状态可能无法区分。
- 待验证：桌面应用里的 app-server 会不会执行 hooks.json；hook 进程能否回溯到 `ChatGPT.exe` 主 PID。

### DeepSeek Harness（dsh-desktop 0.2.1-rc.3）
- 应用包里有插件系统（`dsh-plugin-manager`、cordis 插件加载器）、会话事件类型（`dsh-session/known-event-types`）、本地 API 网关和 SDK JSON-RPC。`~/.dsh/plugins-data` 已经有别的插件数据（aurabot）。
- 计划：按大肥鱼的做法，用 `dsh plugin --profile desktop add <tgz>` 安装一个只转发事件类型、会话 ID、时间的小插件。
- 待验证：插件 API 的具体事件名、插件能否知道宿主主 PID（插件跑在 runner 子进程里，可以回溯父链）。

### Gemini 桌面应用 1.27.4
- 没找到公开的本地状态接口。首版按进程召唤，显示“程序运行中”，不推测内部状态。
- Gemini CLI 没装，按企划要求不安装，只作为以后的可选扩展。

## 可复用的现有项目：大肥鱼（seawhilt/dafeiyu）

- MIT 许可的代码；角色美术另有非商用许可，本项目不使用它的美术。
- Windows 端是 Qt 程序，守护进程和 CLI 用 Node.js。它的设计是多个产品共用一只桌宠，本项目要“每个主实例一个角色”，所以只参考它的**事件接入方式**（Claude 写 `settings.json` hooks 并备份成 `.dafeiyu.bak`；Codex 用 `hooks.json` + `/hooks` 信任；DSH 用插件 tgz），不复用它的窗口代码，也没有拉取它的仓库。
- 本机的 `D:\dafeiyu` 目录实际装的是 DeepSeek Harness 应用本体，不是大肥鱼源码。

## 桌面快捷方式定位

阶段 4 再做：计划使用 Shell 的 `IFolderView::GetItemPosition` 只读图标位置。本阶段还没验证。素材里每个角色的 `iconAnchor` 已能读到（自动测试覆盖）。

## 未解决的问题

1. 关闭真实 Agent 后角色收起，需要你实测一次。
2. 三个 hooks/插件接口都还是“待验证”，阶段 2 逐个做小实验。
3. 是否把“终端里单独运行的 Claude Code CLI / Codex CLI”也算独立实例？现在默认不算，设置里可以打开。

## 企划第二阶段核对（2026-12-15）

| Agent | 对话接口 | 本机核对结果 |
|---|---|---|
| Claude Code 2.1.345（桌面版内置） | `claude -p --output-format stream-json --verbose`，`--resume` 续聊，`--permission-prompt-tool mcp__agentpet__approve` 把确认交给对话框 | `claude auth status` 显示 CLI 没登录（桌面版的登录不共享）；跑一次返回 `no_credential`，对话框显示“未登录”和登录命令 |
| Codex（桌面版 26.1209 自带 codex.exe） | `codex app-server` JSON-RPC v2：thread/start、thread/resume、turn/start、turn/interrupt，命令和改文件确认是服务端发来的请求 | 已登录（ChatGPT）。config.toml 的模型 `gpt-6.1-sol` 账号不能用，改用 model/list 的默认模型 `gpt-6-luna` 后：回复、多轮、拒绝命令都正常，拒绝后文件没有被创建 |
| DeepSeek Harness 0.2.1-rc.3 | `dsh --profile headless --patch <桌宠补丁> --json`，`--session-id` 续聊 | 补丁打开 headless 里默认关闭的 credentials/authorization/deepseek-account 插件，用桌面版的 DeepSeek 账号登录和模型（provider `deepseek-account`）。**已验证**：对话框 @DeepSeek 收到回复。headless 不会发确认请求 |
| Gemini 桌面 1.27.4 | 没有公开的本地对话接口 | 显示“暂不支持” |
| Antigravity（agy 1.5.31，App 在 `%LOCALAPPDATA%\Programs\antigravity`） | `agy acp`（ACP）：initialize、session/new、session/load、session/prompt、session/cancel、session/request_permission、session/set_config_option(model) | 已登录。回复、多轮、拒绝写文件都正常；session/new 返回当前模型（`gemini-4-neon-high`），也能选 Claude 模型 |

Antigravity hooks（`~/.gemini/config/hooks.json`）：SessionStart、PreInvocation、PostInvocation、PreToolUse、PostToolUse、Stop，输入里有 conversationId、rootConversationId、modelName、toolCall.name、terminationReason、fullyIdle。真机核对：用 agy 跑任务时角色依次显示思考 → 工作 → 完成；模型自己调用 `pet_react` 让角色挥手；会话中把模型换成 Claude 后，状态从 Gemini 角色移走。没有“等待权限确认”的 hook 事件。

注意：从带控制台的命令行里用 `CreateNoWindow` 启动 `agy acp` 时它可能不回应握手；桌宠本身没有控制台，不受影响（对话框实测正常）。

## 用量 / 余额（2026-12-16）

| Agent | 能拿到什么 | 来源 | 限制 |
|---|---|---|---|
| Codex | 额度窗口已用 %、重置时间、套餐、本次会话 token | `~/.codex/sessions/YYYY/MM/DD/rollout-*.jsonl` 里的 `token_count` 事件（`rate_limits.primary/secondary`），只读 | 只在 Codex 跑过任务后更新；本机 go 套餐只有一个 30 天窗口 |
| Claude Code | 5 小时 / 每周额度已用 %、重置时间 | 官方状态栏命令（`statusLine` → `AgentPetHook.exe statusline`，写 `%APPDATA%\AgentDesktopPet\usage\claude.json`）；`StopFailure` 的 `error=rate_limit` 记为撞限额 | 只有在终端里用 Claude Code 时才会调用状态栏；Claude 桌面应用的 Code 页这次实测没有调用。已有自己的 statusLine 时不覆盖 |
| DeepSeek | 账户余额（充值 + 赠送）、每个任务的 token、今日合计 | DSH 插件注入 DSH 自己的 `deepseekAccount` 服务调用 `getBalance`（登录 token 不经过插件）；`step/end` 的 usage 累加 | 需要已登录 DeepSeek 账号的 DSH，并重启 DSH 加载新插件；余额是钱（¥），没有“剩余 token”这个数 |

- 代码：`src/Core/Usage.cs`（解析、合并、提醒、汇报节奏）、`src/App/PetAppContext.Usage.cs`（读取、菜单、气泡、对话框提醒）。状态存 `%APPDATA%\AgentDesktopPet\usage-state.json`。
- 提醒：窗口 80%（可调 70/90）和 95% 各一次，用完一次，每个重置周期重新计；DeepSeek 余额 ≤ ¥5（可调）和 ≤ ¥1 各一次，充值后重新计。超过一天的旧数据只显示不提醒。
- 汇报：角色工作中、数据一小时内更新过时，每 20 分钟最多一次（托盘可调/关），角色之间至少隔 3 分钟。

## 企划第三阶段核对（2026-12-17）

- 桌面写入：通过 Shell 的 IFolderView2（桌面 ShellView）读位置，`SelectAndPositionItems(SVSI_POSITIONITEM)` 挪一个项目，写完立刻读回核对。实测本机桌面“对齐到网格”打开时，程序逐步挪动不会被吸回网格；开着“自动排列图标”时一律不动手。
- 本机实测：测试快捷方式按 20 px 一步挪 115 px，6 步，每步约 25 ms；带着过期的“上一步位置”去挪会被拒绝。图标被窗口挡住时推和打开都会拒绝并说明原因。
- 模型调用：`claude -p --output-format json --tools "" --strict-mcp-config --no-session-persistence --disable-slash-commands --setting-sources project,local --model haiku`（`--bare` 不能用 OAuth 登录，所以不用）；`codex exec --ephemeral --skip-git-repo-check --ignore-user-config --ignore-rules -s read-only --output-schema … -o …`。两者都在空的临时目录里跑，提示词从 stdin 进。
- 隔离：调用进程带 `AGENTPET_AUTOTALK=1`，hook 程序见到它直接退出；`AGENTPET_PIPE` 指向一个没人听的管道，DSH 插件也不会上报；桌宠自己启动的 Agent 进程不会召唤角色。
- 测试时用 `AGENTPET_TALK_EXE` 指向一个假 CLI，没有发起真实模型调用；真实调用要等你同意后再试。
