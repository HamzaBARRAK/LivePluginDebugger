using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LPD.Core.Filtering;
using LPD.Core.Model;
using LPD.Core.Registration;
using LPD.Listener.Tunnels;
using LPD.XTB.Session;
using Xunit;

namespace LPD.Tests
{
    public class TunnelHealthMonitorTests
    {
        /// <summary>Scripted probe: null = success, otherwise the failure reason.</summary>
        private sealed class ScriptedProbe
        {
            private readonly Queue<string> _results = new Queue<string>();
            public int Calls;

            public ScriptedProbe(params string[] results)
            {
                foreach (var result in results) _results.Enqueue(result);
            }

            public void Enqueue(string result) => _results.Enqueue(result);

            public Task<string> Probe(CancellationToken cancellationToken)
            {
                Calls++;
                return Task.FromResult(_results.Count > 0 ? _results.Dequeue() : null);
            }
        }

        private sealed class Recorder
        {
            public readonly List<string> Events = new List<string>();

            public Recorder(TunnelHealthMonitor monitor)
            {
                monitor.Unhealthy += reason => Events.Add("unhealthy:" + reason);
                monitor.Healthy += () => Events.Add("healthy");
                monitor.RestartRequested += failures => Events.Add("restart:" + failures);
            }
        }

        private static async Task Run(TunnelHealthMonitor monitor, int times)
        {
            for (var i = 0; i < times; i++) await monitor.CheckOnceAsync(CancellationToken.None);
        }

        [Fact]
        public async Task TwoConsecutiveFailures_RaiseProblemOnce()
        {
            var probe = new ScriptedProbe("timeout", "HTTP 502", "HTTP 502", "HTTP 502");
            var monitor = new TunnelHealthMonitor(probe.Probe);
            var recorder = new Recorder(monitor);

            await Run(monitor, 1);
            Assert.Empty(recorder.Events);
            Assert.False(monitor.IsUnhealthy);

            await Run(monitor, 3);
            Assert.Equal(new[] { "unhealthy:HTTP 502" }, recorder.Events);
            Assert.True(monitor.IsUnhealthy);
            Assert.Equal(4, monitor.ConsecutiveFailures);
        }

        [Fact]
        public async Task SingleFailure_IsForgottenAfterSuccess()
        {
            var probe = new ScriptedProbe("timeout", null, "timeout", null);
            var monitor = new TunnelHealthMonitor(probe.Probe);
            var recorder = new Recorder(monitor);

            await Run(monitor, 4);

            Assert.Empty(recorder.Events);
            Assert.Equal(0, monitor.ConsecutiveFailures);
        }

        [Fact]
        public async Task SuccessAfterProblem_RaisesRecoveredOnce()
        {
            var probe = new ScriptedProbe("a", "b", null, null, null);
            var monitor = new TunnelHealthMonitor(probe.Probe);
            var recorder = new Recorder(monitor);

            await Run(monitor, 5);

            Assert.Equal(new[] { "unhealthy:b", "healthy" }, recorder.Events);
            Assert.False(monitor.IsUnhealthy);
        }

        [Fact]
        public async Task ProbeException_CountsAsFailure()
        {
            var calls = 0;
            var monitor = new TunnelHealthMonitor(_ =>
            {
                calls++;
                throw new InvalidOperationException("boom");
            });
            var recorder = new Recorder(monitor);

            await Run(monitor, 2);

            Assert.Equal(new[] { "unhealthy:boom" }, recorder.Events);
        }

        [Fact]
        public async Task ResetUnhealthy_FirstSuccessRaisesRecovered()
        {
            var monitor = new TunnelHealthMonitor(new ScriptedProbe(null, null).Probe);
            var recorder = new Recorder(monitor);
            monitor.Reset(false);

            await Run(monitor, 2);

            Assert.Equal(new[] { "healthy" }, recorder.Events);
        }

        [Fact]
        public async Task ResetHealthy_IsSilent()
        {
            var monitor = new TunnelHealthMonitor(new ScriptedProbe("a", "b", null).Probe);
            var recorder = new Recorder(monitor);

            await Run(monitor, 2);
            monitor.Reset(true);
            await Run(monitor, 1);

            Assert.Equal(new[] { "unhealthy:b" }, recorder.Events);
            Assert.False(monitor.IsUnhealthy);
        }

        [Fact]
        public async Task NoRestart_WhenThresholdIsZero()
        {
            var probe = new ScriptedProbe();
            for (var i = 0; i < 20; i++) probe.Enqueue("down");
            var monitor = new TunnelHealthMonitor(probe.Probe);
            var recorder = new Recorder(monitor);

            await Run(monitor, 20);

            Assert.Equal(new[] { "unhealthy:down" }, recorder.Events);
        }

        [Fact]
        public async Task Restart_AtThresholdThenPeriodically()
        {
            var probe = new ScriptedProbe();
            for (var i = 0; i < 14; i++) probe.Enqueue("down");
            var monitor = new TunnelHealthMonitor(probe.Probe) { RestartThreshold = 3, RestartEvery = 10 };
            var recorder = new Recorder(monitor);

            await Run(monitor, 14);

            Assert.Equal(new[] { "unhealthy:down", "restart:3", "restart:13" }, recorder.Events);
        }

        [Fact]
        public async Task PausedMonitor_SkipsTheProbe()
        {
            var probe = new ScriptedProbe("a", "b");
            var paused = true;
            var monitor = new TunnelHealthMonitor(probe.Probe) { IsPaused = () => paused };

            Assert.False(await monitor.CheckOnceAsync(CancellationToken.None));
            Assert.Equal(0, probe.Calls);

            paused = false;
            Assert.True(await monitor.CheckOnceAsync(CancellationToken.None));
            Assert.Equal(1, probe.Calls);
        }

        [Fact]
        public async Task ProbesNeverOverlap()
        {
            var pending = new TaskCompletionSource<string>();
            var calls = 0;
            var monitor = new TunnelHealthMonitor(_ =>
            {
                Interlocked.Increment(ref calls);
                return pending.Task;
            });

            var first = monitor.CheckOnceAsync(CancellationToken.None);
            Assert.False(await monitor.CheckOnceAsync(CancellationToken.None));

            pending.SetResult(null);
            Assert.True(await first);
            Assert.Equal(1, calls);
        }

        [Fact]
        public async Task ResultOfProbeInFlightDuringReset_IsIgnored()
        {
            var pending = new TaskCompletionSource<string>();
            var monitor = new TunnelHealthMonitor(_ => pending.Task);
            var recorder = new Recorder(monitor);

            var inFlight = monitor.CheckOnceAsync(CancellationToken.None);
            monitor.Reset(true);
            pending.SetResult("stale");

            Assert.False(await inFlight);
            Assert.Equal(0, monitor.ConsecutiveFailures);
            Assert.Empty(recorder.Events);
        }

        [Fact]
        public async Task Loop_UsesInterval_AndStopCancelsTheProbe()
        {
            var delays = new List<TimeSpan>();
            var probeStarted = new TaskCompletionSource<CancellationToken>();
            var probeCancelled = new TaskCompletionSource<bool>();
            var monitor = new TunnelHealthMonitor(async token =>
            {
                probeStarted.TrySetResult(token);
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                catch (OperationCanceledException)
                {
                    probeCancelled.TrySetResult(true);
                    throw;
                }
                return null;
            }, TimeSpan.FromSeconds(30), (interval, token) =>
            {
                lock (delays) delays.Add(interval);
                return Task.CompletedTask;
            });
            var recorder = new Recorder(monitor);

            monitor.Start();
            await WithTimeout(probeStarted.Task);
            monitor.Stop();

            Assert.True(await WithTimeout(probeCancelled.Task));
            lock (delays) Assert.Equal(new[] { TimeSpan.FromSeconds(30) }, delays);
            Assert.Empty(recorder.Events);
        }

        [Fact]
        public async Task Loop_RaisesProblemThenRecovered()
        {
            var probe = new ScriptedProbe("a", "b", null);
            var recovered = new TaskCompletionSource<bool>();
            var monitor = new TunnelHealthMonitor(probe.Probe, TimeSpan.FromMilliseconds(1), (i, t) => Task.Delay(1, t));
            var recorder = new Recorder(monitor);
            monitor.Healthy += () => recovered.TrySetResult(true);

            monitor.Start();
            await WithTimeout(recovered.Task);
            monitor.Stop();

            Assert.Equal(new[] { "unhealthy:b", "healthy" }, recorder.Events.GetRange(0, 2));
        }

        [Fact]
        public void AllCalls_WithAsynchronousTwins_CreatesSystemJobs()
        {
            var user = Guid.NewGuid();
            var asynchronous = new TwinStepPlan { Mode = (int)StepMode.Asynchronous };
            var synchronous = new TwinStepPlan { Mode = (int)StepMode.Synchronous };

            Assert.True(DebugSession.CreatesSystemJobsForAllCalls(new CallerScope(CallerScopeMode.All, user), new[] { synchronous, asynchronous }));
            Assert.False(DebugSession.CreatesSystemJobsForAllCalls(new CallerScope(CallerScopeMode.All, user), new[] { synchronous }));
            Assert.False(DebugSession.CreatesSystemJobsForAllCalls(new CallerScope(CallerScopeMode.Mine, user), new[] { asynchronous }));
            Assert.False(DebugSession.CreatesSystemJobsForAllCalls(new CallerScope(CallerScopeMode.Users, user), new[] { asynchronous }));
        }

        private static async Task<T> WithTimeout<T>(Task<T> task)
        {
            var winner = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(task, winner);
            return await task;
        }
    }
}
