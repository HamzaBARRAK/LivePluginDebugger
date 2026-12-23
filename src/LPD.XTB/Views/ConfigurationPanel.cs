using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using LPD.Core.Localization;
using LPD.Core.Model;
using LPD.Core.Pipe;
using LPD.Core.Registration;
using LPD.XTB.Session;

namespace LPD.XTB.Views
{
    /// <summary>
    /// Left panel: the DLL's classes and their steps (checkboxes), fidelity setting per step,
    /// call scope and session options.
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
        private readonly CheckBox _allowWrites;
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
            _fidelity.Items.AddRange(new object[] { Tr.T("Config_Fidelity_Comfortable"), Tr.T("Config_Fidelity_Faithful") });
            _fidelity.SelectedIndexChanged += OnFidelityChanged;
            _fidelityNote = new Label { Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(1000, 0), ForeColor = Color.DarkGoldenrod };

            var stepGroup = new GroupBox { Text = Tr.T("Config_SelectedStep"), Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6) };
            stepGroup.Controls.Add(_fidelityNote);
            stepGroup.Controls.Add(_fidelity);
            stepGroup.Controls.Add(new Label { Text = Tr.T("Config_Fidelity"), Dock = DockStyle.Top, AutoSize = true });
            stepGroup.Controls.Add(_stepDetails);

            _scope = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
            _scope.Items.AddRange(new object[] { Tr.T("Config_Scope_Mine"), Tr.T("Config_Scope_Users"), Tr.T("Config_Scope_All") });
            _scope.SelectedIndexChanged += (s, e) =>
            {
                UpdateScopeNote();
                if (!_updating) ScopeChanged?.Invoke(this, EventArgs.Empty);
            };
            _users = new Button { Text = Tr.T("Config_UsersButton"), AutoSize = true };
            _users.Click += (s, e) => UsersRequested?.Invoke(this, EventArgs.Empty);
            _scopeNote = new Label { AutoSize = true, MaximumSize = new Size(320, 0), ForeColor = Ui.Muted };

            _allowWrites = new CheckBox { Text = Tr.T("Config_AllowRealWrites"), AutoSize = true };
            _allowWrites.CheckedChanged += (s, e) => _allowWrites.ForeColor = _allowWrites.Checked ? Color.FromArgb(180, 80, 0) : SystemColors.ControlText;
            _breakAtStart = new CheckBox { Text = Tr.T("Config_BreakAtStart"), AutoSize = true };
            _simulateStage = new CheckBox { Text = Tr.T("Config_SimulateStage"), AutoSize = true };
            foreach (var box in new[] { _allowWrites, _breakAtStart, _simulateStage })
            {
                box.CheckedChanged += (s, e) =>
                {
                    if (!_updating) OptionsChanged?.Invoke(this, EventArgs.Empty);
                };
            }

            var tips = new ToolTip();
            tips.SetToolTip(_allowWrites, Tr.T("Config_AllowRealWrites_Tip1") + "\n" + Tr.T("Config_AllowRealWrites_Tip2"));
            tips.SetToolTip(_breakAtStart, Tr.T("Config_BreakAtStart_Tip"));
            tips.SetToolTip(_simulateStage, Tr.T("Config_SimulateStage_Tip1") + "\n" + Tr.T("Config_SimulateStage_Tip2"));

            var scopeRow = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = false };
            scopeRow.Controls.Add(_scope);
            scopeRow.Controls.Add(_users);

            var sessionFlow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
            sessionFlow.Controls.Add(new Label { Text = Tr.T("Config_CallerScope"), AutoSize = true });
            sessionFlow.Controls.Add(scopeRow);
            sessionFlow.Controls.Add(_scopeNote);
            sessionFlow.Controls.Add(_allowWrites);
            sessionFlow.Controls.Add(_breakAtStart);
            sessionFlow.Controls.Add(_simulateStage);

            var sessionGroup = new GroupBox { Text = Tr.T("Config_Session"),Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6) };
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
            Controls.Add(new Label { Text = Tr.T("Config_Title"),Dock = DockStyle.Top, AutoSize = true, Font = new Font(Font, FontStyle.Bold), Padding = new Padding(0, 0, 0, 4) });
            Controls.Add(bottom);
            Controls.Add(_warnings);

            SetStepControlsEnabled(false);

            // Notes wrap at the panel's width (otherwise they get cut off).
            Resize += (s, e) => WrapNotes();
            WrapNotes();
        }

        private void WrapNotes()
        {
            var width = Math.Max(120, ClientSize.Width - Padding.Horizontal - 24);
            foreach (var label in new[] { _stepDetails, _fidelityNote, _scopeNote })
            {
                label.MaximumSize = new Size(width, 0);
            }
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

        /// <summary>Unchecked by default: the local code's writes are blocked and listed.</summary>
        public bool AllowRealWrites
        {
            get => _allowWrites.Checked;
            set => SetQuietly(_allowWrites, value);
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

        /// <summary>The next (or current) session uses the Dataverse relay: the faithful setting is described as it works there.</summary>
        public bool RelayMode
        {
            get => _relayMode;
            set
            {
                if (_relayMode == value) return;
                _relayMode = value;
                var selected = _fidelity.SelectedIndex;
                _updating = true;
                _fidelity.Items[1] = Tr.T(value ? "Config_Fidelity_FaithfulRelay" : "Config_Fidelity_Faithful");
                _fidelity.SelectedIndex = selected;
                _updating = false;
                ShowSelectedStep();
            }
        }

        private bool _relayMode;

        /// <summary>Option B: in relay mode, the faithful setting captures at the original stage, failures included.</summary>
        public bool RelayOutsideTransaction { get; set; }

        /// <summary>During a session: steps and their fidelity are locked (twins created), everything else remains editable.</summary>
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
                var classNode = new TreeNode(type.FullName) { Tag = type, ToolTipText = Tr.F("Config_Constructor", type.Constructor) };
                if (typeSteps.Count == 0)
                {
                    classNode.Text += "  — " + Tr.T("Config_NoStep");
                    classNode.ForeColor = Ui.Muted;
                }

                foreach (var step in typeSteps)
                {
                    var stepNode = new TreeNode(step.DisplayLabel + (step.IsDisabled ? "  " + Tr.T("Config_Disabled") : string.Empty))
                    {
                        Tag = step,
                        ToolTipText = step.Name,
                        Checked = previouslyChecked.Contains(step.Id)
                    };
                    if (step.IsDisabled) stepNode.ForeColor = Ui.Muted;
                    if (step.IsMainOperation)
                    {
                        // Step of a Custom API main plugin (stage 30): no twin can be registered there.
                        stepNode.Text += "  — " + Tr.T("Config_MainOperation");
                        stepNode.ForeColor = Ui.Muted;
                        stepNode.Checked = false;
                    }
                    classNode.Nodes.Add(stepNode);
                }

                var selectable = Selectable(classNode).ToList();
                classNode.Checked = selectable.Count > 0 && selectable.All(n => n.Checked);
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
                .Where(n => n.Checked && n.Tag is StepDefinition step && !step.IsMainOperation)
                .Select(n => (StepDefinition)n.Tag);

        /// <summary>Step nodes that can be ticked (not the main operation of a Custom API).</summary>
        private static IEnumerable<TreeNode> Selectable(TreeNode classNode) =>
            classNode.Nodes.Cast<TreeNode>().Where(n => n.Tag is StepDefinition step && !step.IsMainOperation);

        private void ShowWarnings(IEnumerable<string> warnings)
        {
            var list = warnings?.ToList() ?? new List<string>();
            _warnings.Text = string.Join(Environment.NewLine, list.Select(w => "⚠ " + w));
            _warnings.Visible = list.Count > 0;
        }

        private void OnBeforeCheck(object sender, TreeViewCancelEventArgs e)
        {
            if (_updating) return;
            if (_locked || e.Node.Tag is PluginTypeInfo && !Selectable(e.Node).Any() ||
                e.Node.Tag is StepDefinition step && step.IsMainOperation)
            {
                e.Cancel = true;
            }
        }

        private void OnAfterCheck(object sender, TreeViewEventArgs e)
        {
            if (_updating || e.Action == TreeViewAction.Unknown) return;

            _updating = true;
            if (e.Node.Tag is PluginTypeInfo)
            {
                foreach (var child in Selectable(e.Node)) child.Checked = e.Node.Checked;
            }
            else if (e.Node.Parent != null)
            {
                e.Node.Parent.Checked = Selectable(e.Node.Parent).All(n => n.Checked);
            }
            _updating = false;

            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        private void ShowSelectedStep()
        {
            var step = _tree.SelectedNode?.Tag as StepDefinition;
            if (step == null)
            {
                _stepDetails.Text = Tr.T("Config_SelectStep");
                _fidelityNote.Text = string.Empty;
                SetStepControlsEnabled(false);
                return;
            }

            var lines = new List<string>
            {
                step.Name,
                Tr.F("Config_StepSummary", EnumText.Stage(step.Stage), EnumText.Mode(step.Mode), step.Rank),
                Tr.F("Config_FilteringAttributes", string.IsNullOrWhiteSpace(step.FilteringAttributes) ? Tr.T("Config_AllAttributes") : step.FilteringAttributes)
            };
            if (step.Images.Count > 0)
            {
                lines.Add(Tr.F("Config_Images", string.Join(", ", step.Images.Select(i => $"{i.EntityAlias} ({(ImageType)i.ImageType})"))));
            }
            if (!string.IsNullOrEmpty(step.RegisteredPackageName)) lines.Add(Tr.F("Config_Package", step.RegisteredPackageName, step.RegisteredPackageVersion));
            if (step.ImpersonatingUserId.HasValue) lines.Add(Tr.F("Config_RunsAs", step.ImpersonatingUserId));
            if (!string.IsNullOrEmpty(step.UnsecureConfiguration)) lines.Add(Tr.F("Config_UnsecureConfig", Truncate(step.UnsecureConfiguration, 80)));
            if (step.SecureConfigurationId.HasValue)
            {
                lines.Add(step.SecureConfigurationUnreadable
                    ? Tr.T("Config_SecureConfigUnreadable")
                    : Tr.T("Config_SecureConfigRead"));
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
                _fidelityNote.Text = Tr.T("Config_Note_NaturallyFaithful");
            }
            else if (plan.Fidelity == FidelityMode.Faithful && _relayMode)
            {
                // Relay: capture then local run, the operation never waits (no synchronous round trip through the relay).
                _fidelityNote.Text = Tr.T(RelayOutsideTransaction ? "Config_Note_FaithfulRelayB" : "Config_Note_FaithfulRelay");
            }
            else if (plan.Fidelity == FidelityMode.Faithful)
            {
                _fidelityNote.Text = Tr.T("Config_Note_Faithful") +
                                     (plan.RankOrderNotGuaranteed ? Environment.NewLine + Tr.F("Config_Note_RankOrder", plan.Rank) : string.Empty);
            }
            else if (step.Stage < (int)PipelineStage.PostOperation)
            {
                _fidelityNote.Text = Tr.T("Config_Note_Comfortable");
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
                    _scopeNote.Text = Tr.T("Config_ScopeNote_Mine");
                    break;
                case CallerScopeMode.Users:
                    _scopeNote.Text = _scopeUserCount == 0 ? Tr.T("Config_ScopeNote_NoUser") : Tr.F("Config_ScopeNote_Users", _scopeUserCount);
                    break;
                default:
                    _scopeNote.Text = Tr.T("Config_ScopeNote_All");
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
