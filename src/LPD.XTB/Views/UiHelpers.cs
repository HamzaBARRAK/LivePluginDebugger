using System;
using System.Collections;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using LPD.Core.Localization;
using LPD.Core.Model;
using Microsoft.Xrm.Sdk;

namespace LPD.XTB.Views
{
    internal static class Ui
    {
        public static readonly Font Mono = new Font("Consolas", 9F);
        public static readonly Color ChangedBack = Color.FromArgb(255, 248, 214);
        public static readonly Color AddedBack = Color.FromArgb(224, 245, 224);
        public static readonly Color ErrorBack = Color.FromArgb(253, 226, 226);
        public static readonly Color WarningBack = Color.FromArgb(255, 243, 205);
        public static readonly Color InfoBack = Color.FromArgb(222, 235, 250);
        public static readonly Color Muted = Color.FromArgb(120, 120, 120);
        public static readonly Color ErrorFore = Color.FromArgb(180, 30, 30);

        public static ListView DetailsList(params (string Text, int Width)[] columns)
        {
            var list = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                HideSelection = false,
                GridLines = false,
                MultiSelect = false
            };
            foreach (var (text, width) in columns) list.Columns.Add(text, width);
            return list;
        }

        public static void InvokeIfNeeded(this Control control, Action action)
        {
            if (control.IsDisposed || control.Disposing) return;
            if (control.InvokeRequired)
            {
                try
                {
                    control.BeginInvoke(action);
                }
                catch (InvalidOperationException)
                {
                    // Control closed in the meantime.
                }
            }
            else
            {
                action();
            }
        }

        public static string StatusText(ExecutionRecord record)
        {
            switch (record.Status)
            {
                case ExecutionStatus.Received:
                    return Tr.T("Ui_Status_Queued");
                case ExecutionStatus.Running:
                    var elapsed = record.StartedAtUtc.HasValue ? (DateTime.UtcNow - record.StartedAtUtc.Value).TotalSeconds : 0;
                    if (record.SyncDeadlineUtc.HasValue)
                    {
                        var left = (record.SyncDeadlineUtc.Value - DateTime.UtcNow).TotalSeconds;
                        return left > 0 ? Tr.F("Ui_Status_RunningLeft", left) : Tr.T("Ui_Status_RunningExceeded");
                    }
                    return elapsed >= 2 ? Tr.F("Ui_Status_RunningElapsed", elapsed) : Tr.T("Ui_Status_Running");
                case ExecutionStatus.Success:
                    return Tr.T("Ui_Status_Success");
                case ExecutionStatus.Exception:
                    return record.IsInvalidPluginExecution ? Tr.T("Ui_Status_Blocks") : Tr.T("Ui_Status_Exception");
                default:
                    return Tr.T("Ui_Status_HostError");
            }
        }

        public static Color StatusColor(ExecutionRecord record)
        {
            switch (record.Status)
            {
                case ExecutionStatus.Success: return Color.FromArgb(22, 120, 46);
                case ExecutionStatus.Exception: return Color.FromArgb(180, 30, 30);
                case ExecutionStatus.HostError: return Color.FromArgb(160, 90, 0);
                default: return Color.FromArgb(30, 80, 160);
            }
        }

        public static string Duration(double ms) =>
            ms <= 0 ? string.Empty : ms < 1000 ? string.Format(Tr.Culture, "{0:0} ms", ms) : string.Format(Tr.Culture, "{0:0.0} s", ms / 1000);

        /// <summary>Readable representation of an SDK value (attribute, parameter).</summary>
        public static string Format(object value)
        {
            switch (value)
            {
                case null:
                    return "(null)";
                case string s:
                    return "\"" + s + "\"";
                case EntityReference r:
                    return $"→ {r.LogicalName} {r.Id}{(string.IsNullOrEmpty(r.Name) ? "" : " (" + r.Name + ")")}";
                case OptionSetValue o:
                    return $"option {o.Value}";
                case OptionSetValueCollection oc:
                    return "options [" + string.Join(", ", oc.Select(o => o.Value)) + "]";
                case Money m:
                    return "money " + m.Value.ToString(CultureInfo.InvariantCulture);
                case AliasedValue a:
                    return $"{a.EntityLogicalName}.{a.AttributeLogicalName} = {Format(a.Value)}";
                case Entity e:
                    return Tr.F("Ui_Format_Entity", e.LogicalName, e.Id, e.Attributes.Count);
                case EntityCollection c:
                    return $"{c.Entities.Count} × {c.EntityName}";
                case DateTime d:
                    return d.ToString("u", CultureInfo.InvariantCulture) + (d.Kind == DateTimeKind.Utc ? "" : $" ({d.Kind})");
                case bool b:
                    return b ? "true" : "false";
                case IFormattable f:
                    return f.ToString(null, CultureInfo.InvariantCulture);
                case IEnumerable list:
                    return "[" + string.Join(", ", list.Cast<object>().Select(Format)) + "]";
                default:
                    return value.ToString();
            }
        }

        /// <summary>Tree nodes for a value, with details of entities and collections.</summary>
        public static TreeNode Node(string label, object value)
        {
            var node = new TreeNode($"{label} : {Format(value)}");
            switch (value)
            {
                case Entity e:
                    foreach (var attribute in e.Attributes.OrderBy(a => a.Key)) node.Nodes.Add(Node(attribute.Key, attribute.Value));
                    break;
                case EntityCollection c:
                    for (var i = 0; i < c.Entities.Count; i++) node.Nodes.Add(Node($"[{i}]", c.Entities[i]));
                    break;
                case ParameterCollection p:
                    foreach (var item in p.OrderBy(i => i.Key)) node.Nodes.Add(Node(item.Key, item.Value));
                    break;
            }
            return node;
        }
    }
}
