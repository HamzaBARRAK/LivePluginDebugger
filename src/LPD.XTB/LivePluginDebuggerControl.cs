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
        private readonly CaptureStore _captures;
        private readonly SessionRegistry _registry;
        private readonly PluginHostClient _host;
        private readonly ExecutionEngine _engine;
        private readonly SemaphoreSlim _hostLock = new SemaphoreSlim(1, 1);

        private ToolStripComboBox _assemblyCombo;
        private ToolStripButton _start;
        private ToolStripButton _stop;
        private ToolStripButton _reload;
        private ToolStripButton _attach;
        private ConfigurationPanel _configuration;
        private ExecutionFeed _feed;
        private ExecutionDetail _detail;
        private Panel _banner;
        private Label _bannerText;
        private Button _bannerAction;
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
                this.InvokeIfNeeded(() => ShowBanner("Capture not saved to disk: " + ex.Message, BannerKind.Warning));
            };

            BuildUi();
            ApplySettingsToUi();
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
            _assemblyCombo = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320, ToolTipText = "Recent DLLs for this connection" };
            _assemblyCombo.ComboBox.DisplayMember = "Display";
            _assemblyCombo.SelectedIndexChanged += (s, e) =>
            {
                if (_assemblyCombo.SelectedItem is RecentItem item && !string.Equals(item.Path, _assemblyPath, StringComparison.OrdinalIgnoreCase)) LoadAssembly(item.Path);
            };
            toolbar.Items.Add(_assemblyCombo);
            toolbar.Items.Add(new ToolStripButton("Browse…", null, (s, e) => BrowseAssembly()));
            toolbar.Items.Add(new ToolStripSeparator());

            _start = new ToolStripButton("▶ Start", null, (s, e) => StartSession()) { Font = new Font(toolbar.Font, FontStyle.Bold), ForeColor = Color.FromArgb(22, 120, 46) };
            _stop = new ToolStripButton("■ Stop", null, (s, e) => StopSession()) { Font = new Font(toolbar.Font, FontStyle.Bold), ForeColor = Color.FromArgb(180, 30, 30) };
            toolbar.Items.Add(_start);
            toolbar.Items.Add(_stop);
            toolbar.Items.Add(new ToolStripSeparator());

            _reload = new ToolStripButton("⟳ Reload", null, (s, e) => ReloadAssembly()) { ToolTipText = "Reload the DLL after a build (restarts the host process)" };
            _attach = new ToolStripButton("Attach VS", null, (s, e) => AttachVisualStudio()) { ToolTipText = "Copy the host process id to attach Visual Studio" };
            toolbar.Items.Add(_reload);
            toolbar.Items.Add(_attach);
            toolbar.Items.Add(new ToolStripSeparator());

            var captures = new ToolStripDropDownButton("Captures");
            captures.DropDownItems.Add("Open capture file…", null, (s, e) => ImportCapture());
            captures.DropDownItems.Add("Show saved captures", null, (s, e) => ShowSavedCaptures());
            captures.DropDownItems.Add("Open captures folder", null, (s, e) => OpenFolder(_captures.Folder));
            captures.DropDownItems.Add(new ToolStripSeparator());
            captures.DropDownItems.Add("Clear executions list", null, (s, e) => _feed.Clear());
            captures.DropDownItems.Add("Delete all captures…", null, (s, e) => DeleteAllCaptures());
            toolbar.Items.Add(captures);

            toolbar.Items.Add(new ToolStripButton("Clean up", null, (s, e) => FindOrphans(true)) { ToolTipText = "Find and remove temporary elements left in the environment" });
            toolbar.Items.Add(new ToolStripButton("Settings", null, (s, e) => ShowSettings()));
            toolbar.Items.Add(new ToolStripButton("Help", null, (s, e) => OpenUrl(HelpUrl)) { Alignment = ToolStripItemAlignment.Right });

            _banner = new Panel { Dock = DockStyle.Top, Height = 30, Visible = false, Padding = new Padding(6, 4, 6, 4) };
            _bannerText = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
            _bannerAction = new Button { Dock = DockStyle.Right, AutoSize = true, Visible = false };
            _bannerAction.Click += (s, e) => _bannerCallback?.Invoke();
            var bannerClose = new Button { Text = "✕", Dock = DockStyle.Right, Width = 28, FlatStyle = FlatStyle.Flat };
            bannerClose.FlatAppearance.BorderSize = 0;
            bannerClose.Click += (s, e) => _banner.Visible = false;
            _banner.Controls.Add(_bannerText);
            _banner.Controls.Add(_bannerAction);
            _banner.Controls.Add(bannerClose);

            _configuration = new ConfigurationPanel();
            _configuration.SelectionChanged += (s, e) => UpdateState();
            _configuration.ScopeChanged += (s, e) => ApplyScope();
            _configuration.UsersRequested += (s, e) => PickUsers();
            _configuration.OptionsChanged += (s, e) => ApplyOptions();

            _feed = new ExecutionFeed();
            _feed.SelectedRecordChanged += (s, record) => _detail.Show(record);

            _detail = new ExecutionDetail();
            _detail.ReplayRequested += (s, mode) => Replay(_detail.Record, mode);
            _detail.ExportRequested += (s, e) => ExportCapture(_detail.Record);
            _detail.PipelineInspectorRequested += (s, e) => OpenPipelineInspector(_detail.Record);

            var right = new SplitContainer { Dock = DockStyle.Fill, SplitterDistance = 300 };
            right.Panel1.Controls.Add(_feed);
            right.Panel2.Controls.Add(_detail);
            var main = new SplitContainer { Dock = DockStyle.Fill, SplitterDistance = 340, FixedPanel = FixedPanel.Panel1 };
            main.Panel1.Controls.Add(_configuration);
            main.Panel2.Controls.Add(right);
            Load += (s, e) =>
            {
                main.SplitterDistance = Math.Min(360, Math.Max(250, Width / 4));
                right.SplitterDistance = Math.Max(300, (right.Width - right.SplitterWidth) * 45 / 100);
            };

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

        private void ApplySettingsToUi()
        {
            _configuration.ScopeMode = _settings.DefaultScope;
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
            _attach.Enabled = _host.IsRunning;
            _assemblyCombo.Enabled = !active;
            _configuration.Locked = active;

            if (active)
            {
                var twins = _session.Twins;
                var fidelity = twins.All(t => t.Plan.Fidelity == FidelityMode.Comfortable) ? "comfortable"
                    : twins.All(t => t.Plan.Fidelity == FidelityMode.Faithful) ? "faithful" : "mixed fidelity";
                _statusSession.Text = $"● Session active · {twins.Count} step(s) · {fidelity} · {_session.Scope.Describe()}";
                _statusSession.ForeColor = Color.FromArgb(22, 120, 46);
                _statusTunnel.Text = _session.PublicUrl?.ToString() ?? string.Empty;
                _statusTunnel.ToolTipText = "Click to copy the tunnel URL";
            }
            else
            {
                _statusSession.Text = _load?.Success == true ? $"○ No session · {selected.Count} step(s) selected" : "○ No session · load a DLL";
                _statusSession.ForeColor = Ui.Muted;
                _statusTunnel.Text = string.Empty;
            }

            _statusHost.Text = _host.IsRunning ? $"Host PID {_host.ProcessId}" : string.Empty;

            if (_environment == null)
            {
                _statusEnvironment.Text = "Not connected";
                _statusEnvironment.BackColor = Color.Transparent;
                _statusEnvironment.ForeColor = Ui.Muted;
            }
            else
            {
                _statusEnvironment.Text = $"{_environment.FriendlyName} · {(_environment.IsProduction ? "PRODUCTION" : _environment.EnvironmentType)}";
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

        private void ShowBanner(string text, BannerKind kind, string actionText = null, Action action = null)
        {
            _bannerText.Text = text;
            _banner.BackColor = kind == BannerKind.Error ? Ui.ErrorBack : kind == BannerKind.Warning ? Ui.WarningBack : Ui.InfoBack;
            _bannerCallback = action;
            _bannerAction.Text = actionText ?? string.Empty;
            _bannerAction.Visible = action != null;
            _banner.Visible = true;
        }

        private void HideBanner() => _banner.Visible = false;

        #endregion

        #region Connexion

        private void OnLoad(object sender, EventArgs e)
        {
            try
            {
                var purged = _captures.Purge(_settings.CapturePurgeDays);
                if (purged > 0) LogInfo($"{purged} capture(s) older than {_settings.CapturePurgeDays} days deleted.");
            }
            catch (Exception ex)
            {
                LogWarning("Capture purge failed: " + ex.Message);
            }

            if (Service != null) OnConnected();
        }

        public override void UpdateConnection(IOrganizationService newService, ConnectionDetail detail, string actionName, object parameter)
        {
            // La session est liée à l'environnement : on l'arrête (et on nettoie) avant de changer de connexion.
            if (_session?.IsActive == true)
            {
                MessageBox.Show(this, "The connection is changing: the debugging session is stopped and its temporary elements removed first.",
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
                Message = "Reading the environment…",
                Work = (worker, args) => args.Result = ReadEnvironment(service, detail),
                PostWorkCallBack = args =>
                {
                    if (args.Error != null)
                    {
                        ShowBanner("Environment could not be read: " + args.Error.Message, BannerKind.Error);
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
                    if (!string.IsNullOrEmpty(_assemblyPath) && _load?.Success == true) DiscoverSteps();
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
                EnvironmentType = "unknown type"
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
                Title = "Plugin assembly to debug",
                Filter = "Plugin assembly (*.dll)|*.dll",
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
                MessageBox.Show(this, "Stop the session before changing the DLL.", ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            WorkAsync(new WorkAsyncInfo
            {
                Message = "Loading " + Path.GetFileName(path) + "…",
                Work = (worker, args) => args.Result = RestartHostAndLoad(path),
                PostWorkCallBack = args =>
                {
                    var result = args.Error == null ? (LoadResult)args.Result : null;
                    if (result == null || !result.Success)
                    {
                        MessageBox.Show(this, "The DLL could not be loaded:\n" + (args.Error?.Message ?? result?.Error), ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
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
                        ShowBanner("No public class implementing Microsoft.Xrm.Sdk.IPlugin was found in this DLL.", BannerKind.Warning);
                    }
                    else
                    {
                        ExecuteMethod(DiscoverSteps);
                    }
                }
            });
        }

        private LoadResult RestartHostAndLoad(string path)
        {
            _hostLock.Wait();
            try
            {
                _host.Stop();
                _host.StartAsync().GetAwaiter().GetResult();
                return _host.LoadAsync(path).GetAwaiter().GetResult();
            }
            finally
            {
                _hostLock.Release();
            }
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
                    ShowBanner($"The host process was restarted (PID {_host.ProcessId}): reattach Visual Studio.", BannerKind.Warning, "Attach VS", AttachVisualStudio);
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

            WorkAsync(new WorkAsyncInfo
            {
                Message = "Looking for registered steps…",
                Work = (worker, args) => args.Result = new StepDiscovery(Service).Discover(names),
                PostWorkCallBack = args =>
                {
                    if (args.Error != null)
                    {
                        ShowBanner("Steps could not be read: " + args.Error.Message, BannerKind.Error);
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
                yield return $"Local DLL version {_load.AssemblyVersion} differs from the registered assembly ({string.Join(", ", mismatches)}): " +
                             "the local code is not the deployed code.";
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
                        ShowBanner($"{Path.GetFileName(_assemblyPath)} was rebuilt at {DateTime.Now:HH:mm:ss}.", BannerKind.Info, "Reload", ReloadAssembly);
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
                MessageBox.Show(this, "An execution is in progress (maybe paused in Visual Studio). Reloading restarts the host process and aborts it. Continue?",
                    ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                return;
            }

            var path = _assemblyPath;
            var previousTypes = _load?.PluginTypes.Select(t => t.FullName).ToList() ?? new List<string>();

            WorkAsync(new WorkAsyncInfo
            {
                Message = "Reloading " + Path.GetFileName(path) + "…",
                Work = (worker, args) => args.Result = RestartHostAndLoad(path),
                PostWorkCallBack = args =>
                {
                    var result = args.Error == null ? (LoadResult)args.Result : null;
                    if (result == null || !result.Success)
                    {
                        ShowBanner("Reload failed: " + (args.Error?.Message ?? result?.Error), BannerKind.Error, "Retry", ReloadAssembly);
                        UpdateState();
                        return;
                    }

                    _load = result;
                    var typesChanged = !previousTypes.SequenceEqual(result.PluginTypes.Select(t => t.FullName));
                    if (typesChanged && _session?.IsActive != true) DiscoverSteps();
                    else _configuration.ShowAssembly(_load, _steps, _settings.DefaultFidelity, AssemblyWarnings());

                    UpdateState();
                    if (_settings.LaunchDebugger) ShowBanner($"DLL reloaded at {DateTime.Now:HH:mm:ss}.", BannerKind.Info);
                    else ShowBanner($"DLL reloaded at {DateTime.Now:HH:mm:ss}: reattach Visual Studio to the new host process (PID {_host.ProcessId}).",
                        BannerKind.Info, "Attach VS", AttachVisualStudio);
                }
            });
        }

        private void OnHostExited()
        {
            if (_closing) return;
            UpdateState();
            ShowBanner("The host process stopped (crash, infinite loop killed, or closed by Visual Studio). It restarts on the next execution.",
                BannerKind.Warning, "Restart now", () => Task.Run(EnsureHostReadyAsync));
        }

        private void AttachVisualStudio()
        {
            if (!_host.IsRunning)
            {
                MessageBox.Show(this, "The host process is not running: load a DLL first.", ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Clipboard.SetText(_host.ProcessId.ToString());
            MessageBox.Show(this,
                $"Host process: LPD.PluginHost.exe, PID {_host.ProcessId} (copied to the clipboard).\n\n" +
                "Visual Studio: Debug › Attach to Process (Ctrl+Alt+P), filter on the PID, code type \"Managed (.NET Framework 4.x)\".\n" +
                "VS Code: \"type\": \"clr\", \"request\": \"attach\", \"processId\": " + _host.ProcessId + ".\n\n" +
                "Tip: the \"Launch debugger\" setting lets you pick the Visual Studio instance on the first execution instead.",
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
            if (_session != null) _session.Scope = scope;
            UpdateState();
        }

        private void PickUsers()
        {
            ExecuteMethod(() =>
            {
                var current = _settings.UsersFor(_environment?.OrganizationUrl ?? string.Empty);
                using (var dialog = new UserPickerDialog(Service, current, _environment?.UserId ?? Guid.Empty, _environment?.UserName))
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    _settings.SetUsers(_environment?.OrganizationUrl ?? string.Empty, dialog.SelectedUsers);
                    TrySaveSettings();
                    ApplyScope();
                }
            });
        }

        private void StartSession() => ExecuteMethod(StartSessionCore);

        private void StartSessionCore()
        {
            if (_environment == null || _load?.Success != true) return;

            var selected = _configuration.GetSelectedSteps();
            if (selected.Count == 0) return;

            if (!_settings.DataWarningAcknowledged)
            {
                var accept = MessageBox.Show(this,
                    "During a session, Dataverse sends the execution context of the chosen steps (record data included) through a public " +
                    "tunnel to this machine. Requests are authenticated with a secret key per session, and captures are stored locally.\n\n" +
                    "Make sure this is acceptable for the data of this environment. Continue?",
                    ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (accept != DialogResult.Yes) return;
                _settings.DataWarningAcknowledged = true;
                TrySaveSettings();
            }

            // Configuration sécurisée illisible : saisie manuelle masquée.
            foreach (var step in selected.Select(s => s.Step).Where(s => s.SecureConfigurationUnreadable && s.SecureConfiguration == null))
            {
                step.SecureConfiguration = InputDialog.Ask(this, "Secure configuration",
                    $"The secure configuration of \"{step.Name}\" cannot be read with your rights.\nType it to pass it to the plugin, or leave empty:",
                    password: true) ?? string.Empty;
            }

            if (!ConfirmCreation(selected)) return;

            var service = Service;
            var scope = BuildScope();
            var session = new DebugSession(service, _environment, _settings, _engine, _registry, scope);
            session.ExecutionReceived += r => this.InvokeIfNeeded(() => _feed.Add(r));
            session.IgnoredCountChanged += count => this.InvokeIfNeeded(() => _feed.SetIgnored(count));
            session.Problem += message => this.InvokeIfNeeded(() => OnSessionProblem(message));
            session.Recovered += message => this.InvokeIfNeeded(() => ShowBanner(message, BannerKind.Info));
            session.Log += message => LogInfo(message);

            WorkAsync(new WorkAsyncInfo
            {
                Message = "Starting the session…",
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
                    if (session.HasSynchronousTwins) notes.Add("faithful steps make the original operation wait for your breakpoints (60 s max)");
                    if (session.Scope.Mode == CallerScopeMode.All && session.Twins.Any(t => !t.Plan.IsSynchronous))
                    {
                        notes.Add("every execution creates a system job (asynchronous twins, all calls)");
                    }
                    ShowBanner($"Session active: trigger the operation in Dataverse. Host PID {_host.ProcessId}" +
                               (notes.Count > 0 ? " — " + string.Join("; ", notes) + "." : "."),
                        session.HasSynchronousTwins ? BannerKind.Warning : BannerKind.Info,
                        _settings.LaunchDebugger ? null : "Attach VS", _settings.LaunchDebugger ? null : (Action)AttachVisualStudio);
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
                $"Environment: {_environment.FriendlyName} ({_environment.OrganizationUrl})",
                "",
                $"The session will create 1 service endpoint (webhook), {selected.Count} twin step(s) and {images} image(s):"
            };
            foreach (var s in selected)
            {
                var plan = TwinStepCalculator.Compute(s.Step, s.Fidelity);
                lines.Add($"  • {s.Step.Name} → {EnumText.Stage(plan.Stage)} {EnumText.Mode(plan.Mode)}, rank {plan.Rank} ({s.Fidelity.ToString().ToLowerInvariant()})");
            }
            lines.Add("");
            lines.Add("All of them are named \"[DEBUG-TMP] …\" and removed when you stop the session.");

            var production = _environment.IsProduction && _settings.ProductionWarning;
            if (production)
            {
                lines.Insert(0, "⚠ THIS IS A PRODUCTION ENVIRONMENT.");
                lines.Insert(1, "");
                if (selected.Any(s => TwinStepCalculator.Compute(s.Step, s.Fidelity).IsSynchronous))
                {
                    lines.Add("Faithful steps make real users' operations wait while you are on a breakpoint.");
                }
                lines.Add("(This warning can be disabled in the settings.)");
            }
            lines.Add("");
            lines.Add("Start the session?");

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
                : base("Your account is missing privileges needed to create the temporary elements:\n  " + string.Join("\n  ", privileges) +
                       "\n\nSystem Administrator has them; System Customizer may not (service endpoints, step images). Nothing was created.")
            {
            }
        }

        private void PreflightChecks(IOrganizationService service, BackgroundWorker worker)
        {
            worker.ReportProgress(0, "Checking privileges…");
            var missing = PrivilegeChecker.FindMissing(service, _environment.UserId);
            if (missing != null && missing.Count > 0) throw new MissingPrivilegesException(missing);

            if (_settings.TunnelType != TunnelKind.DevTunnels) return;

            worker.ReportProgress(0, "Checking the devtunnel CLI…");
            var executable = DevTunnelProvider.FindExecutable(_settings.DevTunnelPath)
                             ?? throw new FileNotFoundException("The devtunnel CLI was not found (PATH or settings). Install it: " + DevTunnelProvider.InstallUrl);
            var loggedIn = new DevTunnelProvider(executable).IsLoggedInAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (!loggedIn) throw new DevTunnelLoginRequiredException(executable);
        }

        private void OnStartFailed(Exception error)
        {
            switch (error)
            {
                case DevTunnelLoginRequiredException login:
                    if (MessageBox.Show(this,
                            "The devtunnel CLI needs a signed-in account (Microsoft or GitHub) once on this machine.\n\nOpen the sign-in now? Start the session again afterwards.",
                            ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    {
                        new DevTunnelProvider(login.Executable).StartLogin();
                    }
                    break;
                case FileNotFoundException notFound when notFound.Message.Contains("devtunnel"):
                    if (MessageBox.Show(this, notFound.Message + "\n\nOpen the installation page?", ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                    {
                        OpenUrl(DevTunnelProvider.InstallUrl);
                    }
                    break;
                default:
                    MessageBox.Show(this, "The session could not start:\n\n" + error.Message +
                                          "\n\nWhatever was created has been removed (use Clean up if in doubt).",
                        ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    break;
            }
        }

        private void OnSessionProblem(string message)
        {
            if (_session?.HasSynchronousTwins == true)
            {
                ShowBanner(message, BannerKind.Error, "Switch to comfortable", SwitchToComfortable);
            }
            else
            {
                ShowBanner(message, BannerKind.Error);
            }
        }

        private void SwitchToComfortable()
        {
            var session = _session;
            if (session == null) return;
            WorkAsync(new WorkAsyncInfo
            {
                Message = "Switching faithful twins to comfortable…",
                Work = (worker, args) => session.SwitchToComfortable(),
                PostWorkCallBack = args =>
                {
                    if (args.Error != null) ShowBanner("Switch failed: " + args.Error.Message, BannerKind.Error);
                    else ShowBanner("Twins switched to comfortable (asynchronous): original operations are no longer blocked.", BannerKind.Info);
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
                Message = "Stopping the session and removing temporary elements…",
                Work = (worker, args) => args.Result = session.Stop(text => worker.ReportProgress(0, text)),
                ProgressChanged = args => SetWorkingMessage(args.UserState as string),
                PostWorkCallBack = args =>
                {
                    session.Dispose();
                    _session = null;
                    UpdateState();

                    if (args.Error != null)
                    {
                        ShowBanner("Stop failed: " + args.Error.Message + " — use Clean up.", BannerKind.Error, "Clean up", () => FindOrphans(true));
                        return;
                    }

                    var results = (List<DeletedArtifact>)args.Result;
                    var failed = results.Where(r => r.Outcome == DeleteOutcome.Failed).ToList();
                    var summary = "Session stopped. Removed from the environment:\n\n" + string.Join("\n", results.Select(r => "  " + r)) +
                                  "\n\nCaptures remain available for replay.";
                    if (failed.Count > 0)
                    {
                        ShowBanner($"{failed.Count} temporary element(s) could not be removed.", BannerKind.Error, "Clean up", () => FindOrphans(true));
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
                if (interactive) ExecuteMethod(() => FindOrphans(true));
                return;
            }

            var service = Service;
            var organizationUrl = _environment?.OrganizationUrl ?? string.Empty;

            WorkAsync(new WorkAsyncInfo
            {
                Message = "Looking for temporary elements…",
                Work = (worker, args) =>
                {
                    var found = new OrphanFinder(service).FindAll();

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
                    if (args.Error != null)
                    {
                        if (interactive) MessageBox.Show(this, "Search failed: " + args.Error.Message, ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }

                    var result = (Tuple<List<OrphanArtifact>, HashSet<Guid>>)args.Result;
                    var found = result.Item1;
                    var running = result.Item2;
                    var others = found.Where(f => !f.SessionId.HasValue || !running.Contains(f.SessionId.Value)).ToList();
                    _statusOrphans.Text = others.Count == 0 ? "0 orphan" : $"⚠ {others.Count} temporary element(s)";
                    _statusOrphans.ForeColor = others.Count == 0 ? Ui.Muted : Color.FromArgb(180, 30, 30);

                    var mine = others.Any(f => f.IsFromThisMachine(Environment.MachineName));
                    if (!interactive && !mine) return;
                    if (interactive && found.Count == 0)
                    {
                        MessageBox.Show(this, "No temporary element found in this environment.", ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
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
                Message = "Removing temporary elements…",
                Work = (worker, args) => args.Result = new OrphanFinder(service).Delete(artifacts),
                PostWorkCallBack = args =>
                {
                    if (args.Error != null)
                    {
                        MessageBox.Show(this, "Cleanup failed: " + args.Error.Message, ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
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
            _statusHost.Text = _host.IsRunning ? $"Host PID {_host.ProcessId}" : string.Empty;
        }

        private void Replay(ExecutionRecord record, ReplayMode mode)
        {
            if (record == null) return;
            if (_load?.Success != true)
            {
                MessageBox.Show(this, "Load the plugin DLL first: the replay runs the current build.", ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (_load.PluginTypes.All(t => t.FullName != record.PluginTypeName))
            {
                MessageBox.Show(this, $"The class {record.PluginTypeName} is not in the loaded DLL.", ToolName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (mode == ReplayMode.CurrentData && _executor == null)
            {
                MessageBox.Show(this, "Replay on current data needs a connection to the environment.", ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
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
                var answer = MessageBox.Show(this,
                    $"The code makes a call that is not in the capture:\n\n  {call.Summary}\n\n" +
                    "Yes: execute it for real on the environment\nNo: return an empty response\nCancel: stop the replay (the call throws)",
                    ToolName + " — faithful replay", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                decision = answer == DialogResult.Yes ? UnrecordedCallDecision.ExecuteForReal
                    : answer == DialogResult.No ? UnrecordedCallDecision.EmptyResponse
                    : UnrecordedCallDecision.Stop;
            }));
            return decision;
        }

        private void ImportCapture()
        {
            using (var dialog = new OpenFileDialog { Filter = "Live Plugin Debugger capture (*.lpdcapture)|*.lpdcapture", Multiselect = true })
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
                        MessageBox.Show(this, $"{Path.GetFileName(file)} could not be read: {ex.Message}", ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                }
            }
        }

        private void ShowSavedCaptures()
        {
            var loaded = 0;
            foreach (var file in _captures.List().Take(200).Reverse())
            {
                try
                {
                    _feed.Add(CaptureStore.Read(file));
                    loaded++;
                }
                catch (Exception)
                {
                    // Capture illisible ignorée.
                }
            }
            if (loaded == 0) MessageBox.Show(this, "No saved capture.", ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void ExportCapture(ExecutionRecord record)
        {
            if (record == null) return;
            if (MessageBox.Show(this, "A capture contains data from the environment (record values, user ids). Share it only where that is acceptable.\n\nExport?",
                    ToolName, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            {
                return;
            }

            using (var dialog = new SaveFileDialog { Filter = "Live Plugin Debugger capture (*.lpdcapture)|*.lpdcapture", FileName = CaptureStore.FileNameFor(record) })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    CaptureStore.Write(record, dialog.FileName);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Export failed: " + ex.Message, ToolName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void DeleteAllCaptures()
        {
            if (MessageBox.Show(this, $"Delete all captures in {_captures.Folder}?", ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            var count = _captures.DeleteAll();
            _feed.Clear();
            _detail.Show(null);
            MessageBox.Show(this, $"{count} capture(s) deleted.", ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void OpenPipelineInspector(ExecutionRecord record)
        {
            if (record == null) return;

            var handler = OnOutgoingMessage;
            if (handler == null)
            {
                OpenUrl(ToolLibraryUrl);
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
            catch (Exception)
            {
                if (MessageBox.Show(this, "Event Pipeline Inspector does not seem to be installed. Open the XrmToolBox Tool Library page?",
                        ToolName, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                {
                    OpenUrl(ToolLibraryUrl);
                }
            }
        }

        #endregion

        #region Divers

        private void ShowSettings()
        {
            using (var dialog = new SettingsDialog(_settings))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                CopySettings(dialog.Settings, _settings);
                TrySaveSettings();
                ApplySettingsToUi();
                UpdateState();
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
                var answer = MessageBox.Show(this, "A debugging session is active. Closing stops it and removes its temporary elements from the environment.\n\nClose?",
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
