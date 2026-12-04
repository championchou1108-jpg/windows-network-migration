using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace OpenAIProxyMonitor
{
    public sealed class NodeScore
    {
        public string Node { get; set; }
        public string ProviderId { get; set; }
        public string Subscription { get; set; }
        public bool IsDirect { get; set; }
        public int Screening { get; set; }
        public string Key { get { return ProviderId == null ? Node : ProviderId + "|" + Node; } }
        public int[] Samples { get; set; }
        public int[] LongSamples { get; set; }
        public int Connections { get; set; }
        public string LinkState { get; set; }
        public int LongPassed { get { return (LongSamples ?? new int[0]).Count(x => x > 0); } }
        public int LongCount { get { return (LongSamples ?? new int[0]).Length; } }
        public int LongWorst { get { return (LongSamples ?? new int[0]).DefaultIfEmpty(0).Max(); } }
        public int Passed { get { return Samples.Count(x => x > 0); } }
        public bool CoversAllEndpoints { get { return Samples.Length == 6 && Enumerable.Range(0, 3).All(i => Samples[i] > 0 || Samples[i + 3] > 0); } }
        public int Worst { get { return Samples.DefaultIfEmpty(0).Max(); } }
        public int Median
        {
            get
            {
                var good = Samples.Where(x => x > 0).OrderBy(x => x).ToArray();
                return good.Length == 0 ? 0 : (good[(good.Length - 1) / 2] + good[good.Length / 2]) / 2;
            }
        }
        public int Spread { get { return Passed < 2 ? int.MaxValue : Worst - Samples.Where(x => x > 0).Min(); } }
    }

    public sealed class Ranking
    {
        public int Version { get; set; }
        public string ScopeKey { get; set; }
        public string Group { get; set; }
        public DateTime FinishedUtc { get; set; }
        public int Screened { get; set; }
        public int PassedScreen { get; set; }
        public int SubscriptionCount { get; set; }
        public int LoadedSubscriptions { get; set; }
        public NodeScore[] Scores { get; set; }
        public string Notice { get; set; }
        public string Recommended { get { return !string.IsNullOrEmpty(Notice) ? null : (Scores ?? new NodeScore[0]).Where(x => x.CoversAllEndpoints && x.LongPassed >= 2 &&
            x.LongPassed >= x.LongCount * 0.9 && x.LongSamples.Last() > 0).Select(x => x.Key).FirstOrDefault(); } }
    }

    internal enum ProbePhase { Loading, Screening, Retest, PreparingLong, Long }

    internal sealed class ProbeProgress
    {
        public string Stage;
        public ProbePhase Phase;
        public bool IsScreening { get { return Phase == ProbePhase.Screening; } }
        public int Screened, PassedScreen;
        public DateTime EndsUtc;
        public NodeScore[] Scores;
    }

    internal sealed class Ranker
    {
        private static readonly string[] Urls = {
            "https://chatgpt.com" + LongProbe.CodexPath, "https://chatgpt.com/", "https://auth.openai.com/?oaipm=1"
        };
        private static readonly string[] Expected = { "405", "200-399", "200-399" };
        private readonly MihomoClient client;

        public Ranker(MihomoClient client) { this.client = client; }

        public async Task<Ranking> Run(ProxyRoster roster, IProgress<ProbeProgress> progress, CancellationToken token, int longSeconds = 300, int sampleSeconds = 15, bool includeDirect = true, bool currentNodeOnly = false)
        {
            var catalog = roster == null ? null : ProbeSubscriptions.Read();
            var direct = includeDirect ? new NodeScore { IsDirect = true, Node = NativeConnections.Label, Subscription = "本机", Samples = new int[0] } : null;
            if (catalog != null) progress.Report(new ProbeProgress { Stage = "读取 " + catalog.Items.Length + " 个订阅" });
            NodeScore[] all;
            NodeScore[] scores;
            using (var core = catalog == null ? null : await LongProbe.IsolatedCore.Start(roster.Pipe, catalog, new NodeScore[0], token).ConfigureAwait(false))
            {
                var nodes = core == null ? new NodeScore[0] : await client.ReadProbeNodes(core.Pipe, catalog, token).ConfigureAwait(false);
                if (currentNodeOnly && roster != null)
                    nodes = nodes.Where(n => n.ProviderId == roster.ProfileId && n.Node == roster.Selected).ToArray();
                all = direct == null ? nodes : new[] { direct }.Concat(nodes).ToArray();
                if (all.Length == 0) throw new IOException("暂无可测试的线路");
                var pipe = core == null ? null : core.Pipe;
                int checkedCount = 0, passedCount = 0;
                foreach (var node in all) node.Screening = -1;
                var screenLock = new object();
                var sinceUpdate = System.Diagnostics.Stopwatch.StartNew();
                Action publishScreen = () =>
                {
                    progress.Report(new ProbeProgress {
                        Phase = ProbePhase.Screening, Screened = checkedCount, PassedScreen = passedCount,
                        Stage = "初测 " + checkedCount + " / " + all.Length + " · 通过 " + passedCount,
                        Scores = Snapshot(OrderScreen(all))
                    });
                    sinceUpdate.Restart();
                };
                publishScreen();
                await Work(all.Length, async i =>
                {
                    var delay = await Check(pipe, all[i], 0, token).ConfigureAwait(false);
                    lock (screenLock)
                    {
                        all[i].Screening = delay;
                        checkedCount++;
                        if (delay > 0) passedCount++;
                        if (checkedCount == 1 || checkedCount == all.Length || sinceUpdate.ElapsedMilliseconds >= 250) publishScreen();
                    }
                }, token).ConfigureAwait(false);

                var passed = nodes.Where(n => n.Screening > 0).OrderBy(n => n.Screening).ToArray();
                var shortlist = passed.Take(10).ToList();
                var selected = roster == null ? null : nodes.FirstOrDefault(n => n.ProviderId == roster.ProfileId && n.Node == roster.Selected);
                if (selected != null && !shortlist.Contains(selected)) shortlist.Add(selected);
                // A single screening miss can be transient. Retry a few alternatives before concluding none are reachable.
                if (passed.Length < 3)
                    shortlist.AddRange(nodes.Where(n => !shortlist.Contains(n)).Take(3 - passed.Length));
                if (direct != null) shortlist.Add(direct);
                scores = shortlist.ToArray();
                foreach (var score in scores) score.Samples = new int[6];
                for (int round = 0; round < 2 && scores.Length > 0; round++)
                {
                    int currentRound = round;
                    progress.Report(new ProbeProgress { Phase = ProbePhase.Retest,
                        Stage = "复测 " + (round + 1) + " / 2  ·  " + scores.Length + " 条线路", Scores = Snapshot(Order(scores)) });
                    for (int endpoint = 0; endpoint < 3; endpoint++)
                    {
                        int target = endpoint;
                        await Work(scores.Length, async i =>
                        {
                            var score = scores[(i + currentRound) % scores.Length];
                            score.Samples[currentRound * 3 + target] = await Check(pipe, score, target, token).ConfigureAwait(false);
                        }, token).ConfigureAwait(false);
                        progress.Report(new ProbeProgress { Phase = ProbePhase.Retest,
                            Stage = "复测 " + (round + 1) + " / 2  ·  " + scores.Length + " 条线路", Scores = Snapshot(Order(scores)) });
                    }
                    if (round == 0) await Task.Delay(900, token).ConfigureAwait(false);
                }
            }
            var finalists = ChooseFinalists(scores);
            string notice = null;
            if (finalists.Length > 0)
            {
                progress.Report(new ProbeProgress { Phase = ProbePhase.PreparingLong,
                    Stage = "准备长测 " + finalists.Length + " 条线路", Scores = Snapshot(finalists) });
                try
                {
                    await LongProbe.Run(roster, catalog, finalists, progress, longSeconds, sampleSeconds, token).ConfigureAwait(false);
                }
                catch (IOException error) { token.ThrowIfCancellationRequested(); notice = "长测未完成 · " + error.Message; }
                catch (TimeoutException) { token.ThrowIfCancellationRequested(); notice = "长测启动超时 · 已保留初测和复测"; }
            }
            else notice = "复测结束 · 无线路进入长测";
            if (catalog != null && ProbeSubscriptions.Read().Key != catalog.Key) notice = "测速期间订阅已更新 · 已保留测量结果";
            if (includeDirect && NativeConnections.HasTunnel()) notice = "测速期间启用了系统隧道 · 已保留测量结果";
            return new Ranking {
                Version = 3,
                ScopeKey = catalog == null ? RankingStore.Key(NativeConnections.Label) : catalog.Key, Group = catalog == null ? NativeConnections.Label : "全部订阅", FinishedUtc = DateTime.UtcNow,
                SubscriptionCount = catalog == null ? 0 : catalog.Items.Length, LoadedSubscriptions = all.Where(x => !x.IsDirect).Select(x => x.ProviderId).Distinct().Count(),
                Screened = all.Length, PassedScreen = all.Count(x => x.Screening > 0), Notice = notice,
                Scores = OrderLong(finalists).Concat(Order(scores.Except(finalists)))
                    .Concat(OrderScreen(all.Except(scores))).ToArray()
            };
        }

        internal static NodeScore[] ChooseFinalists(NodeScore[] scores)
        {
            var direct = scores.Where(x => x.IsDirect);
            return Order(scores).Where(x => !x.IsDirect && (x.Samples[0] > 0 || x.Samples[3] > 0))
                .Take(scores.Any(x => x.IsDirect) ? 4 : 5).Concat(direct).ToArray();
        }

        internal static IEnumerable<NodeScore> OrderScreen(IEnumerable<NodeScore> scores)
        {
            return scores.OrderByDescending(s => s.Screening > 0).ThenByDescending(s => s.Screening == 0)
                .ThenBy(s => s.Screening).ThenBy(s => s.Key, StringComparer.Ordinal);
        }

        internal static IEnumerable<NodeScore> Order(IEnumerable<NodeScore> scores)
        {
            return scores.OrderByDescending(x => x.CoversAllEndpoints).ThenByDescending(x => x.Passed)
                .ThenBy(x => x.Worst).ThenBy(x => x.Spread).ThenBy(x => x.Median).ThenBy(x => x.Node, StringComparer.Ordinal);
        }

        internal static IEnumerable<NodeScore> OrderLong(IEnumerable<NodeScore> scores)
        {
            return scores.OrderByDescending(x => x.LongCount > 0 ? (double)x.LongPassed / x.LongCount : -1)
                .ThenBy(x => x.LinkState == "在线" ? 0 : 1)
                .ThenBy(x => Math.Max(0, x.Connections - 1)).ThenBy(x => x.LongWorst).ThenByDescending(x => x.CoversAllEndpoints)
                .ThenByDescending(x => x.Passed).ThenBy(x => x.Node, StringComparer.Ordinal);
        }

        internal static NodeScore[] Snapshot(IEnumerable<NodeScore> scores)
        {
            return scores.Select(x => new NodeScore {
                Node = x.Node, ProviderId = x.ProviderId, Subscription = x.Subscription, Screening = x.Screening, IsDirect = x.IsDirect,
                Samples = (int[])x.Samples.Clone(), LongSamples = x.LongSamples == null ? null : (int[])x.LongSamples.Clone(),
                Connections = x.Connections, LinkState = x.LinkState
            }).ToArray();
        }

        private async Task<int> Check(string pipe, NodeScore node, int endpoint, CancellationToken token)
        {
            try
            {
                if (node.IsDirect) return await LongProbe.CheckDirect(Urls[endpoint], Expected[endpoint], token).ConfigureAwait(false);
                return (await client.Check(pipe, node.Node, Urls[endpoint], Expected[endpoint], token, node.ProviderId).ConfigureAwait(false)).GetValueOrDefault();
            }
            catch (IOException) { token.ThrowIfCancellationRequested(); return 0; }
            catch (TimeoutException) { token.ThrowIfCancellationRequested(); return 0; }
        }

        private static Task Work(int total, Func<int, Task> operation, CancellationToken token)
        {
            int current = -1;
            var workers = Enumerable.Range(0, Math.Min(5, total)).Select(async ignored =>
            {
                int index;
                while ((index = Interlocked.Increment(ref current)) < total)
                {
                    token.ThrowIfCancellationRequested();
                    await operation(index).ConfigureAwait(false);
                }
            });
            return Task.WhenAll(workers);
        }
    }

    internal static class RankingStore
    {
        private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenAIProxyMonitor");
        private static readonly string FilePath = Path.Combine(Folder, "last-ranking.json");
        private const int MaxRankingJsonLength = 16 * 1024 * 1024;

        public static DateTime LastWriteUtc { get { return File.GetLastWriteTimeUtc(FilePath); } }

        public static string Key(string scope)
        {
            using (var hash = SHA256.Create()) return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(scope)));
        }

        public static Ranking Read()
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                var ranking = new JavaScriptSerializer { MaxJsonLength = MaxRankingJsonLength }.Deserialize<Ranking>(File.ReadAllText(FilePath));
                return ranking != null && ranking.Version == 3 && ranking.Scores != null && ranking.Scores.All(x => x.Samples != null) ? ranking : null;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        public static void Save(Ranking rank)
        {
            Directory.CreateDirectory(Folder);
            var temporary = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(temporary, new JavaScriptSerializer { MaxJsonLength = MaxRankingJsonLength }.Serialize(rank), Encoding.UTF8);
                if (File.Exists(FilePath)) File.Replace(temporary, FilePath, null);
                else File.Move(temporary, FilePath);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
