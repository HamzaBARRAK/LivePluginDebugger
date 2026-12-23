using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using LPD.Core.Localization;
using Label = System.Windows.Forms.Label;

namespace LPD.XTB.Views
{
    /// <summary>
    /// Replaces MessageBox: the Windows message box writes its buttons in the language of Windows ("Oui / Non" on a
    /// French system) whatever the language chosen in the tool. Same signatures and results as MessageBox.Show.
    /// </summary>
    internal static class ToolMessageBox
    {
        public static DialogResult Show(IWin32Window owner, string text) =>
            Show(owner, text, "Live Plugin Debugger", MessageBoxButtons.OK, MessageBoxIcon.None);

        public static DialogResult Show(IWin32Window owner, string text, string caption) =>
            Show(owner, text, caption, MessageBoxButtons.OK, MessageBoxIcon.None);

        public static DialogResult Show(IWin32Window owner, string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon,
            MessageBoxDefaultButton defaultButton = MessageBoxDefaultButton.Button1)
        {
            using (var dialog = new MessageDialog(text, caption, buttons, icon, defaultButton))
            {
                return dialog.ShowDialog(owner);
            }
        }

        private sealed class MessageDialog : Form
        {
            private const int LongTextLines = 22;

            public MessageDialog(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon, MessageBoxDefaultButton defaultButton)
            {
                Text = caption;
                Font = SystemFonts.MessageBoxFont;
                FormBorderStyle = FormBorderStyle.FixedDialog;
                StartPosition = FormStartPosition.CenterParent;
                ShowInTaskbar = false;
                MinimizeBox = false;
                MaximizeBox = false;
                AutoSize = true;
                AutoSizeMode = AutoSizeMode.GrowAndShrink;

                var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Padding = new Padding(14, 14, 14, 6), Dock = DockStyle.Fill };
                var image = IconOf(icon);
                if (image != null)
                {
                    layout.Controls.Add(new PictureBox { Image = image.ToBitmap(), SizeMode = PictureBoxSizeMode.AutoSize, Margin = new Padding(0, 0, 12, 0) }, 0, 0);
                }

                text = (text ?? string.Empty).Replace("\r\n", "\n");
                Control body;
                if (text.Count(c => c == '\n') > LongTextLines)
                {
                    // Long summaries (lists of deleted items): scrollable, and the text can be copied.
                    body = new TextBox
                    {
                        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
                        BackColor = SystemColors.Control, Text = text.Replace("\n", "\r\n"), Size = new Size(620, 380)
                    };
                }
                else
                {
                    body = new Label { Text = text, AutoSize = true, MaximumSize = new Size(620, 0), Margin = new Padding(0, 2, 0, 0) };
                }
                layout.Controls.Add(body, 1, 0);

                var panel = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(8) };
                var choices = Choices(buttons);
                foreach (var choice in choices.Reverse())
                {
                    var button = new Button { Text = choice.Text, DialogResult = choice.Result, AutoSize = true, MinimumSize = new Size(88, 0) };
                    panel.Controls.Add(button);
                }
                layout.Controls.Add(panel, 0, 1);
                layout.SetColumnSpan(panel, 2);
                Controls.Add(layout);

                var ordered = panel.Controls.Cast<Button>().Reverse().ToList();
                var index = defaultButton == MessageBoxDefaultButton.Button3 ? 2 : defaultButton == MessageBoxDefaultButton.Button2 ? 1 : 0;
                AcceptButton = ordered[Math.Min(index, ordered.Count - 1)];
                ActiveControl = (Control)AcceptButton;
                var cancel = ordered.FirstOrDefault(b => b.DialogResult == DialogResult.Cancel || b.DialogResult == DialogResult.No) ?? ordered.Last();
                CancelButton = cancel;
            }

            private static (string Text, DialogResult Result)[] Choices(MessageBoxButtons buttons)
            {
                switch (buttons)
                {
                    case MessageBoxButtons.OKCancel: return new[] { (Tr.T("Common_Ok"), DialogResult.OK), (Tr.T("Common_Cancel"), DialogResult.Cancel) };
                    case MessageBoxButtons.YesNo: return new[] { (Tr.T("Common_Yes"), DialogResult.Yes), (Tr.T("Common_No"), DialogResult.No) };
                    case MessageBoxButtons.YesNoCancel:
                        return new[] { (Tr.T("Common_Yes"), DialogResult.Yes), (Tr.T("Common_No"), DialogResult.No), (Tr.T("Common_Cancel"), DialogResult.Cancel) };
                    default: return new[] { (Tr.T("Common_Ok"), DialogResult.OK) };
                }
            }

            private static Icon IconOf(MessageBoxIcon icon)
            {
                switch (icon)
                {
                    case MessageBoxIcon.Error: return SystemIcons.Error;
                    case MessageBoxIcon.Warning: return SystemIcons.Warning;
                    case MessageBoxIcon.Question: return SystemIcons.Question;
                    case MessageBoxIcon.Information: return SystemIcons.Information;
                    default: return null;
                }
            }
        }
    }
}
