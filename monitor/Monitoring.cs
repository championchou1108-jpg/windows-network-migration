using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace OpenAIProxyMonitor
{
    internal sealed class Reading
    {
        public bool? Internet;
        public ProxyRoster Roster;
        public ObservedConnection[] Connections = new ObservedConnection[0];
        public ObservedConnection[] DirectConnections = new ObservedConnection[0];
        public DateTime[] Faults = new DateTime[0];
        public NodeFault[] NodeFaults = new NodeFault[0], CodexIncidents = new NodeFault[0], NetworkIncidents = new NodeFault[0];
        public NodeFault RecentLocalFault, RecentCodexFault, RecentClashNodeFault;
        public ModelRoute[] ModelRoutes = new ModelRoute[0];
        public bool CanReadModelRoutes, DesktopModelCaptureActive;
        public ModelProbeReceipt LastModelProbe;
        public bool CanReadConnections, CanReadCodex;
        public bool CanProbeDirect, CanReadDirect;
    }

    internal sealed class LocalMonitor
    {
        public readonly MihomoClient Clash = new MihomoClient();
        private readonly ErrorReader errors = new ErrorReader();
        private string pipe;

        public async Task<Reading> Read(CancellationToken token)
        {
            var reading = new Reading { Internet = IsOnline() };
            reading.Faults = errors.NewFaults(out reading.CanReadCodex);
            try
            {
                try
                {
                    if (pipe == null) pipe = Clash.DiscoverPipe();
                    if (pipe == null) return reading;
                    reading.Roster = await Clash.ReadRoster(pipe, token).ConfigureAwait(false);
                }
                catch (IOException) { pipe = null; return reading; }
                catch (TimeoutException) { pipe = null; return reading; }
                catch (UnauthorizedAccessException) { pipe = null; return reading; }
                catch (System.Management.ManagementException) { pipe = null; return reading; }

                errors.ReadNodeFaults(reading);
                try
                {
                    reading.Connections = await Clash.ReadConnections(pipe, token).ConfigureAwait(false);
                    reading.CanReadConnections = true;
                }
                catch (IOException) { }
                catch (TimeoutException) { }
                return reading;
            }
            finally
            {
                if (!token.IsCancellationRequested)
                {
                    ReadDirect(reading);
                    errors.ReadHistory(reading);
                    errors.ReadModelRoutes(reading);
                }
            }
        }

        private static void ReadDirect(Reading reading)
        {
            try
            {
                reading.CanProbeDirect = !NativeConnections.HasTunnel();
                if (!reading.CanProbeDirect || !NativeConnections.CanObserveCodex()) return;
                reading.DirectConnections = NativeConnections.Read();
                reading.CanReadDirect = true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (KeyNotFoundException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private static bool? IsOnline()
        {
            object instance = null;
            try
            {
                Type type = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"));
                instance = Activator.CreateInstance(type);
                return (bool)type.InvokeMember("IsConnectedToInternet", BindingFlags.GetProperty, null, instance, null);
            }
            catch (COMException) { }
            catch (TargetInvocationException) { }
            catch (MissingMethodException) { }
            finally { if (instance != null && Marshal.IsComObject(instance)) Marshal.ReleaseComObject(instance); }
            return NetworkInterface.GetIsNetworkAvailable() ? (bool?)null : false;
        }
    }

    internal sealed partial class ErrorReader
    {
        private const int SqliteRow = 100;
        private static readonly Regex OpenAiText = new Regex(@"\b(?:[a-z0-9-]+\.)*(?:chatgpt\.com|openai\.com|oaistatic\.com|oaiusercontent\.com)(?:\b|:)", RegexOptions.IgnoreCase);
        private static readonly Regex Fault = new Regex(@"stream disconnected|stream closed|stream terminated|error sending request|connection failed|connection reset|connection abort|connection timed out|i/o timeout|deadline exceeded|handshake.{0,25}(?:fail|timeout)|\b1005[34]\b|\bconnectex\b", RegexOptions.IgnoreCase);
        private static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private readonly DateTime started = DateTime.UtcNow;
        private readonly string codexDirectory = Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        private readonly string clashDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "mihomo-party", "logs");
        private string database, coreFile;
        private long lastId, offset;
        private string partial = "";
        private string nodeScope, nodeFile, nodePartial = "";
        private string selectedNode;
        private long nodeOffset;
        private Dictionary<string, string> endpoints = new Dictionary<string, string>();
        private readonly List<NodeFault> nodeHistory = new List<NodeFault>();
        private readonly List<NodeFault> codexHistory = new List<NodeFault>();
        private readonly List<NodeFault> localHistory = new List<NodeFault>();
        private NodeFault[] forwarderHistory = new NodeFault[0];
        private DateTime lastForwarderWrite;
        private DateTime titleIndexWrite, titleRefreshAfter;
        private readonly Dictionary<string, string> indexedTitles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> stateTitles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private bool? previousNetwork;
        private bool previousClash;

        public DateTime[] NewFaults(out bool canReadCodex)
        {
            var hits = new List<DateTime>();
            canReadCodex = ReadCodex(hits);
            ReadClash(hits);
            return hits.ToArray();
        }

        public void ReadNodeFaults(Reading reading)
        {
            var roster = reading.Roster;
            selectedNode = roster.Selected;
            string path = Path.Combine(clashDirectory, "core-" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
            bool seed = nodeScope != roster.Scope;
            try
            {
                if (seed)
                {
                    var config = Path.Combine(Directory.GetParent(clashDirectory).FullName, "work", "config.yaml");
                    using (var stream = new FileStream(config, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(stream)) endpoints = NodeFault.ReadEndpoints(reader);
                    nodeScope = roster.Scope;
                    nodeHistory.Clear();
                    nodeFile = null;
                }
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (nodeFile != path || nodeOffset > stream.Length)
                    {
                        nodeOffset = seed ? Math.Max(0, stream.Length - 4 * 1024 * 1024) : 0;
                        nodePartial = "";
                        nodeFile = path;
                    }
                    if (stream.Length > nodeOffset)
                    {
                        const int limit = 4 * 1024 * 1024;
                        if (stream.Length - nodeOffset > limit) { nodeOffset = stream.Length - limit; nodePartial = ""; }
                        stream.Position = nodeOffset;
                        var bytes = new byte[(int)(stream.Length - nodeOffset)];
                        int read = stream.Read(bytes, 0, bytes.Length);
                        nodeOffset = stream.Position;
                        string[] lines = (nodePartial + Encoding.UTF8.GetString(bytes, 0, read)).Split('\n');
                        nodePartial = lines.Last();
                        var found = lines.Take(lines.Length - 1).Select(line => NodeFault.Parse(line, endpoints)).Where(f => f != null).ToArray();
                        if (!seed) reading.NodeFaults = found.Where(f => f.Node != null).ToArray();
                        nodeHistory.AddRange(found);
                        if (nodeHistory.Count > 400) nodeHistory.RemoveRange(0, nodeHistory.Count - 400);
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void ReadHistory(Reading reading)
        {
            var now = DateTime.UtcNow;
            if (reading.Internet == false && previousNetwork == true)
                localHistory.Add(new NodeFault { At = now, Kind = IncidentKind.WindowsNetwork, TargetHost = "Windows 联网状态", Reported = "Windows 判定离线",
                    Detail = "Windows 的联网状态变为离线。这里没有能定位到网卡、路由器或运营商的证据。", Evidence = "IsConnectedToInternet = false" });
            if (reading.Roster == null && previousClash)
                localHistory.Add(new NodeFault { At = now, Kind = IncidentKind.ClashMonitor, TargetHost = "Clash 管理接口", Reported = "Clash 监控接口无响应",
                    Detail = "悬浮窗这次没读到 Clash 的管理数据。实际网络连接是否中断，需要看另外的连接日志。", Evidence = "上次能读取 Clash，当前没有可读的代理组" });
            previousNetwork = reading.Internet;
            previousClash = reading.Roster != null;
            if (localHistory.Count > 10) localHistory.RemoveRange(0, localHistory.Count - 10);
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "CodexBitBrowserProxy", "monitor.log");
            try
            {
                var changed = File.GetLastWriteTimeUtc(path);
                if (changed != lastForwarderWrite && File.Exists(path))
                {
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        stream.Position = Math.Max(0, stream.Length - 64 * 1024);
                        using (var reader = new StreamReader(stream))
                            forwarderHistory = NodeFault.ReadForwarderEvents(reader.ReadToEnd().Split('\n'))
                                .OrderByDescending(f => f.At).Take(8).ToArray();
                    }
                    lastForwarderWrite = changed;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            var local = localHistory.Concat(forwarderHistory).OrderByDescending(f => f.At);
            reading.RecentLocalFault = local.FirstOrDefault();
            reading.RecentCodexFault = codexHistory.OrderByDescending(f => f.At).FirstOrDefault();
            reading.RecentClashNodeFault = nodeHistory.Where(f => f.Node != null && f.Node == selectedNode).OrderByDescending(f => f.At).FirstOrDefault();
            reading.CodexIncidents = codexHistory.OrderByDescending(f => f.At).Take(5).ToArray();
            reading.NetworkIncidents = nodeHistory.Concat(local).OrderByDescending(f => f.At).Take(5).ToArray();
            ReadConversationTitles(reading.CodexIncidents, now);
        }

        private void ReadConversationTitles(NodeFault[] incidents, DateTime now)
        {
            var codexIncidents = incidents.Where(f => f.ConversationId != null).ToArray();
            if (codexIncidents.Length == 0) return;
            if (now >= titleRefreshAfter)
            {
                titleRefreshAfter = now.AddSeconds(5);
                try
                {
                    var path = Path.Combine(codexDirectory, "session_index.jsonl");
                    var changed = File.GetLastWriteTimeUtc(path);
                    if (changed != titleIndexWrite && File.Exists(path))
                    {
                        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        using (var file = new StreamReader(stream))
                        {
                            var json = new JavaScriptSerializer();
                            indexedTitles.Clear();
                            string line;
                            while ((line = file.ReadLine()) != null)
                            {
                                try
                                {
                                    var entry = json.Deserialize<Dictionary<string, string>>(line);
                                    string id, title;
                                    if (entry != null && entry.TryGetValue("id", out id) && !string.IsNullOrWhiteSpace(id) &&
                                        entry.TryGetValue("thread_name", out title) && !string.IsNullOrWhiteSpace(title))
                                        indexedTitles[id] = CleanTitle(title);
                                }
                                catch (ArgumentException) { }
                                catch (InvalidOperationException) { }
                            }
                        }
                        titleIndexWrite = changed;
                    }
                    var missing = codexIncidents.Select(f => f.ConversationId).Distinct().Where(id => !indexedTitles.ContainsKey(id)).ToArray();
                    if (missing.Length > 0) ReadStateTitles(missing);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            foreach (var incident in codexIncidents)
            {
                string title;
                if (indexedTitles.TryGetValue(incident.ConversationId, out title) ||
                    stateTitles.TryGetValue(incident.ConversationId, out title)) incident.ConversationTitle = title;
            }
        }

        private void ReadStateTitles(string[] ids)
        {
            var path = Directory.GetFiles(codexDirectory, "state_*.sqlite").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            if (path == null) return;
            IntPtr db = IntPtr.Zero, statement = IntPtr.Zero;
            try
            {
                if (sqlite3_open_v2(Utf8(path), out db, 1, IntPtr.Zero) != 0) return;
                sqlite3_busy_timeout(db, 100);
                // These IDs have already been normalized by Guid.TryParseExact.
                var sql = "SELECT id, COALESCE(NULLIF(name,''), title) FROM threads WHERE id IN ('" + string.Join("','", ids) + "')";
                if (sqlite3_prepare_v2(db, Utf8(sql), -1, out statement, IntPtr.Zero) != 0) return;
                while (sqlite3_step(statement) == SqliteRow)
                {
                    string id = ReadString(sqlite3_column_text(statement, 0), sqlite3_column_bytes(statement, 0));
                    string title = CleanTitle(ReadString(sqlite3_column_text(statement, 1), sqlite3_column_bytes(statement, 1)));
                    if (id.Length > 0 && title.Length > 0) stateTitles[id] = title;
                }
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            finally
            {
                if (statement != IntPtr.Zero) sqlite3_finalize(statement);
                if (db != IntPtr.Zero) sqlite3_close(db);
            }
        }

        private static string CleanTitle(string value)
        {
            var title = Regex.Replace(value, @"\s+", " ").Trim();
            return title.Length <= 160 ? title : title.Substring(0, 159) + "…";
        }

        private bool ReadCodex(List<DateTime> hits)
        {
            IntPtr db = IntPtr.Zero, statement = IntPtr.Zero;
            try
            {
                if (database == null || !File.Exists(database))
                {
                    database = Directory.GetFiles(codexDirectory, "logs_*.sqlite").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                    lastId = 0;
                }
                if (database == null || sqlite3_open_v2(Utf8(database), out db, 1, IntPtr.Zero) != 0) return false;
                sqlite3_busy_timeout(db, 180);
                long from = (long)(DateTime.UtcNow.AddHours(-6) - UnixEpoch).TotalSeconds;
                var sql = "SELECT id,ts,feedback_log_body,thread_id FROM logs WHERE id>" + lastId.ToString(CultureInfo.InvariantCulture) +
                    " AND ts>=" + from.ToString(CultureInfo.InvariantCulture) +
                    " AND ((target='codex_core::responses_retry' AND level IN ('ERROR','WARN')) OR " +
                    "(target='codex_http_client::client' AND feedback_log_body LIKE '%error sending request%')) ORDER BY id LIMIT 250";
                if (sqlite3_prepare_v2(db, Utf8(sql), -1, out statement, IntPtr.Zero) != 0) return false;
                int code;
                while ((code = sqlite3_step(statement)) == SqliteRow)
                {
                    lastId = sqlite3_column_int64(statement, 0);
                    DateTime time = UnixEpoch.AddSeconds(sqlite3_column_int64(statement, 1));
                    var body = ReadString(sqlite3_column_text(statement, 2), sqlite3_column_bytes(statement, 2));
                    var threadId = ReadString(sqlite3_column_text(statement, 3), sqlite3_column_bytes(statement, 3));
                    var incident = NodeFault.FromCodex(time, body, threadId);
                    if (incident == null) continue;
                    if (!codexHistory.Any(f => f.IsSameCodexFailure(incident)))
                        codexHistory.Add(incident);
                    if (time >= started) hits.Add(time);
                }
                if (codexHistory.Count > 40) codexHistory.RemoveRange(0, codexHistory.Count - 40);
                return code == 101;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            finally
            {
                if (statement != IntPtr.Zero) sqlite3_finalize(statement);
                if (db != IntPtr.Zero) sqlite3_close(db);
            }
        }

        private void ReadClash(List<DateTime> hits)
        {
            var path = Path.Combine(clashDirectory, "core-" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (coreFile != path)
                    {
                        offset = coreFile == null ? stream.Length : 0;
                        coreFile = path;
                        partial = "";
                    }
                    if (offset > stream.Length) { offset = 0; partial = ""; }
                    if (offset == stream.Length) return;
                    const int limit = 256 * 1024;
                    if (stream.Length - offset > limit) { offset = stream.Length - limit; partial = ""; }
                    stream.Position = offset;
                    byte[] bytes = new byte[(int)Math.Min(limit, stream.Length - offset)];
                    var read = stream.Read(bytes, 0, bytes.Length);
                    offset = stream.Position;
                    string[] lines = (partial + Encoding.UTF8.GetString(bytes, 0, read)).Split('\n');
                    partial = lines.Last();
                    foreach (var line in lines.Take(lines.Length - 1))
                    {
                        if (!OpenAiText.IsMatch(line) || !Fault.IsMatch(line)) continue;
                        var match = Regex.Match(line, @"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})?");
                        DateTime time;
                        if (!DateTime.TryParse(match.Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out time)) time = DateTime.UtcNow;
                        if (time >= started) hits.Add(time);
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static byte[] Utf8(string text) { return Encoding.UTF8.GetBytes(text + "\0"); }

        private static string ReadString(IntPtr pointer, int length)
        {
            if (pointer == IntPtr.Zero || length <= 0) return "";
            var bytes = new byte[Math.Min(length, 16 * 1024)];
            Marshal.Copy(pointer, bytes, 0, bytes.Length);
            return Encoding.UTF8.GetString(bytes);
        }

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open_v2(byte[] file, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_busy_timeout(IntPtr db, int milliseconds);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int length, out IntPtr statement, IntPtr tail);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_step(IntPtr statement);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern long sqlite3_column_int64(IntPtr statement, int column);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_bytes(IntPtr statement, int column);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_finalize(IntPtr statement);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close(IntPtr db);
    }
}
