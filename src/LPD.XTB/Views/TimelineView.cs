using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using LPD.Core.Localization;
using LPD.Core.Model;

namespace LPD.XTB.Views
{
    /// <summary>
    /// Frise d'une exécution (spécification, section 11.2) : le plugin, chaque appel au service avec sa durée,
    /// chaque trace. Les appels répétés à l'identique et les ColumnSet(true) sont signalés.
    /// </summary>
    internal sealed class TimelineView : Control
    {
        private const int RowHeight = 22;
        private const int LabelWidth = 260;
        private const int Pad = 8;

        private static readonly Brush PluginBrush = new SolidBrush(Color.FromArgb(24, 64, 120));
        private static readonly Brush CallBrush = new SolidBrush(Color.FromArgb(70, 130, 200));
        private static readonly Brush BlockedBrush = new SolidBrush(Color.FromArgb(230, 150, 40));
        private static readonly Brush ReplayedBrush = new SolidBrush(Color.FromArgb(140, 90, 190));
        private static readonly Brush FaultBrush = new SolidBrush(Color.FromArgb(200, 50, 50));
        private static readonly Brush TraceBrush = new SolidBrush(Color.FromArgb(90, 90, 90));

        private readonly ToolTip _tip = new ToolTip();
        private readonly List<(Rectangle Area, string Text)> _hotspots = new List<(Rectangle, string)>();
        private ExecutionRecord _record;
        private string _lastTip;

        public TimelineView()
        {
            DoubleBuffered = true;
            BackColor = Color.White;
            Dock = DockStyle.Top;
            ResizeRedraw = true;
            // Hauteur de départ non nulle : la hauteur réelle est calculée au premier dessin, qui n'a pas lieu à 0 px.
            Height = RowHeight * 4 + Pad * 2;
        }

        public ExecutionRecord Record
        {
            get => _record;
            set
            {
                _record = value;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            _hotspots.Clear();
            var g = e.Graphics;

            if (_record == null)
            {
                g.DrawString(Tr.T("Timeline_SelectExecution"),Font, Brushes.Gray, Pad, Pad);
                return;
            }

            List<RecordedCall> calls;
            List<TraceEntry> traces;
            lock (_record.Calls) calls = _record.Calls.ToList();
            lock (_record.Traces) traces = _record.Traces.ToList();

            var total = Math.Max(1, Math.Max(_record.DurationMs,
                Math.Max(calls.Select(c => c.OffsetMs + c.DurationMs).DefaultIfEmpty(0).Max(), traces.Select(t => t.OffsetMs).DefaultIfEmpty(0).Max())));
            var chartLeft = LabelWidth + Pad;
            var chartWidth = Math.Max(50, Width - chartLeft - Pad * 2);
            float X(double ms) => chartLeft + (float)(ms / total * chartWidth);

            var repeated = calls.GroupBy(c => c.RequestXml).Where(g2 => g2.Count() > 1).ToDictionary(g2 => g2.Key, g2 => g2.Count());

            var y = Pad;
            g.DrawString($"0 ms", Font, Brushes.Gray, chartLeft, y);
            var end = Ui.Duration(total);
            g.DrawString(end, Font, Brushes.Gray, chartLeft + chartWidth - g.MeasureString(end, Font).Width, y);
            y += RowHeight;

            DrawRow(g, ref y, _record.PluginTypeName ?? "Plugin", PluginBrush, X(0), X(_record.DurationMs > 0 ? _record.DurationMs : total),
                Tr.F("Timeline_Execute", Ui.Duration(_record.DurationMs), Ui.StatusText(_record)));

            foreach (var call in calls)
            {
                var brush = call.IsFault ? FaultBrush : call.Blocked ? BlockedBrush : call.Replayed ? ReplayedBrush : CallBrush;
                var label = $"{call.Sequence}. {call.Summary}";
                var flags = new List<string>();
                if (call.Blocked) flags.Add(Tr.T("Timeline_Flag_Blocked"));
                if (call.Replayed) flags.Add(Tr.T("Timeline_Flag_Replayed"));
                if (call.IsFault) flags.Add(Tr.F("Timeline_Flag_Fault", call.FaultMessage));
                if (call.AllColumns) flags.Add("ColumnSet(true)");
                if (repeated.TryGetValue(call.RequestXml ?? string.Empty, out var count)) flags.Add(Tr.F("Timeline_Flag_Identical", count));

                DrawRow(g, ref y, label, brush, X(call.OffsetMs), X(call.OffsetMs + call.DurationMs),
                    label + Environment.NewLine + Tr.F("Timeline_CallAt", Ui.Duration(call.OffsetMs), Ui.Duration(call.DurationMs)) +
                    (flags.Count > 0 ? Environment.NewLine + string.Join(" · ", flags) : string.Empty),
                    warn: call.AllColumns || repeated.ContainsKey(call.RequestXml ?? string.Empty));
            }

            if (traces.Count > 0)
            {
                g.DrawString(Tr.T("Timeline_Traces"),Font, Brushes.Black, Pad, y + 3);
                foreach (var trace in traces)
                {
                    var x = X(trace.OffsetMs);
                    g.FillRectangle(TraceBrush, x - 1, y + 4, 3, RowHeight - 8);
                    _hotspots.Add((new Rectangle((int)x - 3, y, 7, RowHeight), $"{Ui.Duration(trace.OffsetMs)} [{trace.Kind}] {trace.Text}"));
                }
                y += RowHeight;
            }

            var legendY = y + 6;
            var legendX = Pad;
            foreach (var (brush, text) in new[] { (CallBrush, Tr.T("Timeline_Legend_Executed")), (BlockedBrush, Tr.T("Timeline_Legend_Blocked")), (ReplayedBrush, Tr.T("Timeline_Legend_Replayed")), (FaultBrush, Tr.T("Timeline_Legend_Fault")), (Brushes.DarkOrange, Tr.T("Timeline_Legend_Warning")) })
            {
                g.FillRectangle(brush, legendX, legendY + 4, 10, 10);
                g.DrawString(text, Font, Brushes.Gray, legendX + 14, legendY + 1);
                legendX += 30 + (int)g.MeasureString(text, Font).Width;
            }

            var height = legendY + RowHeight + Pad;
            if (Height != height) Height = height;
        }

        private void DrawRow(Graphics g, ref int y, string label, Brush brush, float x1, float x2, string tip, bool warn = false)
        {
            var text = label.Length > 42 ? label.Substring(0, 41) + "…" : label;
            g.DrawString((warn ? "⚠ " : string.Empty) + text, Font, warn ? Brushes.DarkOrange : Brushes.Black, Pad, y + 3);
            var width = Math.Max(2, x2 - x1);
            g.FillRectangle(brush, x1, y + 4, width, RowHeight - 8);
            _hotspots.Add((new Rectangle(Pad, y, Width, RowHeight), tip));
            y += RowHeight;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var hit = _hotspots.LastOrDefault(h => h.Area.Contains(e.Location)).Text;
            if (hit == _lastTip) return;
            _lastTip = hit;
            _tip.SetToolTip(this, hit);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _tip.Dispose();
            base.Dispose(disposing);
        }
    }
}
