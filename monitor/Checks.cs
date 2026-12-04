using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenAIProxyMonitor
{
    internal static class Checks
    {
        public static object Run()
        {
            var passed = new List<string>();
            var baseline = new DateTime(2026, 11, 19, 0, 0, 0, DateTimeKind.Utc);
            var fastPartial = new NodeScore { Node = "fast partial", Samples = new[] { 80, 0, 60, 80, 0, 60 }, LongSamples = new[] { 60, 80 }, Connections = 1 };
            var slowComplete = new NodeScore { Node = "slow complete", Samples = new[] { 200, 250, 375, 425, 480, 480 }, LongSamples = new[] { 120, 0, 170 }, Connections = 2 };
            var fastComplete = new NodeScore { Node = "fast complete", Samples = new[] { 150, 160, 170, 180, 190, 200 }, LongSamples = new[] { 140, 175, 200 }, Connections = 1 };
            var rank = new Ranking { Scores = Ranker.Order(new[] { fastPartial, slowComplete, fastComplete }).ToArray() };
            Check(passed, "complete and sustained results outrank faster partial results", rank.Recommended == fastComplete.Node && rank.Scores[2].Node == fastPartial.Node);
            Check(passed, "missing an endpoint produces no recommendation", new Ranking { Scores = new[] { fastPartial } }.Recommended == null);
            Check(passed, "long ranking penalizes a missed sample", Ranker.OrderLong(new[] { slowComplete, fastComplete }).First() == fastComplete);
            Check(passed, "one successful long sample is insufficient", new Ranking { Scores = new[] { new NodeScore { Samples = fastComplete.Samples, LongSamples = new[] { 100 } } } }.Recommended == null);
            string yaml = LongProbe.BuildSubscriptionConfig("port: 7890\nproxies:\n  - name: A\n    type: ss\ndns:\n  listen: 127.0.0.1:1053\ntun:\n  enable: true\n",
                new[] { new ProbeSubscription { Id = "a" } }, new[] { new NodeScore { Node = "A", ProviderId = "a" } }, new[] { 30123 }, "test");
            Check(passed, "long probe config isolates listeners and disables TUN", yaml.Contains("port: 30123") && !yaml.Contains("7890") && !yaml.Contains("1053") && !yaml.Contains("enable: true"));
            Check(passed, "OpenAI hostname match stays scoped", MihomoClient.IsOpenAi("ws.chatgpt.com.") && !MihomoClient.IsOpenAi("maliciouschatgpt.com"));
            var roster = new ProxyRoster { Scope = "one", Selected = "Y02" };
            var gate = new TimeoutGate();
            var noEvents = new NodeFault[0];
            Check(passed, "idle and network recovery stay passive",
                !gate.ShouldRank(baseline, roster, false, false, noEvents) && !gate.ShouldRank(baseline.AddSeconds(1), roster, true, false, noEvents));
            var first = new NodeFault { At = baseline.AddSeconds(2), Node = "Y02", TargetHost = "chatgpt.com", TimedOut = true };
            var second = new NodeFault { At = baseline.AddSeconds(9), Node = "Y02", TargetHost = "chatgpt.com", TimedOut = true };
            var last = new NodeFault { At = baseline.AddSeconds(13), Node = "Y02", TargetHost = "chatgpt.com", TimedOut = true };
            Check(passed, "one unknown-duration timeout and a short streak do not trigger",
                !gate.ShouldRank(first.At, roster, true, false, new[] { first }) && !gate.ShouldRank(second.At, roster, true, false, new[] { second }));
            Check(passed, "undated timeout durations cannot be inferred from gaps between errors",
                !gate.ShouldRank(last.At, roster, true, false, new[] { first, second, last }));
            var longFault = new NodeFault { At = baseline, Node = "Y02", TargetHost = "chatgpt.com", TimedOut = true, TimeoutMilliseconds = 10500 };
            Check(passed, "explicit timeout duration starts a rank only for the selected node",
                new TimeoutGate().ShouldRank(baseline, roster, true, false, new[] { longFault }) &&
                !new TimeoutGate().ShouldRank(baseline, new ProxyRoster { Scope = "one", Selected = "Y01" }, true, false, new[] { longFault }));
            Check(passed, "only fresh confirmed timeouts trigger and an active rank prevents duplicates",
                gate.ShouldRank(last.At, roster, true, false, new[] { longFault }) &&
                !gate.ShouldRank(last.At, roster, true, false, new[] { longFault }) &&
                !new TimeoutGate().ShouldRank(baseline, roster, true, true, new[] { longFault }) &&
                !new TimeoutGate().ShouldRank(baseline.AddSeconds(60), roster, true, false, new[] { longFault }));
            var endpoints = NodeFault.ReadEndpoints(new System.IO.StringReader("proxies:\n  - name: Y02\n    server: edge.example\n    port: 20016\nproxy-groups:\n  - name: unrelated\n"));
            string log = "time=\"2026-11-19T00:00:00+00:00\" level=warning msg=\"[TCP] dial group 127.0.0.1:12345 --> chatgpt.com:443 error: edge.example:20016 connect error: i/o timeout\"";
            var parsed = NodeFault.Parse(log, endpoints);
            var unattributed = NodeFault.Parse(log.Replace("edge.example:20016 connect error: i/o timeout", "failed to create session: context deadline exceeded after 12s"), endpoints);
            Check(passed, "Clash warning attributes the node via its upstream endpoint",
                parsed != null && parsed.Node == "Y02" && !parsed.TimeoutMilliseconds.HasValue &&
                NodeFault.Parse(log.Replace("edge.example:20016", "unknown.example:20016"), endpoints).Node == null &&
                unattributed != null && unattributed.Node == null && unattributed.TimedOut &&
                !new TimeoutGate().ShouldRank(baseline, roster, true, false, new[] { unattributed }));
            Check(passed, "duration requires explicit units",
                NodeFault.Parse(log.Replace("i/o timeout", "i/o timeout after 11.5s"), endpoints).TimeoutMilliseconds == 11500 &&
                NodeFault.Parse(log.Replace("i/o timeout", "i/o timeout after 11.5"), endpoints).TimeoutMilliseconds == null);
            var groupTimeout = NodeFault.Parse(log.Replace("dial group", "dial 统一代理 (match GeoSite/openai)")
                .Replace("edge.example:20016 connect error: i/o timeout", "failed to create session: context deadline exceeded"), endpoints);
            Check(passed, "a Clash group can be recorded without guessing a node",
                groupTimeout != null && groupTimeout.TimedOut && groupTimeout.Node == null && groupTimeout.ProxyGroup == "统一代理" &&
                groupTimeout.Evidence.Contains("统一代理"));
            var streamFault = NodeFault.FromCodex(baseline, "stream disconnected before completion: network error: error decoding response body");
            var sendFault = NodeFault.FromCodex(baseline, "error sending request for url (https://chatgpt.com/backend-api/codex/responses)");
            var bridgeFault = NodeFault.FromForwarder("2026-11-19T08:00:00+08:00 WAITING_FOR_CLASH_DIRECT Local SOCKS connect timed out");
            var retryWithoutUrl = NodeFault.FromCodex(baseline, "stream connection failed; waiting to retry error=Connection failed: error sending request retry_delay=60s");
            var tlsFault = NodeFault.FromCodex(baseline, "stream disconnected before completion: invalid peer certificate: certificate not valid for name");
            Check(passed, "URL-free retries and TLS certificate errors are reported under Codex requests",
                retryWithoutUrl != null && retryWithoutUrl.Kind == IncidentKind.CodexRequest &&
                tlsFault != null && tlsFault.Kind == IncidentKind.CodexRequest && tlsFault.Status == "证书校验失败" &&
                NodeFault.FromCodex(baseline, "error sending request for an unrelated service") == null);
            Check(passed, "Codex and loopback outages appear without guessing a node",
                streamFault != null && sendFault != null && bridgeFault != null && bridgeFault.At == baseline &&
                new[] { streamFault, sendFault, bridgeFault }.All(f => f.Node == null && !gate.ShouldRank(baseline, roster, true, false, new[] { f })));
            var recovery = NodeFault.ReadForwarderEvents(new[] {
                "2026-11-19T08:00:00+08:00 WAITING_FOR_CLASH_DIRECT Local SOCKS connect timed out",
                "2026-11-19T08:00:03+08:00 STARTING ",
                "2026-11-19T08:00:07+08:00 ON_LOCAL_READY ",
                "2026-11-19T08:02:00+08:00 WAITING_FOR_CLASH_DIRECT Clash SOCKS port is not listening",
                "2026-11-19T08:02:03+08:00 OFF ",
                "2026-11-19T08:40:00+08:00 ON_LOCAL_READY "
            }).ToArray();
            Check(passed, "a local proxy failure records its own evidence and first recovery",
                recovery.Length == 2 && recovery[0].Kind == IncidentKind.ClashPort && recovery[0].TimedOut &&
                recovery[0].Evidence == "Local SOCKS connect timed out" && recovery[0].RecoveredAt == baseline.AddSeconds(7) &&
                !recovery[1].RecoveredAt.HasValue && !recovery[1].TimedOut &&
                streamFault.Stage == "Codex 读取回复" && streamFault.Evidence == "error decoding response body");
            var firstChat = "01234567-1234-1234-1234-012345678901";
            var secondChat = "01234567-1234-1234-1234-012345678902";
            var requestFailure = "error sending request for url (https://chatgpt.com/backend-api/codex/responses)";
            var firstChatFault = NodeFault.FromCodex(baseline, requestFailure, firstChat);
            Check(passed, "Winsock reset and abort remain distinct from a generic transport error",
                NodeFault.FromCodex(baseline, requestFailure + ": os error 10053").Detail.Contains("本机中止") &&
                NodeFault.FromCodex(baseline, requestFailure + ": os error 10054").Detail.Contains("连接重置") &&
                firstChatFault.Detail.Contains("未知"));
            Check(passed, "duplicate network failures are grouped only within the same chat",
                firstChatFault.ConversationId == firstChat &&
                firstChatFault.IsSameCodexFailure(NodeFault.FromCodex(baseline.AddSeconds(1), requestFailure, firstChat)) &&
                !firstChatFault.IsSameCodexFailure(NodeFault.FromCodex(baseline.AddSeconds(1), requestFailure, secondChat)) &&
                !firstChatFault.IsSameCodexFailure(NodeFault.FromCodex(baseline.AddSeconds(1), requestFailure)));
            var nativeCandidate = new NodeScore { Node = NativeConnections.Label, IsDirect = true, Samples = new int[6] };
            var proxyCandidates = Enumerable.Range(0, 6).Select(i => new NodeScore { Node = "proxy " + i, Samples = fastComplete.Samples }).ToArray();
            var finalists = Ranker.ChooseFinalists(proxyCandidates.Concat(new[] { nativeCandidate }).ToArray());
            Check(passed, "a direct baseline gets one slot even if its retest failed",
                finalists.Length == 5 && finalists.Count(s => s.IsDirect) == 1 && Ranker.Snapshot(finalists).Any(s => s.IsDirect));
            var rates = new TrafficRates();
            var measured = new ObservedConnection { Id = "native", Download = 30, Upload = 10 };
            var skipped = new ObservedConnection { Id = "unavailable", HasCounters = false };
            rates.Update(new[] { measured, skipped }, true, false, baseline);
            var later = new ObservedConnection { Id = measured.Id, Download = 130, Upload = 50 };
            rates.Update(new[] { later, skipped }, true, false, baseline.AddSeconds(2));
            Check(passed, "known native counters still produce a rate with partial coverage",
                rates.Known && rates.Counted == 1 && rates.Down == 50 && rates.Up == 20 &&
                !NativeConnections.IsExternal(System.Net.IPAddress.Parse("::ffff:127.0.0.1")));
            var a = new NodeScore { Node = "same", Subscription = "A", ProviderId = "a", Samples = new int[0] };
            var b = new NodeScore { Node = "same", Subscription = "B", ProviderId = "b", Samples = new int[0] };
            string federated = LongProbe.BuildSubscriptionConfig("proxies:\n  - name: unrelated\ndns:\n  listen: 127.0.0.1:1053\n",
                new[] { new ProbeSubscription { Id = "a" }, new ProbeSubscription { Id = "b" } },
                new[] { a, b }, new[] { 32123, 32124 }, "test");
            Check(passed, "same-name nodes are isolated by subscription",
                a.Key != b.Key && !federated.Contains("unrelated") && federated.Contains("use: [\"a\"]") && federated.Contains("use: [\"b\"]"));
            var endFailed = new NodeScore { Node = "end failed", Samples = fastComplete.Samples, LongSamples = new[] { 10, 10, 10, 10, 10, 10, 10, 10, 10, 0 } };
            Check(passed, "a final failed sample clears recommendation even when previous samples passed",
                new Ranking { Scores = new[] { endFailed } }.Recommended == null);
            var pending = new NodeScore { Node = "pending", Screening = -1, Samples = new int[0] };
            var failed = new NodeScore { Node = "failed", Screening = 0, Samples = new int[0] };
            fastComplete.Screening = 120;
            slowComplete.Screening = 240;
            var initial = Ranker.Snapshot(Ranker.OrderScreen(new[] { pending, failed, slowComplete, fastComplete }));
            fastComplete.Screening = 300;
            var completedRow = RankingDetails.CreateRow(initial[0], 0, true);
            var failedRow = RankingDetails.CreateRow(initial[2], 2, true);
            var pendingRow = RankingDetails.CreateRow(initial[3], 3, true);
            Check(passed, "screening keeps live and saved stage values distinct",
                initial.Select(s => s.Node).SequenceEqual(new[] { fastComplete.Node, slowComplete.Node, failed.Node, pending.Node }) &&
                completedRow.SubItems[3].Text == "120 ms" && completedRow.SubItems[4].Text == "6/6" &&
                failedRow.Text == "—" && failedRow.SubItems[3].Text == "未通过" &&
                pendingRow.Text == "—" && pendingRow.SubItems[3].Text == "待测");
            using (var details = new RankingDetails(true))
            {
                var list = details.Controls.OfType<System.Windows.Forms.ListView>().Single();
                details.SetResults(null, new ProbeProgress { Stage = "初测 3 / 4 · 通过 2", Scores = initial, Phase = ProbePhase.Screening });
                bool live = list.VirtualListSize == 4 && list.Items[3].SubItems[3].Text == "待测";
                details.SetResults(new Ranking { Scores = new[] { failed, slowComplete, fastComplete } }, null);
                Check(passed, "the details window updates the live and completed initial table",
                    live && list.VirtualListSize == 3 && list.Items[0].SubItems[3].Text == "240 ms");
            }
            var modelReader = new ErrorReader();
            var routes = new Dictionary<string, ModelRoute>();
            const string thread = "01a22b00-0000-7000-8000-000000000001";
            const string turn = "01a22b00-0001-7000-8000-000000000001";
            const string nextTurn = "01a22b00-0002-7000-8000-000000000001";
            string spans = "turn{turn.id=\"" + turn + "\"}:run_sampling_request{model=gpt-6.2-astra}:";
            string nextSpans = spans.Replace(turn, nextTurn);
            const string response = " Request completed method=POST url=https://chatgpt.com/backend-api/codex/responses status=200 OK headers=";
            modelReader.ApplyModelLog(routes, baseline, thread, "feedback_tags", spans + " model=\"gpt-6.2-astra\"");
            modelReader.ApplyModelLog(routes, baseline, thread, "codex_http_client::client", spans + response + "{\"server\":\"cloudflare\"}");
            Check(passed, "a 200 and local request model leave the served route unconfirmed",
                routes[thread].Requested == "gpt-6.2-astra" && routes[thread].Reported == null);
            modelReader.ApplyModelLog(routes, baseline.AddSeconds(1), thread, "codex_http_client::client", spans + response + "{\"openai-model\":\"gpt-6.2-sol\"}");
            Check(passed, "an explicit response header records a different server model",
                routes[thread].Reported == "gpt-6.2-sol" && routes[thread].Changed && routes[thread].Evidence == "HTTP 响应头");
            modelReader.ApplyModelLog(routes, baseline.AddSeconds(2), thread, "feedback_tags", spans + " model=\"gpt-6.2-astra\"");
            Check(passed, "a new request does not inherit the earlier response header", routes[thread].Reported == null);
            modelReader.ApplyModelLog(routes, baseline.AddSeconds(3), thread, "codex_core::responses_retry",
                spans + " stream disconnected - retrying sampling request (1/5)... sampling_error=Selected model is at capacity");
            Check(passed, "capacity waits appear as model retries and stay out of network incidents",
                routes[thread].CapacityRetry && NodeFault.FromCodex(baseline, "stream disconnected: Selected model is at capacity", thread) == null);
            modelReader.ApplyModelLog(routes, baseline.AddSeconds(4), thread, "codex_http_client::client", nextSpans + response + "{\"server\":\"cloudflare\"}");
            modelReader.ApplyModelLog(routes, baseline.AddSeconds(5), thread, "codex_api::sse::responses",
                spans + " SSE event: {\"type\":\"response.metadata\",\"headers\":{\"openai-model\":\"late-old-model\"}}");
            Check(passed, "late events from an older turn cannot change the new turn",
                routes[thread].TurnId == nextTurn && !routes[thread].CapacityRetry && routes[thread].Reported == null);
            modelReader.ApplyModelLog(routes, baseline.AddSeconds(6), thread, "codex_api::sse::responses",
                nextSpans + " SSE event: {\"type\":\"response.metadata\",\"response\":{\"headers\":{\"x-openai-model\":[\"gpt-6.2-astra\"]}},\"headers\":{\"openai-model\":\"other\"}}");
            Check(passed, "Responses stream metadata follows the server header precedence",
                routes[thread].Reported == "gpt-6.2-astra" && !routes[thread].Changed);
            modelReader.ApplyModelLog(routes, baseline.AddSeconds(7), thread, "codex_app_server::outgoing",
                nextSpans + " notification={\"method\":\"model/rerouted\",\"params\":{\"threadId\":\"" + thread +
                "\",\"turnId\":\"" + nextTurn + "\",\"toModel\":\"gpt-6.2-sol\"}}");
            Check(passed, "a structured reroute for the same thread and turn is shown",
                routes[thread].Reported == "gpt-6.2-sol" && routes[thread].Evidence == "Codex 重路由通知");
            using (var modelView = new ModelRouteDetails())
            {
                modelView.UpdateRoutes(true, new[] { routes[thread] });
                var grid = modelView.Controls.OfType<System.Windows.Forms.DataGridView>().Single();
                Check(passed, "the details distinguish requested and server-reported models",
                    grid.Rows[0].Cells[2].Value.ToString() == "gpt-6.2-astra" && grid.Rows[0].Cells[3].Value.ToString().Contains("与请求不同"));
            }
            modelReader.ApplyModelLog(routes, baseline.AddSeconds(8), thread, "codex_http_client::client",
                nextSpans + response + "{\"x-codex-safety-buffering-faster-model\":\"gpt-6-luna\"}");
            Check(passed, "a safety buffering header and HTTP 200 do not confirm the served model", routes[thread].Reported == null);
            modelReader.ApplyModelLog(routes, baseline.AddSeconds(9), thread, "codex_core::session::turn",
                nextSpans + " server reported model gpt-6.2-astra (matches requested model)");
            Check(passed, "native receipt confirms the server served the requested model",
                routes[thread].Reported == "gpt-6.2-astra" && !routes[thread].Changed && routes[thread].Evidence == "Codex 原生模型确认日志");
            modelReader.ApplyModelLog(routes, baseline.AddSeconds(10), thread, "codex_core::session",
                "turn{turn.id=\"" + nextTurn + "\"}: server reported model gpt-6.2-sol while requested model was gpt-6.2-astra");
            Check(passed, "native mismatch receipt shows both models without HTTP metadata",
                routes[thread].Reported == "gpt-6.2-sol" && routes[thread].Requested == "gpt-6.2-astra" && routes[thread].Changed);
            modelReader.ApplyModelLog(routes, baseline.AddSeconds(11), thread, "codex_http_client::client",
                nextSpans + response + "{\"server\":\"cloudflare\"}");
            modelReader.ApplyModelLog(routes, baseline.AddSeconds(12), thread, "codex_api::sse::responses",
                nextSpans + " SSE event: {\"type\":\"response.completed\",\"response\":{\"model\":\"gpt-6.2-sol\"}}");
            Check(passed, "the response body model is recorded separately from explicit route evidence",
                routes[thread].ResponseBodyModel == "gpt-6.2-sol" && routes[thread].Reported == null && !routes[thread].Changed);
            modelReader.ApplyModelLog(routes, baseline.AddSeconds(13), thread, "feedback_tags", nextSpans + " model=\"gpt-6.2-astra\"");
            Check(passed, "a later request clears only the current response label",
                routes[thread].ResponseBodyModel == null && routes[thread].LastResponseBodyModel == "gpt-6.2-sol");
            using (var modelView = new ModelRouteDetails())
            {
                var row = new ModelRoute { ThreadId = thread };
                var probe = new ModelProbeReceipt { RequestedModel = "gpt-6.2-sol",
                    ResponseBodyModel = "gpt-6.2-sol", TestedAtUtc = baseline };
                modelView.UpdateRoutes(true, new[] { row }, probe);
                var grid = modelView.Controls.OfType<System.Windows.Forms.DataGridView>().Single();
                var summary = modelView.Controls.OfType<System.Windows.Forms.Label>().Single(label => label.AccessibleName == "独立短测结果");
                Check(passed, "the response-body column has a visible empty state",
                    grid.Columns[4].Visible && grid.Columns[4].HeaderText == "响应体模型" &&
                    grid.Rows[0].Cells[4].Value.ToString() == "本机无记录");
                Check(passed, "the independent probe is displayed outside the live conversation rows",
                    summary.Text.Contains("单独发起的测试请求") && summary.Text.Contains("响应体模型  gpt-6.2-sol") &&
                    grid.Rows[0].Cells[4].Value.ToString() != "gpt-6.2-sol");
                row.RememberResponseBody("gpt-6.2-sol", baseline.AddSeconds(12));
                modelView.UpdateRoutes(true, new[] { row }, probe);
                Check(passed, "a pending request displays the prior confirmed model with a timestamp",
                    grid.Rows[0].Cells[4].Value.ToString().StartsWith("gpt-6.2-sol\n最近 ", StringComparison.Ordinal));
                row.ResponseBodyModel = "gpt-6.2-astra";
                modelView.UpdateRoutes(true, new[] { row }, probe);
                Check(passed, "the response-body column displays the exact recorded model when available",
                    grid.Rows[0].Cells[4].Value.ToString() == "gpt-6.2-astra");
            }
            var captured = new Dictionary<string, ModelRoute>();
            ErrorReader.IndexCapturedReply(captured, baseline.AddSeconds(15), new Dictionary<string, object>
            { { "responseId", "resp_smoketest" }, { "responseBodyModel", "gpt-6.2-sol" } });
            var join = new Dictionary<string, object>
            { { "thread_id", thread }, { "turn_id", turn }, { "response_id", "resp_smoketest" } };
            var pendingRoute = new ModelRoute { ThreadId = thread, TurnId = nextTurn, At = baseline.AddSeconds(16) };
            ErrorReader.MatchCapturedReply(pendingRoute, captured, join);
            Check(passed, "another turn in the same conversation supplies history only",
                pendingRoute.ResponseBodyModel == null && pendingRoute.LastResponseBodyModel == "gpt-6.2-sol");
            join["turn_id"] = nextTurn;
            ErrorReader.MatchCapturedReply(pendingRoute, captured, join);
            Check(passed, "a newer request in the same turn retains a prior confirmed model",
                pendingRoute.ResponseBodyModel == null && pendingRoute.LastResponseBodyAt == baseline.AddSeconds(15));
            var otherRoute = new ModelRoute { ThreadId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", TurnId = nextTurn };
            ErrorReader.MatchCapturedReply(otherRoute, captured, join);
            Check(passed, "responded model history never crosses conversations", otherRoute.LastResponseBodyModel == null);
            var captureRoute = new ModelRoute { ThreadId = thread, TurnId = nextTurn, At = baseline.AddSeconds(14) };
            ErrorReader.MatchCapturedReply(captureRoute, captured, join);
            join["turn_id"] = nextTurn;
            ErrorReader.MatchCapturedReply(captureRoute, captured, join);
            Check(passed, "a live response id matches only the same thread and turn",
                captureRoute.ResponseBodyModel == "gpt-6.2-sol" && captureRoute.Reported == null);
            using (var captureDetails = new ModelRouteDetails())
            {
                captureDetails.UpdateRoutes(true, new[] { captureRoute }, null, true);
                var flag = captureDetails.Controls.OfType<System.Windows.Forms.Label>()
                    .Single(label => label.AccessibleName == "独立短测结果");
                Check(passed, "the model view reports when desktop capture is attached", flag.Text.Contains("桌面自动采集  已接入"));
            }
            return new { passed = passed.Count, checks = passed };
        }

        private static void Check(List<string> tests, string name, bool success)
        {
            if (!success) throw new InvalidOperationException(name);
            tests.Add(name);
        }
    }
}
