using System;
using System.Drawing;
using System.Windows.Forms;

namespace OpenAIProxyMonitor
{
    internal sealed class IncidentDetails : Form
    {
        private readonly TextBox conversation, timestamp, stage, endpoint, detail, evidence, conversationId;
        private readonly Label subject;

        public IncidentDetails()
        {
            Text = "断线明细";
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            ClientSize = new Size(500, 366);
            MinimumSize = new Size(470, 402);
            Font = new Font("Microsoft YaHei UI", 10F);

            var table = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12, 8, 12, 8), ColumnCount = 2, RowCount = 7 };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 84));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            stage = AddField(table, 0, "出错环节", 30, false);
            detail = AddField(table, 1, "发生了什么", 80, true);
            conversation = AddField(table, 2, "对话", 43, true);
            subject = (Label)table.GetControlFromPosition(0, 2);
            timestamp = AddField(table, 3, "发生时间", 30, false);
            endpoint = AddField(table, 4, "连接目标", 30, false);
            evidence = AddField(table, 5, "日志与恢复", 62, true);
            conversationId = AddField(table, 6, "对话 ID", 30, false);
            var close = new Button { Text = "关闭", AutoSize = true, DialogResult = DialogResult.Cancel, Anchor = AnchorStyles.Right };
            close.Click += delegate { Close(); };
            var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 38, Padding = new Padding(0, 0, 12, 0), FlowDirection = FlowDirection.RightToLeft };
            actions.Controls.Add(close);
            CancelButton = close;
            Controls.Add(table);
            Controls.Add(actions);
        }

        private static TextBox AddField(TableLayoutPanel table, int row, string label, int height, bool multiline)
        {
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            table.Controls.Add(new Label { Text = label, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, row);
            var field = new TextBox { Dock = DockStyle.Fill, ReadOnly = true, Multiline = multiline, AccessibleName = label };
            if (multiline) field.ScrollBars = ScrollBars.Vertical;
            table.Controls.Add(field, 1, row);
            return field;
        }

        public void SetIncident(NodeFault incident)
        {
            Text = incident.Status + " · 断线明细";
            stage.Text = incident.Stage;
            detail.Text = incident.Detail ?? incident.Description;
            subject.Text = incident.IsCodex ? "对话" : "影响范围";
            conversation.AccessibleName = subject.Text;
            conversation.Text = incident.IsCodex
                ? incident.ConversationTitle ?? (incident.ConversationId == null ? "未记录对应对话" : "对话标题未知")
                : incident.Kind == IncidentKind.WindowsNetwork ? "本机联网状态"
                : incident.Kind == IncidentKind.ClashMonitor ? "悬浮窗读取 Clash 状态" : "走 Clash 的连接";
            timestamp.Text = incident.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            endpoint.Text = incident.TargetHost;
            evidence.Text = string.IsNullOrWhiteSpace(incident.Evidence) ? "日志未提供进一步信息" : incident.Evidence;
            if (incident.RecoveredAt.HasValue)
                evidence.Text += Environment.NewLine + "本地转发恢复 " + incident.RecoveredAt.Value.ToLocalTime().ToString("HH:mm:ss") +
                    "（约 " + (incident.RecoveredAt.Value - incident.At).TotalSeconds.ToString("0.0") + " 秒后）";
            conversationId.Text = incident.ConversationId ?? "—";
        }
    }
}
