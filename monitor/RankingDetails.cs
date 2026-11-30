using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace OpenAIProxyMonitor
{
    internal sealed class RankingDetails : Form
    {
        private readonly ListView table;
        private readonly Label hint;
        private readonly ComboBox view;
        private Ranking completed;
        private ProbeProgress screening;
        private NodeScore[] rows = new NodeScore[0];

        public RankingDetails(bool screeningActive)
        {
            Text = "节点测速总榜";
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            Font = new Font("Microsoft YaHei UI", 10F);
            ClientSize = new Size(840, 490);
            MinimumSize = new Size(810, 330);

            view = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 114, AccessibleName = "榜单排序" };
            view.Items.AddRange(new object[] { "综合排名", "初测排名" });
            view.SelectedIndex = screeningActive ? 1 : 0;
            view.SelectedIndexChanged += delegate { Render(); };
            hint = new Label { AutoSize = true, Padding = new Padding(6, 5, 0, 0) };
            var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(8, 5, 8, 5) };
            toolbar.Controls.Add(view);
            toolbar.Controls.Add(hint);

            table = new ListView { View = View.Details, VirtualMode = true, FullRowSelect = true, Dock = DockStyle.Fill,
                AccessibleName = "节点初测、复测及长测结果" };
            table.Columns.Add("排名", 54);
            table.Columns.Add("订阅", 132);
            table.Columns.Add("节点", 216);
            table.Columns.Add("初测", 98);
            table.Columns.Add("复测", 83);
            table.Columns.Add("长测", 193);
            table.RetrieveVirtualItem += delegate(object sender, RetrieveVirtualItemEventArgs e)
            {
                e.Item = e.ItemIndex < rows.Length ? CreateRow(rows[e.ItemIndex], e.ItemIndex, view.SelectedIndex == 1) : new ListViewItem();
            };
            Controls.Add(table);
            Controls.Add(toolbar);
            Render();
        }

        public void SetResults(Ranking result, ProbeProgress initial)
        {
            if (completed == result && screening == initial) return;
            bool justStarted = screening == null && initial != null;
            completed = result;
            screening = initial;
            if (justStarted && view.SelectedIndex != 1) view.SelectedIndex = 1;
            else Render();
        }

        private void Render()
        {
            bool initialOnly = view.SelectedIndex == 1;
            if (initialOnly && screening != null)
            {
                rows = screening.Scores;
                hint.Text = screening.Stage;
            }
            else if (completed != null)
            {
                rows = initialOnly ? Ranker.OrderScreen(completed.Scores).ToArray() : completed.Scores;
                hint.Text = (screening != null ? "上一轮 · " : "") + completed.LoadedSubscriptions + " 个订阅 · " + completed.Screened + " 条线路 · 初测通过 " +
                    completed.PassedScreen + " · " + completed.FinishedUtc.ToLocalTime().ToString("HH:mm:ss") + " 完成";
            }
            else
            {
                rows = new NodeScore[0];
                hint.Text = initialOnly ? "等待初测结果" : "等待综合排名";
            }
            table.VirtualListSize = rows.Length;
            table.Invalidate();
        }

        internal static ListViewItem CreateRow(NodeScore score, int index, bool initialOnly)
        {
            bool passed = score.Screening > 0 || (!initialOnly && (score.Passed > 0 || score.LongPassed > 0));
            string initial = score.Screening < 0 ? "待测" : score.Screening == 0 ? "未通过" : score.Screening + " ms";
            string retest = score.Samples.Length == 0 ? "—" : score.Passed + "/6";
            string sustained = score.LongCount == 0 ? "—" :
                score.LongPassed + "/" + score.LongCount + " · 最慢 " + (score.LongWorst > 0 ? score.LongWorst + " ms" : "—");
            return new ListViewItem(new[] { passed ? (index + 1).ToString() : "—", score.Subscription, score.Node, initial, retest, sustained });
        }
    }
}
