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
using LPD.Core.Session;
using LPD.Listener.Tunnels;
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
    /// Écran principal (spécification, section 13) : configuration à gauche, flux des exécutions au centre,
    /// détail à droite, état de la session en bas.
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
        private ToolStripSplitButton _reload;
        private ToolStripMenuItem _killHost;
        private ToolStripButton _attach;
        private ConfigurationPanel _configuration;
        private ExecutionFeed _feed;
        private ExecutionDetail _detail;
        private Panel _banner;
        private Label _bannerText;
        private Button _bannerAction;
        private Button _bannerClose;
        private Action _bannerCallback;
        private ToolStripStatusLabel _statusSession;
        private ToolStripStatusLabel _statusTunnel;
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
            Tr.SetLanguage(_settings.Language); // avant la construction de l'interface : un changement de langue prend effet à la réouverture
            _captures = new CaptureStore(_settings.EffectiveCaptureFolder);
            _registry = new SessionRegistry(ToolSettings.SessionsFolder);

            // L'hôte charge le SDK Dataverse fourni par XrmToolBox (non embarqué dans l'outil).
            _host = new PluginHostClient(FindHostExecutable(), Path.GetDirectoryName(typeof(IOrganizationService).Assembly.Location));
            _host.Exited += (s, e) => this.InvokeIfNeeded(OnHostExited);

            _engine = new ExecutionEngine(_host, _captures)
            {
                EnsureHostReady = EnsureHostReadyAsync,
                OnUnrecordedCall = AskUnrecordedCall
            };
            _engine.ExecutionUpdated += r => this.InvokeIfNeeded(() => OnExecutionUpdated(r));
            _engine.TraceAdded += (r, t) => this.InvokeIfNeeded(() => _detail.MarkDirty(r));
            _engine.CallAdded += (r, c) => this.InvokeIfNeeded(() => _detail.MarkDirty(r));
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
            // Un autre outil peut transmettre le chemin d'une DLL à déboguer.
            if (message.TargetArgument is string path && File.Exists(path)) LoadAssembly(path);
        }

        #region Interface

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

            var right = new SplitContainer { Dock = DockStyle.Fill, SplitterDistance = 300 };
            right.Panel1.Controls.Add(_feed);
            right.Panel2.Controls.Add(_detail);
            var main = new SplitContainer { Dock = DockStyle.Fill, SplitterDistance = 340, FixedPanel = FixedPanel.Panel1 };
            main.Panel1.Controls.Add(_configuration);
            main.Panel2.Controls.Add(right);
            // Proportions posées une fois la vraie taille connue (au chargement, l'onglet n'a pas encore sa largeur) :
            // configuration 360 px environ, détail assez large pour ses onglets, flux entre les deux.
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
            status.Items.AddRange(new ToolStripItem[] { _statusSession, _statusTunnel, _statusHost, _statusEnvironment, _statusOrphans });

            Controls.Add(main);
            Controls.Add(_banner);
            Controls.Add(toolbar);
            Controls.Add(status);
            ResumeLayout();
        }

        /// <summary>
        /// Options modifiables à tout moment (panneau et paramètres). Le périmètre n'en fait pas partie :
        /// le périmètre par défaut ne vaut que pour une nouvelle session.
        /// </summary>
        private void ApplyOptionsToUi()
        {
            _configuration.ReadOnlyWrites = _settings.ReadOnlyWrites;
            _configuration.BreakAtStart = _settings.BreakAtStart;
            _configuration.SimulateStage = _settings.SimulateStage;
            ApplyOptions();
        }

        private void UpdateState()
        {
            var active = _session?.IsActive == true;
            var selected = _configuration.GetSelectedSteps();

            _start.Enabled = !active && _load?.Success == true && selected.Count > 0;
            _stop.Enabled = active;
            _reload.Enabled = !string.IsNullOrEmpty(_assemblyPath);
            _killHost.Enabled = _host.IsRunning;
            _attach.Enabled = _host.IsRunning;
            _assemblyCombo.Enabled = !active;
            _configuration.Locked = active;

            if (active)
            {
                var twins = _session.Twins;
                var fidelity = twins.All(t => t.Plan.Fidelity == FidelityMode.Comfortable) ? Tr.T("Control_FidelityComfortable")
                    : twins.All(t => t.Plan.Fidelity == FidelityMode.Faithful) ? Tr.T("Control_FidelityFaithful") : Tr.T("Control_FidelityMixed");
                _statusSession.Text = Tr.F("Control_StatusSessionActive", twins.Count, fidelity, _session.Scope.Describe());
                _statusSession.ForeColor = Color.FromArgb(22, 120, 46);
                _statusTunnel.Text = _session.PublicUrl?.ToString() ?? string.Empty;
                _statusTunnel.ToolTipText = Tr.T("Control_TunnelCopyTip");
            }
            else
            {
                _statusSession.Text = _load?.Success == true ? Tr.F("Control_StatusNoSessionSelected", selected.Count) : Tr.T("Control_StatusNoSessionLoadDll");
                _statusSession.ForeColor = Ui.Muted;
                _statusTunnel.Text = string.Empty;
            }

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
        /// Bandeau d'état. Un problème en cours (<paramref name="sticky"/> : hôte arrêté, erreur du listener ou du tunnel)
        /// ne se ferme pas : il reste jusqu'au bandeau suivant (retour à la normale, arrêt de la session…).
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

        #region Connexion

        private void OnLoad(object sender, EventArgs e)
        {
            PurgeCaptures();

            if (Service != null) OnConnected();

            // Avertissement sur les données au premier lancement de l'outil (spécification, section 16), une seule fois.
            if (!_settings.DataWarningAcknowledged) BeginInvoke(new Action(ShowDataWarningOnce));
        }

        private void ShowDataWarningOnce()
        {
            if (_settings.DataWarningAcknowledged || IsDisposed) return;
            _settings.DataWarningAcknowledged = true;
            TrySaveSettings();
            MessageBox.Show(this, Tr.T("Control_DataWarningFirstLaunch"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        public override void UpdateConnection(IOrganizationService newService, ConnectionDetail detail, string actionName, object parameter)
        {
            // La session est liée à l'environnement : on l'arrête (et on nettoie) avant de changer de connexion.
            if (_session?.IsActive == true)
            {
                MessageBox.Show(this, Tr.T("Control_ConnectionChanging"),
                    ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                StopSessionBlocking();
            }

            base.UpdateConnection(newService, detail, actionName, parameter);
            OnConnected();
        }

        private void OnConnected()
        {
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
                        // DLL chargée avant la connexion : retenue pour cet environnement, puis recherche des steps.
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
                // On-premises ou version ancienne : type inconnu, aucun environnement n'est bloqué.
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
                MessageBox.Show(this, Tr.T("Control_StopBeforeChangingDll"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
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
                        MessageBox.Show(this, Tr.F("Control_DllLoadFailed", args.Error?.Message ?? result?.Error), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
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
                        // Charger une DLL ne demande pas de connexion : les steps seront cherchés à la connexion.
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
                    // Chargement annulé : hôte arrêté, il recharge la DLL courante à la prochaine exécution.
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
        /// Exécute un travail long que l'utilisateur peut annuler (spécification, section 13.2) : à l'annulation,
        /// le jeton est signalé et le résultat abandonné (une requête Dataverse déjà partie se termine en arrière-plan).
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

        /// <summary>Relance l'hôte et recharge la DLL courante s'il s'est arrêté (plantage, boucle infinie tuée).</summary>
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
                }
            });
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

        /// <summary>Plusieurs événements par compilation : on attend que l'écriture soit terminée.</summary>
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
                MessageBox.Show(this, Tr.T("Control_ReloadBusyConfirm"),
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
        /// Tue l'hôte tout de suite (exécution bloquée dans une boucle infinie, spécification, section 20.4) puis le relance
        /// avec la DLL courante. L'exécution en cours se termine en « erreur de l'hôte ».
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
                    // Sans attendre le verrou : l'exécution bloquée peut le tenir ; Kill() fait échouer les appels en attente.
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
                MessageBox.Show(this, Tr.T("Control_HostNotRunning"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Clipboard.SetText(_host.ProcessId.ToString());
            MessageBox.Show(this, Tr.F("Control_AttachInstructions", _host.ProcessId.ToString()),
                ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        #endregion

        #region Session

        private void ApplyOptions()
        {
            _settings.ReadOnlyWrites = _configuration.ReadOnlyWrites;
            _settings.BreakAtStart = _configuration.BreakAtStart;
            _settings.SimulateStage = _configuration.SimulateStage;

            _engine.Options = new RunOptions
            {
                ReadOnlyWrites = _settings.ReadOnlyWrites,
                BreakAtStart = _settings.BreakAtStart,
                LaunchDebugger = _settings.LaunchDebugger,
                ReuseInstance = _settings.ReuseInstance,
                EnvironmentId = _environment?.EnvironmentId,
                TenantId = _environment?.TenantId ?? Guid.Empty
            };
            TrySaveSettings();
        }

        private CallerScope BuildScope()
        {
            var users = _settings.UsersFor(_environment?.OrganizationUrl ?? string.Empty);
            _configuration.SetScopeUserCount(users.Count);
            return new CallerScope(_configuration.ScopeMode, _environment?.UserId ?? Guid.Empty, users.Select(u => u.Id));
        }

        /// <summary>Le périmètre change à tout moment, sans redémarrer la session.</summary>
        private void ApplyScope()
        {
            var scope = BuildScope();
            if (_session != null)
            {
                _session.Scope = scope;
                // Passage à « Tous les appels » en session avec des jumeaux asynchrones (spécification, section 7).
                if (_session.AllCallsCreatesSystemJobs) ShowBanner(Tr.T("Session_AllCallsSystemJobs"), BannerKind.Warning);
            }
            UpdateState();
        }

        // ExecuteMethod : XrmToolBox refuse les lambdas (il rappelle la méthode par son nom après la connexion).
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

        /// <summary>Ouvre la fenêtre de connexion de XrmToolBox ; la suite se fait dans UpdateConnection.</summary>
        private void RequestConnection() => ExecuteMethod(AfterConnection);

        private void AfterConnection()
        {
            // Rien : UpdateConnection lit l'environnement et cherche les steps de la DLL chargée.
        }

        private void FindOrphansInteractive() => FindOrphans(true);

        private void StartSession() => ExecuteMethod(StartSessionCore);

        private void StartSessionCore()
        {
            if (_environment == null || _load?.Success != true) return;

            var selected = _configuration.GetSelectedSteps();
            if (selected.Count == 0) return;

            // Filet de sécurité : l'avertissement est normalement montré au premier lancement de l'outil.
            if (!_settings.DataWarningAcknowledged)
            {
                var accept = MessageBox.Show(this, Tr.T("Control_DataWarning"),
                    ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (accept != DialogResult.Yes) return;
                _settings.DataWarningAcknowledged = true;
                TrySaveSettings();
            }

            // Configuration sécurisée illisible : saisie manuelle masquée.
            foreach (var step in selected.Select(s => s.Step).Where(s => s.SecureConfigurationUnreadable && s.SecureConfiguration == null))
            {
                step.SecureConfiguration = InputDialog.Ask(this, Tr.T("Control_SecureConfigTitle"),
                    Tr.F("Control_SecureConfigPrompt", step.Name),
                    password: true) ?? string.Empty;
            }

            if (!ConfirmCreation(selected)) return;

            var service = Service;
            var scope = BuildScope();
            var session = new DebugSession(service, _environment, _settings, _engine, _registry, scope);
            session.ExecutionReceived += r => this.InvokeIfNeeded(() => _feed.Add(r));
            session.IgnoredCountChanged += count => this.InvokeIfNeeded(() => _feed.SetIgnored(count));
            // UpdateState : la barre d'état reprend l'URL du tunnel, qui change après une reconnexion.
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

                        session.Start(selected, Progress, cancel.Token);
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
                    if (session.HasSynchronousTwins) notes.Add(Tr.T("Control_NoteFaithfulWait"));
                    if (session.Scope.Mode == CallerScopeMode.All && session.Twins.Any(t => !t.Plan.IsSynchronous))
                    {
                        notes.Add(Tr.T("Control_NoteSystemJobs"));
                    }
                    ShowBanner(Tr.F("Control_SessionActiveBanner", _host.ProcessId) +
                               (notes.Count > 0 ? " — " + string.Join("; ", notes) + "." : "."),
                        session.HasSynchronousTwins ? BannerKind.Warning : BannerKind.Info,
                        _settings.LaunchDebugger ? null : Tr.T("Control_AttachVs"), _settings.LaunchDebugger ? null : (Action)AttachVisualStudio);
                }
            });
        }

        /// <summary>Récapitulatif avant toute création (spécification, sections 8.1 et 13.2).</summary>
        private bool ConfirmCreation(IList<SelectedStep> selected)
        {
            var images = selected.Sum(s =>
            {
                var plan = TwinStepCalculator.Compute(s.Step, s.Fidelity);
                return s.Step.Images.Count(i => TwinStepCalculator.TwinImageType(i, plan).HasValue);
            });

            var lines = new List<string>
            {
                Tr.F("Control_ConfirmEnvironment", _environment.FriendlyName, _environment.OrganizationUrl),
                "",
                Tr.F("Control_ConfirmWillCreate", selected.Count, images)
            };
            foreach (var s in selected)
            {
                var plan = TwinStepCalculator.Compute(s.Step, s.Fidelity);
                var fidelity = s.Fidelity == FidelityMode.Faithful ? Tr.T("Control_FidelityFaithful") : Tr.T("Control_FidelityComfortable");
                lines.Add(Tr.F("Control_ConfirmStepLine", s.Step.Name, EnumText.Stage(plan.Stage), EnumText.Mode(plan.Mode), plan.Rank, fidelity));
            }
            lines.Add("");
            lines.Add(Tr.T("Control_ConfirmNamedRemoved"));

            var production = _environment.IsProduction && _settings.ProductionWarning;
            if (production)
            {
                lines.Insert(0, Tr.T("Control_ConfirmProduction"));
                lines.Insert(1, "");
                if (selected.Any(s => TwinStepCalculator.Compute(s.Step, s.Fidelity).IsSynchronous))
                {
                    lines.Add(Tr.T("Control_ConfirmFaithfulProduction"));
                }
                lines.Add(Tr.T("Control_ConfirmWarningCanBeDisabled"));
            }
            lines.Add("");
            lines.Add(Tr.T("Control_ConfirmStart"));

            return MessageBox.Show(this, string.Join(Environment.NewLine, lines), ToolName, MessageBoxButtons.YesNo,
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
            var missing = PrivilegeChecker.FindMissing(service, _environment.UserId);
            if (missing != null && missing.Count > 0) throw new MissingPrivilegesException(missing);

            if (_settings.TunnelType != TunnelKind.DevTunnels) return;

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
                case DevTunnelLoginRequiredException login:
                    if (MessageBox.Show(this, Tr.T("Control_DevTunnelLogin"),
                            ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    {
                        WaitForDevTunnelLogin(login.Executable);
                    }
                    break;
                case FileNotFoundException notFound when notFound.Message.Contains("devtunnel"):
                    var answer = MessageBox.Show(this, Tr.F("Control_DevTunnelDownloadAsk", DevTunnelProvider.DownloadedPath),
                        ToolName, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (answer == DialogResult.Yes) DownloadDevTunnel();
                    else if (answer == DialogResult.No) OpenUrl(DevTunnelProvider.InstallUrl);
                    break;
                default:
                    MessageBox.Show(this, Tr.F("Control_StartFailed", error.Message),
                        ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    break;
            }
        }

        /// <summary>Premier usage sans CLI : téléchargement de la CLI officielle (signée Microsoft), puis reprise du démarrage.</summary>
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
                        if (MessageBox.Show(this, Tr.F("Control_DevTunnelDownloadFailed", args.Error.Message, DevTunnelProvider.InstallUrl),
                                ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                        {
                            OpenUrl(DevTunnelProvider.InstallUrl);
                        }
                        return;
                    }
                    LogInfo("devtunnel downloaded: " + args.Result);
                    StartSession(); // la connexion du compte est demandée à la suite si besoin
                }
            });
        }

        /// <summary>
        /// Connexion unique de la CLI : la fenêtre de connexion s'ouvre dans le navigateur, l'outil attend qu'elle aboutisse
        /// (5 minutes au plus) puis reprend le démarrage de la session.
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
                    else if (args.Error == null && !args.Cancelled) MessageBox.Show(this, Tr.T("Control_DevTunnelLoginTimeout"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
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

        private void StopSession()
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
                    MessageBox.Show(this, summary, ToolName, MessageBoxButtons.OK, failed.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
                }
            });
        }

        /// <summary>Arrêt synchrone (fermeture de l'outil, changement de connexion).</summary>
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
                Cursor.Current = cursor;
            }

            if (_closing) return;
            HideBanner(); // un problème de la session arrêtée n'est plus d'actualité
            ApplyPendingCaptureSettings();
        }

        #endregion

        #region Nettoyage

        /// <summary>
        /// Recherche des éléments temporaires (registre local + Dataverse). Au lancement, la fenêtre n'apparaît
        /// que s'il y a des éléments de ce poste ; le bouton Nettoyer l'affiche toujours.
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

                    // Entrées du registre dont plus rien n'existe : le fichier local est supprimé.
                    var ids = new HashSet<Guid>(found.Select(f => f.Id));
                    var running = new HashSet<Guid>();
                    foreach (var entry in _registry.LoadForOrganization(organizationUrl))
                    {
                        if (_session != null && entry.SessionId == _session.Id) continue;
                        var stillThere = (entry.ServiceEndpointId.HasValue && ids.Contains(entry.ServiceEndpointId.Value)) ||
                                         entry.TwinSteps.Any(t => ids.Contains(t.Id));
                        if (!stillThere) _registry.Remove(entry.SessionId);
                        else if (entry.IsOwnerAlive()) running.Add(entry.SessionId); // autre instance de XrmToolBox sur ce poste
                    }
                    if (_session != null) running.Add(_session.Id);
                    args.Result = Tuple.Create(found, running);
                },
                PostWorkCallBack = args =>
                {
                    if (args.Cancelled) return;
                    if (args.Error != null)
                    {
                        if (interactive) MessageBox.Show(this, Tr.F("Control_SearchFailed", args.Error.Message), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }

                    var result = (Tuple<List<OrphanArtifact>, HashSet<Guid>>)args.Result;
                    var found = result.Item1;
                    var running = result.Item2;
                    var others = found.Where(f => !f.SessionId.HasValue || !running.Contains(f.SessionId.Value)).ToList();
                    _statusOrphans.Text = others.Count == 0 ? Tr.T("Control_NoOrphan") : Tr.F("Control_OrphanCount", others.Count);
                    _statusOrphans.ForeColor = others.Count == 0 ? Ui.Muted : Color.FromArgb(180, 30, 30);

                    var mine = others.Any(f => f.IsFromThisMachine(Environment.MachineName));
                    if (!interactive && !mine) return;
                    if (interactive && found.Count == 0)
                    {
                        MessageBox.Show(this, Tr.T("Control_NoOrphanFound"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }

                    using (var dialog = new CleanupDialog(found, Environment.MachineName, _session?.Id, running))
                    {
                        if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Selected.Count == 0) return;
                        DeleteOrphans(dialog.Selected);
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
                    // Un élément à la fois (webhooks en dernier) : l'annulation s'arrête entre deux suppressions,
                    // les éléments restants apparaissent encore au prochain nettoyage.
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
                        MessageBox.Show(this, Tr.F("Control_CleanupFailed", args.Error.Message), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }
                    var results = (List<DeletedArtifact>)args.Result;
                    MessageBox.Show(this, string.Join("\n", results.Select(r => r.ToString())), ToolName, MessageBoxButtons.OK,
                        results.Any(r => r.Outcome == DeleteOutcome.Failed) ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
                    FindOrphans(false);
                }
            });
        }

        #endregion

        #region Exécutions, captures et rejeu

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
        /// Exécution fidèle qui retient l'opération d'origine : bandeau avec « Répondre maintenant » à portée de clic, le temps
        /// compte (60 s). Il disparaît dès que la réponse est partie. Un problème en cours (bandeau fixe) n'est pas remplacé.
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

        /// <summary>« Répondre maintenant (200) » : libère l'opération d'origine, l'exécution locale continue (spécification, section 4.5).</summary>
        private void RespondNow(ExecutionRecord record)
        {
            if (record == null) return;
            if (!_engine.RespondNow(record.Id, Tr.T("Control_RespondNowWarning")))
            {
                MessageBox.Show(this, Tr.T("Control_RespondNowUnavailable"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void Replay(ExecutionRecord record, ReplayMode mode)
        {
            if (record == null) return;
            if (_load?.Success != true)
            {
                MessageBox.Show(this, Tr.T("Control_ReplayNeedsDll"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (_load.PluginTypes.All(t => t.FullName != record.PluginTypeName))
            {
                MessageBox.Show(this, Tr.F("Control_ClassNotInDll", record.PluginTypeName), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (mode == ReplayMode.CurrentData && Service == null)
            {
                // Règle XrmToolBox : une action qui demande une connexion ouvre la fenêtre de connexion.
                RequestConnection();
                return;
            }
            if (mode == ReplayMode.CurrentData && _executor == null)
            {
                MessageBox.Show(this, Tr.T("Control_ReplayNeedsConnection"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var step = _steps.FirstOrDefault(s => s.Id == record.StepId) ?? new StepDefinition
            {
                Id = record.StepId,
                Name = record.StepName,
                PluginTypeName = record.PluginTypeName
            };

            Task.Run(() => _engine.ReplayAsync(record, step, mode, r => this.InvokeIfNeeded(() => _feed.Add(r, select: true))));
        }

        /// <summary>Appel non enregistré pendant un rejeu fidèle : exécuter, réponse vide, ou arrêter.</summary>
        private UnrecordedCallDecision AskUnrecordedCall(RecordedCall call)
        {
            var decision = UnrecordedCallDecision.Stop;
            Invoke(new Action(() =>
            {
                var answer = MessageBox.Show(this, Tr.F("Control_UnrecordedCall", call.Summary),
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
                        MessageBox.Show(this, Tr.F("Control_CaptureReadFailed", Path.GetFileName(file), ex.Message), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                }
            }
        }

        private void ShowSavedCaptures()
        {
            // Les 200 dernières captures de l'environnement connecté (toutes si aucun n'est connecté).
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
                    // Capture illisible ignorée.
                }
            }
            // Même ordre qu'avant : de la plus ancienne à la plus récente, la plus récente arrive en tête du flux.
            for (var i = records.Count - 1; i >= 0; i--) _feed.Add(records[i]);
            if (records.Count == 0) MessageBox.Show(this, Tr.T("Control_NoSavedCapture"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void ExportCapture(ExecutionRecord record)
        {
            if (record == null) return;
            if (MessageBox.Show(this, Tr.T("Control_ExportWarning"),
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
                    MessageBox.Show(this, Tr.F("Control_ExportFailed", ex.Message), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void DeleteAllCaptures()
        {
            if (MessageBox.Show(this, Tr.F("Control_DeleteAllConfirm", _captures.Folder), ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            var count = _captures.DeleteAll();
            _feed.Clear();
            _detail.Show(null);
            MessageBox.Show(this, Tr.F("Control_CapturesDeleted", count), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void OpenPipelineInspector(ExecutionRecord record)
        {
            if (record == null) return;

            // Outil absent : XrmToolBox affiche lui-même « Tool '…' was not found. You can install it from the Tool Library ».
            // Sans bus de messages (hôte ancien) ou en cas d'échec, l'outil propose la Tool Library au lieu de ne rien faire.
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
                    // Format lu par Event Pipeline Inspector : "table|message" ; l'id du step en 3e partie est ignoré pour l'instant.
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
            if (MessageBox.Show(this, Tr.T("Control_PipelineInspectorMissing"),
                    ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
            {
                OpenUrl(ToolLibraryUrl);
            }
        }

        /// <summary>Limites connues du débogage local (spécification, sections 18 et 21.7).</summary>
        private void ShowLimits()
        {
            MessageBox.Show(this, Tr.T("Control_LimitsText"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        #endregion

        #region Divers

        private void ShowSettings()
        {
            using (var dialog = new SettingsDialog(_settings))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                var previousScope = _settings.DefaultScope;
                CopySettings(dialog.Settings, _settings);
                TrySaveSettings();
                ApplyOptionsToUi();

                // Le périmètre par défaut vaut pour la prochaine session : celui de la session en cours ne change pas.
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
                        MessageBox.Show(this, Tr.T("Control_CaptureSettingsAfterStop"), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    else
                    {
                        ApplyCaptureSettings();
                    }
                }
                UpdateState();
            }
        }

        /// <summary>Dossier des captures et délai de purge : appliqués hors session, sans réouvrir l'outil.</summary>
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
                // Pas de navigateur par défaut.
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
                var answer = MessageBox.Show(this, Tr.T("Control_CloseConfirm"),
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
