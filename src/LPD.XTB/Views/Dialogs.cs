using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using LPD.Core.Localization;
using LPD.Core.Session;
using LPD.Listener.Tunnels;
using Microsoft.Xrm.Sdk;
using Label = System.Windows.Forms.Label;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.XTB.Views
{
    internal abstract class ToolDialog : Form
    {
        protected ToolDialog(string title, Size size)
        {
            Text = title;
            Size = size;
            MinimumSize = new Size(Math.Min(size.Width, 420), Math.Min(size.Height, 260));
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MinimizeBox = false;
            MaximizeBox = false;
            Font = SystemFonts.MessageBoxFont;
        }

        protected FlowLayoutPanel AddButtons(params Button[] buttons)
        {
            var panel = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(6) };
            panel.Controls.AddRange(buttons);
            Controls.Add(panel);
            return panel;
        }

        protected static Button DialogButton(string text, DialogResult result) =>
            new Button { Text = text, DialogResult = result, AutoSize = true, MinimumSize = new Size(90, 0) };
    }

    /// <summary>Value input (masked secure configuration, URL…).</summary>
    internal sealed class InputDialog : ToolDialog
    {
        private readonly TextBox _input;

        private InputDialog(string title, string prompt, bool password, string value) : base(title, new Size(520, 200))
        {
            FormBorderStyle = FormBorderStyle.FixedDialog;
            _input = new TextBox { Dock = DockStyle.Top, UseSystemPasswordChar = password, Text = value ?? string.Empty };
            var label = new Label { Text = prompt, Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(480, 0), Padding = new Padding(0, 0, 0, 6) };
            var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10) };
            body.Controls.Add(_input);
            body.Controls.Add(label);
            Controls.Add(body);

            var ok = DialogButton(Tr.T("Common_Ok"), DialogResult.OK);
            var cancel = DialogButton(Tr.T("Common_Cancel"), DialogResult.Cancel);
            AddButtons(cancel, ok);
            AcceptButton = ok;
            CancelButton = cancel;
        }

        public static string Ask(IWin32Window owner, string title, string prompt, bool password = false, string value = null)
        {
            using (var dialog = new InputDialog(title, prompt, password, value))
            {
                return dialog.ShowDialog(owner) == DialogResult.OK ? dialog._input.Text : null;
            }
        }
    }

    /// <summary>Tool settings (specification, section 17).</summary>
    internal sealed class SettingsDialog : ToolDialog
    {
        public SettingsDialog(ToolSettings settings) : base(Tr.T("Dialog_Settings_Title"), new Size(560, 600))
        {
            Settings = settings.Clone();
            var grid = new PropertyGrid { Dock = DockStyle.Fill, SelectedObject = Settings, ToolbarVisible = false, PropertySort = PropertySort.Categorized };
            Controls.Add(grid);

            var ok = DialogButton(Tr.T("Common_Ok"), DialogResult.OK);
            var cancel = DialogButton(Tr.T("Common_Cancel"), DialogResult.Cancel);
            var defaults = new Button { Text = Tr.T("Dialog_Settings_RestoreDefaults"), AutoSize = true, MinimumSize = new Size(90, 0) };
            defaults.Click += (s, e) =>
            {
                if (ToolMessageBox.Show(this, Tr.T("Dialog_Settings_RestoreDefaultsConfirm"), Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                        MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                RestoreDefaults(Settings);
                grid.Refresh();
            };
            AddButtons(cancel, ok, defaults);
            AcceptButton = ok;
            CancelButton = cancel;
        }

        public ToolSettings Settings { get; }

        /// <summary>
        /// Every setting shown in the grid back to its value of a new installation; what is not a setting (data warning
        /// already accepted, recent DLLs, chosen users) is kept. Saved only if the dialog is confirmed.
        /// </summary>
        internal static void RestoreDefaults(ToolSettings settings)
        {
            var fresh = new ToolSettings();
            foreach (System.ComponentModel.PropertyDescriptor property in System.ComponentModel.TypeDescriptor.GetProperties(settings))
            {
                if (!property.IsBrowsable || property.IsReadOnly) continue;
                property.SetValue(settings, property.GetValue(fresh));
            }
        }
    }

    /// <summary>
    /// The tunnel does not work on this network: cause in plain words, the message for the IT department
    /// (domains to allow, checks made) with a copy button, and the other connection modes.
    /// </summary>
    internal sealed class ConnectivityDialog : ToolDialog
    {
        /// <summary>The user chose "Use a manual URL…".</summary>
        public const DialogResult ManualUrl = DialogResult.Retry;

        /// <summary>The user chose "Use the Dataverse relay" (never chosen by the tool itself).</summary>
        public const DialogResult UseRelay = DialogResult.Yes;

        private readonly CheckBox _remember;

        /// <param name="relayUnavailable">Null if the relay can be offered, otherwise why not (missing privileges…).</param>
        public ConnectivityDialog(ConnectivityReport report, string note, string relayUnavailable) : base(Tr.T("Connectivity_Title"), new Size(780, 640))
        {
            var explanation = Tr.F("Connectivity_Explanation", report.Summary) + (string.IsNullOrEmpty(note) ? string.Empty : "\n\n" + note);
            var intro = new Label { Text = explanation, Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(740, 0), Padding = new Padding(10) };
            var message = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Font = new Font(FontFamily.GenericMonospace, 9f),
                Text = report.ToMessage().Replace("\r\n", "\n").Replace("\n", "\r\n")
            };
            var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10, 0, 10, 0) };
            body.Controls.Add(message);

            // The other modes: the relay is proposed, never chosen for the user.
            var relayText = new Label
            {
                Text = relayUnavailable == null ? Tr.T("Mode_RelayProposal") : Tr.F("Mode_RelayUnavailable", relayUnavailable),
                Dock = DockStyle.Top,
                AutoSize = true,
                MaximumSize = new Size(740, 0),
                Padding = new Padding(0, 8, 0, 4)
            };
            _remember = new CheckBox { Text = Tr.T("Mode_RememberRelay"), Dock = DockStyle.Top, AutoSize = true, Enabled = relayUnavailable == null };
            var relayPanel = new Panel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(10, 0, 10, 0) };
            relayPanel.Controls.Add(_remember);
            relayPanel.Controls.Add(relayText);

            Controls.Add(body);
            Controls.Add(relayPanel);
            Controls.Add(intro);

            var copy = new Button { Text = Tr.T("Connectivity_Copy"), AutoSize = true, MinimumSize = new Size(90, 0) };
            copy.Click += (s, e) =>
            {
                try
                {
                    Clipboard.SetText(message.Text);
                    copy.Text = Tr.T("Connectivity_Copied");
                }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    // Clipboard held by another application: the text stays selectable.
                    message.SelectAll();
                    message.Focus();
                }
            };
            var relay = DialogButton(Tr.T("Mode_UseRelay"), UseRelay);
            relay.Enabled = relayUnavailable == null;
            var manual = DialogButton(Tr.T("Connectivity_UseManualUrl"), ManualUrl);
            var close = DialogButton(Tr.T("Connectivity_Close"), DialogResult.Cancel);
            AddButtons(close, manual, relay, copy);
            CancelButton = close;
            RelayButton = relay;
        }

        /// <summary>"Always use this mode for this environment" was checked.</summary>
        public bool RememberRelay => _remember.Checked;

        internal Button RelayButton { get; }
    }

    /// <summary>
    /// Manual public URL in one place: what to relay (the local port), the address, a test through it, and saving.
    /// Used from the tunnel diagnostic and from the mode menu, so nobody has to look for it in the settings.
    /// </summary>
    internal sealed class ManualUrlDialog : ToolDialog
    {
        private readonly TextBox _url;
        private readonly Label _result;
        private readonly Button _test;
        private readonly Button _save;
        private readonly int _port;

        public ManualUrlDialog(string current, int port) : base(Tr.T("ManualUrl_Title"), new Size(640, 300))
        {
            _port = port;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            var intro = new Label { Text = Tr.F("ManualUrl_Intro", port), Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(600, 0), Padding = new Padding(10, 10, 10, 8) };
            _url = new TextBox { Dock = DockStyle.Top, Text = current ?? "https://" };
            _url.TextChanged += (s, e) => ShowResult(null, Color.Empty);
            _result = new Label { Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(600, 0), Padding = new Padding(0, 8, 0, 0) };
            var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10, 0, 10, 0) };
            body.Controls.Add(_result);
            body.Controls.Add(_url);
            body.Controls.Add(new Label { Text = Tr.T("ManualUrl_Address"), Dock = DockStyle.Top, AutoSize = true });
            Controls.Add(body);
            Controls.Add(intro);

            _test = new Button { Text = Tr.T("ManualUrl_Test"), AutoSize = true, MinimumSize = new Size(90, 0) };
            _test.Click += async (s, e) => await TestAsync();
            _save = DialogButton(Tr.T("ManualUrl_Save"), DialogResult.OK);
            _save.Click += (s, e) =>
            {
                var invalid = ManualUrlCheck.Validate(_url.Text, out var url);
                if (invalid != null)
                {
                    ShowResult(invalid, Ui.ErrorFore);
                    DialogResult = DialogResult.None;
                    return;
                }
                Url = url;
            };
            var cancel = DialogButton(Tr.T("Common_Cancel"), DialogResult.Cancel);
            AddButtons(cancel, _save, _test);
            AcceptButton = _save;
            CancelButton = cancel;
        }

        /// <summary>The address to save (scheme and host only), set when the user saves.</summary>
        public Uri Url { get; private set; }

        private async Task TestAsync()
        {
            var invalid = ManualUrlCheck.Validate(_url.Text, out var url);
            if (invalid != null)
            {
                ShowResult(invalid, Ui.ErrorFore);
                return;
            }
            _test.Enabled = _save.Enabled = false;
            ShowResult(Tr.T("ManualUrl_Testing"), SystemColors.GrayText);
            try
            {
                var failure = await ManualUrlCheck.TestAsync(url, _port, System.Threading.CancellationToken.None);
                ShowResult(failure == null ? Tr.F("ManualUrl_Reachable", _port) : Tr.F("ManualUrl_Unreachable", failure, _port),
                    failure == null ? Color.FromArgb(22, 120, 46) : Ui.ErrorFore);
            }
            finally
            {
                if (!IsDisposed) _test.Enabled = _save.Enabled = true;
            }
        }

        private void ShowResult(string text, Color color)
        {
            _result.Text = text ?? string.Empty;
            if (!color.IsEmpty) _result.ForeColor = color;
        }
    }

    /// <summary>
    /// Clean-up of temporary items (specification, section 8.5): items from this machine are checked,
    /// items from another machine or another user require explicit confirmation.
    /// </summary>
    internal sealed class CleanupDialog : ToolDialog
    {
        private readonly ListView _list;
        private readonly string _machine;
        private bool _confirming;

        public CleanupDialog(IEnumerable<OrphanArtifact> artifacts, string machine, Guid? activeSessionId, ICollection<Guid> runningSessionIds)
            : base(Tr.T("Dialog_Cleanup_Title"), new Size(1160, 440))
        {
            _machine = machine;
            _list = Ui.DetailsList((Tr.T("Dialog_Col_Type"), 175), (Tr.T("Dialog_Col_Name"), 330), (Tr.T("Dialog_Col_Machine"), 120), (Tr.T("Dialog_Col_User"), 180),
                (Tr.T("Dialog_Col_Started"), 130), (Tr.T("Dialog_Col_Status"), 210));
            _list.CheckBoxes = true;

            var now = DateTimeOffset.Now;
            foreach (var artifact in artifacts)
            {
                // Session running here or in another XrmToolBox instance on this machine: never deleted from here.
                var current = activeSessionId.HasValue && artifact.SessionId == activeSessionId;
                var active = artifact.SessionId.HasValue && runningSessionIds.Contains(artifact.SessionId.Value);
                var infrastructure = artifact.LogicalName == OrphanFinder.RelayInfrastructure;
                var status = infrastructure ? Tr.T("Dialog_Cleanup_StatusShared")
                    : current ? Tr.T("Dialog_Cleanup_StatusCurrent")
                    : active ? Tr.T("Dialog_Cleanup_StatusRunningElsewhere")
                    : artifact.IsProbablyOrphan(now) ? Tr.T("Dialog_Cleanup_StatusOrphan")
                    : artifact.IsFromThisMachine(machine) ? Tr.T("Dialog_Cleanup_StatusThisMachine") : Tr.T("Dialog_Cleanup_StatusOther");

                var item = new ListViewItem(new[]
                {
                    TypeText(artifact),
                    artifact.Name,
                    artifact.Machine,
                    artifact.User,
                    (artifact.StartedAt ?? (artifact.CreatedOn.HasValue ? new DateTimeOffset(artifact.CreatedOn.Value) : (DateTimeOffset?)null))?.ToLocalTime().ToString("g", Tr.Culture) ?? "",
                    status
                })
                { Tag = artifact };

                if (active) item.ForeColor = Ui.Muted;
                else if (!artifact.IsFromThisMachine(machine)) item.BackColor = Ui.WarningBack;
                // The relay infrastructure is shared by every relay session: never checked by default.
                item.Checked = !infrastructure && !active && artifact.IsFromThisMachine(machine);
                _list.Items.Add(item);
            }

            _list.ItemCheck += OnItemCheck;

            var intro = new Label
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                MaximumSize = new Size(860, 0),
                Padding = new Padding(8),
                Text = Tr.T("Dialog_Cleanup_Intro")
            };

            Controls.Add(_list);
            Controls.Add(intro);

            var delete = DialogButton(Tr.T("Dialog_Cleanup_Delete"), DialogResult.OK);
            var close = DialogButton(Tr.T("Common_Close"), DialogResult.Cancel);
            AddButtons(close, delete);
            CancelButton = close;
        }

        public List<OrphanArtifact> Selected =>
            _list.CheckedItems.Cast<ListViewItem>().Select(i => (OrphanArtifact)i.Tag).ToList();

        private static string TypeText(OrphanArtifact artifact)
        {
            switch (artifact.LogicalName)
            {
                case "serviceendpoint": return Tr.T("Dialog_Cleanup_TypeWebhook");
                case "solution": return Tr.T("Dialog_Cleanup_TypeRelaySolution");
                case Core.Relay.RelayContract.Table: return Tr.T("Dialog_Cleanup_TypeRelayRows");
                case OrphanFinder.RelayInfrastructure: return Tr.T("Dialog_Cleanup_TypeRelayInfrastructure");
                default: return Tr.T("Dialog_Cleanup_TypeTwinStep");
            }
        }

        private void OnItemCheck(object sender, ItemCheckEventArgs e)
        {
            if (_confirming || e.NewValue != CheckState.Checked) return;
            var artifact = (OrphanArtifact)_list.Items[e.Index].Tag;
            if (artifact.LogicalName == OrphanFinder.RelayInfrastructure)
            {
                _confirming = true;
                var remove = ToolMessageBox.Show(this, Tr.T("Dialog_Cleanup_RemoveRelayInfrastructure"), Text, MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                _confirming = false;
                if (remove != DialogResult.Yes) e.NewValue = CheckState.Unchecked;
                return;
            }
            if (_list.Items[e.Index].ForeColor == Ui.Muted)
            {
                ToolMessageBox.Show(this, Tr.T("Dialog_Cleanup_RunningSession"), Text,MessageBoxButtons.OK, MessageBoxIcon.Information);
                e.NewValue = CheckState.Unchecked;
                return;
            }
            if (artifact.IsFromThisMachine(_machine)) return;

            _confirming = true;
            var answer = ToolMessageBox.Show(this,
                Tr.F("Dialog_Cleanup_CreatedElsewhere", artifact.Name, artifact.Machine ?? Tr.T("Dialog_Cleanup_AnotherMachine"), artifact.User ?? Tr.T("Dialog_Cleanup_AnotherUser")) +
                "\n\n" + Tr.T("Dialog_Cleanup_ConfirmDelete"),
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            _confirming = false;
            if (answer != DialogResult.Yes) e.NewValue = CheckState.Unchecked;
        }
    }

    /// <summary>User selection for the "Selected users" scope (users and application users).</summary>
    internal sealed class UserPickerDialog : ToolDialog
    {
        private readonly IOrganizationService _service;
        private readonly HashSet<Guid> _selected;
        private readonly Dictionary<Guid, ScopeUser> _known = new Dictionary<Guid, ScopeUser>();
        private readonly ListView _list;
        private readonly TextBox _search;
        private readonly Label _status;
        private List<ScopeUser> _all = new List<ScopeUser>();
        private bool _filling;

        public UserPickerDialog(IOrganizationService service, IEnumerable<ScopeUser> selected, Guid currentUserId, string currentUserName)
            : base(Tr.T("Dialog_Users_Title"), new Size(620, 520))
        {
            _service = service;
            var initial = selected.ToList();
            _selected = new HashSet<Guid>(initial.Select(u => u.Id));
            foreach (var user in initial) _known[user.Id] = user;
            if (currentUserId != Guid.Empty && !_known.ContainsKey(currentUserId))
            {
                _known[currentUserId] = new ScopeUser { Id = currentUserId, Name = currentUserName ?? Tr.T("Dialog_Users_Me") };
            }

            _search = new TextBox { Dock = DockStyle.Top };
            _search.TextChanged += (s, e) => Fill();
            _status = new Label { Dock = DockStyle.Top, AutoSize = true, ForeColor = Ui.Muted, Padding = new Padding(0, 4, 0, 4), Text = Tr.T("Dialog_Users_Loading") };
            _list = Ui.DetailsList((Tr.T("Dialog_Col_Name"), 260), (Tr.T("Dialog_Col_Type"), 140), (Tr.T("Dialog_Users_ColDomain"), 200));
            _list.CheckBoxes = true;
            _list.ItemChecked += (s, e) =>
            {
                if (_filling) return;
                var user = (ScopeUser)e.Item.Tag;
                if (e.Item.Checked) _selected.Add(user.Id);
                else _selected.Remove(user.Id);
            };

            var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8) };
            body.Controls.Add(_list);
            body.Controls.Add(_status);
            body.Controls.Add(_search);
            body.Controls.Add(new Label { Text = Tr.T("Dialog_Users_Search"), Dock = DockStyle.Top, AutoSize = true });
            Controls.Add(body);

            var ok = DialogButton(Tr.T("Common_Ok"), DialogResult.OK);
            var cancel = DialogButton(Tr.T("Common_Cancel"), DialogResult.Cancel);
            AddButtons(cancel, ok);
            AcceptButton = ok;
            CancelButton = cancel;

            Load += async (s, e) => await LoadUsersAsync();
        }

        public List<ScopeUser> SelectedUsers =>
            _selected.Select(id => _known.TryGetValue(id, out var user) ? user : new ScopeUser { Id = id, Name = id.ToString() }).ToList();

        private async Task LoadUsersAsync()
        {
            try
            {
                _all = await Task.Run(() =>
                {
                    var query = new QueryExpression("systemuser")
                    {
                        ColumnSet = new ColumnSet("fullname", "domainname", "applicationid", "accessmode"),
                        Orders = { new OrderExpression("fullname", OrderType.Ascending) },
                        PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 }
                    };
                    query.Criteria.AddCondition("isdisabled", ConditionOperator.Equal, false);

                    var users = new List<ScopeUser>();
                    while (true)
                    {
                        var page = _service.RetrieveMultiple(query);
                        users.AddRange(page.Entities.Select(e =>
                        {
                            var applicationId = e.GetAttributeValue<Guid?>("applicationid");
                            var domainName = e.GetAttributeValue<string>("domainname");
                            return new ScopeUser
                            {
                                Id = e.Id,
                                Name = e.GetAttributeValue<string>("fullname") ?? domainName ?? e.Id.ToString(),
                                IsApplicationUser = applicationId.HasValue,
                                Detail = applicationId.HasValue ? applicationId.Value.ToString() : domainName
                            };
                        }));
                        if (!page.MoreRecords) break;
                        query.PageInfo.PageNumber++;
                        query.PageInfo.PagingCookie = page.PagingCookie;
                    }
                    return users;
                });

                foreach (var user in _all) _known[user.Id] = user;
                _status.Text = Tr.F("Dialog_Users_Count", _all.Count);
            }
            catch (Exception ex)
            {
                _status.Text = Tr.F("Dialog_Users_LoadFailed", ex.Message);
                _all = _known.Values.ToList();
            }
            Fill();
        }

        private void Fill()
        {
            var filter = _search.Text.Trim();
            var users = _all
                .Where(u => filter.Length == 0 || u.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            (u.Detail ?? string.Empty).IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderByDescending(u => _selected.Contains(u.Id))
                .ThenBy(u => u.Name)
                .Take(500);

            _filling = true;
            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (var user in users)
            {
                _list.Items.Add(new ListViewItem(new[] { user.Name, user.IsApplicationUser ? Tr.T("Dialog_Users_TypeApplication") : Tr.T("Dialog_Users_TypeUser"), user.Detail ?? string.Empty })
                {
                    Tag = user,
                    Checked = _selected.Contains(user.Id)
                });
            }
            _list.EndUpdate();
            _filling = false;
        }
    }
}
