using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using LPD.Core.Localization;
using LPD.Core.Model;

namespace LPD.XTB.Views
{
    /// <summary>Execution feed, most recent at the top (specification, section 11.1).</summary>
    internal sealed class ExecutionFeed : UserControl
    {
        private const int MaxItems = 2000;

        private readonly ListView _list;
        private readonly Label _ignored;
        private readonly Timer _ticker;
        private readonly Dictionary<Guid, ListViewItem> _items = new Dictionary<Guid, ListViewItem>();

        public ExecutionFeed()
        {
            Dock = DockStyle.Fill;

            _list = Ui.DetailsList((Tr.T("Feed_Col_Time"), 70), (Tr.T("Feed_Col_Source"), 60), (Tr.T("Feed_Col_Message"), 90), (Tr.T("Feed_Col_Table"), 100), (Tr.T("Feed_Col_Step"), 200),
                (Tr.T("Feed_Col_TriggeredBy"), 140), (Tr.T("Feed_Col_Duration"), 70), (Tr.T("Feed_Col_Status"), 170));
            _list.ShowItemToolTips = true;
            // Display order: status and duration right after the time (always visible), source last.
            _list.Columns[7].DisplayIndex = 1;
            _list.Columns[6].DisplayIndex = 2;
            _list.Columns[1].DisplayIndex = 7;
            _list.SelectedIndexChanged += (s, e) => SelectedRecordChanged?.Invoke(this, Selected);

            // Context menu: release the original operation of a running synchronous execution (specification, section 4.5).
            var menu = new ContextMenuStrip();
            var respondNow = new ToolStripMenuItem(Tr.T("Detail_RespondNow"), null, (s, e) =>
            {
                if (ExecutionDetail.CanRespondNow(Selected)) RespondNowRequested?.Invoke(this, Selected);
            }) { ToolTipText = Tr.T("Detail_RespondNowTip") };
            menu.Items.Add(respondNow);
            menu.Opening += (s, e) =>
            {
                respondNow.Enabled = ExecutionDetail.CanRespondNow(Selected);
                e.Cancel = Selected == null;
            };
            _list.ContextMenuStrip = menu;

            _ignored = new Label { Dock = DockStyle.Bottom, AutoSize = false, Height = 20, ForeColor = Ui.Muted, TextAlign = ContentAlignment.MiddleLeft };

            Controls.Add(_list);
            Controls.Add(_ignored);
            Controls.Add(new Label
            {
                Text = Tr.T("Feed_Title"),
                Dock = DockStyle.Top,
                AutoSize = true,
                Font = new Font(Font, FontStyle.Bold),
                Padding = new Padding(4, 4, 0, 4)
            });

            // Countdown for synchronous executions and duration of running executions
            // (a pause on a breakpoint cannot be told apart from a long execution).
            _ticker = new Timer { Interval = 1000 };
            _ticker.Tick += (s, e) =>
            {
                foreach (var item in _items.Values)
                {
                    var record = (ExecutionRecord)item.Tag;
                    if (record.Status == ExecutionStatus.Running || record.Status == ExecutionStatus.Received) UpdateItem(item, record);
                }
            };
            _ticker.Start();
        }

        public event EventHandler<ExecutionRecord> SelectedRecordChanged;

        public event EventHandler<ExecutionRecord> RespondNowRequested;

        public ExecutionRecord Selected => _list.SelectedItems.Count > 0 ? (ExecutionRecord)_list.SelectedItems[0].Tag : null;

        public IEnumerable<ExecutionRecord> Records => _items.Values.Select(i => (ExecutionRecord)i.Tag);

        public void Add(ExecutionRecord record, bool select = false)
        {
            if (_items.ContainsKey(record.Id))
            {
                Update(record);
                return;
            }

            var item = new ListViewItem(new string[8]) { Tag = record, UseItemStyleForSubItems = false };
            UpdateItem(item, record);
            _list.Items.Insert(0, item);
            _items[record.Id] = item;

            while (_list.Items.Count > MaxItems)
            {
                var last = _list.Items[_list.Items.Count - 1];
                _items.Remove(((ExecutionRecord)last.Tag).Id);
                _list.Items.Remove(last);
            }

            if (select || _list.Items.Count == 1)
            {
                _list.SelectedItems.Clear();
                item.Selected = true;
                item.EnsureVisible();
            }
        }

        public void Update(ExecutionRecord record)
        {
            if (_items.TryGetValue(record.Id, out var item)) UpdateItem(item, record);
        }

        public void SetIgnored(int count)
        {
            _ignored.Text = count == 0 ? string.Empty : "  " + Tr.F("Feed_Ignored", count);
        }

        public void Clear()
        {
            _list.Items.Clear();
            _items.Clear();
            SetIgnored(0);
        }

        private static void UpdateItem(ListViewItem item, ExecutionRecord record)
        {
            var subItems = item.SubItems;
            subItems[0].Text = record.ReceivedAtUtc.ToLocalTime().ToString("HH:mm:ss");
            subItems[1].Text = record.Local != null && record.Source != ExecutionSource.Replay ? Tr.T("Feed_Source_Local")
                : record.Source == ExecutionSource.Replay
                ? (record.ReplayMode == ReplayMode.Faithful ? Tr.T("Feed_Source_Replay") : Tr.T("Feed_Source_Replay") + "*")
                : Tr.T("Feed_Source_Listen");
            subItems[2].Text = record.MessageName;
            subItems[3].Text = record.EntityName;
            subItems[4].Text = record.StepName ?? record.PluginTypeName;
            subItems[5].Text = record.InitiatingUserName ?? record.InitiatingUserId.ToString();
            subItems[6].Text = Ui.Duration(record.DurationMs);
            subItems[7].Text = Ui.StatusText(record);
            subItems[7].ForeColor = Ui.StatusColor(record);

            var badges = new List<string>();
            if (record.StageSimulated) badges.Add(Tr.T("Feed_Badge_SimulatedStage"));
            if (record.Rebuilt) badges.Add(Tr.T("Feed_Badge_Rebuilt"));
            if (record.RelayDelaySeconds.HasValue) badges.Add(Tr.F("Feed_Badge_Relay", record.RelayDelaySeconds.Value.ToString("0.0", Tr.Culture)));
            if (record.Warnings.Count > 0) badges.Add(Tr.F("Feed_Badge_Warnings", record.Warnings.Count));
            item.ToolTipText = badges.Count > 0 ? string.Join(" · ", badges) : null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _ticker.Dispose();
            base.Dispose(disposing);
        }
    }
}
