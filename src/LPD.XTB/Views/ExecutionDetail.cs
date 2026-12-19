using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using LPD.Core.Model;
using LPD.Core.Serialization;
using Microsoft.Xrm.Sdk;
using Label = System.Windows.Forms.Label;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LPD.XTB.Views
{
    /// <summary>
    /// Détail d'une exécution (spécification, section 11.3) : contexte, Target avant / après, traçage,
    /// appels au service, frise, brut ; boutons Rejouer, Exporter, Pipeline Inspector.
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
        private readonly TimelineView _timeline;
        private readonly TextBox _raw;
        private readonly TabControl _tabs;
        private readonly Button _replay;
        private readonly Button _export;
        private readonly Button _pipelineInspector;
        private readonly Timer _refreshTimer;
        private ExecutionRecord _record;
        private bool _dirty;
        private int _shownTraces;
        private int _shownCalls;

        public ExecutionDetail()
        {
            Dock = DockStyle.Fill;

            _header = new Label { Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(2000, 0), Padding = new Padding(4), Font = new Font(Font, FontStyle.Bold) };
            _messages = new TextBox { Dock = DockStyle.Top, Multiline = true, ReadOnly = true, Height = 60, ScrollBars = ScrollBars.Vertical, Visible = false };

            _context = new TreeView { Dock = DockStyle.Fill, Font = Ui.Mono };

            _target = Ui.DetailsList(("Column", 160), ("Received", 220), ("After execution", 220), ("", 80));

            _traces = Ui.DetailsList(("At", 70), ("Kind", 80), ("Text", 600));
            _traces.MultiSelect = true;
            _traces.KeyDown += CopySelectedTraces;

            _calls = Ui.DetailsList(("#", 35), ("At", 65), ("Duration", 65), ("Request", 320), ("Result", 260));
            _calls.SelectedIndexChanged += (s, e) => ShowCallDetail();
            _callDetail = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = Ui.Mono };
            var callsSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
            callsSplit.Panel1.Controls.Add(_calls);
            callsSplit.Panel2.Controls.Add(_callDetail);

            _timeline = new TimelineView();
            var timelineHost = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.White };
            timelineHost.Controls.Add(_timeline);

            _raw = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = Ui.Mono };

            _tabs = new TabControl { Dock = DockStyle.Fill };
            AddTab("Context", _context);
            AddTab("Target", _target);
            AddTab("Tracing", _traces);
            AddTab("Service calls", callsSplit);
            AddTab("Timeline", timelineHost);
            AddTab("Raw", _raw);
            _tabs.SelectedIndexChanged += (s, e) => _dirty = true;

            _replay = new Button { Text = "Replay ▾", AutoSize = true };
            var replayMenu = new ContextMenuStrip();
            replayMenu.Items.Add("Faithful — recorded service responses", null, (s, e) => ReplayRequested?.Invoke(this, ReplayMode.Faithful));
            replayMenu.Items.Add("On current data — calls executed on the environment", null, (s, e) => ReplayRequested?.Invoke(this, ReplayMode.CurrentData));
            _replay.Click += (s, e) => replayMenu.Show(_replay, new Point(0, _replay.Height));

            _export = new Button { Text = "Export…", AutoSize = true };
            _export.Click += (s, e) => ExportRequested?.Invoke(this, EventArgs.Empty);
            _pipelineInspector = new Button { Text = "Open in Event Pipeline Inspector", AutoSize = true };
            _pipelineInspector.Click += (s, e) => PipelineInspectorRequested?.Invoke(this, EventArgs.Empty);

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(2) };
            buttons.Controls.AddRange(new Control[] { _replay, _export, _pipelineInspector });

            Controls.Add(_tabs);
            Controls.Add(_messages);
            Controls.Add(_header);
            Controls.Add(buttons);

            // Les traces et appels arrivent en direct : rafraîchissement groupé.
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

        public ExecutionRecord Record => _record;

        public void Show(ExecutionRecord record)
        {
            _record = record;
            _shownTraces = 0;
            _shownCalls = 0;
            _traces.Items.Clear();
            _calls.Items.Clear();
            _callDetail.Clear();

            var enabled = record != null;
            _replay.Enabled = enabled && !string.IsNullOrEmpty(record.ExecutedContextJson);
            _export.Enabled = enabled;
            _pipelineInspector.Enabled = enabled;

            if (record == null)
            {
                _header.Text = "No execution selected.";
                _messages.Visible = false;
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

        /// <summary>L'exécution affichée a changé (statut, trace, appel) : rafraîchissement au prochain tick.</summary>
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

        private void AddTab(string title, Control content)
        {
            var page = new TabPage(title);
            page.Controls.Add(content);
            _tabs.TabPages.Add(page);
        }

        private void RefreshHeader()
        {
            var r = _record;
            var source = r.Source == ExecutionSource.Replay
                ? $"Replay ({(r.ReplayMode == ReplayMode.Faithful ? "faithful" : "current data")})"
                : "Listen";
            _header.Text = $"{Ui.StatusText(r)} · {r.MessageName} {r.EntityName} · {r.StepName ?? r.PluginTypeName} · {source} · {Ui.Duration(r.DurationMs)}";
            _header.ForeColor = Ui.StatusColor(r);

            var lines = new List<string>();
            if (r.Status == ExecutionStatus.Exception || r.Status == ExecutionStatus.HostError)
            {
                lines.Add(r.IsInvalidPluginExecution
                    ? "The plugin blocks the operation: " + r.ExceptionMessage
                    : $"{r.ExceptionType}: {r.ExceptionMessage}");
            }
            if (r.StageSimulated) lines.Add($"Simulated stage: received at {EnumText.Stage(r.TwinStage)} ({EnumText.Mode(r.TwinMode)}), presented as {EnumText.Stage(r.OriginalStage)} ({EnumText.Mode(r.OriginalMode)}).");
            lines.AddRange(r.Warnings.Select(w => "⚠ " + w));

            _messages.Text = string.Join(Environment.NewLine, lines);
            _messages.BackColor = r.Status == ExecutionStatus.Exception || r.Status == ExecutionStatus.HostError ? Ui.ErrorBack : Ui.WarningBack;
            _messages.Visible = lines.Count > 0;
        }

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
                    var result = call.IsFault ? "Fault: " + call.FaultMessage
                        : call.Blocked ? "Blocked (read-only), simulated response"
                        : call.Replayed ? "Replayed from capture"
                        : "OK";
                    if (call.AllColumns) result += " · ColumnSet(true)";
                    if (repeated.TryGetValue(call.RequestXml ?? string.Empty, out var count)) result += $" · identical ×{count}";

                    var item = new ListViewItem(new[] { call.Sequence.ToString(), Ui.Duration(call.OffsetMs), Ui.Duration(call.DurationMs), call.Summary, result }) { Tag = call };
                    if (call.IsFault) item.BackColor = Ui.ErrorBack;
                    else if (call.Blocked || call.AllColumns || repeated.ContainsKey(call.RequestXml ?? string.Empty)) item.BackColor = Ui.WarningBack;
                    _calls.Items.Add(item);
                }
                _calls.EndUpdate();
                _shownCalls = calls.Count;
            }

            _timeline.Record = _record;
            _timeline.Invalidate();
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
            if (!string.IsNullOrEmpty(call.Note)) text.AppendLine("Note: " + call.Note);
            text.AppendLine();
            text.AppendLine("── Request ──");
            text.AppendLine(DescribeRequest(call.RequestXml));
            text.AppendLine();
            text.AppendLine("── Response ──");
            text.AppendLine(call.IsFault ? $"Fault {call.FaultErrorCode}: {call.FaultMessage}" : DescribeResponse(call.ResponseXml));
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
            if (string.IsNullOrEmpty(xml)) return "(none)";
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
                    if (collection.Entities.Count > 50) text.Append(indent).AppendLine($"  … {collection.Entities.Count - 50} more");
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
                _context.Nodes.Add("Context not readable: " + ex.Message);
            }
            _context.EndUpdate();
        }

        private void AddContextNodes(TreeNodeCollection nodes, RemoteExecutionContext c, bool top)
        {
            nodes.Add($"Message : {c.MessageName}");
            nodes.Add($"Table : {c.PrimaryEntityName} {c.PrimaryEntityId}");
            if (!string.IsNullOrEmpty(c.SecondaryEntityName) && c.SecondaryEntityName != "none") nodes.Add($"Secondary table : {c.SecondaryEntityName}");
            var stage = $"Stage : {EnumText.Stage(c.Stage)} ({c.Stage}) · {EnumText.Mode(c.Mode)}";
            if (top && _record.StageSimulated) stage += $"   [simulated — twin ran at {EnumText.Stage(_record.TwinStage)} {EnumText.Mode(_record.TwinMode)}]";
            nodes.Add(stage);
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
                    _target.Items.Add(new ListViewItem(new[] { "(no Entity Target in InputParameters)", "", "", "" }));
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
                        var afterText = after == null ? "(not executed)" : hasAfter ? Ui.Format(valueAfter) : "(removed)";
                        var change = after == null ? "" : !hadBefore ? "added" : !hasAfter ? "removed" : beforeText != afterText ? "modified" : "";

                        var item = new ListViewItem(new[] { key, beforeText, afterText, change });
                        if (change == "added") item.BackColor = Ui.AddedBack;
                        else if (change.Length > 0) item.BackColor = Ui.ChangedBack;
                        _target.Items.Add(item);
                    }
                }
            }
            catch (Exception ex)
            {
                _target.Items.Add(new ListViewItem(new[] { "Not readable: " + ex.Message, "", "", "" }));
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
            text.AppendLine("── HTTP headers ──");
            foreach (var header in _record.Headers.OrderBy(h => h.Key)) text.AppendLine($"{header.Key}: {header.Value}");
            text.AppendLine();
            text.AppendLine("── Body received ──");
            text.AppendLine(Pretty(_record.ReceivedContextJson));
            if (_record.ExecutedContextJson != null && _record.ExecutedContextJson != _record.ReceivedContextJson)
            {
                text.AppendLine();
                text.AppendLine("── Context presented to the plugin ──");
                text.AppendLine(Pretty(_record.ExecutedContextJson));
            }
            if (_record.StackTrace != null)
            {
                text.AppendLine();
                text.AppendLine("── Exception ──");
                text.AppendLine(_record.StackTrace);
            }
            _raw.Text = text.ToString();
        }

        private static string Pretty(string json)
        {
            if (string.IsNullOrEmpty(json)) return "(empty)";
            try
            {
                // Format interne de l'outil : XML DataContract ; corps du webhook : JSON.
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
