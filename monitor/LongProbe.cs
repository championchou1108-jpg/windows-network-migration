using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace OpenAIProxyMonitor
{
    internal static class LongProbe
    {
        private const string Host = "chatgpt.com";
        internal const string CodexPath = "/backend-api/codex/responses";
        private static readonly HashSet<string> Sections = new HashSet<string>(StringComparer.Ordinal)
        { "hosts", "ipv6", "dns", "interface-name", "tcp-concurrent" };
        private static readonly Uri CodexEndpoint = new Uri("https://" + Host + CodexPath);

        public static async Task<int> CheckDirect(string url, string expected, CancellationToken token)
        {
            var endpoint = new Uri(url);
            using (var session = new Session(0))
                return await session.Measure(token, endpoint, expected, 5500).ConfigureAwait(false);
        }

        public static async Task Run(ProxyRoster roster, ProbeSubscriptions catalog, NodeScore[] scores, IProgress<ProbeProgress> progress, int seconds, int sampleSeconds, CancellationToken token)
        {
            var proxied = scores.Where(s => !s.IsDirect).ToArray();
            using (var core = proxied.Length == 0 ? null : await IsolatedCore.Start(roster.Pipe, catalog, proxied, token).ConfigureAwait(false))
            {
                int nextPort = 0;
                var sessions = scores.Select(s => new Session(s.IsDirect ? 0 : core.Ports[nextPort++])).ToArray();
                var observations = scores.Select(x => new List<int>()).ToArray();
                var watch = Stopwatch.StartNew();
                var end = DateTime.UtcNow.AddSeconds(seconds);
                var locker = new object();
                Action publish = () =>
                {
                    lock (locker) progress.Report(new ProbeProgress {
                        Phase = ProbePhase.Long, Stage = "Codex 入口长测 · " + scores.Length + " 条线路",
                        EndsUtc = end, Scores = Ranker.Snapshot(Ranker.OrderLong(scores))
                    });
                };
                try
                {
                    foreach (var score in scores) score.LinkState = "连接中";
                    publish();
                    var work = Enumerable.Range(0, scores.Length).Select(async i =>
                    {
                        for (int at = 0; at <= seconds; at += sampleSeconds)
                        {
                            var delay = TimeSpan.FromSeconds(at) - watch.Elapsed;
                            while (delay > TimeSpan.Zero)
                            {
                                await Task.Delay(Math.Min(1000, (int)Math.Ceiling(delay.TotalMilliseconds)), token).ConfigureAwait(false);
                                if (sessions[i].ObserveClosed())
                                {
                                    lock (locker) scores[i].LinkState = "连接断开";
                                    publish();
                                }
                                delay = TimeSpan.FromSeconds(at) - watch.Elapsed;
                            }
                            int elapsed = await sessions[i].Measure(token).ConfigureAwait(false);
                            lock (locker)
                            {
                                observations[i].Add(elapsed);
                                scores[i].LongSamples = observations[i].ToArray();
                                scores[i].Connections = sessions[i].Connections;
                                scores[i].LinkState = elapsed > 0 ? (sessions[i].Connected ? "在线" : "已关闭") : sessions[i].LastFailure;
                            }
                            publish();
                        }
                    }).ToArray();
                    await Task.WhenAll(work).ConfigureAwait(false);
                }
                finally
                {
                    foreach (var session in sessions) session.Dispose();
                }
            }
        }

        private sealed class Session : IDisposable
        {
            private readonly int port;
            private TcpClient tcp;
            private SslStream tls;
            public string LastFailure { get; private set; }
            public int Connections { get; private set; }
            public bool Connected { get { return tls != null; } }
            public Session(int port) { this.port = port; }

            public bool ObserveClosed()
            {
                if (!Connected || tcp == null) return false;
                var socket = tcp.Client;
                try
                {
                    if (!socket.Poll(0, SelectMode.SelectError) &&
                        !(socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0)) return false;
                }
                catch (SocketException) { }
                Dispose();
                return true;
            }

            public async Task<int> Measure(CancellationToken token, Uri endpoint = null, string expected = "405", int timeoutMs = 6500)
            {
                endpoint = endpoint ?? CodexEndpoint;
                var watch = Stopwatch.StartNew();
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    timeout.CancelAfter(timeoutMs);
                    using (timeout.Token.Register(AbortSocket))
                    {
                        try
                        {
                            if (tls == null) await Connect(endpoint, timeout.Token).ConfigureAwait(false);
                            var request = Encoding.ASCII.GetBytes("HEAD " + endpoint.PathAndQuery + " HTTP/1.1\r\nHost: " + endpoint.Host +
                                "\r\nUser-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36\r\nConnection: keep-alive\r\n\r\n");
                            var stream = tls;
                            await stream.WriteAsync(request, 0, request.Length, timeout.Token).ConfigureAwait(false);
                            var response = await ReadHeaders(stream, timeout.Token).ConfigureAwait(false);
                            int status = Status(response);
                            bool closing = Regex.IsMatch(response, @"(?im)^Connection:\s*close\s*$");
                            bool accepted = expected == "405" ? status == 405 : status >= 200 && status < 400;
                            if (closing || !accepted) Dispose();
                            if (accepted) return Math.Max(1, (int)watch.ElapsedMilliseconds);
                            LastFailure = "HTTP " + status;
                            return 0;
                        }
                        catch (Exception e)
                        {
                            Dispose();
                            token.ThrowIfCancellationRequested();
                            if (!(e is SocketException || e is IOException || e is OperationCanceledException ||
                                e is InvalidOperationException || e is System.Security.Authentication.AuthenticationException)) throw;
                            LastFailure = timeout.IsCancellationRequested ? "响应超时" :
                                e is AuthenticationException ? "TLS 失败" : "连接断开";
                            return 0;
                        }
                    }
                }
            }

            private async Task Connect(Uri endpoint, CancellationToken token)
            {
                bool dual = port == 0 && Socket.OSSupportsIPv6;
                tcp = new TcpClient(dual ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork) { NoDelay = true };
                if (dual) tcp.Client.DualMode = true;
                token.ThrowIfCancellationRequested();
                if (port == 0) await tcp.ConnectAsync(endpoint.Host, endpoint.Port).ConfigureAwait(false);
                else await tcp.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
                var raw = tcp.GetStream();
                if (port != 0)
                {
                    var connect = Encoding.ASCII.GetBytes("CONNECT " + endpoint.Host + ":443 HTTP/1.1\r\nHost: " + endpoint.Host + ":443\r\n\r\n");
                    await raw.WriteAsync(connect, 0, connect.Length, token).ConfigureAwait(false);
                    if (Status(await ReadHeaders(raw, token).ConfigureAwait(false)) != 200) throw new IOException("本地测试代理拒绝连接");
                }
                tls = new SslStream(raw, false);
                await tls.AuthenticateAsClientAsync(endpoint.Host, null, SslProtocols.Tls12, false).ConfigureAwait(false);
                Connections++;
            }

            private static async Task<string> ReadHeaders(Stream stream, CancellationToken token)
            {
                var block = new byte[2048];
                using (var result = new MemoryStream())
                {
                    while (result.Length < 32768)
                    {
                        int read = await stream.ReadAsync(block, 0, block.Length, token).ConfigureAwait(false);
                        if (read == 0) break;
                        result.Write(block, 0, read);
                        var text = Encoding.ASCII.GetString(result.GetBuffer(), 0, (int)result.Length);
                        if (text.Contains("\r\n\r\n")) return text;
                    }
                }
                throw new IOException("连接关闭或缺少 HTTP 响应头");
            }

            private static int Status(string response)
            {
                int value;
                var parts = response.Split(' ');
                return parts.Length > 1 && int.TryParse(parts[1], out value) ? value : 0;
            }

            private void AbortSocket()
            {
                // TcpClient.Close clears the socket while the Framework's pending EndConnect still needs it.
                var client = tcp;
                if (client == null) return;
                var socket = client.Client;
                if (socket != null) socket.Close();
            }

            public void Dispose()
            {
                var secure = tls;
                tls = null;
                if (secure != null) secure.Dispose();
                if (tcp != null) tcp.Close();
                tcp = null;
            }
        }

        private static StringBuilder BaseConfig(string original)
        {
            var result = new StringBuilder("mode: rule\r\nallow-lan: false\r\nbind-address: 127.0.0.1\r\nlog-level: silent\r\n" +
                "geo-auto-update: false\r\ntun: {enable: false}\r\nprofile: {store-selected: false, store-fake-ip: false}\r\nrules: ['MATCH,REJECT']\r\n");
            string section = null;
            foreach (var line in original.Split('\n'))
            {
                string value = line.TrimEnd('\r');
                if (value.Length == 0 || value.StartsWith("#", StringComparison.Ordinal)) continue;
                if (!char.IsWhiteSpace(value[0]) && value[0] != '-')
                {
                    int colon = value.IndexOf(':');
                    section = colon > 0 ? value.Substring(0, colon).Trim('\'', '"') : null;
                }
                if (section == null || !Sections.Contains(section)) continue;
                if (section == "dns" && Regex.IsMatch(value, @"^\s+listen:")) value = "  listen: 127.0.0.1:0";
                result.AppendLine(value);
            }
            return result;
        }

        internal static string BuildSubscriptionConfig(string original, ProbeSubscription[] subscriptions, NodeScore[] scores, int[] ports, string pipe)
        {
            var serializer = new JavaScriptSerializer();
            // Use the current core's DNS and network options while each provider owns its own node names.
            var result = BaseConfig(original);
            result.AppendLine("external-controller-pipe: " + serializer.Serialize(@"\\.\pipe\" + pipe));
            result.AppendLine("proxy-providers:");
            foreach (var profile in subscriptions)
            {
                result.AppendLine("  " + serializer.Serialize(profile.Id) + ":");
                result.AppendLine("    type: file");
                result.AppendLine("    path: " + serializer.Serialize("./" + profile.Id + ".yaml"));
                result.AppendLine("    health-check: {enable: false}");
            }
            result.AppendLine("proxy-groups:");
            if (scores.Length == 0)
            {
                result.AppendLine("  - { name: oaipm-inventory, type: select, empty-fallback: REJECT, use: [" +
                    string.Join(", ", subscriptions.Select(p => serializer.Serialize(p.Id))) + "] }");
                return result.ToString();
            }
            for (int i = 0; i < scores.Length; i++)
            {
                result.AppendLine("  - { name: oaipm-line-" + i + ", type: select, empty-fallback: REJECT, use: [" +
                    serializer.Serialize(scores[i].ProviderId) + "], filter: " + serializer.Serialize("^" + Regex.Escape(scores[i].Node) + "$") + " }");
            }
            result.AppendLine("listeners:");
            for (int i = 0; i < scores.Length; i++)
                result.AppendLine("  - { name: oaipm-port-" + i + ", type: http, listen: 127.0.0.1, port: " +
                    ports[i].ToString(CultureInfo.InvariantCulture) + ", proxy: oaipm-line-" + i + " }");
            return result.ToString();
        }

        internal sealed class IsolatedCore : IDisposable
        {
            public int[] Ports;
            public string Pipe;
            private Process child;
            private string directory;
            public static async Task<IsolatedCore> Start(string pipe, ProbeSubscriptions catalog, NodeScore[] scores, CancellationToken token)
            {
                string source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "mihomo-party", "work", "config.yaml");
                string binary = null;
                using (var query = new System.Management.ManagementObjectSearcher("SELECT CommandLine, ExecutablePath FROM Win32_Process WHERE Name = 'mihomo.exe' OR Name = 'mihomo-alpha.exe' OR Name = 'mihomo-smart.exe'"))
                using (var cores = query.Get())
                    foreach (System.Management.ManagementObject process in cores)
                        using (process)
                    {
                        var command = process["CommandLine"] as string ?? "";
                        var path = process["ExecutablePath"] as string;
                        if (path == null || command.IndexOf(@"\\.\pipe\" + pipe, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        binary = path;
                        break;
                    }
                if (binary == null) throw new IOException("找不到当前 Clash Party 内核");
                var instance = "oaipm-" + Guid.NewGuid().ToString("N");
                var runner = new IsolatedCore { Ports = PortsFor(scores.Length), Pipe = instance, directory = Path.Combine(Path.GetTempPath(), instance) };
                try
                {
                    Directory.CreateDirectory(runner.directory);
                    var config = Path.Combine(runner.directory, "probe.yaml");
                    string data;
                    using (var file = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(file)) data = reader.ReadToEnd();
                    var profiles = catalog.Items.Where(x => File.Exists(x.Path) && (scores.Length == 0 || scores.Any(s => s.ProviderId == x.Id))).ToArray();
                    if (profiles.Length == 0) throw new IOException("没有可读取的本地订阅");
                    foreach (var profile in profiles)
                        File.Copy(profile.Path, Path.Combine(runner.directory, profile.Id + ".yaml"));
                    File.WriteAllText(config, BuildSubscriptionConfig(data, profiles, scores, runner.Ports, runner.Pipe), new UTF8Encoding(false));
                    var info = new ProcessStartInfo(binary, "-d \"" + runner.directory + "\" -f \"" + config + "\"") {
                        UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
                    };
                    runner.child = Process.Start(info);
                    for (int i = 0; i < 45; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        if (runner.child.HasExited) throw new IOException("当前订阅无法启动隔离长测");
                        if (scores.Length == 0)
                        {
                            try { if (await new MihomoClient().Ready(runner.Pipe, token).ConfigureAwait(false)) return runner; }
                            catch (IOException) { }
                            catch (TimeoutException) { }
                        }
                        else
                        {
                            var checks = await Task.WhenAll(runner.Ports.Select(Ready)).ConfigureAwait(false);
                            if (checks.All(x => x)) return runner;
                        }
                        await Task.Delay(130, token).ConfigureAwait(false);
                    }
                    throw new IOException("隔离长测没有就绪");
                }
                catch { runner.Dispose(); throw; }
            }

            private static int[] PortsFor(int count)
            {
                var sockets = new List<TcpListener>();
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        var server = new TcpListener(IPAddress.Loopback, 0);
                        server.Start();
                        sockets.Add(server);
                    }
                    return sockets.Select(s => ((IPEndPoint)s.LocalEndpoint).Port).ToArray();
                }
                finally { foreach (var server in sockets) server.Stop(); }
            }

            private static async Task<bool> Ready(int port)
            {
                using (var tcp = new TcpClient())
                {
                    try
                    {
                        var connection = tcp.ConnectAsync(IPAddress.Loopback, port);
                        if (await Task.WhenAny(connection, Task.Delay(300)).ConfigureAwait(false) != connection) return false;
                        await connection.ConfigureAwait(false);
                        return true;
                    }
                    catch (SocketException) { return false; }
                }
            }

            public void Dispose()
            {
                if (child != null)
                {
                    try { if (!child.HasExited) { child.Kill(); child.WaitForExit(2000); } }
                    catch (InvalidOperationException) { }
                    finally { child.Dispose(); }
                }
                try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
