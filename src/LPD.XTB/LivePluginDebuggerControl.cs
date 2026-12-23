using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using LPD.Core.Capture;
using LPD.Core.Filtering;
using LPD.Core.Localization;
using LPD.Core.Model;
using LPD.Core.Pipe;
using LPD.Core.Registration;
using LPD.Core.Relay;
using LPD.Core.Serialization;
using LPD.Core.Session;
using LPD.Listener.Tunnels;
using LPD.XTB.Local;
using LPD.XTB.Session;
using LPD.XTB.Views;
using McTools.Xrm.Connection;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Label = System.Windows.Forms.Label;
using Microsoft.Xrm.Sdk.Organization;
using Microsoft.Xrm.Sdk.Query;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;

namespace LPD.XTB
{
    /// <summary>
    /// Main screen (specification, section 13): configuration on the left, execution feed in the center,
    /// details on the right, session status at the bottom.
    /// </summary>
    public sealed class LivePluginDebuggerControl : PluginControlBase, IGitHubPlugin, IHelpPlugin, IMessageBusHost
    {
        private const string PipelineInspectorToolName = "Event Pipeline Inspector";
        private const string ToolLibraryUrl = "https://www.xrmtoolbox.com/plugins/";

        private readonly ToolSettings _settings;
        private CaptureStore _captures;
        private bool _captureSettingsPending;
        private int _appliedPurgeDays;
        private readonly SessionRegistry _registry;
        private readonly PluginHostClient _host;
        private readonly ExecutionEngine _engine;
        private readonly SemaphoreSlim _hostLock = new SemaphoreSlim(1, 1);

        private ToolStripComboBox _assemblyCombo;
        private ToolStripButton _start;
        private ToolStripButton _stop;
        private ToolStripButton _localRun;
        private ToolStripSplitButton _reload;
        private ToolStripMenuItem _killHost;
        private ToolStripButton _attach;
        private ConfigurationPanel _configuration;
        private ExecutionFeed _feed;
        private ExecutionDetail _detail;
        private Panel _banner;
        private Panel _writesWarning;
        private bool _allowRealWrites;
        private readonly HashSet<string> _treatedAsRead = new HashSet<string>(StringComparer.Ordinal);
        private Label _bannerText;
        private Button _bannerAction;
        private Button _bannerClose;
        private Action _bannerCallback;
        private ToolStripStatusLabel _statusSession;
        private ToolStripStatusLabel _statusTunnel;
        private ToolStripStatusLabel _statusMode;
        private TunnelKind _sessionMode;
        private TunnelKind? _modeOverride;
        private IList<SelectedStep> _lastSelected;
        private bool _cleanupOpen;
        private ToolStripStatusLabel _statusHost;
        private ToolStripStatusLabel _statusEnvironment;
        private ToolStripStatusLabel _statusOrphans;

        private EnvironmentInfo _environment;
        private OrganizationExecutor _executor;
        private DebugSession _session;
        private string _assemblyPath;
        private LoadResult _load;
        private List<StepDefinition> _steps = new List<StepDefinition>();
        private FileSystemWatcher _watcher;
        private System.Windows.Forms.Timer _rebuildTimer;
        private bool _closing;
        private Guid? _heldBannerRecord;

        public LivePluginDebuggerControl()
        {
            _settings = ToolSettings.Load();
            Tr.SetLanguage(_settings.Language); // before the UI is built: a language change takes effect when the tool is reopened
            _captures = new CaptureStore(_settings.EffectiveCaptureFolder);
            _registry = new SessionRegistry(ToolSettings.SessionsFolder);

            // The host loads the Dataverse SDK provided by XrmToolBox (not bundled with the tool).
            _host = new PluginHostClient(FindHostExecutable(), Path.GetDirectoryName(typeof(IOrganizationService).Assembly.Location));
            _host.Exited += (s, e) => this.InvokeIfNeeded(OnHostExited);
            _host.SymbolsDirectory = _settings.SymbolsFolder;

            _engine = new ExecutionEngine(_host, _captures)
            {
                EnsureHostReady = EnsureHostReadyAsync,
                OnUnrecordedCall = AskUnrecordedCall
            };
            _engine.ExecutionUpdated += r => this.InvokeIfNeeded(() => OnExecutionUpdated(r));
            _engine.TraceAdded += (r, t) => this.InvokeIfNeeded(() => _detail.MarkDirty(r));
            _engine.CallAdded += (r, c) => this.InvokeIfNeeded(() => _detail.MarkDirty(r));
            _engine.NotificationNotSent += r => this.InvokeIfNeeded(() =>
                ShowBanner(Tr.F("Control_NotificationNotSent", r.MessageName, r.EntityName, r.PluginTypeName), BannerKind.Warning));
            _engine.SaveFailed += (r, ex) =>
            {
                LogError($"Capture not saved ({r.MessageName} {r.EntityName}, {r.Source}): {ex}");
                this.InvokeIfNeeded(() => ShowBanner(Tr.F("Control_CaptureNotSaved", ex.Message), BannerKind.Warning));
            };

            BuildUi();
            _configuration.ScopeMode = _settings.DefaultScope;
            ApplyOptionsToUi();
            UpdateState();

            Load += OnLoad;
        }

        // IGitHubPlugin / IHelpPlugin
        public string RepositoryName => "LivePluginDebugger";
        public string UserName => "HamzaBARRAK";
        public string HelpUrl => "https://github.com/HamzaBARRAK/LivePluginDebugger#readme";

        // IMessageBusHost
        public event EventHandler<MessageBusEventArgs> OnOutgoingMessage;

        public void OnIncomingMessage(MessageBusEventArgs message)
        {
            // Another tool can send the path of a DLL to debug.
            if (message.TargetArgument is string path && File.Exists(path)) LoadAssembly(path);
        }

        #region User interface

        private void BuildUi()
        {
            SuspendLayout();
            Dock = DockStyle.Fill;

            var toolbar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, ImageScalingSize = new Size(16, 16) };
            toolbar.Items.Add(new ToolStripLabel("DLL"));
            _assemblyCombo = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320, ToolTipText = Tr.T("Control_RecentDllsTip") };
            _assemblyCombo.ComboBox.DisplayMember = "Display";
            _assemblyCombo.SelectedIndexChanged += (s, e) =>
            {
                if (_assemblyCombo.SelectedItem is RecentItem item && !string.Equals(item.Path, _assemblyPath, StringComparison.OrdinalIgnoreCase)) LoadAssembly(item.Path);
            };
            toolbar.Items.Add(_assemblyCombo);
            toolbar.Items.Add(new ToolStripButton(Tr.T("Control_Browse"), null, (s, e) => BrowseAssembly()));
            toolbar.Items.Add(new ToolStripSeparator());

            _start = new ToolStripButton(Tr.T("Control_Start"), null, (s, e) => StartSession()) { Font = new Font(toolbar.Font, FontStyle.Bold), ForeColor = Color.FromArgb(22, 120, 46) };
            _stop = new ToolStripButton(Tr.T("Control_Stop"), null, (s, e) => StopSession()) { Font = new Font(toolbar.Font, FontStyle.Bold), ForeColor = Color.FromArgb(180, 30, 30) };
            toolbar.Items.Add(_start);
            toolbar.Items.Add(_stop);
            _localRun = new ToolStripButton(Tr.T("Control_LocalRun"), null, (s, e) => OpenLocalRun()) { ToolTipText = Tr.T("Control_LocalRunTip") };
            toolbar.Items.Add(_localRun);
            toolbar.Items.Add(new ToolStripSeparator());

            _reload = new ToolStripSplitButton(Tr.T("Control_Reload")) { ToolTipText = Tr.T("Control_ReloadTip") };
            _reload.ButtonClick += (s, e) => ReloadAssembly();
            _killHost = new ToolStripMenuItem(Tr.T("Control_KillHost"), null, (s, e) => KillHost());
            _reload.DropDownItems.Add(_killHost);
            _reload.DropDownOpening += (s, e) => _killHost.Enabled = _host.IsRunning;
            _attach = new ToolStripButton(Tr.T("Control_AttachVs"), null, (s, e) => AttachVisualStudio()) { ToolTipText = Tr.T("Control_AttachVsTip") };
            toolbar.Items.Add(_reload);
            toolbar.Items.Add(_attach);
            toolbar.Items.Add(new ToolStripSeparator());

            var captures = new ToolStripDropDownButton(Tr.T("Control_Captures"));
            captures.DropDownItems.Add(Tr.T("Control_OpenCaptureFile"), null, (s, e) => ImportCapture());
            captures.DropDownItems.Add(Tr.T("Control_ShowSavedCaptures"), null, (s, e) => ShowSavedCaptures());
            captures.DropDownItems.Add(Tr.T("Control_OpenCapturesFolder"), null, (s, e) => OpenFolder(_captures.Folder));
            captures.DropDownItems.Add(new ToolStripSeparator());
            captures.DropDownItems.Add(Tr.T("Control_ClearExecutions"), null, (s, e) => _feed.Clear());
            captures.DropDownItems.Add(Tr.T("Control_DeleteAllCaptures"), null, (s, e) => DeleteAllCaptures());
            toolbar.Items.Add(captures);

            toolbar.Items.Add(new ToolStripButton(Tr.T("Control_CleanUp"), null, (s, e) => FindOrphans(true)) { ToolTipText = Tr.T("Control_CleanUpTip") });
            toolbar.Items.Add(new ToolStripButton(Tr.T("Control_Settings"), null, (s, e) => ShowSettings()));
            toolbar.Items.Add(new ToolStripButton(Tr.T("Control_Help"), null, (s, e) => OpenUrl(HelpUrl)) { Alignment = ToolStripItemAlignment.Right });
            toolbar.Items.Add(new ToolStripButton("ⓘ " + Tr.T("Control_Limits"), null, (s, e) => ShowLimits())
            {
                Alignment = ToolStripItemAlignment.Right,
                ToolTipText = Tr.T("Control_LimitsTip")
            });

            _banner = new Panel { Dock = DockStyle.Top, Height = 30, Visible = false, Padding = new Padding(6, 4, 6, 4) };
            _bannerText = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
            _bannerAction = new Button { Dock = DockStyle.Right, AutoSize = true, Visible = false };
            _bannerAction.Click += (s, e) => _bannerCallback?.Invoke();
            _bannerClose = new Button { Text = "✕", Dock = DockStyle.Right, Width = 28, FlatStyle = FlatStyle.Flat };
            _bannerClose.FlatAppearance.BorderSize = 0;
            _bannerClose.Click += (s, e) => _banner.Visible = false;
            _banner.Controls.Add(_bannerText);
            _banner.Controls.Add(_bannerAction);
            _banner.Controls.Add(_bannerClose);

            // Real writes allowed: visible for as long as the option is on (never saved).
            _writesWarning = new Panel { Dock = DockStyle.Top, Height = 30, Visible = false, Padding = new Padding(6, 4, 6, 4), BackColor = Color.FromArgb(255, 200, 120) };
            var writesText = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, Text = Tr.T("Control_RealWritesWarning"), Font = new Font(Font, FontStyle.Bold) };
            var writesBlock = new Button { Dock = DockStyle.Right, AutoSize = true, Text = Tr.T("Control_BlockWritesAgain") };
            writesBlock.Click += (s, e) => SetAllowRealWrites(false);
            _writesWarning.Controls.Add(writesText);
            _writesWarning.Controls.Add(writesBlock);

            _configuration = new ConfigurationPanel();
            _configuration.SelectionChanged += (s, e) => UpdateState();
            _configuration.ScopeChanged += (s, e) => ApplyScope();
            _configuration.UsersRequested += (s, e) => PickUsers();
            _configuration.OptionsChanged += (s, e) => ApplyOptions();

            _feed = new ExecutionFeed();
            _feed.SelectedRecordChanged += (s, record) => _detail.Show(record);
            _feed.RespondNowRequested += (s, record) => RespondNow(record);

            _detail = new ExecutionDetail();
            _detail.RespondNowRequested += (s, record) => RespondNow(record);
            _detail.ReplayRequested += (s, mode) => Replay(_detail.Record, mode);
            _detail.ExportRequested += (s, e) => ExportCapture(_detail.Record);
            _detail.PipelineInspectorRequested += (s, e) => OpenPipelineInspector(_detail.Record);
            _detail.IsTreatedAsRead = message => _treatedAsRead.Contains(message);
            _detail.TreatAsReadRequested += TreatAsRead;

            var right = new SplitContainer { Dock = DockStyle.Fill, SplitterDistance = 300 };
            right.Panel1.Controls.Add(_feed);
            right.Panel2.Controls.Add(_detail);
            var main = new SplitContainer { Dock = DockStyle.Fill, SplitterDistance = 340, FixedPanel = FixedPanel.Panel1 };
            main.Panel1.Controls.Add(_configuration);
            main.Panel2.Controls.Add(right);
            // Proportions set once the actual size is known (on load, the tab does not have its width yet):
            // configuration about 360 px, details wide enough for their tabs, feed in between.
            var laidOut = false;
            void ApplyInitialLayout()
            {
                if (laidOut || Width < 900) return;
                laidOut = true;
                main.SplitterDistance = Math.Min(380, Math.Max(320, Width / 4));
                var available = right.Width - right.SplitterWidth;
                right.SplitterDistance = Math.Max(320, available - Math.Max(560, available * 45 / 100));
            }
            Load += (s, e) => ApplyInitialLayout();
            Resize += (s, e) => ApplyInitialLayout();

            var status = new StatusStrip();
            _statusSession = new ToolStripStatusLabel { Spring = false };
            _statusTunnel = new ToolStripStatusLabel { IsLink = true };
            _statusTunnel.Click += (s, e) =>
            {
                if (_session?.PublicUrl != null) Clipboard.SetText(_session.PublicUrl.ToString());
            };
            _statusHost = new ToolStripStatusLabel { ForeColor = Ui.Muted };
            _statusEnvironment = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleRight };
            _statusOrphans = new ToolStripStatusLabel { IsLink = true };
            _statusOrphans.Click += (s, e) => FindOrphans(true);
            _statusMode = new ToolStripStatusLabel { ToolTipText = Tr.T("Mode_StatusTip"), IsLink = true };
            _statusMode.Click += (s, e) => ShowModeMenu();
            status.Items.AddRange(new ToolStripItem[] { _statusSession, _statusMode, _statusTunnel, _statusHost, _statusEnvironment, _statusOrphans });

            Controls.Add(main);
            Controls.Add(_writesWarning);
            Controls.Add(_banner);
            Controls.Add(toolbar);
            Controls.Add(status);
            ResumeLayout();
        }

        /// <summary>
        /// Options that can be changed at any time (panel and settings). The scope is not one of them:
        /// the default scope only applies to a new session.
        /// </summary>
        private void ApplyOptionsToUi()
        {
            _configuration.AllowRealWrites = _allowRealWrites;
            _configuration.BreakAtStart = _settings.BreakAtStart;
            _configuration.SimulateStage = _settings.SimulateStage;
            ApplyOptions();
        }

        private void UpdateState()
        {
            var active = _session?.IsActive == true;
            var selected = _configuration.GetSelectedSteps();

            _start.Enabled = !active && _load?.Success == true && selected.Count > 0;
            _localRun.Enabled = !active && _load?.Success == true && (_load.ActivityTypes?.Count > 0 || _load.PluginTypes.Count > 0);
            _stop.Enabled = active;
            _reload.Enabled = !string.IsNullOrEmpty(_assemblyPath);
            _killHost.Enabled = _host.IsRunning;
            _attach.Enabled = _host.IsRunning;
            _assemblyCombo.Enabled = !active;
            _configuration.Locked = active;

            if (active)
            {
                // One line per original step: in relay mode the faithful setting uses two twins for one step.
                var steps = _session.Twins.GroupBy(t => t.Original.Id)
                    .Select(g => g.Any(t => t.RelayKind != RelayTwinKind.Plain || t.Plan.Fidelity == FidelityMode.Faithful) ? FidelityMode.Faithful : FidelityMode.Comfortable)
                    .ToList();
                var fidelity = steps.All(f => f == FidelityMode.Comfortable) ? Tr.T("Control_FidelityComfortable")
                    : steps.All(f => f == FidelityMode.Faithful) ? Tr.T("Control_FidelityFaithful") : Tr.T("Control_FidelityMixed");
                _statusSession.Text = Tr.F("Control_StatusSessionActive", steps.Count, fidelity, _session.Scope.Describe());
                _statusSession.ForeColor = Color.FromArgb(22, 120, 46);
                // Relay: no tunnel URL (the mode label already says "Dataverse relay").
                _statusTunnel.Text = _session.IsRelay ? string.Empty : _session.PublicUrl?.ToString() ?? string.Empty;
                _statusTunnel.ToolTipText = Tr.T("Control_TunnelCopyTip");
            }
            else
            {
                _statusSession.Text = _load?.Success == true ? Tr.F("Control_StatusNoSessionSelected", selected.Count) : Tr.T("Control_StatusNoSessionLoadDll");
                _statusSession.ForeColor = Ui.Muted;
                _statusTunnel.Text = string.Empty;
            }

            // Connection mode, always shown: the one of the running session, otherwise the one the next session will use.
            var mode = active ? (_session.IsRelay ? TunnelKind.DataverseRelay : _sessionMode) : _environment == null ? _settings.TunnelType : ConnectionModes.Effective(_settings, _environment.OrganizationUrl);
            _statusMode.Text = ConnectionModes.Describe(mode, _environment != null && mode == TunnelKind.DataverseRelay && ConnectionModes.IsRemembered(_settings, _environment.OrganizationUrl));
            _configuration.RelayOutsideTransaction = _settings.RelayCaptureFailuresAtOriginalStage;
            _configuration.RelayMode = mode == TunnelKind.DataverseRelay;

            _statusHost.Text = _host.IsRunning ? Tr.F("Control_StatusHostPid", _host.ProcessId) : string.Empty;

            if (_environment == null)
            {
                _statusEnvironment.Text = Tr.T("Control_NotConnected");
                _statusEnvironment.BackColor = Color.Transparent;
                _statusEnvironment.ForeColor = Ui.Muted;
            }
            else
            {
                _statusEnvironment.Text = $"{_environment.FriendlyName} · {(_environment.IsProduction ? Tr.T("Control_Production") : _environment.EnvironmentType)}";
                _statusEnvironment.BackColor = _environment.IsProduction ? Color.FromArgb(180, 30, 30) : Color.Transparent;
                _statusEnvironment.ForeColor = _environment.IsProduction ? Color.White : SystemColors.ControlText;
            }
        }

        private enum BannerKind
        {
            Info,
            Warning,
            Error
        }

        /// <summary>
        /// Status banner. An ongoing problem (<paramref name="sticky"/>: host stopped, listener or tunnel error)
        /// does not close: it stays until the next banner (back to normal, session stopped…).
        /// </summary>
        private void ShowBanner(string text, BannerKind kind, string actionText = null, Action action = null, bool sticky = false)
        {
            _bannerClose.Visible = !sticky;
            _bannerText.Text = text;
            _banner.BackColor = kind == BannerKind.Error ? Ui.ErrorBack : kind == BannerKind.Warning ? Ui.WarningBack : Ui.InfoBack;
            _bannerCallback = action;
            _bannerAction.Text = actionText ?? string.Empty;
            _bannerAction.Visible = action != null;
            _banner.Visible = true;
        }

        private void HideBanner()
        {
            _banner.Visible = false;
            _bannerClose.Visible = true;
        }

        #endregion

        #region Connection

        private void OnLoad(object sender, EventArgs e)
        {
            PurgeCaptures();

            if (Service != null) OnConnected();

            // Data warning on the tool's first launch (specification, section 16), shown only once.
            if (!_settings.DataWarningAcknowledged) BeginInvoke(new Action(ShowDataWarningOnce));
        }

        private void ShowDataWarningOnce()
        {
            if (_settings.DataWarningAcknowledged || IsDisposed) return;
            _settings.DataWarningAcknowledged = true;
            TrySaveSettings();
            ToolMessageBox.Show(this, Tr.T("Control_DataWarningFirstLaunch"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        public override void UpdateConnection(IOrganizationService newService, ConnectionDetail detail, string actionName, object parameter)
        {
            // The session is tied to the environment: stop it (and clean up) before switching connections.
            if (_session?.IsActive == true)
            {
                ToolMessageBox.Show(this, Tr.T("Control_ConnectionChanging"),
                    ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                StopSessionBlocking();
            }

            base.UpdateConnection(newService, detail, actionName, parameter);
            OnConnected();
        }

        private void OnConnected()
        {
            // Write choices are tied to the environment: a new connection starts with writes blocked again.
            ResetWriteChoices();
            _environment = null;
            _executor?.Dispose();
            _executor = null;
            _engine.Executor = null;
            UpdateState();
            if (Service == null) return;

            var service = Service;
            var detail = ConnectionDetail;

            WorkAsync(new WorkAsyncInfo
            {
                Message = Tr.T("Control_ReadingEnvironment"),
                Work = (worker, args) => args.Result = ReadEnvironment(service, detail),
                PostWorkCallBack = args =>
                {
                    if (args.Error != null)
                    {
                        ShowBanner(Tr.F("Control_EnvironmentReadFailed", args.Error.Message), BannerKind.Error);
                        return;
                    }

                    _environment = (EnvironmentInfo)args.Result;
                    _executor = new OrganizationExecutor(service, detail?.ServiceClient, _environment.UserId);
                    _engine.Executor = _executor;
                    ApplyOptions();
                    ApplyScope();
                    RefreshRecentAssemblies();
                    UpdateState();

                    FindOrphans(false);
                    if (!string.IsNullOrEmpty(_assemblyPath) && _load?.Success == true)
                    {
                        // DLL loaded before connecting: remembered for this environment, then its steps are looked up.
                        HideBanner();
                        _settings.Remember(_environment.OrganizationUrl, _assemblyPath);
                        TrySaveSettings();
                        RefreshRecentAssemblies();
                        DiscoverSteps();
                    }
                }
            });
        }

        private static EnvironmentInfo ReadEnvironment(IOrganizationService service, ConnectionDetail detail)
        {
            var who = (WhoAmIResponse)service.Execute(new WhoAmIRequest());
            var user = service.Retrieve("systemuser", who.UserId, new ColumnSet("fullname", "domainname", "internalemailaddress"));

            var info = new EnvironmentInfo
            {
                UserId = who.UserId,
                OrganizationId = who.OrganizationId,
                UserName = user.GetAttributeValue<string>("internalemailaddress") ?? user.GetAttributeValue<string>("domainname") ?? user.GetAttributeValue<string>("fullname"),
                OrganizationUrl = (detail?.WebApplicationUrl ?? detail?.OriginalUrl ?? string.Empty).TrimEnd('/'),
                FriendlyName = detail?.OrganizationFriendlyName ?? detail?.ConnectionName,
                EnvironmentType = Tr.T("Control_UnknownType")
            };

            try
            {
                var org = (RetrieveCurrentOrganizationResponse)service.Execute(new RetrieveCurrentOrganizationRequest { AccessType = EndpointAccessType.Default });
                info.EnvironmentId = org.Detail.EnvironmentId;
                info.TenantId = Guid.TryParse(org.Detail.TenantId, out var tenant) ? tenant : Guid.Empty;
                info.EnvironmentType = org.Detail.OrganizationType.ToString();
                info.IsProduction = org.Detail.OrganizationType == OrganizationType.Customer;
                if (string.IsNullOrEmpty(info.FriendlyName)) info.FriendlyName = org.Detail.FriendlyName;
            }
            catch (Exception)
            {
                // On-premises or older version: unknown type, no environment is blocked.
            }

            if (string.IsNullOrEmpty(info.EnvironmentId)) info.EnvironmentId = detail?.EnvironmentId;
            return info;
        }

        #endregion

        #region DLL

        private sealed class RecentItem
        {
            public string Path { get; set; }
            public string Display => System.IO.Path.GetFileName(Path) + "  —  " + System.IO.Path.GetDirectoryName(Path);
        }

        private void RefreshRecentAssemblies()
        {
            var paths = _settings.RecentFor(_environment?.OrganizationUrl ?? string.Empty).ToList();
            if (!string.IsNullOrEmpty(_assemblyPath) && !paths.Contains(_assemblyPath, StringComparer.OrdinalIgnoreCase)) paths.Insert(0, _assemblyPath);

            _assemblyCombo.Items.Clear();
            foreach (var path in paths) _assemblyCombo.Items.Add(new RecentItem { Path = path });
            _assemblyCombo.SelectedItem = _assemblyCombo.Items.Cast<RecentItem>()
                .FirstOrDefault(i => string.Equals(i.Path, _assemblyPath, StringComparison.OrdinalIgnoreCase));
        }

        private void BrowseAssembly()
        {
            using (var dialog = new OpenFileDialog
            {
                Title = Tr.T("Control_BrowseTitle"),
                Filter = Tr.T("Control_BrowseFilter"),
                InitialDirectory = string.IsNullOrEmpty(_assemblyPath) ? null : Path.GetDirectoryName(_assemblyPath)
            })
            {
                if (dialog.ShowDialog(this) == DialogResult.OK) LoadAssembly(dialog.FileName);
            }
        }

        private void LoadAssembly(string path)
        {
            if (_session?.IsActive == true)
            {
                ToolMessageBox.Show(this, Tr.T("Control_StopBeforeChangingDll"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            WorkAsync(new WorkAsyncInfo
            {
                Message = Tr.F("Control_Loading", Path.GetFileName(path)),
                IsCancelable = true,
                Work = (worker, args) => args.Result = RunCancelable(worker, args, token => RestartHostAndLoad(path, token)),
                PostWorkCallBack = args =>
                {
                    if (args.Cancelled)
                    {
                        UpdateState();
                        return;
                    }
                    var result = args.Error == null ? (LoadResult)args.Result : null;
                    if (result == null || !result.Success)
                    {
                        ToolMessageBox.Show(this, Tr.F("Control_DllLoadFailed", args.Error?.Message ?? result?.Error), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }

                    _assemblyPath = path;
                    _load = result;
                    _steps = new List<StepDefinition>();
                    WatchAssembly(path);
                    HideBanner();

                    if (_environment != null)
                    {
                        _settings.Remember(_environment.OrganizationUrl, path);
                        TrySaveSettings();
                    }
                    RefreshRecentAssemblies();

                    _configuration.ShowAssembly(_load, _steps, _settings.DefaultFidelity, AssemblyWarnings());
                    UpdateState();

                    if (_load.PluginTypes.Count == 0)
                    {
                        ShowBanner(Tr.T("Control_NoPluginClass"), BannerKind.Warning);
                    }
                    else if (Service == null)
                    {
                        // Loading a DLL does not require a connection: steps are looked up once connected.
                        ShowBanner(Tr.T("Control_ConnectToDiscoverSteps"), BannerKind.Info, Tr.T("Control_Connect"), RequestConnection);
                    }
                    else
                    {
                        DiscoverSteps();
                    }
                }
            });
        }

        private LoadResult RestartHostAndLoad(string path, CancellationToken cancellationToken = default)
        {
            _hostLock.Wait();
            try
            {
                _host.Stop();
                try
                {
                    _host.StartAsync(cancellationToken).GetAwaiter().GetResult();
                    var result = _host.LoadAsync(path, cancellationToken).GetAwaiter().GetResult();
                    cancellationToken.ThrowIfCancellationRequested();
                    return result;
                }
                catch (OperationCanceledException)
                {
                    // Load cancelled: host stopped; it reloads the current DLL on the next execution.
                    _host.Stop();
                    throw;
                }
            }
            finally
            {
                _hostLock.Release();
            }
        }

        /// <summary>
        /// Runs a long task the user can cancel (specification, section 13.2): on cancellation,
        /// the token is signaled and the result discarded (a Dataverse request already sent completes in the background).
        /// </summary>
        private static T RunCancelable<T>(BackgroundWorker worker, DoWorkEventArgs args, Func<CancellationToken, T> work)
        {
            var cancel = new CancellationTokenSource();
            var task = Task.Run(() => work(cancel.Token));
            while (Task.WaitAny(new Task[] { task }, 200) < 0)
            {
                if (!worker.CancellationPending) continue;
                cancel.Cancel();
                args.Cancel = true;
                return default(T);
            }
            return task.GetAwaiter().GetResult();
        }

        /// <summary>Restarts the host and reloads the current DLL if it has stopped (crash, infinite loop killed).</summary>
        private async Task EnsureHostReadyAsync()
        {
            if (_host.IsRunning) return;

            await _hostLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_host.IsRunning || string.IsNullOrEmpty(_assemblyPath)) return;
                await _host.StartAsync().ConfigureAwait(false);
                var result = await _host.LoadAsync(_assemblyPath).ConfigureAwait(false);
                if (!result.Success) throw new InvalidOperationException(result.Error);
                this.InvokeIfNeeded(() =>
                {
                    _load = result;
                    UpdateState();
                    ShowBanner(Tr.F("Control_HostRestarted", _host.ProcessId), BannerKind.Warning, Tr.T("Control_AttachVs"), AttachVisualStudio);
                });
            }
            finally
            {
                _hostLock.Release();
            }
        }

        private void DiscoverSteps()
        {
            if (_load?.Success != true || Service == null) return;
            var names = _load.PluginTypes.Select(t => t.FullName).ToList();
            var service = Service;

            WorkAsync(new WorkAsyncInfo
            {
                Message = Tr.T("Control_LookingForSteps"),
                IsCancelable = true,
                Work = (worker, args) => args.Result = RunCancelable(worker, args, token => new StepDiscovery(service).Discover(names)),
                PostWorkCallBack = args =>
                {
                    if (args.Cancelled) return;
                    if (args.Error != null)
                    {
                        ShowBanner(Tr.F("Control_StepsReadFailed", args.Error.Message), BannerKind.Error);
                        return;
                    }
                    _steps = (List<StepDefinition>)args.Result;
                    _configuration.ShowAssembly(_load, _steps, _settings.DefaultFidelity, AssemblyWarnings());
                    UpdateState();
                    SuggestPackage();
                }
            });
        }

        /// <summary>
        /// The steps come from a plugin package but a DLL was loaded: on Dataverse the package is what runs,
        /// so its .nupkg is the source of truth. Offers to load it when it is found next to the DLL.
        /// </summary>
        private void SuggestPackage()
        {
            if (_load == null || _load.IsPackage || string.IsNullOrEmpty(_assemblyPath)) return;
            var package = _steps.Select(s => s.RegisteredPackageName).FirstOrDefault(n => !string.IsNullOrEmpty(n));
            if (package == null) return;

            var file = PackageLocator.Find(_assemblyPath, package);
            if (file == null) ShowBanner(Tr.F("Control_PackageRegistered", package), BannerKind.Info);
            else ShowBanner(Tr.F("Control_PackageFound", package, Path.GetFileName(file)), BannerKind.Info, Tr.T("Control_LoadPackage"), () => LoadAssembly(file));
        }

        private IEnumerable<string> AssemblyWarnings()
        {
            if (_load == null) yield break;
            foreach (var warning in _load.Warnings) yield return warning;

            var mismatches = _steps
                .Where(s => !string.IsNullOrEmpty(s.RegisteredAssemblyVersion) && s.RegisteredAssemblyVersion != _load.AssemblyVersion)
                .Select(s => s.RegisteredAssemblyVersion)
                .Distinct()
                .ToList();
            if (mismatches.Count > 0)
            {
                yield return Tr.F("Control_VersionMismatch", _load.AssemblyVersion, string.Join(", ", mismatches));
            }
        }

        private void WatchAssembly(string path)
        {
            _watcher?.Dispose();
            _watcher = new FileSystemWatcher(Path.GetDirectoryName(path), Path.GetFileName(path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
            };
            FileSystemEventHandler changed = (s, e) => this.InvokeIfNeeded(OnAssemblyRebuilt);
            _watcher.Changed += changed;
            _watcher.Created += changed;
            _watcher.Renamed += (s, e) => this.InvokeIfNeeded(OnAssemblyRebuilt);
            _watcher.EnableRaisingEvents = true;
        }

        /// <summary>Several events per build: wait until the file has been fully written.</summary>
        private void OnAssemblyRebuilt()
        {
            if (_settings.ReloadBehavior == ReloadBehavior.Never) return;

            if (_rebuildTimer == null)
            {
                _rebuildTimer = new System.Windows.Forms.Timer { Interval = 1500 };
                _rebuildTimer.Tick += (s, e) =>
                {
                    _rebuildTimer.Stop();
                    if (_settings.ReloadBehavior == ReloadBehavior.Automatic && !_engine.IsBusy)
                    {
                        ReloadAssembly();
                    }
                    else
                    {
                        ShowBanner(Tr.F("Control_Rebuilt", Path.GetFileName(_assemblyPath), DateTime.Now), BannerKind.Info, Tr.T("Control_ReloadAction"), ReloadAssembly);
                    }
                };
            }
            _rebuildTimer.Stop();
            _rebuildTimer.Start();
        }

        private void ReloadAssembly()
        {
            if (string.IsNullOrEmpty(_assemblyPath)) return;
            if (_engine.IsBusy &&
                ToolMessageBox.Show(this, Tr.T("Control_ReloadBusyConfirm"),
                    ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                return;
            }

            var path = _assemblyPath;
            var previousTypes = _load?.PluginTypes.Select(t => t.FullName).ToList() ?? new List<string>();

            WorkAsync(new WorkAsyncInfo
            {
                Message = Tr.F("Control_Reloading", Path.GetFileName(path)),
                IsCancelable = true,
                Work = (worker, args) => args.Result = RunCancelable(worker, args, token => RestartHostAndLoad(path, token)),
                PostWorkCallBack = args =>
                {
                    if (args.Cancelled)
                    {
                        UpdateState();
                        return;
                    }
                    var result = args.Error == null ? (LoadResult)args.Result : null;
                    if (result == null || !result.Success)
                    {
                        ShowBanner(Tr.F("Control_ReloadFailed", args.Error?.Message ?? result?.Error), BannerKind.Error, Tr.T("Control_Retry"), ReloadAssembly);
                        UpdateState();
                        return;
                    }

                    _load = result;
                    var typesChanged = !previousTypes.SequenceEqual(result.PluginTypes.Select(t => t.FullName));
                    if (typesChanged && _session?.IsActive != true) DiscoverSteps();
                    else _configuration.ShowAssembly(_load, _steps, _settings.DefaultFidelity, AssemblyWarnings());

                    UpdateState();
                    if (_settings.LaunchDebugger) ShowBanner(Tr.F("Control_Reloaded", DateTime.Now), BannerKind.Info);
                    else ShowBanner(Tr.F("Control_ReloadedReattach", DateTime.Now, _host.ProcessId),
                        BannerKind.Info, Tr.T("Control_AttachVs"), AttachVisualStudio);
                }
            });
        }

        private void OnHostExited()
        {
            if (_closing) return;
            UpdateState();
            ShowBanner(Tr.T("Control_HostStopped"),
                BannerKind.Error, Tr.T("Control_RestartNow"), () => Task.Run(EnsureHostReadyAsync), sticky: true);
        }

        /// <summary>
        /// Kills the host immediately (execution stuck in an infinite loop, specification, section 20.4), then restarts it
        /// with the current DLL. The running execution ends as a "host error".
        /// </summary>
        private void KillHost()
        {
            if (!_host.IsRunning) return;
            var path = _assemblyPath;

            WorkAsync(new WorkAsyncInfo
            {
                Message = Tr.T("Control_KillHost"),
                Work = (worker, args) =>
                {
                    // Without waiting for the lock: the stuck execution may hold it; Kill() makes pending calls fail.
                    _host.Kill();
                    if (string.IsNullOrEmpty(path)) return;
                    args.Result = RestartHostAndLoad(path);
                },
                PostWorkCallBack = args =>
                {
                    var result = args.Error == null ? args.Result as LoadResult : null;
                    if (!string.IsNullOrEmpty(path) && (result == null || !result.Success))
                    {
                        ShowBanner(Tr.F("Control_ReloadFailed", args.Error?.Message ?? result?.Error), BannerKind.Error, Tr.T("Control_Retry"), ReloadAssembly);
                        UpdateState();
                        return;
                    }

                    if (result != null) _load = result;
                    UpdateState();
                    ShowBanner(Tr.F("Control_HostKilled", _host.ProcessId), BannerKind.Warning,
                        _settings.LaunchDebugger ? null : Tr.T("Control_AttachVs"), _settings.LaunchDebugger ? null : (Action)AttachVisualStudio);
                }
            });
        }

        private void AttachVisualStudio()
        {
            if (!_host.IsRunning)
            {
                ToolMessageBox.Show(this, Tr.T("Control_HostNotRunning"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Clipboard.SetText(_host.ProcessId.ToString());
            ToolMessageBox.Show(this, Tr.F("Control_AttachInstructions", _host.ProcessId.ToString()),
                ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        #endregion

        #region Session

        private void ApplyOptions()
        {
            if (_configuration.AllowRealWrites != _allowRealWrites)
            {
                SetAllowRealWrites(_configuration.AllowRealWrites);
                return;
            }

            _settings.BreakAtStart = _configuration.BreakAtStart;
            _settings.SimulateStage = _configuration.SimulateStage;

            _engine.Options = new RunOptions
            {
                ReadOnlyWrites = !_allowRealWrites,
                TreatedAsRead = new HashSet<string>(_treatedAsRead, StringComparer.Ordinal),
                BreakAtStart = _settings.BreakAtStart,
                LaunchDebugger = _settings.LaunchDebugger,
                ReuseInstance = _settings.ReuseInstance,
                EnvironmentId = _environment?.EnvironmentId,
                TenantId = _environment?.TenantId ?? Guid.Empty
            };
            TrySaveSettings();
        }

        /// <summary>
        /// "Allow real writes": explicit confirmation, warning visible for as long as it is on, never saved
        /// (a new connection or a new tool starts blocked again). Applies to live debugging and replays alike.
        /// </summary>
        private void SetAllowRealWrites(bool allow)
        {
            if (allow && !_allowRealWrites &&
                ToolMessageBox.Show(this, Tr.T("Control_RealWritesConfirm"), ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                allow = false;
            }

            _allowRealWrites = allow;
            _configuration.AllowRealWrites = allow;
            _writesWarning.Visible = allow;
            if (allow) LogWarning("Real writes allowed for this session.");
            ApplyOptions();
        }

        /// <summary>"Treat this message as a read" (Custom API that only reads), for this session only.</summary>
        private void TreatAsRead(string message, bool asRead)
        {
            if (asRead) _treatedAsRead.Add(message);
            else _treatedAsRead.Remove(message);
            ApplyOptions();
            ShowBanner(Tr.F(asRead ? "Control_TreatedAsRead" : "Control_TreatedAsWrite", message), BannerKind.Info);
        }

        private void ResetWriteChoices()
        {
            _treatedAsRead.Clear();
            if (_allowRealWrites)
            {
                _allowRealWrites = false;
                _configuration.AllowRealWrites = false;
                _writesWarning.Visible = false;
            }
            ApplyOptions();
        }

        private CallerScope BuildScope()
        {
            var users = _settings.UsersFor(_environment?.OrganizationUrl ?? string.Empty);
            _configuration.SetScopeUserCount(users.Count);
            return new CallerScope(_configuration.ScopeMode, _environment?.UserId ?? Guid.Empty, users.Select(u => u.Id));
        }

        /// <summary>The scope can change at any time, without restarting the session.</summary>
        private void ApplyScope()
        {
            var scope = BuildScope();
            if (_session != null)
            {
                _session.Scope = scope;
                // Switching to "All calls" during a session with asynchronous twins (specification, section 7).
                if (_session.AllCallsCreatesSystemJobs) ShowBanner(Tr.T("Session_AllCallsSystemJobs"), BannerKind.Warning);
            }
            UpdateState();
        }

        // ExecuteMethod: XrmToolBox rejects lambdas (it calls the method back by name after connecting).
        private void PickUsers() => ExecuteMethod(PickUsersCore);

        private void PickUsersCore()
        {
            var current = _settings.UsersFor(_environment?.OrganizationUrl ?? string.Empty);
            using (var dialog = new UserPickerDialog(Service, current, _environment?.UserId ?? Guid.Empty, _environment?.UserName))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                _settings.SetUsers(_environment?.OrganizationUrl ?? string.Empty, dialog.SelectedUsers);
                TrySaveSettings();
                ApplyScope();
            }
        }

        /// <summary>Opens the XrmToolBox connection dialog; the rest happens in UpdateConnection.</summary>
        private void RequestConnection() => ExecuteMethod(AfterConnection);

        private void AfterConnection()
        {
            // Nothing to do: UpdateConnection reads the environment and looks up the loaded DLL's steps.
        }

        private void FindOrphansInteractive() => FindOrphans(true);

        private void StartSession() => ExecuteMethod(StartSessionCore);

        private void StartSessionCore()
        {
            if (_environment == null || _load?.Success != true) return;

            var selected = _configuration.GetSelectedSteps();
            if (selected.Count == 0) return;

            if (!AcknowledgeDataWarning()) return;

            // Secure configuration not readable with the user's role: optional masked entry, kept for this session only.
            foreach (var step in selected.Select(s => s.Step).Where(s => s.SecureConfigurationUnreadable && s.SecureConfiguration == null))
            {
                step.SecureConfiguration = AskSecureConfiguration(step);
            }

            BeginSession(selected);
        }

        /// <summary>Safety net: the warning is normally shown on the tool's first launch.</summary>
        private bool AcknowledgeDataWarning()
        {
            if (_settings.DataWarningAcknowledged) return true;
            var accept = ToolMessageBox.Show(this, Tr.T("Control_DataWarning"), ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Information);
            if (accept != DialogResult.Yes) return false;
            _settings.DataWarningAcknowledged = true;
            TrySaveSettings();
            return true;
        }

        /// <summary>Confirmation, then twin steps (or capture steps of a local execution), tunnel and listener.</summary>
        private void BeginSession(IList<SelectedStep> selected) => BeginSession(selected, false);

        private void BeginSession(IList<SelectedStep> selected, bool relayChecked)
        {
            if (!relayChecked)
            {
                // Mode of this session: the user's choice after a blocked tunnel, otherwise the preference of the environment.
                _sessionMode = _modeOverride ?? ConnectionModes.Effective(_settings, _environment.OrganizationUrl);
                _modeOverride = null;
                _lastSelected = selected;
                UpdateState();
            }
            if (_sessionMode == TunnelKind.DataverseRelay && !relayChecked)
            {
                EnsureRelayInfrastructure(() => BeginSession(selected, true));
                return;
            }
            if (!ConfirmCreation(selected)) return;

            var service = Service;
            var scope = BuildScope();
            var session = new DebugSession(service, _environment, _settings, _engine, _registry, scope, _sessionMode);
            session.ExecutionReceived += r => this.InvokeIfNeeded(() => _feed.Add(r));
            session.LocalCaptureReceived += OnLocalCaptureReceived;
            session.IgnoredCountChanged += count => this.InvokeIfNeeded(() => _feed.SetIgnored(count));
            // UpdateState: the status bar shows the tunnel URL, which changes after a reconnection.
            session.Problem += message => this.InvokeIfNeeded(() => { OnSessionProblem(message); UpdateState(); });
            session.Recovered += message => this.InvokeIfNeeded(() => { ShowBanner(message, BannerKind.Info); UpdateState(); });
            session.Log += message => LogInfo(message);

            WorkAsync(new WorkAsyncInfo
            {
                Message = Tr.T("Control_StartingSession"),
                IsCancelable = true,
                Work = (worker, args) =>
                {
                    PreflightChecks(service, worker);
                    using (var cancel = new CancellationTokenSource())
                    {
                        void Progress(string text)
                        {
                            if (worker.CancellationPending) cancel.Cancel();
                            worker.ReportProgress(0, text);
                        }

                        try
                        {
                            session.Start(selected, Progress, cancel.Token);
                        }
                        catch (TunnelBlockedException blocked)
                        {
                            // The relay is only offered if this user may use it here.
                            blocked.RelayUnavailable = RelayUnavailableReason(service);
                            throw;
                        }
                    }
                },
                ProgressChanged = args => SetWorkingMessage(args.UserState as string),
                PostWorkCallBack = args =>
                {
                    if (args.Error != null)
                    {
                        session.Dispose();
                        OnStartFailed(args.Error);
                        UpdateState();
                        return;
                    }

                    _session = session;
                    _feed.SetIgnored(0);
                    UpdateState();

                    var notes = new List<string>();
                    // Relay: the operation never waits for the local run (its synchronous twin only captures the input).
                    if (session.HasSynchronousTwins && !session.IsRelay) notes.Add(Tr.T("Control_NoteFaithfulWait"));
                    // Waiting for the asynchronous service only when a relay twin is asynchronous (not with option B alone).
                    if (session.IsRelay && session.HasAsynchronousTwins) notes.Add(Tr.T("Relay_NoteWaiting"));
                    if (session.RelayHasFaithful) notes.Add(Tr.T(_settings.RelayCaptureFailuresAtOriginalStage ? "Relay_NoteFaithfulB" : "Relay_NoteFaithfulA"));
                    if (session.Scope.Mode == CallerScopeMode.All && session.Twins.Any(t => !t.Plan.IsSynchronous))
                    {
                        notes.Add(Tr.T("Control_NoteSystemJobs"));
                    }
                    if (session.UnverifiedTunnel != null)
                    {
                        // Tunnel not reachable from here: the relay is proposed, the user decides.
                        ShowBanner(Tr.F("Connectivity_HealthWarning", session.UnverifiedTunnel.Summary), BannerKind.Warning,
                            Tr.T("Mode_OtherModes"), () => OfferOtherModes(session), true);
                        return;
                    }
                    ShowBanner(Tr.F("Control_SessionActiveBanner", _host.ProcessId) +
                               (notes.Count > 0 ? " — " + string.Join("; ", notes) + "." : "."),
                        session.HasSynchronousTwins && !session.IsRelay ? BannerKind.Warning : BannerKind.Info,
                        _settings.LaunchDebugger ? null : Tr.T("Control_AttachVs"), _settings.LaunchDebugger ? null : (Action)AttachVisualStudio);
                }
            });
        }

        /// <summary>
        /// Dataverse relay: the infrastructure (publisher, solution, table, relay plugin) is checked before each session.
        /// Ready: the session starts. Missing or incomplete: created or completed after the user's confirmation.
        /// Something that is not ours in the way, or an incompatible table: nothing is touched, the reason is shown.
        /// </summary>
        private void EnsureRelayInfrastructure(Action next)
        {
            var service = Service;
            WorkAsync(new WorkAsyncInfo
            {
                Message = Tr.T("Relay_Checking"),
                Work = (worker, args) =>
                {
                    // Privileges first: without them nothing is read, installed or started (no silent session without rows).
                    var unavailable = RelayUnavailableReason(service);
                    if (unavailable != null) throw new RelayUnavailableException(unavailable);
                    args.Result = RelayInfrastructure.Evaluate(new RelayInfrastructure(service).ReadState());
                },
                PostWorkCallBack = args =>
                {
                    if (args.Error != null)
                    {
                        ToolMessageBox.Show(this, args.Error is RelayUnavailableException unavailable ? Tr.F("Mode_RelayUnavailable", unavailable.Message) : Tr.F("Relay_CheckFailed", args.Error.Message),
                            ToolName, MessageBoxButtons.OK, args.Error is RelayUnavailableException ? MessageBoxIcon.Warning : MessageBoxIcon.Error);
                        return;
                    }
                    var plan = (RelayInfraPlan)args.Result;
                    switch (plan.Status)
                    {
                        case RelayInfraStatus.Ready:
                            ShowRelayNotice(plan);
                            next();
                            return;
                        case RelayInfraStatus.Blocked:
                            ToolMessageBox.Show(this, Tr.F("Relay_Blocked", plan.Reason) + (plan.SuggestCleanup ? "\n\n" + Tr.T("Relay_SuggestCleanup") : string.Empty),
                                ToolName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                    }

                    if (ToolMessageBox.Show(this, DescribeRelayPlan(plan), ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                            MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    {
                        return;
                    }
                    WorkAsync(new WorkAsyncInfo
                    {
                        Message = Tr.T("Relay_Installing"),
                        Work = (worker, installArgs) =>
                        {
                            var missing = PrivilegeChecker.FindMissing(service, _environment.UserId, PrivilegeChecker.RelayInstallPrivileges);
                            if (missing != null && missing.Count > 0) throw new MissingPrivilegesException(missing);
                            new RelayInfrastructure(service).Apply(plan, text => worker.ReportProgress(0, text));
                        },
                        ProgressChanged = progressArgs => SetWorkingMessage(progressArgs.UserState as string),
                        PostWorkCallBack = installArgs =>
                        {
                            if (installArgs.Error != null)
                            {
                                ToolMessageBox.Show(this, Tr.F("Relay_InstallFailed", installArgs.Error.Message), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                                return;
                            }
                            LogInfo(Tr.T("Relay_Installed"));
                            ShowRelayNotice(plan);
                            next();
                        }
                    });
                }
            });
        }

        /// <summary>
        /// Null if the Dataverse relay can be offered: session privileges, and installation privileges when the relay is
        /// not installed yet; otherwise what is missing, in plain words.
        /// </summary>
        private string RelayUnavailableReason(IOrganizationService service)
        {
            try
            {
                var installed = new RelayInfrastructure(service).TableExists();
                var missing = PrivilegeChecker.FindMissing(service, _environment.UserId, PrivilegeChecker.RelayRequiredPrivileges(installed));
                // Privileges that cannot even be read: not a customizer or administrator, nothing is attempted.
                if (missing == null) return Tr.T("Mode_RelayPrivilegesUnknown");
                return missing.Count > 0 ? Tr.F("Mode_RelayMissingPrivileges", string.Join(", ", missing)) : null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        /// <summary>Newer relay kept, or update postponed because another developer's session is active: said, not blocking.</summary>
        private void ShowRelayNotice(RelayInfraPlan plan)
        {
            if (string.IsNullOrEmpty(plan.Notice)) return;
            LogInfo(plan.Notice);
            ToolMessageBox.Show(this, plan.Notice, ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        /// <summary>What will be created in the environment, before the user confirms.</summary>
        private string DescribeRelayPlan(RelayInfraPlan plan)
        {
            var lines = new List<string> { Tr.F("Relay_ConfirmIntro", _environment.FriendlyName), "" };
            if (plan.CreatePublisher) lines.Add(Tr.F("Relay_ConfirmPublisher", RelayContract.PublisherDisplayName, RelayContract.Prefix));
            if (plan.CreateSolution) lines.Add(Tr.F("Relay_ConfirmSolution", RelayContract.InfraSolutionDisplayName, RelayContract.InfraSolution));
            if (plan.CreateTable) lines.Add(Tr.F("Relay_ConfirmTable", RelayContract.Table));
            else if (plan.MissingColumns.Count > 0) lines.Add(Tr.F("Relay_ConfirmColumns", string.Join(", ", plan.MissingColumns.Select(c => c.LogicalName))));
            if (plan.RegisterAssembly) lines.Add(Tr.F("Relay_ConfirmPlugin", RelayContract.AssemblyName));
            else if (plan.UpdateAssembly) lines.Add(Tr.F("Relay_ConfirmPluginUpdate", RelayContract.AssemblyName));
            lines.Add("");
            lines.Add(Tr.T("Relay_ConfirmOutro"));
            return string.Join("\n", lines);
        }

        /// <summary>
        /// Click on "Mode: …" in the status bar: the relay preference of this environment in one click, and the settings.
        /// The mode does not change during a session.
        /// </summary>
        private void ShowModeMenu()
        {
            var menu = new ContextMenuStrip();
            var connected = _environment != null;
            var remembered = connected && ConnectionModes.IsRemembered(_settings, _environment.OrganizationUrl);
            var relay = new ToolStripMenuItem(Tr.T("Mode_MenuAlwaysRelay"))
            {
                Checked = remembered,
                Enabled = connected && _session?.IsActive != true,
                ToolTipText = _session?.IsActive == true ? Tr.T("Mode_MenuDuringSession") : null
            };
            relay.Click += (s, e) =>
            {
                if (remembered) ConnectionModes.Forget(_settings, _environment.OrganizationUrl);
                else ConnectionModes.Remember(_settings, _environment.OrganizationUrl);
                TrySaveSettings();
                UpdateState();
            };
            menu.Items.Add(relay);
            var idle = _session?.IsActive != true;
            var manual = new ToolStripMenuItem(Tr.T("Mode_MenuManualUrl")) { Enabled = idle, Checked = !remembered && _settings.TunnelType == TunnelKind.ManualUrl };
            manual.Click += (s, e) => AskManualUrl();
            menu.Items.Add(manual);
            var tunnels = new ToolStripMenuItem(Tr.T("Mode_MenuDevTunnels")) { Enabled = idle, Checked = !remembered && _settings.TunnelType == TunnelKind.DevTunnels };
            tunnels.Click += (s, e) =>
            {
                _settings.TunnelType = TunnelKind.DevTunnels;
                if (_environment != null) ConnectionModes.Forget(_settings, _environment.OrganizationUrl);
                TrySaveSettings();
                UpdateState();
            };
            menu.Items.Add(tunnels);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(Tr.T("Control_Settings") + "…", null, (s, e) => ShowSettings());
            menu.Closed += (s, e) => BeginInvoke((Action)menu.Dispose);
            menu.Show(Cursor.Position);
        }

        /// <summary>
        /// The manual URL window: address, test through it, saving. Saved, it becomes the mode of the next sessions
        /// (the relay preference of this environment is removed, since the user chose otherwise).
        /// </summary>
        private bool AskManualUrl()
        {
            using (var dialog = new ManualUrlDialog(_settings.ManualPublicUrl, _settings.ListenerPort))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Url == null) return false;
                _settings.ManualPublicUrl = dialog.Url.ToString().TrimEnd('/');
                _settings.TunnelType = TunnelKind.ManualUrl;
                if (_environment != null) ConnectionModes.Forget(_settings, _environment.OrganizationUrl);
                TrySaveSettings();
                UpdateState();
                return true;
            }
        }

        /// <summary>A banner note (lower case, no final dot) written as a sentence.</summary>
        private static string Sentence(string note) => string.IsNullOrEmpty(note) ? note : char.ToUpper(note[0], Tr.Culture) + note.Substring(1) + ".";

        /// <summary>Summary shown before anything is created (specification, sections 8.1 and 13.2).</summary>
        private bool ConfirmCreation(IList<SelectedStep> selected)
        {
            var relay = _sessionMode == TunnelKind.DataverseRelay;
            // Twins of each step: one per step, or two for the faithful setting in relay mode.
            var twins = selected.SelectMany(s => relay
                    ? RelayTwinPlanner.Plan(s.Step, s.Fidelity, _settings.RelayCaptureFailuresAtOriginalStage)
                        .Select(p => (s.Step, s.Fidelity, p.Plan, Entry: p.Kind == RelayTwinKind.Entry))
                    : new[] { (s.Step, s.Fidelity, Plan: TwinStepCalculator.Compute(s.Step, s.Fidelity), Entry: false) })
                .ToList();
            var images = twins.Where(t => !t.Entry).Sum(t => t.Step.Images.Count(i => TwinStepCalculator.TwinImageType(i, t.Plan).HasValue));

            var lines = new List<string>
            {
                Tr.F("Control_ConfirmEnvironment", _environment.FriendlyName, _environment.OrganizationUrl),
                "",
                relay ? Tr.F("Relay_ConfirmWillCreate", twins.Count, images) : Tr.F("Control_ConfirmWillCreate", twins.Count, images)
            };
            foreach (var t in twins)
            {
                var fidelity = t.Fidelity == FidelityMode.Faithful ? Tr.T("Control_FidelityFaithful") : Tr.T("Control_FidelityComfortable");
                if (t.Entry) fidelity = Tr.T("Relay_ConfirmEntryTwin");
                lines.Add(Tr.F("Control_ConfirmStepLine", t.Step.Name, EnumText.Stage(t.Plan.Stage), EnumText.Mode(t.Plan.Mode), t.Plan.Rank, fidelity));
            }
            lines.Add("");
            lines.Add(Tr.T(relay ? "Relay_ConfirmNamedRemoved" : "Control_ConfirmNamedRemoved"));
            if (relay) lines.Add(Tr.T("Relay_ConfirmSession"));
            if (relay && twins.Any(t => t.Entry)) lines.Add(Sentence(Tr.T(_settings.RelayCaptureFailuresAtOriginalStage ? "Relay_NoteFaithfulB" : "Relay_NoteFaithfulA")));

            var production = _environment.IsProduction && _settings.ProductionWarning;
            if (production)
            {
                lines.Insert(0, Tr.T("Control_ConfirmProduction"));
                lines.Insert(1, "");
                if (!relay && selected.Any(s => TwinStepCalculator.Compute(s.Step, s.Fidelity).IsSynchronous))
                {
                    lines.Add(Tr.T("Control_ConfirmFaithfulProduction"));
                }
                lines.Add(Tr.T("Control_ConfirmWarningCanBeDisabled"));
            }
            lines.Add("");
            lines.Add(Tr.T("Control_ConfirmStart"));

            return ToolMessageBox.Show(this, string.Join(Environment.NewLine, lines), ToolName, MessageBoxButtons.YesNo,
                production ? MessageBoxIcon.Warning : MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        private sealed class DevTunnelLoginRequiredException : Exception
        {
            public DevTunnelLoginRequiredException(string executable) : base("devtunnel is not logged in.")
            {
                Executable = executable;
            }

            public string Executable { get; }
        }

        /// <summary>The Dataverse relay cannot be used by this user here (privileges): the message says what is missing.</summary>
        private sealed class RelayUnavailableException : Exception
        {
            public RelayUnavailableException(string reason) : base(reason)
            {
            }
        }

        private sealed class MissingPrivilegesException : Exception
        {
            public MissingPrivilegesException(IEnumerable<string> privileges)
                : base(Tr.F("Control_MissingPrivileges", string.Join("\n  ", privileges)))
            {
            }
        }

        private void PreflightChecks(IOrganizationService service, BackgroundWorker worker)
        {
            worker.ReportProgress(0, Tr.T("Control_CheckingPrivileges"));
            var missing = PrivilegeChecker.FindMissing(service, _environment.UserId,
                _sessionMode == TunnelKind.DataverseRelay ? PrivilegeChecker.RelaySessionPrivileges : PrivilegeChecker.SessionPrivileges);
            if (missing != null && missing.Count > 0) throw new MissingPrivilegesException(missing);

            if (_sessionMode != TunnelKind.DevTunnels) return;

            worker.ReportProgress(0, Tr.T("Control_CheckingDevTunnel"));
            var executable = DevTunnelProvider.FindExecutable(_settings.DevTunnelPath)
                             ?? throw new FileNotFoundException(Tr.F("Control_DevTunnelNotFound", DevTunnelProvider.InstallUrl));
            var loggedIn = new DevTunnelProvider(executable).IsLoggedInAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (!loggedIn) throw new DevTunnelLoginRequiredException(executable);
        }

        private void OnStartFailed(Exception error)
        {
            switch (error)
            {
                case MissingPrivilegesException missing:
                    // Stopped before creating anything: no "whatever was created has been removed".
                    ToolMessageBox.Show(this, Tr.F("Control_StartBlockedPrivileges", missing.Message), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    break;
                case DevTunnelLoginRequiredException login:
                    if (ToolMessageBox.Show(this, Tr.T("Control_DevTunnelLogin"),
                            ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    {
                        WaitForDevTunnelLogin(login.Executable);
                    }
                    break;
                case TunnelBlockedException blocked:
                    LogInfo(blocked.Report.ToMessage());
                    using (var dialog = new ConnectivityDialog(blocked.Report, blocked.InnerException == null ? blocked.Message : null, blocked.RelayUnavailable))
                    {
                        var choice = dialog.ShowDialog(this);
                        if (choice == ConnectivityDialog.ManualUrl)
                        {
                            if (AskManualUrl() && _lastSelected != null) BeginSession(_lastSelected);
                        }
                        else if (choice == ConnectivityDialog.UseRelay && _lastSelected != null)
                        {
                            // The user's choice, never the tool's: this session, and the next ones if asked.
                            if (dialog.RememberRelay)
                            {
                                ConnectionModes.Remember(_settings, _environment.OrganizationUrl);
                                TrySaveSettings();
                            }
                            _modeOverride = TunnelKind.DataverseRelay;
                            BeginSession(_lastSelected);
                        }
                    }
                    break;
                case FileNotFoundException notFound when notFound.Message.Contains("devtunnel"):
                    var answer = ToolMessageBox.Show(this, Tr.F("Control_DevTunnelDownloadAsk", DevTunnelProvider.DownloadedPath),
                        ToolName, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (answer == DialogResult.Yes) DownloadDevTunnel();
                    else if (answer == DialogResult.No) OpenUrl(DevTunnelProvider.InstallUrl);
                    break;
                default:
                    ToolMessageBox.Show(this, Tr.F("Control_StartFailed", error.Message),
                        ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    break;
            }
        }

        /// <summary>First use without the CLI: downloads the official CLI (signed by Microsoft), then resumes startup.</summary>
        private void DownloadDevTunnel()
        {
            WorkAsync(new WorkAsyncInfo
            {
                Message = Tr.T("Control_DevTunnelDownloading"),
                Work = (worker, args) => args.Result = DevTunnelProvider.Download(),
                PostWorkCallBack = args =>
                {
                    if (args.Error != null)
                    {
                        if (ToolMessageBox.Show(this, Tr.F("Control_DevTunnelDownloadFailed", args.Error.Message, DevTunnelProvider.InstallUrl),
                                ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                        {
                            OpenUrl(DevTunnelProvider.InstallUrl);
                        }
                        return;
                    }
                    LogInfo("devtunnel downloaded: " + args.Result);
                    StartSession(); // account sign-in is requested next if needed
                }
            });
        }

        /// <summary>
        /// One-time CLI sign-in: the sign-in page opens in the browser, the tool waits for it to complete
        /// (5 minutes at most), then resumes starting the session.
        /// </summary>
        private void WaitForDevTunnelLogin(string executable)
        {
            var provider = new DevTunnelProvider(executable);
            provider.StartLogin();

            WorkAsync(new WorkAsyncInfo
            {
                Message = Tr.T("Control_DevTunnelWaitingLogin"),
                IsCancelable = true,
                Work = (worker, args) =>
                {
                    var until = DateTime.UtcNow.AddMinutes(5);
                    while (DateTime.UtcNow < until && !worker.CancellationPending)
                    {
                        if (provider.IsLoggedInAsync(CancellationToken.None).GetAwaiter().GetResult())
                        {
                            args.Result = true;
                            return;
                        }
                        Thread.Sleep(2000);
                    }
                    args.Result = false;
                },
                PostWorkCallBack = args =>
                {
                    if (args.Error == null && args.Result is bool loggedIn && loggedIn) StartSession();
                    else if (args.Error == null && !args.Cancelled) ToolMessageBox.Show(this, Tr.T("Control_DevTunnelLoginTimeout"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            });
        }

        private void OnSessionProblem(string message)
        {
            if (_session?.HasSynchronousTwins == true)
            {
                ShowBanner(message, BannerKind.Error, Tr.T("Control_SwitchToComfortable"), SwitchToComfortable, sticky: true);
            }
            else
            {
                ShowBanner(message, BannerKind.Error, sticky: true);
            }
        }

        private void SwitchToComfortable()
        {
            var session = _session;
            if (session == null) return;
            WorkAsync(new WorkAsyncInfo
            {
                Message = Tr.T("Control_SwitchingToComfortable"),
                Work = (worker, args) => session.SwitchToComfortable(),
                PostWorkCallBack = args =>
                {
                    if (args.Error != null) ShowBanner(Tr.F("Control_SwitchFailed", args.Error.Message), BannerKind.Error);
                    else ShowBanner(Tr.T("Control_SwitchedToComfortable"), BannerKind.Info);
                    UpdateState();
                }
            });
        }

        private void StopSession() => StopSession(null);

        /// <param name="then">Run after a complete stop instead of the summary (switch to another mode).</param>
        private void StopSession(Action then)
        {
            var session = _session;
            if (session == null) return;

            WorkAsync(new WorkAsyncInfo
            {
                Message = Tr.T("Control_StoppingSession"),
                Work = (worker, args) => args.Result = session.Stop(text => worker.ReportProgress(0, text)),
                ProgressChanged = args => SetWorkingMessage(args.UserState as string),
                PostWorkCallBack = args =>
                {
                    session.Dispose();
                    _session = null;
                    ForgetTypedSecureConfigurations();
                    UpdateState();
                    ApplyPendingCaptureSettings();

                    if (args.Error != null)
                    {
                        ShowBanner(Tr.F("Control_StopFailed", args.Error.Message), BannerKind.Error, Tr.T("Control_CleanUp"), () => FindOrphans(true));
                        return;
                    }

                    var results = (List<DeletedArtifact>)args.Result;
                    var failed = results.Where(r => r.Outcome == DeleteOutcome.Failed).ToList();
                    var summary = Tr.F("Control_SessionStopped", string.Join("\n", results.Select(r => "  " + r)));
                    if (failed.Count > 0)
                    {
                        ShowBanner(Tr.F("Control_ElementsNotRemoved", failed.Count), BannerKind.Error, Tr.T("Control_CleanUp"), () => FindOrphans(true));
                    }
                    else
                    {
                        HideBanner();
                    }
                    if (then != null && failed.Count == 0)
                    {
                        then();
                        return;
                    }
                    ToolMessageBox.Show(this, summary, ToolName, MessageBoxButtons.OK, failed.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
                }
            });
        }

        /// <summary>
        /// Session started with a tunnel that could not be checked: the diagnostic and the other modes. Choosing the
        /// relay stops this session (its items are removed) and starts the same steps in relay mode.
        /// </summary>
        private void OfferOtherModes(DebugSession session)
        {
            var report = session.UnverifiedTunnel;
            if (report == null || _session != session) return;
            using (var dialog = new ConnectivityDialog(report, null, RelayUnavailableReason(Service)))
            {
                var choice = dialog.ShowDialog(this);
                if (choice == ConnectivityDialog.ManualUrl)
                {
                    // The session holds the listener port: stopped first, then the address is entered, tested and used.
                    var steps = _lastSelected;
                    StopSession(() =>
                    {
                        if (AskManualUrl() && steps != null) BeginSession(steps);
                    });
                }
                else if (choice == ConnectivityDialog.UseRelay && _lastSelected != null)
                {
                    if (dialog.RememberRelay)
                    {
                        ConnectionModes.Remember(_settings, _environment.OrganizationUrl);
                        TrySaveSettings();
                    }
                    var steps = _lastSelected;
                    StopSession(() =>
                    {
                        _modeOverride = TunnelKind.DataverseRelay;
                        BeginSession(steps);
                    });
                }
            }
        }

        /// <summary>Synchronous stop (tool closing, connection change).</summary>
        private void StopSessionBlocking()
        {
            var session = _session;
            if (session == null) return;

            var cursor = Cursor.Current;
            Cursor.Current = Cursors.WaitCursor;
            try
            {
                var results = session.Stop(null);
                foreach (var result in results) LogInfo("Cleanup: " + result);
            }
            catch (Exception ex)
            {
                LogError("Session stop failed: " + ex.Message);
            }
            finally
            {
                session.Dispose();
                _session = null;
                ForgetTypedSecureConfigurations();
                Cursor.Current = cursor;
            }

            if (_closing) return;
            HideBanner(); // a problem from the stopped session is no longer relevant
            ApplyPendingCaptureSettings();
        }

        #endregion

        #region Local execution

        // XrmToolBox rule: ExecuteMethod receives named methods only.
        private void OpenLocalRun() => ExecuteMethod(OpenLocalRunCore);

        /// <summary>
        /// "Local execution": custom workflow activity or Custom API main plugin, run now on a chosen record, or
        /// captured from Dynamics through temporary steps (then a session like the live one, with its clean-up).
        /// </summary>
        private void OpenLocalRunCore()
        {
            if (_environment == null || _load?.Success != true) return;
            if (_session?.IsActive == true)
            {
                ToolMessageBox.Show(this, Tr.T("Control_LocalRunDuringSession"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            LocalRunChoice choice;
            using (var dialog = new LocalRunDialog(Service, _load, _environment))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Choice == null) return;
                choice = dialog.Choice;
            }

            if (choice.Capture) StartLocalCapture(choice);
            else RunLocalNow(choice);
        }

        private void RunLocalNow(LocalRunChoice choice)
        {
            var context = choice.Context;
            var record = new ExecutionRecord
            {
                Source = ExecutionSource.Local,
                Local = choice.Plan,
                OrganizationUrl = _environment.OrganizationUrl,
                StepName = choice.Plan.Title,
                PluginTypeName = choice.Plan.TypeName,
                MessageName = context.MessageName,
                EntityName = context.PrimaryEntityName,
                EntityId = context.PrimaryEntityId,
                InitiatingUserId = context.InitiatingUserId,
                InitiatingUserName = _environment.UserName,
                CorrelationId = context.CorrelationId,
                Depth = context.Depth,
                ExecutedContextJson = ContextSerializer.Serialize(context)
            };
            _feed.Add(record, select: true);
            Task.Run(() => RunLocal(record));
        }

        /// <summary>Activity run, or Custom API main plugin run (its class, with the context of the request).</summary>
        private Task RunLocal(ExecutionRecord record)
        {
            if (record.Local.Kind == LocalRunKind.WorkflowActivity) return _engine.RunActivityAsync(record);
            return _engine.RunAsync(record, new StepDefinition { Id = record.StepId, Name = record.StepName, PluginTypeName = record.Local.TypeName })
                .ContinueWith(_ => CheckCustomApiOutputs(record), TaskScheduler.Default);
        }

        /// <summary>Outputs of a Custom API main plugin compared with the response properties of its definition.</summary>
        private void CheckCustomApiOutputs(ExecutionRecord record)
        {
            if (record.Status != ExecutionStatus.Success || string.IsNullOrEmpty(record.ContextAfterJson)) return;
            try
            {
                var problems = CustomApiPreparation.CheckOutputs(record.Local, ContextSerializer.Deserialize(record.ContextAfterJson));
                if (problems.Count > 0) _engine.AddWarnings(record, problems);
            }
            catch (Exception ex)
            {
                LogWarning("Custom API outputs not checked: " + ex.Message);
            }
        }

        private void StartLocalCapture(LocalRunChoice choice)
        {
            if (!AcknowledgeDataWarning()) return;
            BeginSession(choice.CaptureSteps.Select(s => new SelectedStep { Step = s, Fidelity = choice.CaptureFidelity }).ToList());
        }

        /// <summary>
        /// A capture step received its context: the inputs are computed for that record (values read from Dataverse,
        /// so off the UI thread), then the activity or main plugin runs locally.
        /// </summary>
        private void OnLocalCaptureReceived(ExecutionRecord record, RemoteExecutionContext context)
        {
            var service = Service;
            Task.Run(() =>
            {
                try
                {
                    if (record.Local.Kind == LocalRunKind.WorkflowActivity)
                    {
                        var activity = _load?.ActivityTypes.FirstOrDefault(a => a.FullName == record.Local.TypeName)
                                       ?? throw new InvalidOperationException(Tr.F("Control_ClassNotInDll", record.Local.TypeName));
                        ActivityRunPreparation.PrepareCaptured(record, context, activity, service);
                    }
                    else
                    {
                        CustomApiPreparation.PrepareCaptured(record, context);
                    }
                }
                catch (Exception ex) when (ex is FormatException || ex is InvalidOperationException || ex is System.ServiceModel.FaultException)
                {
                    _engine.Fail(record, ex.Message);
                    return Task.CompletedTask;
                }
                return RunLocal(record);
            });
        }

        #endregion

        #region Clean-up

        /// <summary>
        /// Looks for temporary items (local registry + Dataverse). On launch, the dialog only appears
        /// if there are items from this machine; the Clean up button always shows it.
        /// </summary>
        private void FindOrphans(bool interactive)
        {
            if (Service == null)
            {
                if (interactive) ExecuteMethod(FindOrphansInteractive);
                return;
            }

            var service = Service;
            var organizationUrl = _environment?.OrganizationUrl ?? string.Empty;

            WorkAsync(new WorkAsyncInfo
            {
                Message = Tr.T("Control_LookingForOrphans"),
                IsCancelable = true,
                Work = (worker, args) =>
                {
                    var found = RunCancelable(worker, args, token => new OrphanFinder(service).FindAll());
                    if (args.Cancel) return;

                    // Registry entries whose items no longer exist: the local file is deleted.
                    var ids = new HashSet<Guid>(found.Select(f => f.Id));
                    var running = new HashSet<Guid>();
                    foreach (var entry in _registry.LoadForOrganization(organizationUrl))
                    {
                        if (_session != null && entry.SessionId == _session.Id) continue;
                        var stillThere = (entry.ServiceEndpointId.HasValue && ids.Contains(entry.ServiceEndpointId.Value)) ||
                                         entry.TwinSteps.Any(t => ids.Contains(t.Id));
                        if (!stillThere) _registry.Remove(entry.SessionId);
                        else if (entry.IsOwnerAlive()) running.Add(entry.SessionId); // another XrmToolBox instance on this machine
                    }
                    if (_session != null) running.Add(_session.Id);
                    args.Result = Tuple.Create(found, running);
                },
                PostWorkCallBack = args =>
                {
                    if (args.Cancelled) return;
                    if (args.Error != null)
                    {
                        if (interactive) ToolMessageBox.Show(this, Tr.F("Control_SearchFailed", args.Error.Message), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }

                    var result = (Tuple<List<OrphanArtifact>, HashSet<Guid>>)args.Result;
                    var found = result.Item1;
                    var running = result.Item2;
                    // The relay infrastructure is shared on purpose: listed in "Clean up", never counted as an orphan.
                    var others = found.Where(f => f.LogicalName != OrphanFinder.RelayInfrastructure && (!f.SessionId.HasValue || !running.Contains(f.SessionId.Value))).ToList();
                    _statusOrphans.Text = others.Count == 0 ? Tr.T("Control_NoOrphan") : Tr.F("Control_OrphanCount", others.Count);
                    _statusOrphans.ForeColor = others.Count == 0 ? Ui.Muted : Color.FromArgb(180, 30, 30);

                    var mine = others.Any(f => f.IsFromThisMachine(Environment.MachineName));
                    if (!interactive && !mine) return;
                    if (interactive && found.Count == 0)
                    {
                        ToolMessageBox.Show(this, Tr.T("Control_NoOrphanFound"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }

                    // One clean-up window at a time: the search at startup and the "Clean up" button may overlap.
                    if (_cleanupOpen) return;
                    _cleanupOpen = true;
                    try
                    {
                        using (var dialog = new CleanupDialog(found, Environment.MachineName, _session?.Id, running))
                        {
                            if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Selected.Count == 0) return;
                            DeleteOrphans(dialog.Selected);
                        }
                    }
                    finally
                    {
                        _cleanupOpen = false;
                    }
                }
            });
        }

        private void DeleteOrphans(List<OrphanArtifact> artifacts)
        {
            var service = Service;
            WorkAsync(new WorkAsyncInfo
            {
                Message = Tr.T("Control_RemovingOrphans"),
                IsCancelable = true,
                Work = (worker, args) =>
                {
                    // One item at a time (webhooks last): cancellation stops between two deletions,
                    // and the remaining items still show up at the next clean-up.
                    var finder = new OrphanFinder(service);
                    var results = new List<DeletedArtifact>();
                    foreach (var artifact in artifacts.OrderBy(a => a.LogicalName == "serviceendpoint" ? 1 : 0))
                    {
                        if (worker.CancellationPending) break;
                        results.AddRange(finder.Delete(new[] { artifact }));
                    }
                    args.Result = results;
                },
                PostWorkCallBack = args =>
                {
                    if (args.Error != null)
                    {
                        ToolMessageBox.Show(this, Tr.F("Control_CleanupFailed", args.Error.Message), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }
                    var results = (List<DeletedArtifact>)args.Result;
                    ToolMessageBox.Show(this, string.Join("\n", results.Select(r => r.ToString())), ToolName, MessageBoxButtons.OK,
                        results.Any(r => r.Outcome == DeleteOutcome.Failed) ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
                    FindOrphans(false);
                }
            });
        }

        #endregion

        #region Executions, captures and replay

        private void OnExecutionUpdated(ExecutionRecord record)
        {
            _feed.Add(record);
            _feed.Update(record);
            if (record.Status != ExecutionStatus.Running && record.Status != ExecutionStatus.Received) _detail.RefreshCompleted(record);
            else _detail.MarkDirty(record);
            _statusHost.Text = _host.IsRunning ? Tr.F("Control_StatusHostPid", _host.ProcessId) : string.Empty;
            ShowHeldOperation(record);
        }

        /// <summary>
        /// Faithful execution holding the original operation: banner with "Respond now" one click away, since time
        /// counts (60 s). It disappears as soon as the response has been sent. An ongoing problem (sticky banner) is not replaced.
        /// </summary>
        private void ShowHeldOperation(ExecutionRecord record)
        {
            if (ExecutionDetail.CanRespondNow(record))
            {
                if (_heldBannerRecord == record.Id || (_banner.Visible && !_bannerClose.Visible)) return;
                _heldBannerRecord = record.Id;
                ShowBanner(Tr.F("Control_OperationHeld", record.MessageName, record.EntityName), BannerKind.Warning,
                    Tr.T("Detail_RespondNow"), () => RespondNow(record));
            }
            else if (_heldBannerRecord == record.Id)
            {
                _heldBannerRecord = null;
                if (_bannerClose.Visible) HideBanner();
            }
        }

        /// <summary>"Respond now (200)": releases the original operation while the local execution continues (specification, section 4.5).</summary>
        private void RespondNow(ExecutionRecord record)
        {
            if (record == null) return;
            if (!_engine.RespondNow(record.Id, Tr.T("Control_RespondNowWarning")))
            {
                ToolMessageBox.Show(this, Tr.T("Control_RespondNowUnavailable"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void Replay(ExecutionRecord record, ReplayMode mode)
        {
            if (record == null) return;
            if (_load?.Success != true)
            {
                ToolMessageBox.Show(this, Tr.T("Control_ReplayNeedsDll"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var known = record.Local?.Kind == LocalRunKind.WorkflowActivity
                ? _load.ActivityTypes.Any(a => a.FullName == record.PluginTypeName)
                : _load.PluginTypes.Any(t => t.FullName == record.PluginTypeName);
            if (!known)
            {
                ToolMessageBox.Show(this, Tr.F("Control_ClassNotInDll", record.PluginTypeName), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (mode == ReplayMode.CurrentData && Service == null)
            {
                // XrmToolBox rule: an action that requires a connection opens the connection dialog.
                RequestConnection();
                return;
            }
            if (mode == ReplayMode.CurrentData && _executor == null)
            {
                ToolMessageBox.Show(this, Tr.T("Control_ReplayNeedsConnection"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var step = _steps.FirstOrDefault(s => s.Id == record.StepId) ?? new StepDefinition
            {
                Id = record.StepId,
                Name = record.StepName,
                PluginTypeName = record.PluginTypeName
            };

            if (step.SecureConfigurationUnreadable && step.SecureConfiguration == null)
            {
                // Outside a session: the typed value is only given to this replay, never kept.
                step = new StepDefinition
                {
                    Id = step.Id,
                    Name = step.Name,
                    PluginTypeName = step.PluginTypeName,
                    UnsecureConfiguration = step.UnsecureConfiguration,
                    SecureConfiguration = AskSecureConfiguration(step)
                };
            }

            Task.Run(() => _engine.ReplayAsync(record, step, mode, r => this.InvokeIfNeeded(() => _feed.Add(r, select: true))));
        }

        /// <summary>
        /// Secure configuration not readable with the user's role: masked, optional entry. Empty or cancelled = null,
        /// as the platform passes when there is none. The value is never saved, logged or captured.
        /// </summary>
        private string AskSecureConfiguration(StepDefinition step)
        {
            var value = InputDialog.Ask(this, Tr.T("Control_SecureConfigTitle"), Tr.F("Control_SecureConfigPrompt", step.Name), password: true);
            return string.IsNullOrEmpty(value) ? null : value;
        }

        /// <summary>Typed secure configurations live for one session only.</summary>
        private void ForgetTypedSecureConfigurations()
        {
            foreach (var step in _steps.Where(s => s.SecureConfigurationUnreadable)) step.SecureConfiguration = null;
        }

        /// <summary>Unrecorded call during a faithful replay: execute, empty response, or stop.</summary>
        private UnrecordedCallDecision AskUnrecordedCall(RecordedCall call)
        {
            var decision = UnrecordedCallDecision.Stop;
            Invoke(new Action(() =>
            {
                var answer = ToolMessageBox.Show(this, Tr.F("Control_UnrecordedCall", call.Summary),
                    Tr.F("Control_FaithfulReplayCaption", ToolName), MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                decision = answer == DialogResult.Yes ? UnrecordedCallDecision.ExecuteForReal
                    : answer == DialogResult.No ? UnrecordedCallDecision.EmptyResponse
                    : UnrecordedCallDecision.Stop;
            }));
            return decision;
        }

        private void ImportCapture()
        {
            using (var dialog = new OpenFileDialog { Filter = Tr.T("Control_CaptureFilter"), Multiselect = true })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                foreach (var file in dialog.FileNames)
                {
                    try
                    {
                        _feed.Add(CaptureStore.Read(file), select: true);
                    }
                    catch (Exception ex)
                    {
                        ToolMessageBox.Show(this, Tr.F("Control_CaptureReadFailed", Path.GetFileName(file), ex.Message), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                }
            }
        }

        private void ShowSavedCaptures()
        {
            // The last 200 captures of the connected environment (all of them if none is connected).
            var organizationUrl = (_environment?.OrganizationUrl ?? string.Empty).TrimEnd('/');
            var records = new List<ExecutionRecord>();
            foreach (var file in _captures.List())
            {
                if (records.Count >= 200) break;
                try
                {
                    var record = CaptureStore.Read(file);
                    if (organizationUrl.Length > 0 &&
                        !string.Equals((record.OrganizationUrl ?? string.Empty).TrimEnd('/'), organizationUrl, StringComparison.OrdinalIgnoreCase)) continue;
                    records.Add(record);
                }
                catch (Exception)
                {
                    // Unreadable capture skipped.
                }
            }
            // Same order as before: oldest to newest, so the newest ends up at the top of the feed.
            for (var i = records.Count - 1; i >= 0; i--) _feed.Add(records[i]);
            if (records.Count == 0) ToolMessageBox.Show(this, Tr.T("Control_NoSavedCapture"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void ExportCapture(ExecutionRecord record)
        {
            if (record == null) return;
            if (ToolMessageBox.Show(this, Tr.T("Control_ExportWarning"),
                    ToolName, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            {
                return;
            }

            using (var dialog = new SaveFileDialog { Filter = Tr.T("Control_CaptureFilter"), FileName = CaptureStore.FileNameFor(record) })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    CaptureStore.Write(record, dialog.FileName);
                }
                catch (Exception ex)
                {
                    ToolMessageBox.Show(this, Tr.F("Control_ExportFailed", ex.Message), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void DeleteAllCaptures()
        {
            if (ToolMessageBox.Show(this, Tr.F("Control_DeleteAllConfirm", _captures.Folder), ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            var count = _captures.DeleteAll();
            _feed.Clear();
            _detail.Show(null);
            ToolMessageBox.Show(this, Tr.F("Control_CapturesDeleted", count), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void OpenPipelineInspector(ExecutionRecord record)
        {
            if (record == null) return;

            // Tool missing: XrmToolBox itself shows "Tool '…' was not found. You can install it from the Tool Library".
            // Without a message bus (older host) or on failure, the tool offers the Tool Library instead of doing nothing.
            var handler = OnOutgoingMessage;
            if (handler == null)
            {
                SuggestPipelineInspectorInstall();
                return;
            }

            try
            {
                handler(this, new MessageBusEventArgs(PipelineInspectorToolName)
                {
                    // Format read by Event Pipeline Inspector: "table|message"; a step id as a third part is ignored for now.
                    TargetArgument = $"{record.EntityName}|{record.MessageName}|{record.StepId}"
                });
            }
            catch (Exception ex)
            {
                LogWarning("Event Pipeline Inspector could not be opened: " + ex.Message);
                SuggestPipelineInspectorInstall();
            }
        }

        private void SuggestPipelineInspectorInstall()
        {
            if (ToolMessageBox.Show(this, Tr.T("Control_PipelineInspectorMissing"),
                    ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
            {
                OpenUrl(ToolLibraryUrl);
            }
        }

        /// <summary>Known limitations of local debugging (specification, sections 18 and 21.7).</summary>
        private void ShowLimits()
        {
            ToolMessageBox.Show(this, Tr.T("Control_LimitsText"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        #endregion

        #region Miscellaneous

        private void ShowSettings()
        {
            using (var dialog = new SettingsDialog(_settings))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                // Option B relies on a behavior Microsoft does not document: said when it is turned on, and it can be declined.
                if (dialog.Settings.RelayCaptureFailuresAtOriginalStage && !_settings.RelayCaptureFailuresAtOriginalStage &&
                    ToolMessageBox.Show(this, Tr.T("Relay_OutsideTransactionWarning"), ToolName, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2) != DialogResult.OK)
                {
                    dialog.Settings.RelayCaptureFailuresAtOriginalStage = false;
                }
                var previousScope = _settings.DefaultScope;
                CopySettings(dialog.Settings, _settings);
                _host.SymbolsDirectory = _settings.SymbolsFolder;
                TrySaveSettings();
                ApplyOptionsToUi();

                // The default scope applies to the next session: the current session's scope does not change.
                if (_settings.DefaultScope != previousScope && _session?.IsActive != true)
                {
                    _configuration.ScopeMode = _settings.DefaultScope;
                    ApplyScope();
                }

                if (!string.Equals(_settings.EffectiveCaptureFolder, _captures.Folder, StringComparison.OrdinalIgnoreCase) ||
                    _settings.CapturePurgeDays != _appliedPurgeDays)
                {
                    if (_session?.IsActive == true)
                    {
                        _captureSettingsPending = true;
                        ToolMessageBox.Show(this, Tr.T("Control_CaptureSettingsAfterStop"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    else
                    {
                        ApplyCaptureSettings();
                    }
                }
                UpdateState();
            }
        }

        /// <summary>Captures folder and retention period: applied outside a session, without reopening the tool.</summary>
        private void ApplyCaptureSettings()
        {
            _captureSettingsPending = false;
            if (!string.Equals(_settings.EffectiveCaptureFolder, _captures.Folder, StringComparison.OrdinalIgnoreCase))
            {
                _captures = new CaptureStore(_settings.EffectiveCaptureFolder);
                _engine.Captures = _captures;
            }
            PurgeCaptures();
        }

        private void ApplyPendingCaptureSettings()
        {
            if (_captureSettingsPending) ApplyCaptureSettings();
        }

        private void PurgeCaptures()
        {
            _appliedPurgeDays = _settings.CapturePurgeDays;
            try
            {
                var purged = _captures.Purge(_settings.CapturePurgeDays);
                if (purged > 0) LogInfo($"{purged} capture(s) older than {_settings.CapturePurgeDays} days deleted.");
            }
            catch (Exception ex)
            {
                LogWarning("Capture purge failed: " + ex.Message);
            }
        }

        private static void CopySettings(ToolSettings from, ToolSettings to)
        {
            foreach (var property in typeof(ToolSettings).GetProperties().Where(p => p.CanRead && p.CanWrite))
            {
                property.SetValue(to, property.GetValue(from));
            }
        }

        private void TrySaveSettings()
        {
            try
            {
                _settings.Save();
            }
            catch (Exception ex)
            {
                LogWarning("Settings not saved: " + ex.Message);
            }
        }

        private static string FindHostExecutable()
        {
            var candidates = new[]
            {
                Path.Combine(LivePluginDebuggerPlugin.ToolDirectory, "LPD.PluginHost.exe"),
                Path.Combine(Path.GetDirectoryName(typeof(LivePluginDebuggerControl).Assembly.Location) ?? string.Empty, "LPD.PluginHost.exe")
            };
            return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
        }

        private static void OpenUrl(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception)
            {
                // No default browser.
            }
        }

        private static void OpenFolder(string folder)
        {
            Directory.CreateDirectory(folder);
            OpenUrl(folder);
        }

        public override void ClosingPlugin(PluginCloseInfo info)
        {
            if (_session?.IsActive == true && !info.Silent)
            {
                var answer = ToolMessageBox.Show(this, Tr.T("Control_CloseConfirm"),
                    ToolName, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
                if (answer != DialogResult.OK)
                {
                    info.Cancel = true;
                    return;
                }
            }

            _closing = true;
            StopSessionBlocking();
            _watcher?.Dispose();
            _rebuildTimer?.Dispose();
            _engine.Dispose();
            _host.Dispose();
            _executor?.Dispose();
            TrySaveSettings();
            base.ClosingPlugin(info);
        }

        #endregion
    }
}
