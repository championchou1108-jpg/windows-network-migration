# ProxyBridge 进程守护

用于恢复原机「Clash 本地 SOCKS 就绪才开启进程转发」的行为。它跟踪自己加载的 Profile，退出或失效时停止对应 CLI。浏览器代理设置由独立 PAC 负责。

在新电脑以你的日常 Windows 用户打开 64 位管理员 PowerShell，并在仓库根目录执行。先确认 Clash Party 的可执行文件名和内核名分别为 `Clash Party.exe`、`mihomo.exe`，ProxyBridge 安装在 `%ProgramFiles%\ProxyBridge`。如布局不同，先改 [MonitorV2.cs](MonitorV2.cs) 再编译。计划任务以当前用户登录时的会话运行。

```powershell
$bridgeDir = Join-Path $env:ProgramFiles 'ProxyBridge'
$bridgeCli = Join-Path $bridgeDir 'ProxyBridge_CLI.exe'
if (!(Test-Path -LiteralPath $bridgeCli -PathType Leaf)) { throw 'ProxyBridge CLI is missing.' }

$taskName = 'CodexBitBrowserSelectiveProxy'
if (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue) { throw 'Task already exists. Inspect it first.' }

$data = Join-Path $env:ProgramData 'CodexBitBrowserProxy'
if (Test-Path -LiteralPath $data) { throw 'Existing routing files found. Back them up and compare before replacing them.' }
$profiles = New-Item -ItemType Directory -Path (Join-Path $data 'profiles')
Copy-Item .\generated\Codex-BitBrowser.pbprofile $profiles.FullName
Copy-Item .\generated\control.json $data
$exe = Join-Path $bridgeDir 'SelectiveProxyMonitor-v2.exe'
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\watchdog\build.ps1 -OutputPath $exe
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

$account = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$action = New-ScheduledTaskAction -Execute $exe
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $account
$principal = New-ScheduledTaskPrincipal -UserId $account -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings
Start-ScheduledTask -TaskName $taskName
```

通过 `%ProgramData%\CodexBitBrowserProxy\monitor-state.json` 核对状态。Clash 就绪时应出现 `ON_LOCAL_READY`，关闭后为 `WAITING_FOR_CLASH_DIRECT`。本地就绪只代表本机 SOCKS 服务可用，选中的节点需另行验证。

暂停进程代理时，把同目录 `control.json` 改为 `{"enabled":false}`，等状态变成 `OFF`。恢复时改回 `true`。更换 profile 后先走一次关闭和恢复，让 CLI 重读文件。若要取消自动启动，先等 `OFF`，再停用计划任务。浏览器 PAC 是否继续工作由其浏览器策略决定。
