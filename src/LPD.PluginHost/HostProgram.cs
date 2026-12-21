using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Threading;
using LPD.Core.Localization;
using LPD.Core.Model;
using LPD.Core.Pipe;
using LPD.Core.Serialization;
using LPD.PluginHost.Services;
using Microsoft.Xrm.Sdk;

namespace LPD.PluginHost
{
    /// <summary>
    /// Host main loop: connects to the XrmToolBox pipe, then runs commands (load, run)
    /// sequentially on the main thread.
    /// </summary>
    internal sealed class HostProgram
    {
        private readonly HostOptions _options;
        private readonly BlockingCollection<Action> _work = new BlockingCollection<Action>();
        private readonly PluginAssemblyLoader _loader = new PluginAssemblyLoader();
        private readonly PluginActivator _activator = new PluginActivator();
        private PipeChannel _channel;

        public HostProgram(HostOptions options)
        {
            _options = options;
        }

        public int Run()
        {
            var pipe = new NamedPipeClientStream(".", _options.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                pipe.Connect(15000);
            }
            catch (TimeoutException)
            {
                Console.Error.WriteLine("XrmToolBox is not answering on pipe " + _options.PipeName);
                return 3;
            }

            _channel = new PipeChannel(pipe);
            _channel.MessageReceived += OnMessage;
            _channel.Closed += _ => _work.CompleteAdding();
            _channel.Start();

            WatchParent();

            _channel.Send(MessageKinds.Hello, new HelloMessage
            {
                ProcessId = Process.GetCurrentProcess().Id,
                HostVersion = Assembly.GetExecutingAssembly().GetName().Version.ToString(),
                SdkVersion = typeof(IPlugin).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version
            });

            foreach (var action in _work.GetConsumingEnumerable())
            {
                action();
            }

            _channel.Dispose();
            return 0;
        }

        private void OnMessage(PipeMessage message)
        {
            switch (message.Kind)
            {
                case MessageKinds.Load:
                    Enqueue(message, () => _channel.Reply(message, MessageKinds.LoadResult, Load(Json.Deserialize<LoadRequest>(message.Body))));
                    break;
                case MessageKinds.Run:
                    Enqueue(message, () => _channel.Reply(message, MessageKinds.RunResult, Execute(Json.Deserialize<RunRequest>(message.Body))));
                    break;
                case MessageKinds.RunActivity:
                    Enqueue(message, () => _channel.Reply(message, MessageKinds.RunResult, ExecuteActivity(Json.Deserialize<ActivityRunRequest>(message.Body))));
                    break;
                case MessageKinds.Shutdown:
                    _work.CompleteAdding();
                    break;
            }
        }

        private void Enqueue(PipeMessage message, Action action)
        {
            try
            {
                _work.Add(() =>
                {
                    try
                    {
                        action();
                    }
                    catch (Exception ex)
                    {
                        TryReplyError(message, ex);
                    }
                });
            }
            catch (InvalidOperationException)
            {
                // Shutting down.
            }
        }

        private void TryReplyError(PipeMessage message, Exception ex)
        {
            try
            {
                _channel.Reply(message, MessageKinds.Error, new ErrorMessage { Message = ex.ToString() });
            }
            catch (Exception)
            {
                // Channel closed.
            }
        }

        private LoadResult Load(LoadRequest request)
        {
            _activator.Clear();
            try
            {
                return _loader.Load(request);
            }
            catch (Exception ex)
            {
                return new LoadResult { Success = false, Error = ex.GetBaseException().Message };
            }
        }

        private RunResult Execute(RunRequest request)
        {
            var result = new RunResult { RunId = request.RunId };

            if (_loader.Assembly == null) return HostFailure(result, Tr.T("Host_NoDllLoaded"));

            var type = _loader.FindType(request.TypeName);
            if (type == null) return HostFailure(result, Tr.F("Host_ClassNotFound", request.TypeName));

            RemoteExecutionContext remote;
            try
            {
                remote = ContextSerializer.Deserialize(request.ContextJson);
            }
            catch (Exception ex)
            {
                return HostFailure(result, Tr.F("Host_UnreadableContext", ex.Message));
            }

            var tracing = new TracingRelay(_channel, request.RunId);
            var context = new LocalExecutionContext(remote, request.EnvironmentId, request.TenantId,
                property => tracing.Send(TraceEntry.KindSystem, Tr.F("Host_ContextPropertyMissing", property)));
            var services = new LocalServiceProvider(context, tracing, new RelayOrganizationServiceFactory(_channel, request.RunId));

            if (request.LaunchDebugger && !Debugger.IsAttached)
            {
                Debugger.Launch();
            }

            var stopwatch = Stopwatch.StartNew();
            try
            {
                var plugin = _activator.GetInstance(type, request.UnsecureConfig, request.SecureConfig, request.ReuseInstance);

                if (request.BreakAtStart)
                {
                    if (Debugger.IsAttached)
                    {
                        // Break right before Execute: press F11 to step into the plugin.
                        Debugger.Break();
                    }
                    else
                    {
                        tracing.Send(TraceEntry.KindSystem, Tr.T("Host_BreakAtStartNoDebugger"));
                    }
                }

                plugin.Execute(services);
                result.Success = true;
            }
            catch (Exception ex)
            {
                var actual = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                result.Success = false;
                result.IsInvalidPluginExecution = actual is InvalidPluginExecutionException;
                result.ExceptionType = actual.GetType().FullName;
                result.Message = actual.Message;
                result.StackTrace = actual.ToString();
                var hint = SdkHint(actual);
                if (hint != null) result.Message += Environment.NewLine + hint;
            }
            finally
            {
                stopwatch.Stop();
                result.DurationMs = stopwatch.Elapsed.TotalMilliseconds;
            }

            try
            {
                result.ContextAfterJson = ContextSerializer.Serialize(remote);
            }
            catch (Exception ex)
            {
                tracing.Send(TraceEntry.KindSystem, Tr.F("Host_ContextNotSerialized", ex.Message));
            }

            return result;
        }

        /// <summary>
        /// A type, method or field missing at run time usually means the plugin was built against a newer SDK than the
        /// one XrmToolBox provides (the host never loads the plugin's copy, as on Dataverse).
        /// </summary>
        private string SdkHint(Exception exception)
        {
            if (!(exception is TypeLoadException || exception is MissingMemberException)) return null;
            var load = _loader.LastResult;
            var host = load?.HostSdkVersion ?? PluginAssemblyLoader.FileVersionOf(typeof(IPlugin).Assembly.Location);
            return string.IsNullOrEmpty(load?.PluginSdkVersion)
                ? Tr.F("Host_SdkMissingMember", host)
                : Tr.F("Host_SdkMissingMemberVersions", load.PluginSdkVersion, host);
        }

        /// <summary>
        /// Local execution of a custom workflow activity: WorkflowInvoker with the IWorkflowContext, the organization
        /// service factory and the tracing service as extensions, as the workflow engine provides them.
        /// The outputs are returned in the OutputParameters of the context.
        /// </summary>
        private RunResult ExecuteActivity(ActivityRunRequest request)
        {
            var result = new RunResult { RunId = request.RunId };

            if (_loader.Assembly == null) return HostFailure(result, Tr.T("Host_NoDllLoaded"));

            var type = _loader.FindType(request.TypeName);
            if (type == null) return HostFailure(result, Tr.F("Host_ClassNotFound", request.TypeName));

            RemoteExecutionContext remote;
            OrganizationRequest inputs;
            try
            {
                remote = ContextSerializer.Deserialize(request.ContextJson);
                inputs = string.IsNullOrEmpty(request.InputsXml) ? new OrganizationRequest() : XrmSerializer.DeserializeRequest(request.InputsXml);
            }
            catch (Exception ex)
            {
                return HostFailure(result, Tr.F("Host_UnreadableContext", ex.Message));
            }

            var tracing = new TracingRelay(_channel, request.RunId);
            var context = new Activities.LocalWorkflowContext(remote, request.StageName, request.WorkflowCategory, request.WorkflowMode);
            var factory = new RelayOrganizationServiceFactory(_channel, request.RunId);

            if (request.LaunchDebugger && !Debugger.IsAttached) Debugger.Launch();

            var stopwatch = Stopwatch.StartNew();
            try
            {
                var activity = (System.Activities.Activity)Activator.CreateInstance(type);
                var arguments = Activities.ActivityDetector.Arguments(type).Where(a => a.IsInput).Select(a => a.Name).ToList();
                var values = inputs.Parameters.Where(p => arguments.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value);

                var invoker = new System.Activities.WorkflowInvoker(activity);
                invoker.Extensions.Add<Microsoft.Xrm.Sdk.Workflow.IWorkflowContext>(() => context);
                invoker.Extensions.Add<IOrganizationServiceFactory>(() => factory);
                invoker.Extensions.Add<ITracingService>(() => tracing);

                if (request.BreakAtStart)
                {
                    // Break right before the activity runs: press F11 (or F5 with a breakpoint in Execute).
                    if (Debugger.IsAttached) Debugger.Break();
                    else tracing.Send(TraceEntry.KindSystem, Tr.T("Host_BreakAtStartNoDebugger"));
                }

                var outputs = invoker.Invoke(values);
                foreach (var output in outputs) remote.OutputParameters[output.Key] = output.Value;
                result.Success = true;
            }
            catch (Exception ex)
            {
                var actual = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                result.Success = false;
                result.IsInvalidPluginExecution = actual is InvalidPluginExecutionException;
                result.ExceptionType = actual.GetType().FullName;
                result.Message = actual.Message;
                result.StackTrace = actual.ToString();
                var hint = SdkHint(actual);
                if (hint != null) result.Message += Environment.NewLine + hint;
            }
            finally
            {
                stopwatch.Stop();
                result.DurationMs = stopwatch.Elapsed.TotalMilliseconds;
            }

            try
            {
                result.ContextAfterJson = ContextSerializer.Serialize(remote);
            }
            catch (Exception ex)
            {
                tracing.Send(TraceEntry.KindSystem, Tr.F("Host_ContextNotSerialized", ex.Message));
            }
            return result;
        }

        private static RunResult HostFailure(RunResult result, string message)
        {
            result.Success = false;
            result.HostError = true;
            result.Message = message;
            return result;
        }

        /// <summary>The host exits if XrmToolBox goes away.</summary>
        private void WatchParent()
        {
            if (_options.ParentProcessId <= 0) return;

            var thread = new Thread(() =>
            {
                try
                {
                    using (var parent = Process.GetProcessById(_options.ParentProcessId)) parent.WaitForExit();
                }
                catch (ArgumentException)
                {
                    // Parent already exited.
                }
                Environment.Exit(0);
            })
            { IsBackground = true, Name = "LPD parent watcher" };
            thread.Start();
        }
    }
}
