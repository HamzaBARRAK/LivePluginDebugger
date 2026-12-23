using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using LPD.Core.Localization;
using LPD.Core.Model;
using LPD.Core.Serialization;
using Microsoft.Xrm.Sdk;
using Label = System.Windows.Forms.Label;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LPD.XTB.Views
{
    /// <summary>
    /// Execution details (specification, section 11.3): context, Target before / after, tracing,
    /// service calls, timeline, raw; Replay, Export and Pipeline Inspector buttons.
    /// </summary>
    internal sealed class ExecutionDetail : UserControl
    {
        private readonly Label _header;
        private readonly TextBox _messages;
        private readonly TreeView _context;
        private readonly ListView _target;
        private readonly ListView _traces;
        private readonly ListView _calls;
        private readonly TextBox _callDetail;
        private readonly ListView _writes;
        private readonly ListView _writeValues;
        private readonly TabPage _writesPage;
        private readonly ContextMenuStrip _callMenu;
        private readonly TimelineView _timeline;
        private readonly TextBox _raw;
        private readonly TabControl _tabs;
        private readonly Button _replay;
        private readonly Button _export;
        private readonly Button _pipelineInspector;
        private readonly Button _respondNow;
        private readonly RichTextBox _stack;
        private readonly ToolTip _tips = new ToolTip();
        private readonly Timer _refreshTimer;
        private ExecutionRecord _record;
        private string _shownStack;
        private List<StackFrameLine> _frames = new List<StackFrameLine>();
        private bool _dirty;
        private int _shownTraces;
        private int _shownCalls;

        public ExecutionDetail()
        {
            Dock = DockStyle.Fill;

            _header = new Label { Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(2000, 0), Padding = new Padding(4), Font = new Font(Font, FontStyle.Bold) };
            _messages = new TextBox { Dock = DockStyle.Top, Multiline = true, ReadOnly = true, Height = 60, ScrollBars = ScrollBars.Vertical, Visible = false };

            // Full stack trace of technical exceptions (specification, section 9.5), below the messages.
            _stack = new RichTextBox
            {
                Dock = DockStyle.Top,
                Height = 130,
                ReadOnly = true,
                WordWrap = false,
                ScrollBars = RichTextBoxScrollBars.Both,
                Font = Ui.Mono,
                BackColor = Ui.ErrorBack,
                BorderStyle = BorderStyle.FixedSingle,
                DetectUrls = false,
                Visible = false
            };
            _stack.MouseUp += OnStackClicked;
            _tips.SetToolTip(_stack, Tr.T("Detail_StackTraceTip"));

            _context = new TreeView { Dock = DockStyle.Fill, Font = Ui.Mono };

            _target = Ui.DetailsList((Tr.T("Detail_Col_Column"), 160), (Tr.T("Detail_Col_Received"), 220), (Tr.T("Detail_Col_After"), 220), ("", 80));

            _traces = Ui.DetailsList((Tr.T("Detail_Col_At"), 70), (Tr.T("Detail_Col_Kind"), 80), (Tr.T("Detail_Col_Text"), 600));
            _traces.MultiSelect = true;
            _traces.KeyDown += CopySelectedTraces;

            _calls = Ui.DetailsList(("#", 35), (Tr.T("Detail_Col_At"), 65), (Tr.T("Detail_Col_Duration"), 65), (Tr.T("Detail_Col_Request"), 320), (Tr.T("Detail_Col_Result"), 260));
            _calls.SelectedIndexChanged += (s, e) => ShowCallDetail();
            _callDetail = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = Ui.Mono };
            var callsSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
            callsSplit.Panel1.Controls.Add(_calls);
            callsSplit.Panel2.Controls.Add(_callDetail);

            // Writes the code would have made (blocked, not sent): message, table, record, then columns and values.
            _writes = Ui.DetailsList(("#", 35), (Tr.T("Detail_Col_Message"), 200), (Tr.T("Detail_Col_Table"), 140), (Tr.T("Detail_Col_Record"), 260));
            _writes.SelectedIndexChanged += (s, e) => ShowWriteValues();
            _writeValues = Ui.DetailsList((Tr.T("Detail_Col_Column"), 200), (Tr.T("Detail_Col_Value"), 500));
            var writesSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
            writesSplit.Panel1.Controls.Add(_writes);
            writesSplit.Panel2.Controls.Add(_writeValues);

            // "Treat this message as a read" (Custom API that only reads): for this session, never saved.
            _callMenu = new ContextMenuStrip();
            _callMenu.Opening += OnCallMenuOpening;
            _calls.ContextMenuStrip = _callMenu;
            _writes.ContextMenuStrip = _callMenu;

            _timeline = new TimelineView();
            var timelineHost = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.White };
            timelineHost.Controls.Add(_timeline);

            _raw = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = Ui.Mono };

            _tabs = new TabControl { Dock = DockStyle.Fill };
            AddTab(Tr.T("Detail_Tab_Context"), _context);
            AddTab(Tr.T("Detail_Tab_Target"), _target);
            AddTab(Tr.T("Detail_Tab_Tracing"), _traces);
            AddTab(Tr.T("Detail_Tab_Calls"), callsSplit);
            _writesPage = AddTab(Tr.T("Detail_Tab_Writes"), writesSplit);
            AddTab(Tr.T("Detail_Tab_Timeline"), timelineHost);
            AddTab(Tr.T("Detail_Tab_Raw"), _raw);
            _tabs.SelectedIndexChanged += (s, e) => _dirty = true;

            _replay = new Button { Text = Tr.T("Detail_Replay"), AutoSize = true };
            var replayMenu = new ContextMenuStrip();
            replayMenu.Items.Add(Tr.T("Detail_ReplayFaithful"), null, (s, e) => ReplayRequested?.Invoke(this, ReplayMode.Faithful));
            replayMenu.Items.Add(Tr.T("Detail_ReplayCurrentData"), null, (s, e) => ReplayRequested?.Invoke(this, ReplayMode.CurrentData));
            _replay.Click += (s, e) => replayMenu.Show(_replay, new Point(0, _replay.Height));

            _export = new Button { Text = Tr.T("Detail_Export"), AutoSize = true };
            _export.Click += (s, e) => ExportRequested?.Invoke(this, EventArgs.Empty);
            _pipelineInspector = new Button { Text = Tr.T("Detail_PipelineInspector"), AutoSize = true };
            _pipelineInspector.Click += (s, e) => PipelineInspectorRequested?.Invoke(this, EventArgs.Empty);
            _respondNow = new Button { Text = Tr.T("Detail_RespondNow"), AutoSize = true, Visible = false, Font = new Font(Font, FontStyle.Bold) };
            _respondNow.Click += (s, e) => RespondNowRequested?.Invoke(this, _record);
            _tips.SetToolTip(_respondNow, Tr.T("Detail_RespondNowTip"));

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(2) };
            buttons.Controls.AddRange(new Control[] { _replay, _export, _pipelineInspector, _respondNow });

            Controls.Add(_tabs);
            Controls.Add(_stack);
            Controls.Add(_messages);
            Controls.Add(_header);
            Controls.Add(buttons);

            // Traces and calls arrive live: batched refresh.
            _refreshTimer = new Timer { Interval = 300 };
            _refreshTimer.Tick += (s, e) =>
            {
                if (!_dirty || _record == null) return;
                _dirty = false;
                RefreshLive();
            };
            _refreshTimer.Start();

            Show(null);
        }

        public event EventHandler<ReplayMode> ReplayRequested;
        public event EventHandler ExportRequested;
        public event EventHandler PipelineInspectorRequested;

        /// <summary>"Respond now (200)" on a synchronous execution that is holding the original operation.</summary>
        public event EventHandler<ExecutionRecord> RespondNowRequested;

        public ExecutionRecord Record => _record;

        /// <summary>True if the execution is still holding the original operation (faithful mode, response not yet sent).</summary>
        public static bool CanRespondNow(ExecutionRecord record) =>
            record != null && record.Source == ExecutionSource.Listen && record.SyncDeadlineUtc.HasValue &&
            (record.Status == ExecutionStatus.Running || record.Status == ExecutionStatus.Received);

        public void Show(ExecutionRecord record)
        {
            _record = record;
            _shownTraces = 0;
            _shownCalls = 0;
            _traces.Items.Clear();
            _calls.Items.Clear();
            _callDetail.Clear();
            _writes.Items.Clear();
            _writeValues.Items.Clear();
            _writesPage.Text = Tr.T("Detail_Tab_Writes");

            var enabled = record != null;
            _replay.Enabled = enabled && !string.IsNullOrEmpty(record.ExecutedContextJson);
            _export.Enabled = enabled;
            _pipelineInspector.Enabled = enabled;
            _shownStack = null;

            if (record == null)
            {
                _header.Text = Tr.T("Detail_NoSelection");
                _messages.Visible = false;
                _respondNow.Visible = false;
                ShowStack(null);
                _context.Nodes.Clear();
                _target.Items.Clear();
                _raw.Clear();
                _timeline.Record = null;
                return;
            }

            RefreshHeader();
            ShowContext();
            ShowTarget();
            ShowRaw();
            RefreshLive();
        }

        /// <summary>The displayed execution has changed (status, trace, call): refresh on the next tick.</summary>
        public void MarkDirty(ExecutionRecord record)
        {
            if (record != null && record == _record) _dirty = true;
        }

        public void RefreshCompleted(ExecutionRecord record)
        {
            if (record != _record) return;
            RefreshHeader();
            ShowTarget();
            ShowRaw();
            RefreshLive();
        }

        private TabPage AddTab(string title, Control content)
        {
            var page = new TabPage(title);
            page.Controls.Add(content);
            _tabs.TabPages.Add(page);
            return page;
        }

        private void RefreshHeader()
        {
            var r = _record;
            var source = r.Local != null && r.Source != ExecutionSource.Replay
                ? Tr.F(r.Source == ExecutionSource.Local ? "Detail_SourceLocal" : "Detail_SourceLocalCaptured", r.Local.Title)
                : r.Source == ExecutionSource.Replay
                ? Tr.F("Detail_SourceReplay", r.ReplayMode == ReplayMode.Faithful ? Tr.T("Detail_ModeFaithful") : Tr.T("Detail_ModeCurrentData"))
                : Tr.T("Detail_SourceListen");
            _header.Text = $"{Ui.StatusText(r)} · {r.MessageName} {r.EntityName} · {r.StepName ?? r.PluginTypeName} · {source} · {Ui.Duration(r.DurationMs)}";
            _header.ForeColor = Ui.StatusColor(r);

            var lines = new List<string>();
            if (r.Status == ExecutionStatus.Exception || r.Status == ExecutionStatus.HostError)
            {
                lines.Add(r.IsInvalidPluginExecution
                    ? Tr.F("Detail_PluginBlocks", r.ExceptionMessage)
                    : $"{r.ExceptionType}: {r.ExceptionMessage}");
            }
            if (r.StageSimulated) lines.Add(Tr.F("Detail_SimulatedStage", EnumText.Stage(r.TwinStage), EnumText.Mode(r.TwinMode), EnumText.Stage(r.OriginalStage), EnumText.Mode(r.OriginalMode)));
            if (r.RelayDelaySeconds.HasValue) lines.Add(Tr.F("Detail_RelayDelay", r.RelayDelaySeconds.Value.ToString("0.0", Tr.Culture)));
            lines.AddRange(r.Warnings.Select(w => "⚠ " + w));

            _messages.Text = string.Join(Environment.NewLine, lines);
            _messages.BackColor = r.Status == ExecutionStatus.Exception || r.Status == ExecutionStatus.HostError ? Ui.ErrorBack : Ui.WarningBack;
            _messages.Visible = lines.Count > 0;

            _respondNow.Visible = CanRespondNow(r);

            // Business exception (InvalidPluginExecutionException): the message is enough; otherwise, the full stack trace.
            var technical = (r.Status == ExecutionStatus.Exception && !r.IsInvalidPluginExecution) || r.Status == ExecutionStatus.HostError;
            ShowStack(technical ? r.StackTrace : null);
        }

        #region Call stack

        /// <summary>Stack trace line: displayed text and, if the PDB provided it, the "file:line" location.</summary>
        private sealed class StackFrameLine
        {
            public string Text;
            public string Location;
            public bool IsUserCode;
        }

        // "at Type.Method(...) in C:\path\File.cs:line 42"; the keywords depend on the runtime language ("à … dans …:ligne 42").
        private static readonly System.Text.RegularExpressions.Regex FramePattern = new System.Text.RegularExpressions.Regex(
            @"^\s*\S+\s+(?<method>[^\s(]+)\(.*?\)(?:\s+\S+\s+(?<file>.+?):\S+\s+(?<line>\d+))?\s*$");

        private static readonly Font MonoBold = new Font(Ui.Mono, FontStyle.Bold);

        private void ShowStack(string stackTrace)
        {
            if (string.IsNullOrWhiteSpace(stackTrace))
            {
                _shownStack = null;
                _frames = new List<StackFrameLine>();
                _stack.Clear();
                _stack.Visible = false;
                return;
            }
            if (stackTrace == _shownStack && _stack.Visible) return;
            _shownStack = stackTrace;

            _frames = ParseStack(stackTrace, _record?.PluginTypeName);
            var userFrame = _frames.FirstOrDefault(f => f.IsUserCode);

            _stack.SuspendLayout();
            _stack.Clear();
            foreach (var frame in _frames)
            {
                var start = _stack.TextLength;
                _stack.AppendText(frame.Text + "\n");
                if (frame != userFrame) continue;
                _stack.Select(start, frame.Text.Length);
                _stack.SelectionFont = MonoBold;
                _stack.SelectionColor = Color.FromArgb(150, 20, 20);
                _stack.SelectionBackColor = Ui.ChangedBack;
            }
            _stack.Select(0, 0);
            _stack.ResumeLayout();
            _stack.Visible = true;
        }

        /// <summary>
        /// Frames from the user's code: those whose type shares the root namespace of the plugin class;
        /// failing that, the first frame with a source file outside System / Microsoft.
        /// </summary>
        private static List<StackFrameLine> ParseStack(string stackTrace, string pluginTypeName)
        {
            var root = string.IsNullOrEmpty(pluginTypeName) ? null : pluginTypeName.Split('.')[0] + ".";
            var frames = new List<StackFrameLine>();
            var methods = new List<string>();
            foreach (var line in stackTrace.Replace("\r\n", "\n").Split('\n').Where(l => l.Trim().Length > 0))
            {
                var frame = new StackFrameLine { Text = line.TrimEnd() };
                var match = FramePattern.Match(line);
                var method = match.Success ? match.Groups["method"].Value : null;
                if (match.Success && match.Groups["file"].Success) frame.Location = match.Groups["file"].Value + ":" + match.Groups["line"].Value;
                frame.IsUserCode = method != null && root != null && method.StartsWith(root, StringComparison.Ordinal);
                frames.Add(frame);
                methods.Add(method);
            }

            if (!frames.Any(f => f.IsUserCode))
            {
                for (var i = 0; i < frames.Count; i++)
                {
                    if (frames[i].Location == null || methods[i].StartsWith("System.", StringComparison.Ordinal) ||
                        methods[i].StartsWith("Microsoft.", StringComparison.Ordinal)) continue;
                    frames[i].IsUserCode = true;
                    break;
                }
            }
            return frames;
        }

        /// <summary>Clicking a frame that has a file copies "file:line".</summary>
        private void OnStackClicked(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || _stack.SelectionLength > 0) return;
            var index = _stack.GetLineFromCharIndex(_stack.GetCharIndexFromPosition(e.Location));
            if (index < 0 || index >= _frames.Count || _frames[index].Location == null) return;

            Clipboard.SetText(_frames[index].Location);
            _tips.Show(Tr.F("Detail_StackTraceCopied", _frames[index].Location), _stack, e.Location.X + 12, e.Location.Y + 12, 2000);
        }

        #endregion

        private void RefreshLive()
        {
            RefreshHeader();

            List<TraceEntry> traces;
            lock (_record.Traces) traces = _record.Traces.Skip(_shownTraces).ToList();
            _traces.BeginUpdate();
            foreach (var trace in traces)
            {
                var item = new ListViewItem(new[] { Ui.Duration(trace.OffsetMs), trace.Kind, trace.Text });
                if (trace.Kind != TraceEntry.KindTrace) item.ForeColor = Ui.Muted;
                _traces.Items.Add(item);
            }
            _traces.EndUpdate();
            _shownTraces += traces.Count;

            List<RecordedCall> calls;
            lock (_record.Calls) calls = _record.Calls.ToList();
            if (calls.Count != _shownCalls)
            {
                var repeated = calls.GroupBy(c => c.RequestXml).Where(g => g.Count() > 1).ToDictionary(g => g.Key ?? string.Empty, g => g.Count());
                _calls.BeginUpdate();
                _calls.Items.Clear();
                foreach (var call in calls)
                {
                    var result = call.IsFault ? Tr.F("Detail_Call_Fault", call.FaultMessage)
                        : call.Blocked ? Tr.T("Detail_Call_Blocked")
                        : call.Replayed ? Tr.T("Detail_Call_Replayed")
                        : Tr.T("Common_Ok");
                    if (call.AllColumns) result += " · ColumnSet(true)";
                    if (repeated.TryGetValue(call.RequestXml ?? string.Empty, out var count)) result += " · " + Tr.F("Detail_Call_Identical", count);

                    var item = new ListViewItem(new[] { call.Sequence.ToString(), Ui.Duration(call.OffsetMs), Ui.Duration(call.DurationMs), call.Summary, result }) { Tag = call };
                    if (call.IsFault) item.BackColor = Ui.ErrorBack;
                    else if (call.Blocked || call.AllColumns || repeated.ContainsKey(call.RequestXml ?? string.Empty)) item.BackColor = Ui.WarningBack;
                    _calls.Items.Add(item);
                }
                _calls.EndUpdate();
                _shownCalls = calls.Count;
                ShowWrites();
            }

            _timeline.Record = _record;
            _timeline.Invalidate();
        }

        /// <summary>"Writes the code would have made": the blocked calls, one line per write.</summary>
        private void ShowWrites()
        {
            var writes = BlockedWrites.From(_record);
            _writesPage.Text = writes.Count == 0 ? Tr.T("Detail_Tab_Writes") : Tr.F("Detail_Tab_WritesCount", writes.Count);

            var selected = _writes.SelectedIndices.Count > 0 ? _writes.SelectedIndices[0] : -1;
            _writes.BeginUpdate();
            _writes.Items.Clear();
            foreach (var write in writes)
            {
                _writes.Items.Add(new ListViewItem(new[] { write.Sequence.ToString(), write.Message, write.Table ?? "", write.RecordId ?? "" })
                {
                    Tag = write,
                    BackColor = Ui.WarningBack
                });
            }
            _writes.EndUpdate();
            if (selected >= 0 && selected < _writes.Items.Count) _writes.Items[selected].Selected = true;
            else ShowWriteValues();
        }

        private void ShowWriteValues()
        {
            _writeValues.BeginUpdate();
            _writeValues.Items.Clear();
            if (_writes.SelectedItems.Count > 0 && _writes.SelectedItems[0].Tag is BlockedWrite write)
            {
                foreach (var value in write.Values) _writeValues.Items.Add(new ListViewItem(new[] { value.Key, value.Value }));
            }
            _writeValues.EndUpdate();
        }

        /// <summary>Message names the user chose to treat as reads for this session (Custom API that only reads).</summary>
        public Func<string, bool> IsTreatedAsRead { get; set; } = _ => false;

        /// <summary>Asks to treat a message as a read (true) or as a write again (false), for this session only.</summary>
        public event Action<string, bool> TreatAsReadRequested;

        private void OnCallMenuOpening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            _callMenu.Items.Clear();
            var list = _callMenu.SourceControl as ListView;
            string message = null;
            if (list?.SelectedItems.Count > 0)
            {
                switch (list.SelectedItems[0].Tag)
                {
                    case RecordedCall call:
                        message = call.RequestName;
                        break;
                    case BlockedWrite write:
                        message = write.Message.Split(new[] { " › " }, StringSplitOptions.None).Last();
                        break;
                }
            }

            // Only Custom API and unknown messages: SDK messages are reads or writes by definition.
            if (!LPD.Core.Service.RequestClassifier.CanBeTreatedAsRead(message))
            {
                e.Cancel = true;
                return;
            }

            var treated = IsTreatedAsRead(message);
            _callMenu.Items.Add(Tr.F(treated ? "Detail_TreatAsWrite" : "Detail_TreatAsRead", message), null,
                (s, a) => TreatAsReadRequested?.Invoke(message, !treated));
        }

        private void ShowCallDetail()
        {
            if (!(_calls.SelectedItems.Count > 0 && _calls.SelectedItems[0].Tag is RecordedCall call))
            {
                _callDetail.Clear();
                return;
            }

            var text = new StringBuilder();
            text.AppendLine(call.Summary);
            if (call.CallerId.HasValue) text.AppendLine("CallerId: " + call.CallerId);
            else text.AppendLine("CallerId: SYSTEM (null)");
            if (!string.IsNullOrEmpty(call.Note)) text.AppendLine(Tr.F("Detail_Call_Note", call.Note));
            text.AppendLine();
            text.AppendLine(Tr.T("Detail_Section_Request"));
            text.AppendLine(DescribeRequest(call.RequestXml));
            text.AppendLine();
            text.AppendLine(Tr.T("Detail_Section_Response"));
            text.AppendLine(call.IsFault ? Tr.F("Detail_Call_FaultCode", call.FaultErrorCode, call.FaultMessage) : DescribeResponse(call.ResponseXml));
            _callDetail.Text = text.ToString();
        }

        private static string DescribeRequest(string xml)
        {
            try
            {
                var request = XrmSerializer.DeserializeRequest(xml);
                return Describe(request.RequestName, request.Parameters);
            }
            catch (Exception)
            {
                return xml;
            }
        }

        private static string DescribeResponse(string xml)
        {
            if (string.IsNullOrEmpty(xml)) return Tr.T("Detail_NoResponse");
            try
            {
                var response = XrmSerializer.DeserializeResponse(xml);
                return Describe(response.ResponseName, response.Results);
            }
            catch (Exception)
            {
                return xml;
            }
        }

        private static string Describe(string name, ParameterCollection parameters)
        {
            var text = new StringBuilder(name).AppendLine();
            foreach (var parameter in parameters) Append(text, parameter.Key, parameter.Value, 1);
            return text.ToString();
        }

        private static void Append(StringBuilder text, string key, object value, int depth)
        {
            if (depth > 6) return;
            var indent = new string(' ', depth * 2);
            text.Append(indent).Append(key).Append(" = ").AppendLine(Ui.Format(value));
            switch (value)
            {
                case Entity entity:
                    foreach (var attribute in entity.Attributes.OrderBy(a => a.Key)) Append(text, attribute.Key, attribute.Value, depth + 1);
                    break;
                case EntityCollection collection:
                    for (var i = 0; i < collection.Entities.Count && i < 50; i++) Append(text, $"[{i}]", collection.Entities[i], depth + 1);
                    if (collection.Entities.Count > 50) text.Append(indent).AppendLine("  " + Tr.F("Detail_More", collection.Entities.Count - 50));
                    break;
                case Microsoft.Xrm.Sdk.Query.QueryBase query:
                    text.Append(indent).Append("  ").AppendLine(XrmSerializer.Serialize(query));
                    break;
            }
        }

        private void ShowContext()
        {
            _context.BeginUpdate();
            _context.Nodes.Clear();
            try
            {
                var context = ContextSerializer.Deserialize(_record.ExecutedContextJson ?? _record.ReceivedContextJson);
                AddContextNodes(_context.Nodes, context, true);
                foreach (TreeNode node in _context.Nodes)
                {
                    if (node.Text.StartsWith("InputParameters") || node.Text.StartsWith("PreEntityImages") || node.Text.StartsWith("PostEntityImages")) node.Expand();
                }
            }
            catch (Exception ex)
            {
                _context.Nodes.Add(Tr.F("Detail_ContextUnreadable", ex.Message));
            }
            _context.EndUpdate();
        }

        private void AddContextNodes(TreeNodeCollection nodes, RemoteExecutionContext c, bool top)
        {
            nodes.Add($"Message : {c.MessageName}");
            nodes.Add(Tr.F("Detail_Ctx_Table", c.PrimaryEntityName, c.PrimaryEntityId));
            if (!string.IsNullOrEmpty(c.SecondaryEntityName) && c.SecondaryEntityName != "none") nodes.Add(Tr.F("Detail_Ctx_SecondaryTable", c.SecondaryEntityName));
            var stage = Tr.F("Detail_Ctx_Stage", EnumText.Stage(c.Stage), c.Stage, EnumText.Mode(c.Mode));
            if (top && _record.StageSimulated) stage += "   " + Tr.F("Detail_Ctx_StageSimulated", EnumText.Stage(_record.TwinStage), EnumText.Mode(_record.TwinMode));
            nodes.Add(stage);

            // Always both: original step and twin (specification, section 6), even without a simulated stage.
            if (top && _record.OriginalStage != 0 && _record.TwinStage != 0)
            {
                nodes.Add(Tr.F("Detail_Ctx_OriginalAndTwin", EnumText.Stage(_record.OriginalStage), EnumText.Mode(_record.OriginalMode),
                    EnumText.Stage(_record.TwinStage), EnumText.Mode(_record.TwinMode)));
            }
            nodes.Add($"Depth : {c.Depth}");
            nodes.Add($"UserId : {c.UserId}");
            nodes.Add($"InitiatingUserId : {c.InitiatingUserId}" + (top && _record.InitiatingUserName != null ? $" ({_record.InitiatingUserName})" : string.Empty));
            nodes.Add($"CorrelationId : {c.CorrelationId}");
            nodes.Add($"OperationId : {c.OperationId}");
            nodes.Add($"OrganizationName : {c.OrganizationName}");
            nodes.Add($"IsInTransaction : {c.IsInTransaction}");
            if (c.OwningExtension != null) nodes.Add($"OwningExtension : {c.OwningExtension.Name} {c.OwningExtension.Id}");

            nodes.Add(Ui.Node("InputParameters", c.InputParameters));
            nodes.Add(Ui.Node("OutputParameters", c.OutputParameters));
            nodes.Add(Ui.Node("SharedVariables", c.SharedVariables));
            var pre = new TreeNode($"PreEntityImages : {c.PreEntityImages.Count}");
            foreach (var image in c.PreEntityImages) pre.Nodes.Add(Ui.Node(image.Key, image.Value));
            nodes.Add(pre);
            var post = new TreeNode($"PostEntityImages : {c.PostEntityImages.Count}");
            foreach (var image in c.PostEntityImages) post.Nodes.Add(Ui.Node(image.Key, image.Value));
            nodes.Add(post);

            if (c.ParentContext != null)
            {
                var parent = new TreeNode("ParentContext");
                AddContextNodes(parent.Nodes, c.ParentContext, false);
                nodes.Add(parent);
            }
        }

        private void ShowTarget()
        {
            _target.BeginUpdate();
            _target.Items.Clear();
            try
            {
                var before = TargetOf(_record.ExecutedContextJson ?? _record.ReceivedContextJson);
                var after = string.IsNullOrEmpty(_record.ContextAfterJson) ? null : TargetOf(_record.ContextAfterJson);

                if (before == null)
                {
                    _target.Items.Add(new ListViewItem(new[] { Tr.T("Detail_Target_None"), "", "", "" }));
                }
                else
                {
                    var keys = before.Attributes.Keys.Union(after?.Attributes.Keys ?? Enumerable.Empty<string>()).OrderBy(k => k);
                    foreach (var key in keys)
                    {
                        var hadBefore = before.Attributes.TryGetValue(key, out var valueBefore);
                        object valueAfter = null;
                        var hasAfter = after != null && after.Attributes.TryGetValue(key, out valueAfter);

                        var beforeText = hadBefore ? Ui.Format(valueBefore) : "";
                        var afterText = after == null ? Tr.T("Detail_Target_NotExecuted") : hasAfter ? Ui.Format(valueAfter) : Tr.T("Detail_Target_RemovedValue");
                        var added = after != null && !hadBefore;
                        var change = after == null ? "" : added ? Tr.T("Detail_Target_Added") : !hasAfter ? Tr.T("Detail_Target_Removed") : beforeText != afterText ? Tr.T("Detail_Target_Modified") : "";

                        var item = new ListViewItem(new[] { key, beforeText, afterText, change });
                        if (added) item.BackColor = Ui.AddedBack;
                        else if (change.Length > 0) item.BackColor = Ui.ChangedBack;
                        _target.Items.Add(item);
                    }
                }
            }
            catch (Exception ex)
            {
                _target.Items.Add(new ListViewItem(new[] { Tr.F("Detail_Target_Unreadable", ex.Message), "", "", "" }));
            }
            _target.EndUpdate();
        }

        private static Entity TargetOf(string json)
        {
            var context = ContextSerializer.Deserialize(json);
            return context.InputParameters.TryGetValue("Target", out var target) ? target as Entity : null;
        }

        private void ShowRaw()
        {
            var text = new StringBuilder();
            text.AppendLine(Tr.T("Detail_Section_Headers"));
            foreach (var header in _record.Headers.OrderBy(h => h.Key)) text.AppendLine($"{header.Key}: {header.Value}");
            text.AppendLine();
            text.AppendLine(Tr.T("Detail_Section_Body"));
            text.AppendLine(Pretty(_record.ReceivedContextJson));
            if (_record.ExecutedContextJson != null && _record.ExecutedContextJson != _record.ReceivedContextJson)
            {
                text.AppendLine();
                text.AppendLine(Tr.T("Detail_Section_Presented"));
                text.AppendLine(Pretty(_record.ExecutedContextJson));
            }
            if (_record.StackTrace != null)
            {
                text.AppendLine();
                text.AppendLine(Tr.T("Detail_Section_Exception"));
                text.AppendLine(_record.StackTrace);
            }
            _raw.Text = text.ToString();
        }

        private static string Pretty(string json)
        {
            if (string.IsNullOrEmpty(json)) return Tr.T("Detail_Empty");
            try
            {
                // Tool's internal format: DataContract XML; webhook body: JSON.
                return json.TrimStart().StartsWith("<")
                    ? System.Xml.Linq.XDocument.Parse(json).ToString()
                    : JToken.Parse(json).ToString(Formatting.Indented);
            }
            catch (Exception ex) when (ex is JsonException || ex is System.Xml.XmlException)
            {
                return json;
            }
        }

        private void CopySelectedTraces(object sender, KeyEventArgs e)
        {
            if (!(e.Control && e.KeyCode == Keys.C) || _traces.SelectedItems.Count == 0) return;
            Clipboard.SetText(string.Join(Environment.NewLine, _traces.SelectedItems.Cast<ListViewItem>().Select(i => $"{i.SubItems[0].Text}\t{i.SubItems[2].Text}")));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _refreshTimer.Dispose();
            base.Dispose(disposing);
        }
    }
}
