# Live Plugin Debugger

<img src="docs/icon.png" alt="" width="96" align="right" />

**XrmToolBox tool for Microsoft Dataverse / Dynamics 365 CE.** Debug a plugin step by step in Visual Studio, live, while the
operation happens in the environment, whatever triggered it: a user, a cloud flow, an integration, an import.

Nothing permanent is installed: a temporary webhook and temporary "twin" steps are created when you start a session and
removed when you stop it.

## How it works (Listen mode)

```text
Trigger (user, flow, API) ──► Dataverse ──► temporary twin step (webhook) ──► dev tunnel ──► your machine
                              (the real plugin                                              LPD.PluginHost.exe runs YOUR DLL
                               still runs on the server)                                    Visual Studio stops on your breakpoint
```

1. You pick your plugin DLL and the registered steps to debug.
2. The tool opens a public tunnel to a local port (Microsoft dev tunnels), and creates a **webhook** protected by a secret key
   that is unique to the session.
3. For each chosen step it creates a **twin step** (same message, table, filtering attributes and images) whose handler is the
   webhook.
4. When the operation happens, Dataverse posts the execution context to the tunnel. The tool checks the key, applies your caller
   scope, and runs your plugin class in `LPD.PluginHost.exe`. Visual Studio is attached to that process.
5. When the session stops, the images, twin steps and webhook are deleted and the tunnel is closed.

## Requirements

- XrmToolBox, connected to the environment with an account that can create and delete service endpoints, steps and step
  images. System Administrator has these privileges; System Customizer may not (the tool checks before creating anything).
- The [devtunnel CLI](https://learn.microsoft.com/azure/developer/dev-tunnels/get-started) in the `PATH`, signed in once:
  `devtunnel user login`.
- Your plugin built in **Debug**, with its `.pdb` next to the `.dll`.

## Quick start

1. Open **Live Plugin Debugger** in XrmToolBox and connect.
2. **Browse…** to your plugin DLL in `bin\Debug`. Classes and their registered steps are listed.
3. Check the steps to debug, and choose a fidelity for each one (see below).
4. **▶ Start**. Review the summary of what will be created, then confirm.
5. **Attach VS**: in Visual Studio, *Debug › Attach to Process*, pick `LPD.PluginHost.exe` (managed .NET Framework code).
6. Trigger the operation in Dataverse. Visual Studio stops on your breakpoint.
7. Fix, rebuild: the tool offers to reload the DLL. **Replay** the capture without waiting for a new execution.
8. **■ Stop** removes everything from the environment.

## Fidelity

| Setting | Twin step | Context received | Constraint |
| --- | --- | --- | --- |
| **Comfortable** (default) | Asynchronous, PostOperation | After the operation: for a Pre plugin, the Target may contain changes made by Pre plugins | No time limit, users are not slowed down |
| **Faithful** | Synchronous, same stage, rank just before the original | Identical to the debugged plugin's | The original operation fails after 60 seconds on a breakpoint |

In comfortable mode, the plugin is shown the original `Stage` and `Mode` by default (badge *simulated stage*).

## Caller scope

| Setting | Executions caught |
| --- | --- |
| **My calls only** (default) | Triggered by the user connected in XrmToolBox |
| **Selected users** | Triggered by the users you pick, e.g. a tester, or the account of a flow or an integration |
| **All calls** | Every execution of the chosen steps |

The filter applies to `InitiatingUserId`. Out-of-scope executions get an immediate `200` without running any code, so other
users are not blocked. Change the scope at any time without restarting the session.

**Cloud flows**: Dataverse attributes a flow's actions to the **owner of the flow's Dataverse connection**, even when the trigger
is set to *Run as: Modifying user*. To catch a flow, select the connection's account (or its application user for a service
principal connection), not the user who triggered the flow. Integrations that impersonate a user (`CallerId`) are attributed to
the impersonated user.

## Local execution

- **Read-only writes** (on by default): `Create`, `Update`, `Delete`… made by your local code are logged with their full
  content but **not executed**, because the server plugin already ran. Reads run normally. A blocked `Create` returns a fake id
  starting with `deb0`.
- `CreateOrganizationService(userId)` is honoured through impersonation when your account has *Act on behalf of another user*.
  Otherwise the call runs as you, and the call detail says so.
- `ITracingService` shows up live in the **Tracing** tab. `ILogger` and `IServiceEndpointNotificationService` are simulated.

## Captures and replay

Each execution is saved as a `.lpdcapture` file: the context, the headers, every service call with its request and response,
the traces and the result.

- **Faithful replay** answers the plugin's service calls from the capture, like the Plug-in Profiler. When the code makes a call
  that is not in the capture, you choose to execute it for real, return an empty response, or stop.
- **Replay on current data** runs the calls against the environment.
- Captures can be exported and imported. They contain environment data, so the tool warns you on export. They are purged
  after 7 days by default.

## Live Plugin Debugger vs Plug-in Profiler

| | Plug-in Profiler | Live Plugin Debugger |
| --- | --- | --- |
| When | After the fact: record, then replay | Live, during the operation |
| Installation | Profiler solution in the environment | Temporary webhook and steps, removed on stop |
| Fix and retry | Rebuild, replay the same capture | Rebuild, replay, or wait for the next real execution |
| Server execution | Plugin runs through the profiler | The server plugin runs normally; your local copy runs alongside |

## Known limits

- **Observation, not replacement**: the server plugin keeps running. Changes your local code makes to the Target do not go back
  to Dataverse, because a webhook only returns success or failure.
- **60 seconds** for synchronous (faithful) twins: past ~60 s on a breakpoint, the original operation fails with
  `0x80050202` ("The webhook service endpoint is not configured correctly or is not available").
- **256 KB**: Dataverse documents that larger contexts are stripped. In our tests asynchronous webhooks delivered 2.1 MB
  contexts in full; if a context does arrive stripped, the tool rebuilds the Target and the images by re-reading the record,
  so the PreImage is approximate, and says so.
- **Comfortable mode**: for a Pre plugin, the context is the one from after the operation. Shared variables already contain the
  values set by the server plugins, and a Custom API's `OutputParameters` arrive empty (use Faithful to see them).
- **Sandbox**: your machine does not apply sandbox restrictions such as network access and time limits.
- **Corporate networks** may block dev tunnels. As an alternative, set *Tunnel type = ManualUrl* with your own HTTPS relay to
  the listener port.
- **Asynchronous twins** create one system job per execution.
- Custom workflow activities (`CodeActivity`) are not supported, only `IPlugin`.

## Crash safety

Every temporary element is written to a local registry (`%AppData%\MscrmTools\XrmToolBox\Settings\LivePluginDebugger\Sessions`)
**before** it is created. All of them are named `[DEBUG-TMP] …` and tagged with the session, machine and user. When the tool
opens, leftovers from this machine are offered for deletion. **Clean up** lists every leftover. Elements from another machine or
user are deleted only if you check them explicitly, and elements of a session still running in another XrmToolBox on the same
machine are never offered.

The `devtunnel` process is tied to XrmToolBox (it ends even if XrmToolBox is killed), and each tunnel is deleted from your
dev tunnels account when the session stops, or at the next start if XrmToolBox crashed.

Several developers, or several XrmToolBox instances, can debug the same step at the same time: each session has its own
tunnel, webhook and twin steps, and with *My calls only* each one sees only its own executions.

## Language

The interface is in English, or in French when Windows is in French. Change it in **Settings › Interface › Language**; it takes
effect when the tool is reopened.

## VS Code

```json
{
  "name": "Attach to LPD host",
  "type": "clr",
  "request": "attach",
  "processId": "${command:pickProcess}"
}
```

## Building from source

```powershell
dotnet build LivePluginDebugger.sln
dotnet test LivePluginDebugger.sln
# Deploy to your local XrmToolBox
dotnet build src/LPD.XTB -p:XrmToolBoxPluginsPath="$env:APPDATA\MscrmTools\XrmToolBox\Plugins"
```

The XrmToolBox layout is assembled in `artifacts/Plugins`:

```text
Plugins\LivePluginDebugger.dll
Plugins\LivePluginDebugger\LPD.Core.dll, LPD.Listener.dll, LPD.PluginHost.exe(.config)
```

| Project | Target | Role |
| --- | --- | --- |
| `LPD.Core` | net462 | Model, serialization, step discovery and twin registration, session registry, captures, pipe |
| `LPD.Listener` | net462 | Local HTTP listener, webhook authentication, tunnels |
| `LPD.PluginHost` | net462 exe | Loads the DLL (shadow copy), runs the plugin, relays service calls |
| `LPD.XTB` | net48 | XrmToolBox tool (UI, session orchestration) |
| `LPD.Tests` | net48 | xUnit tests, including end-to-end runs through the host |
| `LPD.DemoPlugins` | net462 | Demo plugins for manual testing |

## Contributing

Issues and pull requests are welcome: see [CONTRIBUTING.md](CONTRIBUTING.md). Changes are listed in
[CHANGELOG.md](CHANGELOG.md).

## License

[MIT](LICENSE) © Hamza BARRAK
