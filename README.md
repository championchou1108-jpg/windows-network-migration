# Windows 网络监控与 Clash 迁移

包含 OpenAI 网络监控悬浮窗源码、Clash Party 全局覆写、浏览器分流规则、ProxyBridge 进程规则生成器和原有的直连回退守护。查看 [代理进程和域名速查](ROUTING.md)。

## 1. 准备新电脑

- 安装 Windows 10/11 x64 用的 [Clash Party](https://github.com/mihomo-party-org/clash-party/releases)。订阅从自己的订阅服务重新导入。在 Clash 中使用规则模式，配置混合端口 `7890`，保持仅本机可访问、系统代理关、TUN 关。
- 需要 Codex、比特浏览器或 DeepSeek Harness 进程代理时，安装 [ProxyBridge](https://github.com/InterceptSuite/ProxyBridge/releases) Windows 版。使用默认安装目录可直接使用本包的守护源码。
- 根据新电脑的实际网络填写可达的 IPv4 DNS 服务器。必要时在 PowerShell 用 `Get-DnsClientServerAddress -AddressFamily IPv4` 找到实际上网网卡的 DNS。Windows 网卡 DNS 由原网络设置管理。

## 2. 生成迁移文件

在仓库目录打开 64 位 Windows PowerShell。下面的 DNS 和程序路径需要换成新电脑的实际值。比特浏览器路径填写包含主程序的目录，DeepSeek 路径填写包含主程序和 `resources` 的目录。

```powershell
.\Prepare-Migration.ps1 -DnsServers '192.168.1.1' -BitBrowserDirectory 'D:\Apps\BitBrowser' -DeepSeekDirectory 'D:\Apps\DeepSeek Harness'
```

默认启用 Codex、比特浏览器和 DeepSeek Harness 的进程代理。已有软路由、希望 Codex 使用系统出口的电脑可加 `-DisableCodex`。按需加 `-DisableBitBrowser` 或 `-DisableDeepSeek`，并省略对应的安装目录。脚本只生成本地文件，应用设置由下面的步骤完成。

## 3. 应用各项设置

1. 在 Clash Party 的 **覆写** 中导入 `generated\clash-override.yaml`，启用为全局覆写，然后在「统一代理」选节点。先保存已有覆写，避免其他覆写随后覆盖路由优先级。生成的覆写会接管进入 Clash 的规则和 DNS。直接进入 Clash 的其他流量也遵从这份规则。
2. 要给 Chrome、Edge、Firefox 使用相同域名分流，先记录或导出这三项现有用户策略，再用当前 Windows 用户导入 `generated\browser-pac.reg` 并重新打开浏览器。用 `chrome://policy`、`edge://policy`、`about:policies` 核对生效情况。受组织管理的电脑应先确认现有策略。回滚时恢复原策略值。原来没有策略时，仅删除 Chrome/Edge 的 `ProxySettings` 和 Firefox 的 `Proxy` 下本包设置的 `Mode`、`AutoConfigURL`、`Locked`。
3. 需要进程代理但暂时不用守护时，可在管理员 PowerShell 用 ProxyBridge CLI 加载生成的 `Codex-BitBrowser.pbprofile`，见[官方 Windows CLI 用法](https://github.com/InterceptSuite/ProxyBridge/blob/master/Windows/README.md)。需要 Clash 开关联动和异常退出回退时，按[进程代理守护说明](watchdog/README.md)设置。GUI、手动 CLI 和守护管理的 CLI 同一时间只运行一种。

## 4. 编译悬浮窗

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\monitor\build.ps1
```

双击 `monitor\OpenAIProxyMonitor.exe`。用普通浏览器访问 ChatGPT，再用 Codex 发一条普通消息，在悬浮窗的「Clash 转发」视图核对连接。使用 `-DisableCodex` 的电脑可在「Codex 直连」视图核对 Codex。比特和 DeepSeek 各发起一个新连接，再用 Clash 的连接记录确认进入同一节点。若启用了守护，挑一个无任务运行的时段退出一次 Clash，确认新连接恢复本机出口。详见[悬浮窗预览和使用说明](monitor/README.md)。

### 启用桌面模型采集（可选）

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\monitor\Set-DesktopModelCapture.ps1
```

脚本只需运行一次。完全退出 Codex 后从原图标启动，在悬浮窗里展开「模型」，检查「桌面自动采集 已接入」。[模型字段与撤回方法](monitor/README.md#codex-模型路由)。

迁移包保存源码、规则和恢复步骤。新电脑需要自行获取订阅链接、节点、窗口内独立代理凭据及登录状态；监控历史和本机私有 DNS 地址留在原电脑。
