using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using LPD.Core.Model;
using LPD.Core.Pipe;
using LPD.Core.Registration;
using LPD.XTB.Session;

namespace LPD.XTB.Views
{
    /// <summary>
    /// Panneau de gauche : classes de la DLL et leurs steps (cases à cocher), réglage de fidélité par step,
    /// périmètre des appels et options de session.
    /// </summary>
    internal sealed class ConfigurationPanel : UserControl
    {
        private readonly TreeView _tree;
        private readonly Label _stepDetails;
        private readonly ComboBox _fidelity;
        private readonly Label _fidelityNote;
        private readonly ComboBox _scope;
        private readonly Button _users;
        private readonly Label _scopeNote;
        private readonly CheckBox _readOnly;
        private readonly CheckBox _breakAtStart;
        private readonly CheckBox _simulateStage;
        private readonly TextBox _warnings;
        private readonly Dictionary<Guid, FidelityMode> _fidelities = new Dictionary<Guid, FidelityMode>();
        private FidelityMode _defaultFidelity;
        private bool _locked;
        private bool _updating;
        private int _scopeUserCount;

        public ConfigurationPanel()
        {
            Dock = DockStyle.Fill;
            Padding = new Padding(4);

            _tree = new TreeView { Dock = DockStyle.Fill, CheckBoxes = true, HideSelection = false, ShowNodeToolTips = true };
            _tree.BeforeCheck += OnBeforeCheck;
            _tree.AfterCheck += OnAfterCheck;
            _tree.AfterSelect += (s, e) => ShowSelectedStep();

            _stepDetails = new Label { Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(1000, 0), ForeColor = Ui.Muted, Padding = new Padding(0, 2, 0, 4) };
            _fidelity = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
            _fidelity.Items.AddRange(new object[] { "Comfortable (async, PostOperation, no time limit)", "Faithful (sync, same stage, 60 s limit)" });
            _fidelity.SelectedIndexChanged += OnFidelityChanged;
            _fidelityNote = new Label { Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(1000, 0), ForeColor = Color.DarkGoldenrod };

            var stepGroup = new GroupBox { Text = "Selected step", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6) };
            stepGroup.Controls.Add(_fidelityNote);
            stepGroup.Controls.Add(_fidelity);
            stepGroup.Controls.Add(new Label { Text = "Fidelity", Dock = DockStyle.Top, AutoSize = true });
            stepGroup.Controls.Add(_stepDetails);

            _scope = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
            _scope.Items.AddRange(new object[] { "My calls only", "Selected users", "All calls" });
            _scope.SelectedIndexChanged += (s, e) =>
            {
                UpdateScopeNote();
                if (!_updating) ScopeChanged?.Invoke(this, EventArgs.Empty);
            };
            _users = new Button { Text = "Users…", AutoSize = true };
            _users.Click += (s, e) => UsersRequested?.Invoke(this, EventArgs.Empty);
            _scopeNote = new Label { AutoSize = true, MaximumSize = new Size(320, 0), ForeColor = Ui.Muted };

            _readOnly = new CheckBox { Text = "Read-only writes", AutoSize = true };
            _breakAtStart = new CheckBox { Text = "Break at start of each execution", AutoSize = true };
            _simulateStage = new CheckBox { Text = "Simulate original stage", AutoSize = true };
            foreach (var box in new[] { _readOnly, _breakAtStart, _simulateStage })
            {
                box.CheckedChanged += (s, e) =>
                {
                    if (!_updating) OptionsChanged?.Invoke(this, EventArgs.Empty);
                };
            }

            var tips = new ToolTip();
            tips.SetToolTip(_readOnly, "Create, Update, Delete… made by the local plugin are logged with their content but not executed:\nthe server plugin already ran, its effects are not duplicated.");
            tips.SetToolTip(_breakAtStart, "The host calls Debugger.Break() just before Execute (Visual Studio must be attached).");
            tips.SetToolTip(_simulateStage, "Comfortable mode receives the context after the operation:\npresent the original Stage and Mode to the plugin.");

            var scopeRow = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = false };
            scopeRow.Controls.Add(_scope);
            scopeRow.Controls.Add(_users);

            var sessionFlow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
            sessionFlow.Controls.Add(new Label { Text = "Caller scope", AutoSize = true });
            sessionFlow.Controls.Add(scopeRow);
            sessionFlow.Controls.Add(_scopeNote);
            sessionFlow.Controls.Add(_readOnly);
            sessionFlow.Controls.Add(_breakAtStart);
            sessionFlow.Controls.Add(_simulateStage);

            var sessionGroup = new GroupBox { Text = "Session", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6) };
            sessionGroup.Controls.Add(sessionFlow);

            _warnings = new TextBox
            {
                Dock = DockStyle.Bottom,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Height = 70,
                BackColor = Ui.WarningBack,
                Visible = false
            };

            var bottom = new Panel { Dock = DockStyle.Bottom, AutoSize = true };
            bottom.Controls.Add(sessionGroup);
            bottom.Controls.Add(stepGroup);

            Controls.Add(_tree);
            Controls.Add(new Label { Text = "Plugin classes and registered steps", Dock = DockStyle.Top, AutoSize = true, Font = new Font(Font, FontStyle.Bold), Padding = new Padding(0, 0, 0, 4) });
            Controls.Add(bottom);
            Controls.Add(_warnings);

            SetStepControlsEnabled(false);
        }

        public event EventHandler SelectionChanged;
        public event EventHandler ScopeChanged;
        public event EventHandler OptionsChanged;
        public event EventHandler UsersRequested;

        public CallerScopeMode ScopeMode
        {
            get => (CallerScopeMode)Math.Max(0, _scope.SelectedIndex);
            set
            {
                _updating = true;
                _scope.SelectedIndex = (int)value;
                _updating = false;
                UpdateScopeNote();
            }
        }

        public bool ReadOnlyWrites
        {
            get => _readOnly.Checked;
            set => SetQuietly(_readOnly, value);
        }

        public bool BreakAtStart
        {
            get => _breakAtStart.Checked;
            set => SetQuietly(_breakAtStart, value);
        }

        public bool SimulateStage
        {
            get => _simulateStage.Checked;
            set => SetQuietly(_simulateStage, value);
        }

        /// <summary>En session : les steps et leur fidélité sont figés (jumeaux créés), le reste reste modifiable.</summary>
        public bool Locked
        {
            get => _locked;
            set
            {
                _locked = value;
                _simulateStage.Enabled = !value;
                ShowSelectedStep();
            }
        }

        public void SetScopeUserCount(int count)
        {
            _scopeUserCount = count;
            UpdateScopeNote();
        }

        public void Clear()
        {
            _tree.Nodes.Clear();
            _fidelities.Clear();
            ShowWarnings(Enumerable.Empty<string>());
            ShowSelectedStep();
        }

        public void ShowAssembly(LoadResult load, IList<StepDefinition> steps, FidelityMode defaultFidelity, IEnumerable<string> warnings)
        {
            var previouslyChecked = new HashSet<Guid>(GetCheckedSteps().Select(s => s.Id));
            _defaultFidelity = defaultFidelity;

            _tree.BeginUpdate();
            _tree.Nodes.Clear();
            foreach (var type in load.PluginTypes)
            {
                var typeSteps = steps.Where(s => s.PluginTypeName == type.FullName).ToList();
                var classNode = new TreeNode(type.FullName) { Tag = type, ToolTipText = "Constructor: " + type.Constructor };
                if (typeSteps.Count == 0)
                {
                    classNode.Text += "  — no step in this environment";
                    classNode.ForeColor = Ui.Muted;
                }

                foreach (var step in typeSteps)
                {
                    var stepNode = new TreeNode(step.DisplayLabel + (step.IsDisabled ? "  (disabled)" : string.Empty))
                    {
                        Tag = step,
                        ToolTipText = step.Name,
                        Checked = previouslyChecked.Contains(step.Id)
                    };
                    if (step.IsDisabled) stepNode.ForeColor = Ui.Muted;
                    classNode.Nodes.Add(stepNode);
                }

                classNode.Checked = typeSteps.Count > 0 && classNode.Nodes.Cast<TreeNode>().All(n => n.Checked);
                _tree.Nodes.Add(classNode);
            }
            _tree.ExpandAll();
            _tree.EndUpdate();

            ShowWarnings(warnings);
            ShowSelectedStep();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        public IList<SelectedStep> GetSelectedSteps() =>
            GetCheckedSteps().Select(s => new SelectedStep { Step = s, Fidelity = FidelityFor(s) }).ToList();

        public FidelityMode FidelityFor(StepDefinition step) =>
            _fidelities.TryGetValue(step.Id, out var mode) ? mode : _defaultFidelity;

        private IEnumerable<StepDefinition> GetCheckedSteps() =>
            _tree.Nodes.Cast<TreeNode>()
                .SelectMany(n => n.Nodes.Cast<TreeNode>())
                .Where(n => n.Checked && n.Tag is StepDefinition)
                .Select(n => (StepDefinition)n.Tag);

        private void ShowWarnings(IEnumerable<string> warnings)
        {
            var list = warnings?.ToList() ?? new List<string>();
            _warnings.Text = string.Join(Environment.NewLine, list.Select(w => "⚠ " + w));
            _warnings.Visible = list.Count > 0;
        }

        private void OnBeforeCheck(object sender, TreeViewCancelEventArgs e)
        {
            if (_updating) return;
            if (_locked || e.Node.Tag is PluginTypeInfo && e.Node.Nodes.Count == 0) e.Cancel = true;
        }

        private void OnAfterCheck(object sender, TreeViewEventArgs e)
        {
            if (_updating || e.Action == TreeViewAction.Unknown) return;

            _updating = true;
            if (e.Node.Tag is PluginTypeInfo)
            {
                foreach (TreeNode child in e.Node.Nodes) child.Checked = e.Node.Checked;
            }
            else if (e.Node.Parent != null)
            {
                e.Node.Parent.Checked = e.Node.Parent.Nodes.Cast<TreeNode>().All(n => n.Checked);
            }
            _updating = false;

            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        private void ShowSelectedStep()
        {
            var step = _tree.SelectedNode?.Tag as StepDefinition;
            if (step == null)
            {
                _stepDetails.Text = "Select a step to see its details and choose its fidelity.";
                _fidelityNote.Text = string.Empty;
                SetStepControlsEnabled(false);
                return;
            }

            var lines = new List<string>
            {
                step.Name,
                $"{EnumText.Stage(step.Stage)} · {EnumText.Mode(step.Mode)} · rank {step.Rank}",
                "Filtering attributes: " + (string.IsNullOrWhiteSpace(step.FilteringAttributes) ? "(all)" : step.FilteringAttributes)
            };
            if (step.Images.Count > 0)
            {
                lines.Add("Images: " + string.Join(", ", step.Images.Select(i => $"{i.EntityAlias} ({(ImageType)i.ImageType})")));
            }
            if (step.ImpersonatingUserId.HasValue) lines.Add("Runs in the context of user " + step.ImpersonatingUserId);
            if (!string.IsNullOrEmpty(step.UnsecureConfiguration)) lines.Add("Unsecure configuration: " + Truncate(step.UnsecureConfiguration, 80));
            if (step.SecureConfigurationId.HasValue)
            {
                lines.Add(step.SecureConfigurationUnreadable
                    ? "Secure configuration: not readable with your rights (you will be asked for it)."
                    : "Secure configuration: read.");
            }
            _stepDetails.Text = string.Join(Environment.NewLine, lines);

            _updating = true;
            _fidelity.SelectedIndex = (int)FidelityFor(step);
            _updating = false;
            SetStepControlsEnabled(!_locked);
            UpdateFidelityNote(step);
        }

        private void OnFidelityChanged(object sender, EventArgs e)
        {
            if (_updating || !(_tree.SelectedNode?.Tag is StepDefinition step)) return;
            _fidelities[step.Id] = (FidelityMode)_fidelity.SelectedIndex;
            UpdateFidelityNote(step);
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        private void UpdateFidelityNote(StepDefinition step)
        {
            var plan = TwinStepCalculator.Compute(step, FidelityFor(step));
            if (TwinStepCalculator.IsNaturallyFaithful(step))
            {
                _fidelityNote.Text = "Asynchronous PostOperation step: already faithful in comfortable mode.";
            }
            else if (plan.Fidelity == FidelityMode.Faithful)
            {
                _fidelityNote.Text = "The original operation waits for your breakpoint: it fails after 60 seconds." +
                                     (plan.RankOrderNotGuaranteed ? Environment.NewLine + "Rank 1: the twin may run after the original step." : string.Empty);
            }
            else if (step.Stage < (int)PipelineStage.PostOperation)
            {
                _fidelityNote.Text = "Context received after the operation: the Target may contain the changes of Pre plugins.";
            }
            else
            {
                _fidelityNote.Text = string.Empty;
            }
        }

        private void UpdateScopeNote()
        {
            _users.Enabled = ScopeMode == CallerScopeMode.Users;
            switch (ScopeMode)
            {
                case CallerScopeMode.Mine:
                    _scopeNote.Text = "Cloud flows and integrations run under their own account: add it in \"Selected users\" to catch them.";
                    break;
                case CallerScopeMode.Users:
                    _scopeNote.Text = _scopeUserCount == 0 ? "No user selected yet." : $"{_scopeUserCount} user(s) selected.";
                    break;
                default:
                    _scopeNote.Text = "Every execution of the chosen steps. With asynchronous twins, each one creates a system job.";
                    break;
            }
        }

        private void SetStepControlsEnabled(bool enabled)
        {
            _fidelity.Enabled = enabled;
        }

        private void SetQuietly(CheckBox box, bool value)
        {
            _updating = true;
            box.Checked = value;
            _updating = false;
        }

        private static string Truncate(string value, int max) => value.Length <= max ? value : value.Substring(0, max) + "…";
    }
}
