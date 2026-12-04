using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace OpenAIProxyMonitor
{
    internal enum IncidentKind { ClashOutbound, CodexRequest, CodexReply, ClashPort, ClashMonitor, WindowsNetwork }

    internal sealed class NodeFault
    {
        private static readonly Regex Target = new Regex(@"-->\s*(?<target>[a-z0-9.-]+):\d+\s+error:\s*", RegexOptions.IgnoreCase);
        private static readonly Regex Upstream = new Regex(@"^(?<address>\S+)\s+connect error:", RegexOptions.IgnoreCase);
        private static readonly Regex Time = new Regex(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})");
        private static readonly Regex Timeout = new Regex(@"timeout|timed out|deadline exceeded", RegexOptions.IgnoreCase);
        private static readonly Regex Disconnect = new Regex(@"stream (?:disconnected|closed|terminated)|error sending request|connection (?:failed|reset|abort|refused)|broken pipe|unexpected EOF|handshake.{0,25}fail|\b1005[34]\b|\bconnectex\b", RegexOptions.IgnoreCase);
        private static readonly Regex Duration = new Regex(@"\b(?:elapsed|duration|after|took)\s*(?:[=:]\s*|\s+)?(?<value>\d+(?:\.\d+)?)\s*(?<unit>ms|seconds?|s)\b", RegexOptions.IgnoreCase);
        public DateTime At;
        public DateTime? RecoveredAt;
        public IncidentKind Kind;
        public string Node, TargetHost, ProxyGroup;
        public string Reported, Evidence;
        public string ConversationId, ConversationTitle, Detail;
        public int? TimeoutMilliseconds;
        public bool TimedOut;
        public string Description { get { return Reported ?? (TimedOut ? (TimeoutMilliseconds.HasValue ? "超时 " + (TimeoutMilliseconds.Value / 1000.0).ToString("0.##") + " 秒" : "超时 · 时长未知") : "连接中断"); } }
        public bool IsCodex { get { return Kind == IncidentKind.CodexRequest || Kind == IncidentKind.CodexReply; } }

        public string Stage
        {
            get
            {
                switch (Kind)
                {
                    case IncidentKind.CodexRequest: return "Codex 发起请求";
                    case IncidentKind.CodexReply: return "Codex 读取回复";
                    case IncidentKind.ClashPort: return "电脑 → Clash 本地端口";
                    case IncidentKind.ClashMonitor: return "悬浮窗 → Clash 管理接口";
                    case IncidentKind.WindowsNetwork: return "Windows 联网检测";
                    default: return "Clash → 外网";
                }
            }
        }

        public string Status
        {
            get
            {
                switch (Kind)
                {
                    case IncidentKind.CodexRequest: return Reported == "Codex TLS 证书校验失败" ? "证书校验失败" : "发送失败";
                    case IncidentKind.CodexReply: return "回复断开";
                    case IncidentKind.ClashPort: return TimedOut ? "端口超时" : "端口不可用";
                    case IncidentKind.ClashMonitor: return "接口无响应";
                    case IncidentKind.WindowsNetwork: return "系统离线";
                    default: return TimeoutMilliseconds.HasValue ? Description : TimedOut ? "出站超时" : "出站失败";
                }
            }
        }

        public string HistoryTitle
        {
            get
            {
                if (!string.IsNullOrEmpty(ConversationTitle)) return ConversationTitle;
                if (IsCodex) return ConversationId == null ? "Codex · 未记录对话" : "对话标题未知";
                if (!string.IsNullOrEmpty(Node)) return Node;
                return TargetHost;
            }
        }

        public static NodeFault FromCodex(DateTime at, string body, string conversationId = null)
        {
            if (body.IndexOf("Selected model is at capacity", StringComparison.OrdinalIgnoreCase) >= 0) return null;
            bool decoding = body.IndexOf("error decoding response body", StringComparison.OrdinalIgnoreCase) >= 0;
            bool certificate = body.IndexOf("invalid peer certificate", StringComparison.OrdinalIgnoreCase) >= 0;
            bool reply = !certificate && (decoding || body.IndexOf("stream disconnected", StringComparison.OrdinalIgnoreCase) >= 0);
            bool send = body.IndexOf("error sending request", StringComparison.OrdinalIgnoreCase) >= 0 &&
                (body.IndexOf("chatgpt.com/backend-api/codex/responses", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 body.IndexOf("stream connection failed; waiting to retry", StringComparison.OrdinalIgnoreCase) >= 0);
            if (!certificate && !reply && !send) return null;
            Guid id;
            if (certificate)
            {
                bool wrongName = body.IndexOf("certificate not valid for name", StringComparison.OrdinalIgnoreCase) >= 0;
                return new NodeFault { At = at, Kind = IncidentKind.CodexRequest, TargetHost = "chatgpt.com" + LongProbe.CodexPath,
                    Reported = "Codex TLS 证书校验失败", Evidence = wrongName ? "invalid peer certificate · certificate not valid for name" : "invalid peer certificate",
                    ConversationId = Guid.TryParseExact(conversationId, "D", out id) ? id.ToString("D") : null,
                    Detail = wrongName ? "建立 Codex 连接时收到的证书与请求域名不匹配。日志无法定位证书来自哪一跳。" :
                        "建立 Codex 连接时证书验证失败。" };
            }
            string detail = reply ? "Codex 没有收到完整回复。" : "Codex 发起请求时出错，服务器是否收到未知。";
            string evidence = decoding ? "error decoding response body" : reply ? "stream disconnected before completion" : "error sending request";
            var systemCode = Regex.Match(body, @"\bos error\s+(\d{1,6})\b", RegexOptions.IgnoreCase);
            string code = systemCode.Success ? systemCode.Groups[1].Value : "";
            if (code == "10053") detail += "Windows 报告本机中止了已建立的连接，具体触发原因未知。";
            else if (code == "10054") detail += "Windows 收到了连接重置，无法确认是服务器还是中间环节触发。";
            else if (code == "10060" || Timeout.IsMatch(body)) detail += "日志记录了等待超时，未标明超时发生在哪一跳。";
            else if (Disconnect.IsMatch(body)) detail += "日志记录了连接关闭或重置，发起方未知。";
            else detail += "日志未记录是谁先关闭连接。";
            if (systemCode.Success) evidence += " · " + systemCode.Value;
            var concrete = Timeout.Match(body);
            if (concrete.Success) evidence += " · " + concrete.Value;
            return new NodeFault { At = at, Kind = reply ? IncidentKind.CodexReply : IncidentKind.CodexRequest,
                TargetHost = "chatgpt.com" + LongProbe.CodexPath, Reported = reply ? "Codex 回复中断" : "Codex 请求发送失败", Evidence = evidence,
                ConversationId = Guid.TryParseExact(conversationId, "D", out id) ? id.ToString("D") : null, Detail = detail };
        }

        public bool IsSameCodexFailure(NodeFault other)
        {
            return Reported == other.Reported && ConversationId == other.ConversationId && Math.Abs((At - other.At).TotalSeconds) < 4;
        }

        public static NodeFault FromForwarder(string line)
        {
            const string marker = " WAITING_FOR_CLASH_DIRECT ";
            int start = line.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0) return null;
            DateTime at;
            if (!TryTime(line, out at)) return null;
            string reason = line.Substring(start + marker.Length).Trim();
            bool timeout = reason.IndexOf("Local SOCKS connect timed out", StringComparison.OrdinalIgnoreCase) >= 0;
            bool notListening = reason.IndexOf("is not listening", StringComparison.OrdinalIgnoreCase) >= 0;
            string detail = timeout ? "电脑没能在时限内连上 Clash 的本地入口。这次检查还没连到代理节点。" :
                notListening ? "当时没有进程在 Clash 的本地入口监听。日志未记录 Clash 为何没打开端口。" :
                "电脑检查 Clash 本地入口时失败，具体失败环节见下方日志。";
            return new NodeFault { At = at, Kind = IncidentKind.ClashPort, TargetHost = "本机 Clash 端口", Reported = timeout ? "连接 Clash 本地端口超时" : "Clash 本地端口不可用",
                TimedOut = timeout, Detail = detail + "这条记录只涉及使用该入口的应用。",
                Evidence = reason.Length <= 160 ? reason : reason.Substring(0, 159) + "…" };
        }

        public static IEnumerable<NodeFault> ReadForwarderEvents(IEnumerable<string> lines)
        {
            var pending = new List<NodeFault>();
            foreach (string line in lines)
            {
                var failure = FromForwarder(line);
                if (failure != null)
                {
                    pending.Add(failure);
                    yield return failure;
                }
                else if (line.TrimEnd().EndsWith(" ON_LOCAL_READY", StringComparison.Ordinal))
                {
                    DateTime at;
                    if (TryTime(line, out at))
                        foreach (var item in pending.Where(f => f.At <= at)) item.RecoveredAt = at;
                    pending.Clear();
                }
                else if (line.TrimEnd().EndsWith(" OFF", StringComparison.Ordinal)) pending.Clear();
            }
        }

        public static NodeFault Parse(string line, IDictionary<string, string> endpoints)
        {
            var target = Target.Match(line);
            if (!target.Success || !MihomoClient.IsOpenAi(target.Groups["target"].Value)) return null;
            var error = line.Substring(target.Index + target.Length);
            var upstream = Upstream.Match(error);
            string node = null;
            if (upstream.Success) endpoints.TryGetValue(upstream.Groups["address"].Value, out node);
            bool timedOut = Timeout.IsMatch(error);
            if (!timedOut && !Disconnect.IsMatch(error)) return null;
            DateTime stamp;
            if (!TryTime(line, out stamp)) return null;
            var duration = Duration.Match(error);
            double value;
            int? ms = null;
            if (timedOut && duration.Success && double.TryParse(duration.Groups["value"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value))
                ms = (int)Math.Min(int.MaxValue, value * (duration.Groups["unit"].Value.Equals("ms", StringComparison.OrdinalIgnoreCase) ? 1 : 1000));
            var route = Regex.Match(line, @"\bdial (?<group>[^\r\n]+?) \(match [^\r\n]+?\) [^\r\n]*?-->");
            string group = route.Success ? route.Groups["group"].Value : null;
            return new NodeFault { At = stamp, Node = node, TargetHost = target.Groups["target"].Value, TimeoutMilliseconds = ms, TimedOut = timedOut, ProxyGroup = group,
                Detail = (timedOut ? "Clash 连接外网目标时超时。" : "Clash 连接外网目标时失败。") +
                    (node == null ? "日志缺少可唯一对应的节点。" : "日志中的上游地址可对应到这个节点。"),
                Evidence = (timedOut ? Timeout.Match(error).Value : Disconnect.Match(error).Value) +
                    (group == null ? "" : " · Clash 代理组 " + group) };
        }

        private static bool TryTime(string line, out DateTime time)
        {
            return DateTime.TryParse(Time.Match(line).Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out time);
        }

        private static readonly Regex Property = new Regex(@"^\s*(?:-\s+)?(name|server|port):\s*(.*?)\s*$");
        public static Dictionary<string, string> ReadEndpoints(TextReader reader)
        {
            var mapped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string line, name = "", host = "", port = "";
            bool inProxies = false;
            Action flush = () =>
            {
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(host) || string.IsNullOrEmpty(port)) return;
                string key = (host.Contains(":") ? "[" + host.Trim('[', ']') + "]" : host) + ":" + port;
                if (mapped.ContainsKey(key)) ambiguous.Add(key);
                else mapped[key] = name;
            };
            while ((line = reader.ReadLine()) != null)
            {
                if (!inProxies) { inProxies = line.TrimEnd() == "proxies:"; continue; }
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                if (!char.IsWhiteSpace(line[0]) && line[0] != '-') break;
                var field = Property.Match(line);
                if (!field.Success) continue;
                string value = field.Groups[2].Value.Trim('\'', '"');
                switch (field.Groups[1].Value)
                {
                    case "name": flush(); name = value; host = port = ""; break;
                    case "server": host = value; break;
                    case "port": port = value; break;
                }
            }
            flush();
            foreach (string key in ambiguous) mapped.Remove(key);
            return mapped;
        }
    }

    internal sealed class TimeoutGate
    {
        private DateTime lastTrigger, lastEvent;
        private string scope, node;

        public bool ShouldRank(DateTime now, ProxyRoster roster, bool? online, bool alreadyTesting, IEnumerable<NodeFault> events)
        {
            if (roster == null || scope != roster.Scope || node != roster.Selected)
            {
                lastTrigger = lastEvent = DateTime.MinValue;
                scope = roster == null ? null : roster.Scope;
                node = roster == null ? null : roster.Selected;
            }
            if (roster == null || online == false || alreadyTesting || now - lastTrigger < TimeSpan.FromMinutes(5)) return false;
            var confirmed = events.FirstOrDefault(f => !string.IsNullOrEmpty(f.Node) && f.Node == node && f.TimedOut && f.TimeoutMilliseconds >= 10000 &&
                f.At > lastEvent && f.At <= now && now - f.At <= TimeSpan.FromSeconds(25));
            if (confirmed == null) return false;
            lastTrigger = now;
            lastEvent = confirmed.At;
            return true;
        }
    }
}
