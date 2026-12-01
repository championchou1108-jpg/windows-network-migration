using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace OpenAIProxyMonitor
{
    internal sealed class ModelRouteDetails : Form
    {
        private readonly DataGridView table;
        private readonly Label note, shortProbe;
        private string snapshot;

        public ModelRouteDetails()
        {
            Text = "Codex 模型路由";
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            ClientSize = new Size(960, 400);
            MinimumSize = new Size(760, 360);
            Font = new Font("Microsoft YaHei UI", 10F);

            var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 42 };
            var close = new Button { Text = "关闭", AutoSize = true };
            close.Click += delegate { Close(); };
            CancelButton = close;
            footer.Controls.Add(close);
            note = new Label { Dock = DockStyle.Bottom, Height = 56, Padding = new Padding(8, 4, 8, 4), TextAlign = ContentAlignment.MiddleLeft };
            shortProbe = new Label { Dock = DockStyle.Bottom, Height = 74, Padding = new Padding(8, 4, 8, 4),
                TextAlign = ContentAlignment.MiddleLeft, AccessibleName = "独立短测结果", BackColor = SystemColors.Control };
            table = new DataGridView
            {
                Dock = DockStyle.Fill, ReadOnly = true, MultiSelect = false, RowHeadersVisible = false,
                AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.DisplayedCellsExceptHeaders, AccessibleName = "近期 Codex 对话模型列表"
            };
            table.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            AddColumn("对话", 26);
            AddColumn("选择记录", 15);
            AddColumn("请求模型", 15);
            AddColumn("路由回报", 15);
            AddColumn("响应体模型", 16);
            AddColumn("状态 / 时间", 13);
            table.SelectionChanged += delegate { if (table.CurrentRow != null) ShowEvidence(table.CurrentRow.Tag as ModelRoute); };
            Controls.Add(table);
            Controls.Add(note);
            Controls.Add(shortProbe);
            Controls.Add(footer);
        }

        private void AddColumn(string title, int weight)
        {
            table.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = title, FillWeight = weight,
                SortMode = DataGridViewColumnSortMode.NotSortable });
        }

        public void UpdateRoutes(bool readable, ModelRoute[] entries, ModelProbeReceipt probe = null, bool captureActive = false)
        {
            string probeText = probe == null ? "独立短测暂无结果。" :
                "独立短测 · " + probe.TestedAtUtc.ToLocalTime().ToString("MM-dd HH:mm:ss") + " · 单独发起的测试请求\n" +
                "请求模型  " + probe.RequestedModel + "    响应体模型  " + probe.ResponseBodyModel +
                "    路由回报  " + (probe.RouteModel ?? "无记录");
            string capture = captureActive ? "桌面自动采集  已接入" : "桌面自动采集  待启动";
            probeText = capture + Environment.NewLine + probeText;
            if (shortProbe.Text != probeText) shortProbe.Text = probeText;

            var digest = readable.ToString() + "|" + String.Join("\n", entries.Select(route => String.Join("|", new[]
                { route.ThreadId, route.Title, route.Selected, route.SelectionSource, route.Requested, route.Reported, route.ResponseBodyModel, route.LastResponseBodyModel, route.LastResponseBodyAt.Ticks.ToString(), route.Evidence, route.State, route.At.Ticks.ToString() })));
            if (snapshot == digest) return;
            snapshot = digest;
            var previous = table.CurrentRow == null ? null : table.CurrentRow.Tag as ModelRoute;
            table.Rows.Clear();
            int selection = 0;
            foreach (var route in entries)
            {
                int row = table.Rows.Add(String.IsNullOrEmpty(route.Title) ? "本机对话 " + route.ThreadId.Substring(0, 8) : route.Title,
                    route.Selected ?? "未记录", route.Requested ?? "未记录",
                    route.Reported == null ? "无记录" : route.Reported + (route.Changed ? "\n与请求不同" : ""),
                    ResponseBodyCell(route),
                    route.State + "\n" + route.At.ToLocalTime().ToString("HH:mm:ss"));
                table.Rows[row].Tag = route;
                if (previous != null && previous.ThreadId == route.ThreadId) selection = row;
            }
            if (table.Rows.Count == 0)
            {
                note.Text = readable ? "最近 12 分钟没有可归属的本机 Codex 请求。" : "暂时读不到本机 Codex 模型日志。";
                return;
            }
            table.CurrentCell = table.Rows[selection].Cells[0];
            ShowEvidence(table.Rows[selection].Tag as ModelRoute);
        }

        private static string ResponseBodyCell(ModelRoute route)
        {
            if (route.ResponseBodyModel != null) return route.ResponseBodyModel;
            return route.LastResponseBodyModel == null ? "本机无记录" :
                route.LastResponseBodyModel + "\n最近 " + route.LastResponseBodyAt.ToLocalTime().ToString("HH:mm:ss");
        }

        private void ShowEvidence(ModelRoute route)
        {
            if (route == null) return;
            note.Text = "选择来源  " + (route.SelectionSource ?? "未记录") + "    ·    服务端证据  " + (route.Evidence ?? "本机未记录本次请求的服务端模型") +
                (route.CapacityRetry && !route.Ended ? "\n服务端报告所选模型容量已满，Codex 正在等待重试。" :
                route.Changed ? "\n服务端标识与请求不同，可能是模型别名、版本或重路由。" :
                route.ResponseBodyModel != null ? "\n响应体模型来自当前请求的原始回复。" :
                route.LastResponseBodyModel != null ? "\n当前请求尚无响应体模型记录，表中显示最近一次已确认的回复。" :
                "\n近期没有可对应到此对话的响应体模型记录。");
        }
    }
}
