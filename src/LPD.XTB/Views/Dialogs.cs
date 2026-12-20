using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using LPD.Core.Session;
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

    /// <summary>Saisie d'une valeur (configuration sécurisée masquée, URL…).</summary>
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

            var ok = DialogButton("OK", DialogResult.OK);
            var cancel = DialogButton("Cancel", DialogResult.Cancel);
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

    /// <summary>Paramètres de l'outil (spécification, section 17).</summary>
    internal sealed class SettingsDialog : ToolDialog
    {
        public SettingsDialog(ToolSettings settings) : base("Live Plugin Debugger — Settings", new Size(560, 600))
        {
            Settings = settings.Clone();
            var grid = new PropertyGrid { Dock = DockStyle.Fill, SelectedObject = Settings, ToolbarVisible = false, PropertySort = PropertySort.Categorized };
            Controls.Add(grid);

            var ok = DialogButton("OK", DialogResult.OK);
            var cancel = DialogButton("Cancel", DialogResult.Cancel);
            AddButtons(cancel, ok);
            AcceptButton = ok;
            CancelButton = cancel;
        }

        public ToolSettings Settings { get; }
    }

    /// <summary>
    /// Nettoyage des éléments temporaires (spécification, section 8.5) : ceux de ce poste sont cochés,
    /// ceux d'un autre poste ou d'un autre utilisateur demandent une confirmation explicite.
    /// </summary>
    internal sealed class CleanupDialog : ToolDialog
    {
        private readonly ListView _list;
        private readonly string _machine;
        private bool _confirming;

        public CleanupDialog(IEnumerable<OrphanArtifact> artifacts, string machine, Guid? activeSessionId, ICollection<Guid> runningSessionIds)
            : base("Live Plugin Debugger — Clean up temporary elements", new Size(900, 440))
        {
            _machine = machine;
            _list = Ui.DetailsList(("Type", 140), ("Name", 300), ("Machine", 110), ("User", 170), ("Started", 130), ("Status", 160));
            _list.CheckBoxes = true;

            var now = DateTimeOffset.Now;
            foreach (var artifact in artifacts)
            {
                // Session en cours ici ou dans une autre instance de XrmToolBox sur ce poste : jamais supprimée d'ici.
                var current = activeSessionId.HasValue && artifact.SessionId == activeSessionId;
                var active = artifact.SessionId.HasValue && runningSessionIds.Contains(artifact.SessionId.Value);
                var status = current ? "current session"
                    : active ? "running in another XrmToolBox"
                    : artifact.IsProbablyOrphan(now) ? "probable orphan (> 24 h)"
                    : artifact.IsFromThisMachine(machine) ? "this machine" : "other machine / user";

                var item = new ListViewItem(new[]
                {
                    artifact.LogicalName == "serviceendpoint" ? "Webhook (service endpoint)" : "Twin step",
                    artifact.Name,
                    artifact.Machine,
                    artifact.User,
                    (artifact.StartedAt ?? (artifact.CreatedOn.HasValue ? new DateTimeOffset(artifact.CreatedOn.Value) : (DateTimeOffset?)null))?.ToLocalTime().ToString("g") ?? "",
                    status
                })
                { Tag = artifact };

                if (active) item.ForeColor = Ui.Muted;
                else if (!artifact.IsFromThisMachine(machine)) item.BackColor = Ui.WarningBack;
                item.Checked = !active && artifact.IsFromThisMachine(machine);
                _list.Items.Add(item);
            }

            _list.ItemCheck += OnItemCheck;

            var intro = new Label
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                MaximumSize = new Size(860, 0),
                Padding = new Padding(8),
                Text = "Temporary elements created by Live Plugin Debugger were found in this environment. Elements from this machine are " +
                       "selected. Elements from another machine or user may belong to a colleague's running session: they are deleted only " +
                       "if you check them explicitly. Images are removed with their step."
            };

            Controls.Add(_list);
            Controls.Add(intro);

            var delete = DialogButton("Delete selected", DialogResult.OK);
            var close = DialogButton("Close", DialogResult.Cancel);
            AddButtons(close, delete);
            CancelButton = close;
        }

        public List<OrphanArtifact> Selected =>
            _list.CheckedItems.Cast<ListViewItem>().Select(i => (OrphanArtifact)i.Tag).ToList();

        private void OnItemCheck(object sender, ItemCheckEventArgs e)
        {
            if (_confirming || e.NewValue != CheckState.Checked) return;
            var artifact = (OrphanArtifact)_list.Items[e.Index].Tag;
            if (_list.Items[e.Index].ForeColor == Ui.Muted)
            {
                MessageBox.Show(this, "This element belongs to a running session: stop that session to remove it.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                e.NewValue = CheckState.Unchecked;
                return;
            }
            if (artifact.IsFromThisMachine(_machine)) return;

            _confirming = true;
            var answer = MessageBox.Show(this,
                $"\"{artifact.Name}\" was created on {artifact.Machine ?? "another machine"} by {artifact.User ?? "another user"}.\n\n" +
                "If that session is still running, deleting it will stop that developer's debugging. Delete it anyway?",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            _confirming = false;
            if (answer != DialogResult.Yes) e.NewValue = CheckState.Unchecked;
        }
    }

    /// <summary>Choix des utilisateurs du périmètre « Utilisateurs choisis » (utilisateurs et utilisateurs applicatifs).</summary>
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
            : base("Caller scope — Selected users", new Size(620, 520))
        {
            _service = service;
            var initial = selected.ToList();
            _selected = new HashSet<Guid>(initial.Select(u => u.Id));
            foreach (var user in initial) _known[user.Id] = user;
            if (currentUserId != Guid.Empty && !_known.ContainsKey(currentUserId))
            {
                _known[currentUserId] = new ScopeUser { Id = currentUserId, Name = currentUserName ?? "Me" };
            }

            _search = new TextBox { Dock = DockStyle.Top };
            _search.TextChanged += (s, e) => Fill();
            _status = new Label { Dock = DockStyle.Top, AutoSize = true, ForeColor = Ui.Muted, Padding = new Padding(0, 4, 0, 4), Text = "Loading users…" };
            _list = Ui.DetailsList(("Name", 260), ("Type", 120), ("Domain name / application", 200));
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
            body.Controls.Add(new Label { Text = "Search (users and application users of flows / integrations):", Dock = DockStyle.Top, AutoSize = true });
            Controls.Add(body);

            var ok = DialogButton("OK", DialogResult.OK);
            var cancel = DialogButton("Cancel", DialogResult.Cancel);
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
                        users.AddRange(page.Entities.Select(e => new ScopeUser
                        {
                            Id = e.Id,
                            Name = e.GetAttributeValue<string>("fullname") ?? e.GetAttributeValue<string>("domainname") ?? e.Id.ToString(),
                            IsApplicationUser = e.GetAttributeValue<Guid?>("applicationid").HasValue
                        }));
                        if (!page.MoreRecords) break;
                        query.PageInfo.PageNumber++;
                        query.PageInfo.PagingCookie = page.PagingCookie;
                    }
                    return users;
                });

                foreach (var user in _all) _known[user.Id] = user;
                _status.Text = $"{_all.Count} active users.";
            }
            catch (Exception ex)
            {
                _status.Text = "Users could not be loaded: " + ex.Message;
                _all = _known.Values.ToList();
            }
            Fill();
        }

        private void Fill()
        {
            var filter = _search.Text.Trim();
            var users = _all
                .Where(u => filter.Length == 0 || u.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderByDescending(u => _selected.Contains(u.Id))
                .ThenBy(u => u.Name)
                .Take(500);

            _filling = true;
            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (var user in users)
            {
                _list.Items.Add(new ListViewItem(new[] { user.Name, user.IsApplicationUser ? "Application user" : "User", user.Id.ToString() })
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
