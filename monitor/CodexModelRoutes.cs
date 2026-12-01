using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace OpenAIProxyMonitor
{
    internal sealed class ModelRoute
    {
        public string ThreadId, TurnId, Title, Selected, SelectionSource, Requested, Reported, ResponseBodyModel, Evidence;
        public string LastResponseBodyModel;
        public DateTime At, LastResponseBodyAt;
        public bool CapacityRetry, Running, Ended;

        public string State
        {
            get { return Ended ? "已结束" : CapacityRetry ? "容量重试" : Running ? "运行中" : "近期有请求"; }
        }

        public bool Changed
        {
            get { return Reported != null && Requested != null && !String.Equals(Reported, Requested, StringComparison.OrdinalIgnoreCase); }
        }

        public void RememberResponseBody(string model, DateTime at)
        {
            if (model == null || at < LastResponseBodyAt) return;
            LastResponseBodyModel = model;
            LastResponseBodyAt = at;
        }

        public void BeginRequest(string model)
        {
            if (model != null) Requested = model;
            Reported = Evidence = ResponseBodyModel = null;
            CapacityRetry = false;
        }
    }

    internal sealed class ModelProbeReceipt
    {
        public string RequestedModel, ResponseBodyModel, RouteModel;
        public DateTime TestedAtUtc;
    }

    internal sealed partial class ErrorReader
    {
        private const string CapacityText = "Selected model is at capacity";
        private static readonly Regex SampleModel = new Regex(@"\brun_sampling_request\{[^}]*\bmodel=""?([a-z0-9][a-z0-9._-]{0,95})(?=""|[\s}])", RegexOptions.IgnoreCase);
        private static readonly Regex TurnStamp = new Regex(@"\bturn(?:\.id|_id)=""?([a-f0-9-]{36})(?=""|[\s}]|$)", RegexOptions.IgnoreCase);
        private static readonly Regex ValidModel = new Regex(@"\A[a-z0-9][a-z0-9._-]{0,95}\z", RegexOptions.IgnoreCase);
        private static readonly Regex CapturedResponseId = new Regex(@"\Aresp_[a-z0-9_-]{1,150}\z", RegexOptions.IgnoreCase);
        private static readonly Regex TurnEvent = new Regex(@"""type""\s*:\s*""(?:turn_context|task_started|turn_started|task_complete|turn_complete|turn_aborted)""");
        private static readonly Regex ModelReceipt = new Regex(@"\Aserver reported model (?<reported>[a-z0-9][a-z0-9._-]{0,95})(?: \(matches requested model\)| while requested model was (?<requested>[a-z0-9][a-z0-9._-]{0,95}))\z", RegexOptions.IgnoreCase);
        private readonly JavaScriptSerializer modelJson = new JavaScriptSerializer();
        private DateTime modelRefreshAfter;
        private ModelRoute[] modelRoutes = new ModelRoute[0];
        private bool modelReadable, desktopModelCaptureActive;
        private ModelProbeReceipt lastModelProbe;

        public void ReadModelRoutes(Reading reading)
        {
            var now = DateTime.UtcNow;
            if (now >= modelRefreshAfter)
            {
                modelRefreshAfter = now.AddSeconds(4);
                lastModelProbe = ReadModelProbe();
                desktopModelCaptureActive = IsDesktopCaptureActive();
                try
                {
                    modelRoutes = LoadModelRoutes(now);
                    modelReadable = modelRoutes != null;
                }
                catch (IOException) { modelReadable = false; }
                catch (UnauthorizedAccessException) { modelReadable = false; }
                catch (DllNotFoundException) { modelReadable = false; }
                catch (EntryPointNotFoundException) { modelReadable = false; }
            }
            reading.LastModelProbe = lastModelProbe;
            reading.DesktopModelCaptureActive = desktopModelCaptureActive;
            reading.CanReadModelRoutes = modelReadable;
            reading.ModelRoutes = modelReadable ? modelRoutes : new ModelRoute[0];
        }

        private static bool IsDesktopCaptureActive()
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenAIProxyMonitor", "model-stream");
            var running = Process.GetProcessesByName("CodexModelCapture");
            try
            {
                foreach (var process in running)
                {
                    try
                    {
                        string marker = Path.Combine(folder, "desktop-" + process.Id + ".active");
                        if (File.Exists(marker) && File.GetLastWriteTimeUtc(marker) >= process.StartTime.ToUniversalTime().AddSeconds(-1))
                            return true;
                    }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                return false;
            }
            finally { foreach (var process in running) process.Dispose(); }
        }

        private ModelProbeReceipt ReadModelProbe()
        {
            var file = new FileInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OpenAIProxyMonitor", "last-model-probe.json"));
            try
            {
                if (!file.Exists || file.Length > 4096) return null;
                var fields = ParseModelJson(File.ReadAllText(file.FullName, Encoding.UTF8));
                string requested = AsModel(JsonField(fields, "requestedModel") as string);
                string responseBody = AsModel(JsonField(fields, "responseBodyModel") as string);
                DateTime tested;
                if (requested == null || responseBody == null ||
                    !DateTime.TryParse(JsonField(fields, "testedAtUtc") as string, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out tested)) return null;
                return new ModelProbeReceipt { RequestedModel = requested, ResponseBodyModel = responseBody,
                    RouteModel = AsModel(JsonField(fields, "routeModel") as string), TestedAtUtc = tested };
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private ModelRoute[] LoadModelRoutes(DateTime now)
        {
            if (database == null || !File.Exists(database)) return null;
            var state = Directory.GetFiles(codexDirectory, "state_*.sqlite").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            if (state == null) return null;

            long from = (long)(now.AddMinutes(-12) - UnixEpoch).TotalSeconds;
            string sql = "SELECT ts,ts_nanos,thread_id,target,feedback_log_body FROM logs WHERE ts>=" + from.ToString(CultureInfo.InvariantCulture) +
                " AND thread_id IS NOT NULL AND (" +
                "(target='feedback_tags' AND feedback_log_body LIKE '%approval_policy=%' AND feedback_log_body LIKE '%run_sampling_request{%') OR " +
                "(target='codex_http_client::client' AND feedback_log_body LIKE '%Request completed method=POST%/responses %') OR " +
                "(target='codex_http_client::request' AND feedback_log_body LIKE '%Compressed request body with%') OR " +
                "(target='codex_core::responses_retry' AND feedback_log_body LIKE '%" + CapacityText + "%') OR " +
                "(target LIKE 'codex_api::%' AND (feedback_log_body LIKE '%openai-model%' OR " +
                "(feedback_log_body LIKE '%SSE event: {%' AND feedback_log_body LIKE '%\"model\"%'))) OR " +
                "(target LIKE 'codex_core::session%' AND feedback_log_body LIKE '%server reported model %') OR " +
                "(target LIKE 'codex_app_server::%' AND feedback_log_body LIKE '%model/rerouted%')) " +
                "ORDER BY ts DESC, ts_nanos DESC, id DESC LIMIT 1800";
            var events = new List<Tuple<DateTime, string, string, string>>();
            if (!ReadModelRows(database, sql, statement => events.Add(Tuple.Create(UnixEpoch.AddSeconds(sqlite3_column_int64(statement, 0)).AddTicks(sqlite3_column_int64(statement, 1) / 100),
                ModelColumn(statement, 2), ModelColumn(statement, 3), ModelColumn(statement, 4))))) return null;

            var byThread = new Dictionary<string, ModelRoute>();
            events.Reverse();
            foreach (var entry in events)
                ApplyModelLog(byThread, entry.Item1, entry.Item2, entry.Item3, entry.Item4);
            if (byThread.Count == 0) return new ModelRoute[0];
            var captured = ReadCapturedReplies(now.AddMinutes(-12));

            var routes = byThread.Values.OrderByDescending(r => r.At).Take(80).ToDictionary(r => r.ThreadId);
            // Only normalized UUIDs enter the IN clause.
            string metadata = "SELECT id, COALESCE(NULLIF(name,''),title),model,rollout_path FROM threads WHERE archived=0 " +
                "AND COALESCE(agent_path,'') IN ('','/root') AND id IN ('" + String.Join("','", routes.Keys) + "')";
            var visible = new List<ModelRoute>();
            if (!ReadModelRows(state, metadata, statement =>
            {
                var route = routes[ModelColumn(statement, 0)];
                route.Title = CleanTitle(ModelColumn(statement, 1));
                route.Selected = AsModel(ModelColumn(statement, 2));
                if (route.Selected != null) route.SelectionSource = "会话保存值";
                ReadRouteTurn(route, ModelColumn(statement, 3), captured);
                visible.Add(route);
            })) return null;

            return visible.OrderByDescending(r => r.Running || r.CapacityRetry && !r.Ended).ThenByDescending(r => r.At).Take(15).ToArray();
        }

        private Dictionary<string, ModelRoute> ReadCapturedReplies(DateTime from)
        {
            var replies = new Dictionary<string, ModelRoute>(StringComparer.Ordinal);
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenAIProxyMonitor", "model-stream");
            if (!Directory.Exists(folder)) return replies;
            var files = Directory.GetFiles(folder, "*.jsonl").Select(path => new FileInfo(path))
                .Where(file => file.LastWriteTimeUtc >= from).OrderByDescending(file => file.LastWriteTimeUtc).Take(20);
            foreach (var file in files)
            {
                try
                {
                    using (var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        input.Position = Math.Max(0L, input.Length - 256 * 1024);
                        using (var reader = new StreamReader(input, Encoding.UTF8))
                        {
                            if (input.Position > 0) reader.ReadLine();
                            string line;
                            while ((line = reader.ReadLine()) != null)
                            {
                                if (line.Length > 1024) continue;
                                var row = ParseModelJson(line);
                                DateTime at;
                                if (!DateTime.TryParse(JsonField(row, "observedAtUtc") as string, CultureInfo.InvariantCulture,
                                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out at) || at < from) continue;
                                IndexCapturedReply(replies, at, row);
                            }
                        }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return replies;
        }

        internal static void IndexCapturedReply(Dictionary<string, ModelRoute> replies, DateTime at, IDictionary<string, object> row)
        {
            string responseId = JsonField(row, "responseId") as string;
            if (responseId == null || !CapturedResponseId.IsMatch(responseId)) return;
            string body = AsModel(JsonField(row, "responseBodyModel") as string);
            string reported = AsModel(JsonField(row, "routeModel") as string);
            if (body == null && reported == null) return;
            ModelRoute reply;
            if (!replies.TryGetValue(responseId, out reply))
                replies[responseId] = reply = new ModelRoute();
            if (at < reply.At) return;
            reply.At = at;
            reply.Requested = AsModel(JsonField(row, "requestedModel") as string) ?? reply.Requested;
            reply.ResponseBodyModel = body ?? reply.ResponseBodyModel;
            reply.RememberResponseBody(body, at);
            reply.Reported = reported ?? reply.Reported;
        }

        internal static void MatchCapturedReply(ModelRoute route, Dictionary<string, ModelRoute> replies, IDictionary<string, object> usage)
        {
            if ((JsonField(usage, "thread_id") as string) != route.ThreadId) return;
            var turnId = JsonField(usage, "turn_id") as string;
            Guid turn;
            if (!Guid.TryParseExact(turnId, "D", out turn)) return;

            string responseId = JsonField(usage, "response_id") as string;
            ModelRoute reply;
            if (responseId == null || !replies.TryGetValue(responseId, out reply)) return;

            // The current request and the most recent confirmed reply are independent observations.
            route.RememberResponseBody(reply.LastResponseBodyModel, reply.LastResponseBodyAt);
            if (turnId != route.TurnId || reply.At < route.At) return;
            route.At = reply.At;
            if (reply.Requested != null) route.Requested = reply.Requested;
            if (reply.ResponseBodyModel != null) route.ResponseBodyModel = reply.ResponseBodyModel;
            if (reply.Reported != null)
            {
                route.Reported = reply.Reported;
                route.Evidence = "实时回复流的模型响应头";
            }
            route.CapacityRetry = false;
        }

        internal void ApplyModelLog(Dictionary<string, ModelRoute> byThread, DateTime at, string threadId, string target, string body)
        {
            Guid id, turn;
            var stamp = TurnStamp.Match(body);
            if (!Guid.TryParseExact(threadId, "D", out id) || !stamp.Success || !Guid.TryParseExact(stamp.Groups[1].Value, "D", out turn)) return;
            threadId = id.ToString("D");
            string turnId = turn.ToString("D");
            string sampleModel = AsModel(SampleModel.Match(body).Groups[1].Value);
            int messageStart = body.LastIndexOf("}: ", StringComparison.Ordinal);
            string message = messageStart < 0 ? body : body.Substring(messageStart + 3);
            int streamEvent = body.IndexOf("SSE event: {", StringComparison.Ordinal);
            if (streamEvent >= 0 && target.StartsWith("codex_api::", StringComparison.Ordinal)) message = body.Substring(streamEvent);
            bool starting = message.StartsWith("model=", StringComparison.Ordinal) && target == "feedback_tags" ||
                message.StartsWith("Compressed request body with", StringComparison.Ordinal) && target == "codex_http_client::request";
            bool capacity = target == "codex_core::responses_retry" && message.IndexOf(CapacityText, StringComparison.OrdinalIgnoreCase) >= 0;
            bool responding = target == "codex_http_client::client" && message.StartsWith("Request completed method=POST ", StringComparison.Ordinal);
            string evidence, bodyModel;
            string model = RouteReportedModel(target, message, threadId, turnId, out evidence, out bodyModel);
            if (target == "codex_core::session" || target.StartsWith("codex_core::session::", StringComparison.Ordinal))
            {
                var receipt = ModelReceipt.Match(message.TrimEnd());
                if (receipt.Success)
                {
                    model = receipt.Groups["reported"].Value;
                    if (sampleModel == null) sampleModel = AsModel(receipt.Groups["requested"].Value) ?? model;
                    evidence = "Codex 原生模型确认日志";
                }
            }
            if (model == null && bodyModel == null && !capacity && (sampleModel == null || (!starting && !responding))) return;

            ModelRoute route;
            if (!byThread.TryGetValue(threadId, out route) || route.TurnId != turnId)
            {
                // A response from a previous turn must not replace a newer turn.
                if (route != null && String.CompareOrdinal(turnId, route.TurnId) < 0) return;
                var previous = route;
                byThread[threadId] = route = new ModelRoute { ThreadId = threadId, TurnId = turnId };
                if (previous != null) route.RememberResponseBody(previous.LastResponseBodyModel, previous.LastResponseBodyAt);
            }

            if (starting || responding || (sampleModel != null && route.Requested != null && sampleModel != route.Requested))
                route.BeginRequest(sampleModel);
            else if (sampleModel != null) route.Requested = sampleModel;

            route.At = at;
            if (capacity)
            {
                route.Reported = route.Evidence = route.ResponseBodyModel = null;
                route.CapacityRetry = true;
            }
            else
            {
                if (bodyModel != null)
                {
                    route.ResponseBodyModel = bodyModel;
                    route.RememberResponseBody(bodyModel, at);
                }
                if (model != null)
                {
                    route.Reported = model;
                    route.Evidence = evidence;
                    route.CapacityRetry = false;
                }
            }
        }

        private string RouteReportedModel(string target, string message, string threadIdForNotification, string turnIdForNotification, out string evidence, out string bodyModel)
        {
            evidence = bodyModel = null;
            if (target == "codex_http_client::client" && message.StartsWith("Request completed method=POST ", StringComparison.Ordinal))
            {
                int headers = message.IndexOf(" headers={", StringComparison.Ordinal);
                if (headers < 0) return null;
                // Extract only the actual JSON header map. The log message may have appended fields.
                int end = message.LastIndexOf('}');
                if (end < 0) return null;
                var model = HeaderModel(ParseModelJson(message.Substring(headers + 9, end - headers - 8)));
                if (model != null) evidence = "HTTP 响应头";
                return model;
            }
            if (target.StartsWith("codex_api::", StringComparison.Ordinal) && message.StartsWith("SSE event: {", StringComparison.Ordinal))
            {
                var evt = ParseModelJson(message.Substring(11));
                var response = JsonField(evt, "response") as IDictionary<string, object>;
                var eventType = JsonField(evt, "type") as string;
                if (eventType == "response.created" || eventType == "response.in_progress" || eventType == "response.completed")
                    bodyModel = AsModel(JsonField(response, "model") as string);
                var model = HeaderModel(JsonField(response, "headers") as IDictionary<string, object>) ??
                    HeaderModel(JsonField(evt, "headers") as IDictionary<string, object>);
                if (model != null) evidence = "Responses 流响应头";
                return model;
            }
            if (target.StartsWith("codex_app_server::", StringComparison.Ordinal))
            {
                int json = message.IndexOf('{');
                if (json < 0) return null;
                var notification = ParseModelJson(message.Substring(json));
                if ((JsonField(notification, "method") as string) != "model/rerouted") return null;
                var args = JsonField(notification, "params") as IDictionary<string, object>;
                if (!String.Equals(JsonField(args, "threadId") as string, threadIdForNotification, StringComparison.OrdinalIgnoreCase) ||
                    !String.Equals(JsonField(args, "turnId") as string, turnIdForNotification, StringComparison.OrdinalIgnoreCase)) return null;
                var model = AsModel(JsonField(args, "toModel") as string);
                if (model != null) evidence = "Codex 重路由通知";
                return model;
            }
            return null;
        }

        private static string HeaderModel(IDictionary<string, object> headers)
        {
            if (headers == null) return null;
            foreach (var name in new[] { "openai-model", "x-openai-model" })
            {
                var field = headers.FirstOrDefault(pair => String.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
                var values = field as object[];
                string model = AsModel(field as string ?? (values == null ? null : values.FirstOrDefault() as string));
                if (model != null) return model;
            }
            return null;
        }

        private void ReadRouteTurn(ModelRoute route, string rollout, Dictionary<string, ModelRoute> captured)
        {
            if (String.IsNullOrEmpty(rollout)) return;
            if (rollout.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) rollout = @"\\" + rollout.Substring(8);
            else if (rollout.StartsWith(@"\\?\", StringComparison.Ordinal)) rollout = rollout.Substring(4);
            try
            {
                using (var file = new FileStream(rollout, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    file.Position = Math.Max(0, file.Length - 256 * 1024);
                    bool truncated = file.Position > 0;
                    using (var reader = new StreamReader(file, Encoding.UTF8))
                    {
                        if (truncated) reader.ReadLine();
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            bool usage = captured.Count != 0 && line.IndexOf("\"token_usage_record\"", StringComparison.Ordinal) >= 0;
                            bool currentEvent = line.IndexOf(route.TurnId, StringComparison.Ordinal) >= 0 && TurnEvent.IsMatch(line);
                            if (!usage && !currentEvent) continue;
                            var entry = ParseModelJson(line);
                            var payload = JsonField(entry, "payload") as IDictionary<string, object>;
                            var entryType = JsonField(entry, "type") as string;
                            if (entryType == "token_usage_record")
                            {
                                MatchCapturedReply(route, captured, payload);
                                continue;
                            }
                            if (!String.Equals(JsonField(payload, "turn_id") as string, route.TurnId, StringComparison.Ordinal)) continue;
                            if (entryType == "turn_context")
                            {
                                var model = AsModel(JsonField(payload, "model") as string);
                                if (model != null) { route.Selected = model; route.SelectionSource = "本轮上下文"; }
                            }
                            else if (entryType == "event_msg")
                            {
                                var type = JsonField(payload, "type") as string;
                                if (type == "task_started" || type == "turn_started") route.Running = true;
                                if (type == "task_complete" || type == "turn_complete" || type == "turn_aborted")
                                {
                                    route.Ended = true;
                                    route.Running = false;
                                }
                            }
                        }
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
        }

        private IDictionary<string, object> ParseModelJson(string text)
        {
            try { return modelJson.DeserializeObject(text) as IDictionary<string, object>; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        private static object JsonField(IDictionary<string, object> obj, string field)
        {
            object value;
            return obj != null && obj.TryGetValue(field, out value) ? value : null;
        }

        private static string AsModel(string value)
        {
            return !String.IsNullOrEmpty(value) && ValidModel.IsMatch(value) ? value : null;
        }

        private static string ModelColumn(IntPtr statement, int index)
        {
            return ReadString(sqlite3_column_text(statement, index), sqlite3_column_bytes(statement, index));
        }

        private static bool ReadModelRows(string path, string sql, Action<IntPtr> read)
        {
            IntPtr db = IntPtr.Zero, statement = IntPtr.Zero;
            try
            {
                if (sqlite3_open_v2(Utf8(path), out db, 1, IntPtr.Zero) != 0) return false;
                sqlite3_busy_timeout(db, 120);
                if (sqlite3_prepare_v2(db, Utf8(sql), -1, out statement, IntPtr.Zero) != 0) return false;
                int code;
                while ((code = sqlite3_step(statement)) == SqliteRow) read(statement);
                return code == 101;
            }
            finally
            {
                if (statement != IntPtr.Zero) sqlite3_finalize(statement);
                if (db != IntPtr.Zero) sqlite3_close(db);
            }
        }
    }
}
