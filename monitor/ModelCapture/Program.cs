using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal static class Program
{
    private const string RealVariable = "CODEX_MODEL_CAPTURE_REAL";
    private const string SseTarget = "codex_api::sse::responses";
    private const string SseMarker = "SSE event: ";
    private const string WebSocketTarget = "tungstenite::protocol";
    private const string WebSocketMarker = "Received message ";
    private const int MaxLine = 2 * 1024 * 1024;
    private static readonly Regex ModelId = new Regex(@"\A[a-z0-9][a-z0-9._-]{0,95}\z", RegexOptions.IgnoreCase);
    private static readonly Regex ResponseId = new Regex(@"\Aresp_[a-z0-9_-]{1,150}\z", RegexOptions.IgnoreCase);
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = MaxLine, RecursionLimit = 100 };
    private static readonly HashSet<string> Recorded = new HashSet<string>(StringComparer.Ordinal);
    private static readonly string Store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OpenAIProxyMonitor", "model-stream");

    private static int Main(string[] args)
    {
        try
        {
            string real = Environment.GetEnvironmentVariable(RealVariable);
            bool explicitlyProvided = !String.IsNullOrEmpty(real);
            bool desktopOwner = false;
            if (!explicitlyProvided) real = NativeRuntime.Resolve(out desktopOwner);
            string own = Assembly.GetExecutingAssembly().Location;
            if (String.IsNullOrEmpty(real) || !File.Exists(real) ||
                !String.Equals(Path.GetFileName(real), "codex.exe", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(Path.GetFullPath(real), own, StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine("Codex model capture: the installed desktop Codex runtime could not be resolved.");
                return 2;
            }

            // Desktop asks the same executable for version and helper commands as well.
            bool markDesktop = desktopOwner || Environment.GetEnvironmentVariable("CODEX_MODEL_CAPTURE_DESKTOP") == "1";
            bool capture = (desktopOwner || explicitlyProvided || markDesktop) && args.Contains("app-server") && !args.Any(arg =>
                arg == "daemon" || arg == "--print-startup-config" || arg == "generate-ts" ||
                arg == "generate-json-schema" || arg == "--help" || arg == "help");
            var launch = new ProcessStartInfo(real, String.Join(" ", args.Select(QuoteWindowsArgument)))
            {
                UseShellExecute = false, RedirectStandardError = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, CreateNoWindow = true
            };
            if (capture)
            {
                launch.StandardErrorEncoding = Encoding.UTF8;
                launch.EnvironmentVariables["LOG_FORMAT"] = "json";
                var current = launch.EnvironmentVariables["RUST_LOG"];
                launch.EnvironmentVariables["RUST_LOG"] = (String.IsNullOrEmpty(current) ? "warn" : current) +
                    "," + SseTarget + "=trace," + WebSocketTarget + "=trace," + WebSocketTarget + "::frame=warn";
            }
            launch.EnvironmentVariables["CODEX_CLI_PATH"] = real;
            launch.EnvironmentVariables.Remove(RealVariable);
            launch.EnvironmentVariables.Remove("CODEX_MODEL_CAPTURE_DESKTOP");

            using (var child = Process.Start(launch))
            {
                string status = capture && markDesktop ? CreateDesktopStatus() : null;
                try
                {
                    var input = child.StandardInput.BaseStream;
                    Task.Run(delegate
                    {
                        try { CopyInput(Console.OpenStandardInput(), input); }
                        catch (IOException) { }
                        catch (ObjectDisposedException) { }
                        finally { input.Dispose(); }
                    });
                    var output = Task.Run(delegate { child.StandardOutput.BaseStream.CopyTo(Console.OpenStandardOutput()); });
                    if (capture) ReadDiagnostics(child.StandardError);
                    else child.StandardError.BaseStream.CopyTo(Console.OpenStandardError());
                    child.WaitForExit();
                    output.GetAwaiter().GetResult();
                    return child.ExitCode;
                }
                finally { RemoveDesktopStatus(status); }
            }
        }
        catch (Exception error)
        {
            // Keep diagnostic payloads, file contents, and private command line arguments out of errors.
            Console.Error.WriteLine("Codex model capture could not start ({0}).", error.GetType().Name);
            return 1;
        }
    }

    private static string CreateDesktopStatus()
    {
        try
        {
            Directory.CreateDirectory(Store);
            string path = Path.Combine(Store, "desktop-" + Process.GetCurrentProcess().Id + ".active");
            File.WriteAllText(path, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
            return path;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static void RemoveDesktopStatus(string path)
    {
        if (path == null) return;
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void CopyInput(Stream source, Stream destination)
    {
        var buffer = new byte[8192];
        int count;
        while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            destination.Write(buffer, 0, count);
            destination.Flush();
        }
    }

    private static void ReadDiagnostics(TextReader reader)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        bool overflow = false;
        int count;
        while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (int index = 0; index < count; index++)
            {
                char value = buffer[index];
                if (value == '\n')
                {
                    if (!overflow) ProcessLine(line.ToString().TrimEnd('\r'));
                    line.Clear();
                    overflow = false;
                }
                else if (!overflow)
                {
                    if (line.Length == MaxLine) { line.Clear(); overflow = true; }
                    else line.Append(value);
                }
            }
        }
        if (!overflow && line.Length > 0) ProcessLine(line.ToString());
    }

    private static void ProcessLine(string line)
    {
        if (line.IndexOf(SseTarget, StringComparison.Ordinal) < 0 &&
            line.IndexOf(WebSocketTarget, StringComparison.Ordinal) < 0)
        {
            Console.Error.WriteLine(line);
            return;
        }

        // Transport traces include raw messages. Consume them here and persist only validated fields.
        try
        {
            var record = Json.DeserializeObject(line) as IDictionary<string, object>;
            var fields = Field(record, "fields") as IDictionary<string, object>;
            var target = Field(fields, "log.target") as string ?? Field(record, "target") as string;
            bool sse = target == SseTarget;
            bool webSocket = target == WebSocketTarget ||
                (target != null && target.StartsWith(WebSocketTarget + "::", StringComparison.Ordinal));
            if (!sse && !webSocket || Field(record, "level") as string != "TRACE")
            {
                Console.Error.WriteLine(line);
                return;
            }
            var message = Field(fields, "message") as string;
            string prefix = sse ? SseMarker : WebSocketMarker;
            if (message == null || !message.StartsWith(prefix + "{", StringComparison.Ordinal)) return;

            var evt = Json.DeserializeObject(message.Substring(prefix.Length)) as IDictionary<string, object>;
            var response = Field(evt, "response") as IDictionary<string, object>;
            var eventType = Field(evt, "type") as string;
            string bodyModel = eventType == "response.created" || eventType == "response.in_progress" || eventType == "response.completed"
                ? Model(Field(response, "model")) : null;
            string routeModel = HeaderModel(Field(response, "headers")) ?? HeaderModel(Field(evt, "headers"));
            if (bodyModel == null && routeModel == null) return;

            var scopes = Scopes(record).ToArray();
            var threadId = ScopeId(scopes, "thread.id", "threadId", "conversation.id", "thread_id", "conversation_id");
            var turnId = ScopeId(scopes, "turn.id", "turnId", "turn_id");
            var requested = scopes.Where(s => Field(s, "name") as string == "run_sampling_request")
                .Select(s => Model(Field(s, "model"))).FirstOrDefault(m => m != null);
            var responseId = Field(response, "id") as string ?? Field(evt, "response_id") as string;
            if (responseId == null || !ResponseId.IsMatch(responseId)) return;
            string stamp = responseId + "|" + bodyModel + "|" + routeModel;
            if (Recorded.Count >= 4096) Recorded.Clear();
            if (Recorded.Contains(stamp)) return;

            Directory.CreateDirectory(Store);
            var time = DateTime.UtcNow;
            string path = Path.Combine(Store, time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "-" + Process.GetCurrentProcess().Id + ".jsonl");
            var row = Json.Serialize(new { threadId, turnId, responseId, requestedModel = requested, responseBodyModel = bodyModel,
                routeModel, transport = sse ? "sse" : "websocket", observedAtUtc = time.ToString("o", CultureInfo.InvariantCulture) });
            File.AppendAllText(path, row + "\n", new UTF8Encoding(false));
            Recorded.Add(stamp);
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static IEnumerable<IDictionary<string, object>> Scopes(IDictionary<string, object> record)
    {
        var spans = Field(record, "spans") as IEnumerable;
        if (spans != null)
            foreach (var item in spans.Cast<object>().OfType<IDictionary<string, object>>().Reverse()) yield return item;
        var active = Field(record, "span") as IDictionary<string, object>;
        if (active != null) yield return active;
    }

    private static string ScopeId(IDictionary<string, object>[] scopes, params string[] names)
    {
        Guid id;
        foreach (var scope in scopes)
            foreach (string name in names)
                if (Guid.TryParseExact(Field(scope, name) as string, "D", out id)) return id.ToString("D");
        return null;
    }

    private static object Field(IDictionary<string, object> record, string name)
    {
        object value;
        return record != null && record.TryGetValue(name, out value) ? value : null;
    }

    private static string Model(object token)
    {
        var value = token as string;
        return value != null && ModelId.IsMatch(value) ? value : null;
    }

    private static string HeaderModel(object value)
    {
        var headers = value as IDictionary<string, object>;
        if (headers == null) return null;
        foreach (string key in new[] { "openai-model", "x-openai-model" })
        {
            var header = headers.FirstOrDefault(h => String.Equals(key, h.Key, StringComparison.OrdinalIgnoreCase)).Value;
            var values = header as object[];
            var model = Model(header) ?? (values == null ? null : Model(values.FirstOrDefault()));
            if (model != null) return model;
        }
        return null;
    }

    private static string QuoteWindowsArgument(string argument)
    {
        if (argument.Length > 0 && !argument.Any(c => Char.IsWhiteSpace(c) || c == '"')) return argument;
        var quoted = new StringBuilder("\"");
        int slashes = 0;
        foreach (char value in argument)
        {
            if (value == '\\') { slashes++; continue; }
            quoted.Append('\\', value == '"' ? slashes * 2 + 1 : slashes);
            quoted.Append(value);
            slashes = 0;
        }
        quoted.Append('\\', slashes * 2);
        return quoted.Append('"').ToString();
    }
}
