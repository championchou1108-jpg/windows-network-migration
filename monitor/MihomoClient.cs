using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace OpenAIProxyMonitor
{
    internal enum HealthOutcome { Reachable, Timeout, Failed, Unavailable }
    internal sealed class NodeHealth
    {
        public HealthOutcome Outcome;
        public int Milliseconds;
        public DateTime ObservedUtc;
    }

    internal sealed class ProxyRoster
    {
        public string Pipe, Group, Selected, Scope, ProfileId;
        public string[] Nodes;
    }

    internal sealed class ObservedConnection
    {
        public string Id, Route;
        public long Download, Upload;
        public bool HasCounters = true;
    }

    internal sealed class MihomoClient
    {
        private const string PreferredGroup = "统一代理";
        private const int ResponseLimit = 12 * 1024 * 1024;
        private static readonly Regex PipeArgument = new Regex(@"(?:^|\s)-ext-ctl-pipe(?:=|\s+)(?:""([^""]+)""|(\S+))", RegexOptions.IgnoreCase);
        private static readonly Regex NonNode = new Regex(@"下载专用|剩余流量|套餐到期|流量重置|订阅到期|到期时间|官网地址|expire|traffic|reset", RegexOptions.IgnoreCase);
        private static readonly HashSet<string> VirtualNodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "Direct", "Reject", "RejectDrop", "Compatible", "Pass", "PassRule", "Dns", "Rematch" };
        private static readonly string[] OpenAiDomains = { "chatgpt.com", "openai.com", "oaistatic.com", "oaiusercontent.com", "oaistatsig.com", "openaimerge.com" };
        private readonly string clashData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "mihomo-party");

        public string DiscoverPipe()
        {
            var names = new List<string>();
            using (var query = new ManagementObjectSearcher("SELECT CommandLine FROM Win32_Process WHERE Name = 'mihomo.exe' OR Name = 'mihomo-alpha.exe' OR Name = 'mihomo-smart.exe'"))
            using (var matches = query.Get())
                foreach (ManagementObject process in matches)
                    using (process)
                    {
                        var match = PipeArgument.Match(process["CommandLine"] as string ?? "");
                        if (!match.Success) continue;
                        var value = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                        const string prefix = @"\\.\pipe\";
                        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) names.Add(value.Substring(prefix.Length));
                    }
            return names.FirstOrDefault(n => n.StartsWith(@"MihomoParty\", StringComparison.OrdinalIgnoreCase)) ?? names.FirstOrDefault();
        }

        public async Task<ProxyRoster> ReadRoster(string pipe, CancellationToken token)
        {
            var root = (await Get(pipe, "/proxies", 2500, token).ConfigureAwait(false)).Data;
            var all = Map(Value(root, "proxies"));
            var group = all.ContainsKey(PreferredGroup) ? PreferredGroup : "GLOBAL";
            var members = Map(Value(all, group));
            if (members.Count == 0) throw new InvalidDataException("Clash 没有返回代理组");
            var nodes = new HashSet<string>(StringComparer.Ordinal);
            Gather(group, all, new HashSet<string>(StringComparer.Ordinal), nodes);
            string[] names = nodes.OrderBy(n => n, StringComparer.Ordinal).ToArray();
            string source = ReadActiveProfileId();
            string configVersion = File.GetLastWriteTimeUtc(Path.Combine(clashData, "work", "config.yaml")).Ticks.ToString(CultureInfo.InvariantCulture);
            var scope = pipe + "\n" + source + "\n" + configVersion + "\n" + group + "\n" + string.Join("\n", names);
            return new ProxyRoster { Pipe = pipe, Group = group, Selected = Text(Value(members, "now")), Scope = scope, Nodes = names, ProfileId = source };
        }

        private string ReadActiveProfileId()
        {
            try
            {
                using (var stream = new FileStream(Path.Combine(clashData, "profile.yaml"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                        if (line.StartsWith("current:", StringComparison.Ordinal)) return line.Substring(8).Trim().Trim('\'', '"');
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return "";
        }

        private static void Gather(string name, IDictionary<string, object> all, HashSet<string> visited, HashSet<string> nodes)
        {
            if (!visited.Add(name) || !all.ContainsKey(name)) return;
            var info = Map(all[name]);
            object members = Value(info, "all");
            if (members != null)
            {
                foreach (var member in Items(members)) Gather(Text(member), all, visited, nodes);
            }
            else if (!VirtualNodes.Contains(Text(Value(info, "type"))) && !NonNode.IsMatch(name)) nodes.Add(name);
        }

        public async Task<ObservedConnection[]> ReadConnections(string pipe, CancellationToken token)
        {
            var reply = await Get(pipe, "/connections", 2500, token).ConfigureAwait(false);
            return Items(Value(reply.Data, "connections")).Select(Map).Where(c =>
                IsOpenAi(Text(Value(Map(Value(c, "metadata")), "host"))))
                .Select(c => new ObservedConnection {
                    Id = Text(Value(c, "id")), Route = Text(Items(Value(c, "chains")).FirstOrDefault()),
                    Download = Number(Value(c, "download")), Upload = Number(Value(c, "upload"))
                }).Where(c => !string.IsNullOrEmpty(c.Id)).ToArray();
        }

        public static bool IsOpenAi(string host)
        {
            host = host.TrimEnd('.');
            return OpenAiDomains.Any(domain => host.Equals(domain, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));
        }

        public async Task<NodeScore[]> ReadProbeNodes(string pipe, ProbeSubscriptions catalog, CancellationToken token)
        {
            NodeScore[] previous = new NodeScore[0];
            for (int attempt = 0; attempt < 30; attempt++)
            {
                var read = await ReadLoadedProbeNodes(pipe, catalog, token).ConfigureAwait(false);
                if (read.Length > 0 && read.Select(n => n.ProviderId).Distinct().Count() == catalog.Items.Count(p => File.Exists(p.Path))) return read;
                previous = read;
                await Task.Delay(200, token).ConfigureAwait(false);
            }
            return previous;
        }

        private async Task<NodeScore[]> ReadLoadedProbeNodes(string pipe, ProbeSubscriptions catalog, CancellationToken token)
        {
            var response = await Get(pipe, "/providers/proxies", 4000, token).ConfigureAwait(false);
            if (response.Status != 200) throw new IOException("隔离内核未返回订阅节点");
            var providers = Map(Value(response.Data, "providers"));
            return catalog.Items.SelectMany(profile => Items(Value(Map(Value(providers, profile.Id)), "proxies")).Select(Map)
                .Where(p => !VirtualNodes.Contains(Text(Value(p, "type"))))
                .Select(p => Text(Value(p, "name"))).Where(n => n.Length > 0 && !NonNode.IsMatch(n)).Distinct(StringComparer.Ordinal)
                .Select(n => new NodeScore { Node = n, Subscription = profile.Name, ProviderId = profile.Id, Samples = new int[0] })).ToArray();
        }

        public async Task<bool> Ready(string pipe, CancellationToken token)
        {
            return (await Get(pipe, "/version", 1500, token).ConfigureAwait(false)).Status == 200;
        }

        public async Task<int?> Check(string pipe, string node, string url, string status, CancellationToken token, string provider = null)
        {
            var probe = await CheckEndpoint(pipe, node, url, status, token, provider).ConfigureAwait(false);
            return probe.Outcome == HealthOutcome.Reachable ? (int?)probe.Milliseconds : null;
        }

        private async Task<NodeHealth> CheckEndpoint(string pipe, string node, string url, string status, CancellationToken token, string provider)
        {
            var path = (provider == null ? "/proxies/" : "/providers/proxies/" + Uri.EscapeDataString(provider) + "/") + Uri.EscapeDataString(node);
            var address = path + (provider == null ? "/delay" : "/healthcheck") + "?url=" + Uri.EscapeDataString(url) + "&timeout=5500&expected=" + status;
            var clock = Stopwatch.StartNew();
            var result = await Get(pipe, address, 7200, token).ConfigureAwait(false);
            var elapsed = (int)clock.ElapsedMilliseconds;
            if (result.Status == 504) return Health(HealthOutcome.Timeout, 0);
            if (result.Status != 200 || Number(Value(result.Data, "delay")) <= 0)
                return Health(result.Status == 503 || result.Status == 200 ? HealthOutcome.Failed : HealthOutcome.Unavailable, 0);

            // This core can return a positive delay when the HTTP status did not match.
            // Its per-URL history records the status mismatch as zero.
            var info = await Get(pipe, path, 2500, token).ConfigureAwait(false);
            var history = Map(Value(Map(Value(info.Data, "extra")), url));
            var latest = Map(Items(Value(history, "history")).LastOrDefault());
            if (info.Status != 200 || latest.Count == 0) return Health(HealthOutcome.Unavailable, 0);
            if (Number(Value(latest, "delay")) != Number(Value(result.Data, "delay"))) return Health(HealthOutcome.Failed, 0);
            return Health(HealthOutcome.Reachable, Math.Max(1, elapsed));
        }

        private static NodeHealth Health(HealthOutcome outcome, int ms)
        {
            return new NodeHealth { Outcome = outcome, Milliseconds = ms, ObservedUtc = DateTime.UtcNow };
        }

        private sealed class Response
        {
            public int Status;
            public IDictionary<string, object> Data;
        }

        private static async Task<Response> Get(string pipe, string path, int milliseconds, CancellationToken token)
        {
            using (var stream = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous))
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (timeout.Token.Register(delegate { stream.Dispose(); }))
            {
                timeout.CancelAfter(milliseconds);
                try
                {
                    await Task.Run(() => stream.Connect(Math.Min(1000, milliseconds)), timeout.Token).ConfigureAwait(false);
                    var request = Encoding.ASCII.GetBytes("GET " + path + " HTTP/1.1\r\nHost: localhost\r\nAccept: application/json\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(request, 0, request.Length, timeout.Token).ConfigureAwait(false);
                    using (var buffer = new MemoryStream())
                    {
                        byte[] block = new byte[16384];
                        int received;
                        while ((received = await stream.ReadAsync(block, 0, block.Length, timeout.Token).ConfigureAwait(false)) > 0)
                        {
                            if (buffer.Length + received > ResponseLimit) throw new InvalidDataException("Clash 响应过大");
                            buffer.Write(block, 0, received);
                        }
                        timeout.Token.ThrowIfCancellationRequested();
                        return ParseResponse(buffer.ToArray());
                    }
                }
                catch (ObjectDisposedException) { token.ThrowIfCancellationRequested(); throw new IOException("Clash 接口超时"); }
                catch (OperationCanceledException) { token.ThrowIfCancellationRequested(); throw new IOException("Clash 接口超时"); }
            }
        }

        private static Response ParseResponse(byte[] bytes)
        {
            int split = Array.IndexOf(bytes, (byte)'\r');
            while (split >= 0 && (split + 3 >= bytes.Length || bytes[split + 1] != '\n' || bytes[split + 2] != '\r' || bytes[split + 3] != '\n'))
                split = Array.IndexOf(bytes, (byte)'\r', split + 1);
            if (split < 0) throw new InvalidDataException("Clash 没有返回 HTTP 响应");
            string header = Encoding.ASCII.GetString(bytes, 0, split);
            string[] start = header.Split(' ');
            int status;
            if (start.Length < 2 || !int.TryParse(start[1], out status)) throw new InvalidDataException("无效的 Clash HTTP 响应");
            if (status != 200) return new Response { Status = status, Data = Map(null) };
            int position = split + 4;
            string content;
            if (header.IndexOf("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                using (var body = new MemoryStream())
                {
                    while (position < bytes.Length)
                    {
                        int end = Array.IndexOf(bytes, (byte)'\r', position);
                        int length;
                        if (end < 0 || !int.TryParse(Encoding.ASCII.GetString(bytes, position, end - position).Split(';')[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out length))
                            throw new InvalidDataException("无效的 Clash 响应分块");
                        if (length == 0) break;
                        position = end + 2;
                        if (length < 0 || (long)position + length + 2 > bytes.Length) throw new InvalidDataException("Clash 响应不完整");
                        body.Write(bytes, position, length);
                        position += length + 2;
                    }
                    content = Encoding.UTF8.GetString(body.ToArray());
                }
            }
            else content = Encoding.UTF8.GetString(bytes, position, bytes.Length - position);
            return new Response { Status = status, Data = Map(new JavaScriptSerializer { MaxJsonLength = ResponseLimit }.DeserializeObject(content)) };
        }

        private static IDictionary<string, object> Map(object input)
        {
            return input as IDictionary<string, object> ?? new Dictionary<string, object>();
        }

        private static object Value(IDictionary<string, object> input, string key)
        {
            object value;
            return input.TryGetValue(key, out value) ? value : null;
        }

        private static IEnumerable<object> Items(object input)
        {
            return input is IEnumerable && !(input is string) ? ((IEnumerable)input).Cast<object>() : Enumerable.Empty<object>();
        }

        private static string Text(object o) { return o as string ?? ""; }
        private static long Number(object o) { return o is int || o is long ? Convert.ToInt64(o, CultureInfo.InvariantCulture) : 0; }
    }
}
