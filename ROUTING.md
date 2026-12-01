# 哪些流量走代理

以下是迁移包默认恢复的状态。Clash Party 使用规则模式，关闭 Windows 系统代理和 TUN。进入 Clash 的公网连接统一使用「统一代理」所选节点。

| 流量 | 默认通路 | 在哪里改 |
| --- | --- | --- |
| Chrome、Edge、Firefox 中的 ChatGPT / OpenAI 相关网站 | 本机 Clash `127.0.0.1:7890`。PAC 将直连列为候补 | [浏览器 PAC](routing/browser.pac) |
| Codex 桌面端、匹配路径的 Codex CLI 和自带运行时 | 通过 ProxyBridge 接入 Clash，包含模型采集所调用的桌面原版内核路径 | 已有软路由、希望 Codex 直连时，生成配置加 `-DisableCodex` |
| 比特浏览器 | 应用和匹配目录内的子进程通过 ProxyBridge 接入 Clash。窗口里自己设置的独立代理依旧生效 | 生成配置时用 `-DisableBitBrowser` 关闭 |
| DeepSeek Harness | 主程序、内置 Node、Python、Pythonw 通过 ProxyBridge 接入 Clash | 生成配置时用 `-DisableDeepSeek` 关闭 |
| TikTok 主站、视频及相关 CDN | 普通浏览器通过本机 Clash，PAC 将直连列为候补 | [浏览器 PAC](routing/browser.pac) |
| TikTok 广告后台和广告依赖，GitHub、Google、飞书、即梦及其他普通网站 | 普通浏览器默认直连 | [浏览器 PAC](routing/browser.pac) |
| 回环和常见私有网段 | 直连规则优先 | [Clash 覆写](routing/clash-override.yaml.in)和生成的 ProxyBridge 文件 |

应用通路和浏览器域名通路独立。比如普通 Edge 打开 TikTok 广告后台会直连，比特浏览器里的同一网址仍受比特的进程规则和窗口代理设置影响。工具进程按可执行文件路径匹配，独立安装的 CLI、工具或新运行时需要核对路径。

## 浏览器代理域名

下列域名及其子域名走代理：

- `chatgpt.com`、`openai.com`、`oaistatic.com`、`oaiusercontent.com`、`oaistatsig.com`、`openaimerge.com`
- `tiktok.com`、`tiktokcdn.com`、`tiktokcdn-us.com`、`tiktokv.com`、`tiktokv.us`、`ttwstatic.com`、`ttlivecdn.com`。广告、商业登录和分析域名的直连规则优先。

以下为精确匹配的登录、验证和页面依赖：

- `challenges.cloudflare.com`
- `cdn.workos.com`、`forwarder.workos.com`、`frontend-apps-multi-region.workos.com`、`setup.workos.com`
- `images.workoscdn.com`、`workos.imgix.net`
- `o207216.ingest.sentry.io`、`o33249.ingest.us.sentry.io`

普通浏览器的域名和依赖清单以 PAC 为准。直连回到新电脑自己的网络出口，出口地区由新电脑的网络决定。

## 节点和直连回退

- 全局覆写从当前订阅自动收集有效节点。切换节点、切换或新增订阅时，继续到「统一代理」确认所选节点。订阅刷新有单独的下载通路，遇到 TLS 错误可以在 Clash 的订阅设置里切换其下载方式。
- `MATCH,统一代理` 约束**已经进入 Clash** 的公网流量。由 Windows 或浏览器直接发出的连接走系统网络。
- 启用了进程守护时，Clash 退出或本地 SOCKS 服务不可用，守护会停止它管理的 ProxyBridge，后续应用连接恢复本机出口。原有连接可能需要重连。节点超时但 Clash 本地服务仍正常时，要在 Clash 里换节点。
- 浏览器的 `PROXY …; DIRECT` 是候补顺序。具体由浏览器在代理连接失败时决定是否重试；上游慢、收到错误响应或已建立的连接中断时，可能仍须刷新或换节点。

回退到直连是本套配置保留的行为。需要始终使用代理的环境，应先修改回退策略再启用。
