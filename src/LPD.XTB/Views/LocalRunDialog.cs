using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using LPD.Core.Localization;
using LPD.Core.Model;
using LPD.Core.Pipe;
using LPD.Core.Service;
using LPD.XTB.Local;
using LPD.XTB.Session;
using Microsoft.Xrm.Sdk;
using Xrm.Workflow.Core.Model;
using Label = System.Windows.Forms.Label;

namespace LPD.XTB.Views
{
    /// <summary>
    /// "Local execution": runs a custom workflow activity (or a Custom API main plugin) on demand, with its inputs
    /// computed from the workflow and a real record, or captures the workflow trigger with a temporary step.
    /// </summary>
    internal sealed partial class LocalRunDialog : ToolDialog
    {
        private readonly IOrganizationService _service;
        private readonly LoadResult _load;
        private readonly EnvironmentInfo _environment;
        private readonly TabControl _tabs = new TabControl { Dock = DockStyle.Fill };

        // Workflow activity
        private readonly ComboBox _activity = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        private readonly ComboBox _workflow = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        private readonly ComboBox _step = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        private readonly TextBox _record = new TextBox { Dock = DockStyle.Fill };
        private readonly DataGridView _arguments;
        private readonly Label _note = new Label { Dock = DockStyle.Bottom, AutoSize = true, MaximumSize = new Size(860, 0), ForeColor = Ui.Muted, Padding = new Padding(0, 4, 0, 0) };
        private readonly Button _run = new Button { Text = Tr.T("Local_Run"), AutoSize = true, MinimumSize = new Size(110, 0) };
        private readonly Button _capture = new Button { Text = Tr.T("Local_Capture"), AutoSize = true, MinimumSize = new Size(110, 0) };
        private List<ArgumentRow> _rows = new List<ArgumentRow>();
        private readonly Dictionary<string, string> _manual = new Dictionary<string, string>(StringComparer.Ordinal);
        private bool _busy;

        public LocalRunDialog(IOrganizationService service, LoadResult load, EnvironmentInfo environment)
            : base(Tr.T("Local_Title"), new Size(920, 640))
        {
            _service = service;
            _load = load;
            _environment = environment;
            MaximizeBox = true;

            _arguments = new DataGridView
            {
                Dock = DockStyle.Fill,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                RowHeadersVisible = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                SelectionMode = DataGridViewSelectionMode.CellSelect,
                BackgroundColor = SystemColors.Window
            };
            _arguments.Columns.Add(new DataGridViewTextBoxColumn { Name = "Argument", HeaderText = Tr.T("Local_Col_Argument"), ReadOnly = true, FillWeight = 18 });
            _arguments.Columns.Add(new DataGridViewTextBoxColumn { Name = "Type", HeaderText = Tr.T("Local_Col_Type"), ReadOnly = true, FillWeight = 14 });
            _arguments.Columns.Add(new DataGridViewTextBoxColumn { Name = "Expression", HeaderText = Tr.T("Local_Col_Expression"), ReadOnly = true, FillWeight = 24 });
            _arguments.Columns.Add(new DataGridViewTextBoxColumn { Name = "Value", HeaderText = Tr.T("Local_Col_Value"), FillWeight = 28 });
            _arguments.Columns.Add(new DataGridViewTextBoxColumn { Name = "Origin", HeaderText = Tr.T("Local_Col_Origin"), ReadOnly = true, FillWeight = 16 });
            _arguments.CellEndEdit += OnValueEdited;

            _tabs.TabPages.Add(BuildActivityPage());
            BuildCustomApiPage();
            Controls.Add(_tabs);

            var close = DialogButton(Tr.T("Common_Cancel"), DialogResult.Cancel);
            AddButtons(close, _capture, _run);
            CancelButton = close;
            _run.Click += (s, e) => Finish(capture: false);
            _capture.Click += (s, e) => Finish(capture: true);

            _activity.Items.AddRange(load.ActivityTypes.Cast<object>().ToArray());
            _activity.SelectedIndexChanged += async (s, e) => await LoadWorkflowsAsync();
            _workflow.SelectedIndexChanged += (s, e) => ShowSteps();
            _step.SelectedIndexChanged += (s, e) => ShowArguments(null);
            _tabs.SelectedIndexChanged += (s, e) => UpdateButtons();

            Shown += (s, e) =>
            {
                if (_activity.Items.Count > 0) _activity.SelectedIndex = 0;
                else if (_tabs.TabPages.Count > 1) _tabs.SelectedIndex = 1;
                UpdateButtons();
            };
        }

        public LocalRunChoice Choice { get; private set; }

        private TabPage BuildActivityPage()
        {
            var compute = new Button { Text = Tr.T("Local_Compute"), AutoSize = true };
            compute.Click += async (s, e) => await ComputeAsync();
            _record.KeyDown += async (s, e) =>
            {
                if (e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;
                await ComputeAsync();
            };

            var form = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Padding = new Padding(0, 0, 0, 6) };
            form.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            form.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            AddRow(form, Tr.T("Local_Activity"), _activity, null);
            AddRow(form, Tr.T("Local_Workflow"), _workflow, null);
            AddRow(form, Tr.T("Local_Step"), _step, null);
            AddRow(form, Tr.T("Local_Record"), _record, compute);

            var help = new Label { Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(860, 0), Text = Tr.T("Local_ActivityHelp"), Padding = new Padding(0, 0, 0, 6) };

            var page = new TabPage(Tr.T("Local_Tab_Activity")) { Padding = new Padding(8) };
            page.Controls.Add(_arguments);
            page.Controls.Add(_note);
            page.Controls.Add(form);
            page.Controls.Add(help);
            return page;
        }

        private static void AddRow(TableLayoutPanel form, string label, Control control, Control extra)
        {
            var row = form.RowCount++;
            form.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 6, 6, 0) }, 0, row);
            form.Controls.Add(control, 1, row);
            if (extra != null) form.Controls.Add(extra, 2, row);
        }

        private ActivityTypeInfo SelectedActivity => _activity.SelectedItem as ActivityTypeInfo;
        private WorkflowDefinition SelectedWorkflow => (_workflow.SelectedItem as WorkflowItem)?.Workflow;
        private CustomActivityStep SelectedStep => (_step.SelectedItem as StepItem)?.Step;

        private sealed class WorkflowItem
        {
            public WorkflowDefinition Workflow;
            public override string ToString() => Workflow?.ToString() ?? Tr.T("Local_NoWorkflow");
        }

        private sealed class StepItem
        {
            public CustomActivityStep Step;
            public override string ToString() => Step.Id + (string.IsNullOrEmpty(Step.Description) ? string.Empty : " · " + Step.Description);
        }

        /// <summary>Workflows that use the activity (the XAML names its class), plus "no workflow: typed inputs".</summary>
        private async Task LoadWorkflowsAsync()
        {
            var activity = SelectedActivity;
            _workflow.Items.Clear();
            _step.Items.Clear();
            _manual.Clear();
            if (activity == null) return;

            List<WorkflowDefinition> workflows = null;
            await Busy(async () => workflows = await Task.Run(() => new WorkflowCatalog(_service).FindUsing(activity.FullName)));
            if (activity != SelectedActivity) return;

            foreach (var workflow in workflows ?? new List<WorkflowDefinition>()) _workflow.Items.Add(new WorkflowItem { Workflow = workflow });
            _workflow.Items.Add(new WorkflowItem());
            _workflow.SelectedIndex = 0;
            _note.Text = workflows == null || workflows.Count == 0 ? Tr.T("Local_NoWorkflowFound") : string.Empty;
        }

        private void ShowSteps()
        {
            _step.Items.Clear();
            var workflow = SelectedWorkflow;
            if (workflow != null)
            {
                foreach (var step in workflow.StepsCalling(SelectedActivity.FullName)) _step.Items.Add(new StepItem { Step = step });
            }
            _step.Enabled = _step.Items.Count > 1;
            if (_step.Items.Count > 0) _step.SelectedIndex = 0;
            else ShowArguments(null);
            if (workflow != null) _note.Text = ActivityRunPreparation.CanCapture(workflow) ? string.Empty : Tr.T("Local_NoTrigger");
            UpdateButtons();
        }

        /// <summary>Reads the record and computes the inputs (fixed values, values of the record, typed values kept).</summary>
        private async Task ComputeAsync()
        {
            var activity = SelectedActivity;
            if (activity == null) return;

            EntityReference record;
            try
            {
                record = ParseRecord();
            }
            catch (FormatException ex)
            {
                ToolMessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (record == null) return;

            var step = SelectedStep;
            List<ArgumentRow> rows = null;
            await Busy(async () => rows = await Task.Run(() => ActivityInputs.Compute(activity, step, new RecordValueSource(_service, record), _manual)));
            if (rows != null) ShowArguments(rows);
        }

        private EntityReference ParseRecord()
        {
            var text = _record.Text.Trim();
            if (text.Length == 0)
            {
                if (SelectedWorkflow == null && SelectedActivity.Arguments.All(a => !a.IsInput)) return null;
                throw new FormatException(Tr.T("Local_RecordRequired"));
            }
            return (EntityReference)ArgumentValues.Parse(text, ArgumentValues.ReferenceType, SelectedWorkflow?.PrimaryEntity);
        }

        private void ShowArguments(List<ArgumentRow> rows)
        {
            var activity = SelectedActivity;
            _rows = rows ?? (activity == null ? new List<ArgumentRow>() : ActivityInputs.Compute(activity, SelectedStep, null, _manual));
            _arguments.Rows.Clear();
            foreach (var row in _rows)
            {
                var index = _arguments.Rows.Add(row.Argument.Label ?? row.Argument.Name, ArgumentValues.Describe(row.Argument.TypeName, row.Argument.ReferenceTarget),
                    row.Expression, row.Text, OriginText(row));
                var gridRow = _arguments.Rows[index];
                gridRow.Tag = row;
                if (row.Origin == ArgumentOrigin.InputRequired) gridRow.DefaultCellStyle.BackColor = Ui.WarningBack;
                if (row.Origin == ArgumentOrigin.Manual) gridRow.DefaultCellStyle.BackColor = Ui.InfoBack;
                gridRow.Cells["Origin"].ToolTipText = row.Message ?? string.Empty;
                gridRow.Cells["Argument"].ToolTipText = row.Argument.Name + (row.Argument.IsRequired ? " · " + Tr.T("Local_Required") : string.Empty);
            }
            UpdateButtons();
        }

        private static string OriginText(ArgumentRow row)
        {
            switch (row.Origin)
            {
                case ArgumentOrigin.Fixed: return Tr.T("Local_Origin_Fixed");
                case ArgumentOrigin.Dynamic: return Tr.T("Local_Origin_Dynamic");
                case ArgumentOrigin.InputRequired: return Tr.T("Local_Origin_InputRequired");
                case ArgumentOrigin.Manual: return Tr.T("Local_Origin_Manual");
                default: return string.IsNullOrEmpty(row.Argument.DefaultValue) ? Tr.T("Local_Origin_NotSet") : Tr.T("Local_Origin_Default");
            }
        }

        /// <summary>A typed value is kept for this activity, and applied again to each captured record.</summary>
        private void OnValueEdited(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0 || !(_arguments.Rows[e.RowIndex].Tag is ArgumentRow row)) return;
            var text = Convert.ToString(_arguments.Rows[e.RowIndex].Cells["Value"].Value) ?? string.Empty;
            if (text == row.Text) return;

            row.Text = text;
            row.Origin = ArgumentOrigin.Manual;
            _manual[row.Argument.Name] = text;
            _arguments.Rows[e.RowIndex].Cells["Origin"].Value = OriginText(row);
            _arguments.Rows[e.RowIndex].DefaultCellStyle.BackColor = Ui.InfoBack;
        }

        private void UpdateButtons()
        {
            if (_tabs.SelectedIndex == 0)
            {
                _run.Enabled = !_busy && SelectedActivity != null;
                var workflow = SelectedWorkflow;
                _capture.Enabled = !_busy && ActivityRunPreparation.CanCapture(workflow);
            }
            else
            {
                UpdateCustomApiButtons();
            }
        }

        private async Task Busy(Func<Task> work)
        {
            _busy = true;
            UseWaitCursor = true;
            _tabs.Enabled = false;
            UpdateButtons();
            try
            {
                await work();
            }
            catch (Exception ex)
            {
                ToolMessageBox.Show(this, ex.GetBaseException().Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _busy = false;
                UseWaitCursor = false;
                _tabs.Enabled = true;
                UpdateButtons();
            }
        }

        private async void Finish(bool capture)
        {
            if (_tabs.SelectedIndex != 0)
            {
                await FinishCustomApiAsync(capture);
                return;
            }

            _arguments.EndEdit();
            var activity = SelectedActivity;
            var workflow = SelectedWorkflow;
            if (activity == null) return;

            var plan = new LocalRunPlan
            {
                Kind = LocalRunKind.WorkflowActivity,
                TypeName = activity.FullName,
                Title = activity.FullName.Split('.').Last() + (workflow == null ? string.Empty : " · " + workflow.Name),
                WorkflowId = workflow?.Id ?? Guid.Empty,
                WorkflowName = workflow?.Name,
                WorkflowStepId = SelectedStep?.Id,
                WorkflowMode = workflow?.Mode ?? 0,
                StageName = workflow?.Mode == 1 ? "PostOperation" : string.Empty,
                WorkflowXaml = workflow?.Xaml,
                PrimaryEntity = workflow?.PrimaryEntity,
                ManualValues = new Dictionary<string, string>(_manual, StringComparer.Ordinal)
            };

            try
            {
                if (capture)
                {
                    List<StepDefinition> steps = null;
                    await Busy(async () => steps = await Task.Run(() => ActivityRunPreparation.CaptureSteps(_service, workflow, plan)));
                    if (steps == null) return;
                    Choice = new LocalRunChoice { Plan = plan, Capture = true, CaptureSteps = steps };
                }
                else
                {
                    var record = ParseRecord();
                    if (record != null && _rows.All(r => r.Origin != ArgumentOrigin.Dynamic && r.Origin != ArgumentOrigin.Fixed) && workflow != null)
                    {
                        // Inputs never computed for this record: do it now, so the run uses its values.
                        await ComputeAsync();
                    }
                    plan.InputsXml = ActivityInputs.Serialize(_rows);
                    var definition = workflow ?? new WorkflowDefinition { Id = Guid.Empty, Name = activity.FullName, PrimaryEntity = record?.LogicalName };
                    var target = record ?? new EntityReference("none", Guid.Empty);
                    Choice = new LocalRunChoice
                    {
                        Plan = plan,
                        Context = WorkflowContextFactory.Create(definition, target, _environment.UserId, _environment.OrganizationId, _environment.FriendlyName)
                    };
                }
            }
            catch (FormatException ex)
            {
                ToolMessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
