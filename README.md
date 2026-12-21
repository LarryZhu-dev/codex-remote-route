# Codex 手机连接助手

Windows 本机应用，配合 CC Switch 和安卓 ChatGPT 的 Remote 使用。助手检查本地 Codex 的模型入口，帮助用户保留官方登录，并核对一次任务的代理记录。项目独立开发，与 OpenAI 和 CC Switch 没有隶属关系。

**当前实现仅支持 Windows x64。** 源码使用 C#、WPF 和 .NET Framework 4.8。没有 macOS 安装包。移植时建议先读 [Flow.cs](src/Flow.cs) 的状态判断和 [State.cs](src/State.cs) 的撤销逻辑。

## 使用

1. 在 CC Switch 的 Codex 页面选择「路由 → 开始路由」，选定单个第三方供应商，保持 CC Switch 运行。
2. 双击构建生成的 `PhoneLink.exe`，跟随主按钮操作。首次登录请使用手机上的同一 ChatGPT 账号及工作区。助手通过官方 Codex 发起授权。
3. 按提示重开桌面应用，审核「手机连接助手」的两项 Hooks，打开官方配对页扫码。配对后可以从右上角菜单选择「验证手机请求」。

如果助手发现已有账号或冲突的模型设置，会保留原状并提示下一步。移除插件或撤回助手添加的模型设置，可使用右上角菜单。若某个字段后来被其他程序修改，助手会停止自动撤销。

## 构建与测试

在 Windows 11 x64 上使用 PowerShell 7。构建脚本使用系统内置的 .NET Framework 4.x 编译器和 WPF 程序集。完整测试还需要本机安装支持插件和 app-server 的 Codex，且有交互式桌面会话。

```powershell
.\build-native.ps1
.\build-native.ps1 -Test
```

输出文件位于 `build\PhoneLink.exe`。程序已内嵌插件、图标、原生检查程序和界面资源。无需把构建目录或开发工具分发给用户。自行编译的程序没有代码签名。

测试会在临时目录使用隔离的 Codex 配置，启动临时回环服务和标准输入输出模式的 Codex 进程。模型响应由测试程序生成。账号测试使用临时文件中的无效占位值，并只读核验 Windows 凭据存储状态。真实账号登录、设备扫码、线上代理计费需要另行验收。

## 工作原理

- **账号与模型分开管理。** CC Switch 切离托管账号时可能清除原登录。助手先核实第三方路由，在未登录且没有现存登录文件时，用户点击登录后可启用 Codex 的 `keyring` 存储。助手不复制登录令牌。详见 [CC Switch 4.0.47 登录处理](https://github.com/farion1231/cc-switch/blob/v4.0.47/src-tauri/src/services/provider/codex_login.rs#L272-L294)和 [Codex 登录存储](https://learn.chatgpt.com/docs/auth#credential-storage)。
- **覆盖新旧会话。** [RouteConfig.cs](src/RouteConfig.cs) 核验 `openai_base_url` 和 `model_providers.custom.base_url` 是否同指已确认的本机代理。对 CC Switch 接管的本地占位配置，可补全缺失入口并调整默认提供商。不会把官方登录地址指向第三方。
- **提交前检查。** [Guard.cs](src/Guard.cs) 由用户信任的 `UserPromptSubmit` 和 `PreCompact` 钩子调用。检查目标、回环进程和健康状态，异常时请求暂停。它不能覆盖所有网络流量、已在运行的任务或未触发钩子的操作。
- **验证代理记录。** [CCSwitch.cs](src/CCSwitch.cs) 只读访问 CC Switch 的状态和统计，排除导入历史，并将新的代理成功记录与本次会话摘要比对。多任务并行时应单独复测。请求经过代理不等于确认上游最终计费。
- **本地数据。** 插件和检查状态放在 `CODEX_HOME\android-remote-route`。默认模型代理地址为 `127.0.0.1` 上 CC Switch 配置的端口。官方登录、Remote 中继、普通 ChatGPT、语音、云任务和 MCP 可能走独立路径。只使用可信的本地代理和供应商。

## macOS 移植参考

保留路由检查、账号识别、配对和单次验证的顺序。用 SwiftUI 或 AppKit 重做 [Panel.xaml](Panel.xaml)，以 macOS 的应用发现、进程管理、Keychain 和 SQLite 接口替换 Windows 依赖。应先用隔离配置确认目标版本中 Codex 和 CC Switch 各自如何管理登录状态，避免照搬 Windows 的凭据假设。可将 [test](test) 目录的合成场景作为验收依据。
