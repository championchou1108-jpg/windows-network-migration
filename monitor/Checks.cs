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
            var streamFault = NodeFault.FromCodex(baseline, "stream disconnected before completion: network error: error decoding response body");
            var sendFault = NodeFault.FromCodex(baseline, "error sending request for url (https://chatgpt.com/backend-api/codex/responses)");
            var bridgeFault = NodeFault.FromForwarder("2026-11-19T08:00:00+08:00 WAITING_FOR_CLASH_DIRECT Local SOCKS connect timed out");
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
                details.SetResults(null, new ProbeProgress { Stage = "初测 3 / 4 · 通过 2", Scores = initial, IsScreening = true });
                bool live = list.VirtualListSize == 4 && list.Items[3].SubItems[3].Text == "待测";
                details.SetResults(new Ranking { Scores = new[] { failed, slowComplete, fastComplete } }, null);
                Check(passed, "the details window updates the live and completed initial table",
                    live && list.VirtualListSize == 3 && list.Items[0].SubItems[3].Text == "240 ms");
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
