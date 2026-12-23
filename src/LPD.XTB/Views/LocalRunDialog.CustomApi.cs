using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using LPD.Core.Localization;
using LPD.Core.Model;
using LPD.Core.Service;
using LPD.XTB.Local;
using Microsoft.Xrm.Sdk;
using Label = System.Windows.Forms.Label;

namespace LPD.XTB.Views
{
    /// <summary>
    /// Custom API tab: the main plugin of a Custom API runs with typed request parameters, or with requests captured
    /// by a temporary step when AllowedCustomProcessingStepType allows it. The real main plugin always runs in
    /// Dataverse as well: the local execution comes in addition.
    /// </summary>
    internal sealed partial class LocalRunDialog
    {
        private readonly ComboBox _api = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        private readonly TextBox _apiTarget = new TextBox { Dock = DockStyle.Fill };
        private readonly Label _apiInfo = new Label { Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(860, 0), Padding = new Padding(0, 4, 0, 6) };
        private readonly DataGridView _apiParameters = new DataGridView
        {
            Dock = DockStyle.Fill,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            BackgroundColor = SystemColors.Window
        };
        private bool _apisLoaded;

        private CustomApiDefinition SelectedApi => _api.SelectedItem as CustomApiDefinition;

        private void BuildCustomApiPage()
        {
            if (_load.PluginTypes.Count == 0) return;

            _apiParameters.Columns.Add(new DataGridViewTextBoxColumn { Name = "Parameter", HeaderText = Tr.T("Local_Col_Parameter"), ReadOnly = true, FillWeight = 25 });
            _apiParameters.Columns.Add(new DataGridViewTextBoxColumn { Name = "Type", HeaderText = Tr.T("Local_Col_Type"), ReadOnly = true, FillWeight = 20 });
            _apiParameters.Columns.Add(new DataGridViewTextBoxColumn { Name = "Required", HeaderText = Tr.T("Local_Col_Required"), ReadOnly = true, FillWeight = 12 });
            _apiParameters.Columns.Add(new DataGridViewTextBoxColumn { Name = "Value", HeaderText = Tr.T("Local_Col_Value"), FillWeight = 43 });

            var form = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Padding = new Padding(0, 0, 0, 6) };
            form.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            form.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            AddRow(form, Tr.T("Local_CustomApi"), _api, null);
            AddRow(form, Tr.T("Local_ApiTarget"), _apiTarget, null);

            var help = new Label { Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(860, 0), Text = Tr.T("Local_ApiHelp"), Padding = new Padding(0, 0, 0, 6) };

            var page = new TabPage(Tr.T("Local_Tab_CustomApi")) { Padding = new Padding(8) };
            page.Controls.Add(_apiParameters);
            page.Controls.Add(_apiInfo);
            page.Controls.Add(form);
            page.Controls.Add(help);
            _tabs.TabPages.Add(page);

            _api.SelectedIndexChanged += (s, e) => ShowApi();
            _tabs.SelectedIndexChanged += async (s, e) =>
            {
                if (_tabs.SelectedTab == page && !_apisLoaded) await LoadApisAsync();
            };
        }

        /// <summary>Custom API definitions whose main plugin is a class of the DLL.</summary>
        private async Task LoadApisAsync()
        {
            _apisLoaded = true;
            List<CustomApiDefinition> apis = null;
            var names = _load.PluginTypes.Select(t => t.FullName).ToList();
            await Busy(async () => apis = await Task.Run(() => new CustomApiCatalog(_service).FindFor(names)));

            _api.Items.Clear();
            foreach (var api in apis ?? new List<CustomApiDefinition>()) _api.Items.Add(api);
            if (_api.Items.Count > 0) _api.SelectedIndex = 0;
            else _apiInfo.Text = Tr.T("Local_NoCustomApi");
            UpdateButtons();
        }

        private void ShowApi()
        {
            var api = SelectedApi;
            _apiParameters.Rows.Clear();
            if (api == null) return;

            _apiTarget.Enabled = api.IsBound;
            if (!api.IsBound) _apiTarget.Text = string.Empty;

            string capture;
            switch (api.StepType)
            {
                case CustomApiStepType.SyncAndAsync: capture = Tr.T("Local_ApiCaptureSync"); break;
                case CustomApiStepType.AsyncOnly: capture = Tr.T("Local_ApiCaptureAsync"); break;
                default: capture = Tr.T("Local_ApiCaptureNone"); break;
            }
            var outputs = api.Responses.Count == 0 ? "-" : string.Join(", ", api.Responses.Select(r => r.UniqueName + " (" + ArgumentValues.Describe(r.TypeName) + ")"));
            _apiInfo.Text = Tr.F("Local_ApiInfo", api.PluginTypeName, api.IsBound ? api.BoundEntity : Tr.T("Local_ApiGlobal"), api.StepType, outputs) + Environment.NewLine + capture;

            foreach (var parameter in api.Requests)
            {
                var index = _apiParameters.Rows.Add(parameter.UniqueName, ArgumentValues.Describe(parameter.TypeName, parameter.EntityName),
                    parameter.IsOptional ? Tr.T("Common_No") : Tr.T("Common_Yes"), string.Empty);
                var row = _apiParameters.Rows[index];
                row.Tag = parameter;
                if (!parameter.CanBeTyped)
                {
                    row.Cells["Value"].ReadOnly = true;
                    row.Cells["Value"].Value = Tr.T("Local_ApiNotTypable");
                    row.DefaultCellStyle.ForeColor = Ui.Muted;
                }
            }
            UpdateButtons();
        }

        private void UpdateCustomApiButtons()
        {
            var api = SelectedApi;
            _run.Enabled = !_busy && api != null;
            _capture.Enabled = !_busy && api != null && api.StepType != CustomApiStepType.None;
        }

        private async Task FinishCustomApiAsync(bool capture)
        {
            _apiParameters.EndEdit();
            var api = SelectedApi;
            if (api == null) return;

            var plan = new LocalRunPlan
            {
                Kind = LocalRunKind.CustomApi,
                TypeName = api.PluginTypeName,
                Title = api.UniqueName + " · " + api.PluginTypeName.Split('.').Last(),
                CustomApiName = api.UniqueName,
                PrimaryEntity = api.IsBound ? api.BoundEntity : null,
                ExpectedOutputs = api.Responses.Select(r => new LocalRunOutput { Name = r.UniqueName, TypeName = r.TypeName }).ToList()
            };

            try
            {
                if (capture)
                {
                    StepDefinition step = null;
                    var fidelity = FidelityMode.Comfortable;
                    await Busy(async () => step = await Task.Run(() => CustomApiPreparation.CaptureStep(_service, api, plan, out fidelity)));
                    if (step == null) return;
                    Choice = new LocalRunChoice { Plan = plan, Capture = true, CaptureSteps = { step }, CaptureFidelity = fidelity };
                }
                else
                {
                    var values = _apiParameters.Rows.Cast<DataGridViewRow>()
                        .Where(r => r.Tag is CustomApiParameter p && p.CanBeTyped)
                        .ToDictionary(r => ((CustomApiParameter)r.Tag).UniqueName, r => Convert.ToString(r.Cells["Value"].Value));
                    var target = api.IsBound && _apiTarget.Text.Trim().Length > 0
                        ? (EntityReference)ArgumentValues.Parse(_apiTarget.Text, ArgumentValues.ReferenceType, api.BoundEntity)
                        : null;
                    Choice = new LocalRunChoice
                    {
                        Plan = plan,
                        Context = CustomApiPreparation.CreateContext(api, values, target, _environment.UserId, _environment.OrganizationId, _environment.FriendlyName)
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
