# Live Plugin Debugger

**Debug Dataverse plugins step by step in Visual Studio, live, while the real operation happens in your environment — whoever or whatever triggers it.**

Live Plugin Debugger is an XrmToolBox tool for Microsoft Dataverse and Dynamics 365 Customer Engagement. Pick your plugin DLL, tick the registered steps you want to follow, click **▶ Start**, and trigger the operation the way it really happens: a user in a model-driven app, a cloud flow, an integration, a data import. Dataverse sends the real execution context to your machine, your local build of the plugin runs in a dedicated process, and Visual Studio stops on your breakpoint with real data, real images and real shared variables.

Nothing permanent is installed. When you start a session the tool creates a temporary webhook and temporary "twin" steps, all named `[DEBUG-TMP] …`; when you stop, they are deleted. It needs almost no configuration: the dev tunnel that carries executions to your machine is downloaded and signed in on first use, the plugin host process is started for you, and the tool checks your privileges before it creates anything.

[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![Platform](https://img.shields.io/badge/XrmToolBox-plugin-2b579a)
![.NET Framework](https://img.shields.io/badge/.NET%20Framework-4.8-512bd4)
![Dataverse](https://img.shields.io/badge/Dataverse-online-0b6a0b)

![Live Plugin Debugger during a session: steps on the left, executions feed in the middle, execution detail on the right](docs/images/main-window.png)

---

## Contents

- [Why this tool](#why-this-tool)
- [Features at a glance](#features-at-a-glance)
- [How it works](#how-it-works)
- [Installation](#installation)
- [Requirements and permissions](#requirements-and-permissions)
- [Quick start](#quick-start)
- [First run: dev tunnels](#first-run-dev-tunnels)
- [The window](#the-window)
- [Choosing the DLL and the steps](#choosing-the-dll-and-the-steps)
- [Fidelity: comfortable or faithful](#fidelity-comfortable-or-faithful)
- [Caller scope](#caller-scope)
- [Local execution](#local-execution)
- [Debugging in Visual Studio](#debugging-in-visual-studio)
- [Execution details](#execution-details)
- [Captures and replay](#captures-and-replay)
- [Sessions, safety and clean-up](#sessions-safety-and-clean-up)
- [Settings](#settings)
- [Language](#language)
- [Security and privacy](#security-and-privacy)
- [Known limitations](#known-limitations)
- [Troubleshooting and FAQ](#troubleshooting-and-faq)
- [Architecture](#architecture)
- [Building from source](#building-from-source)
- [Contributing](#contributing)
- [Changelog](#changelog)
- [License and author](#license-and-author)

## Why this tool

Every Dynamics developer who started on-premises remembers it: a plugin misbehaves, you open Visual Studio, attach to `w3wp.exe` or to the Asynchronous Processing Service on the CRM server, put a breakpoint, and the next time a user saves the record, the debugger stops on your line. Real user, real data, real pipeline, step by step.

Then everything moved to the cloud, and that simple gesture disappeared. Dataverse runs your plugin in a sandbox on Microsoft's servers. There is no process to attach to, no remote debugger, no way to stop on a breakpoint while the real operation happens. For years the community has been working around it, one compromise at a time:

- **Tracing** (`ITracingService`) tells you what you thought of logging, after the fact, and only if the plugin fails or trace logging is on. Add a trace, rebuild, register, reproduce, read the log, start again.
- **The Plug-in Profiler** records an execution and replays it in the Plugin Registration Tool. It needs the profiler solution in the environment, it replaces your step while profiling, and you debug a recording, not the live operation.
- **Unit tests and fake contexts** never have the exact context a cloud flow or an integration produces: the right `InitiatingUserId`, the images, the shared variables set by other plugins, the depth, the parent context.
- **"It only fails when the flow runs"**: the bugs that matter most come from cloud flows, integrations, imports and other plugins, exactly the triggers you cannot reproduce from your desk.

Live Plugin Debugger brings the on-premises experience back to Dataverse online: **trigger the operation the way it really happens, and Visual Studio stops on your breakpoint, live, with the real context.**

![Visual Studio stopped on a breakpoint in AccountPreUpdatePlugin.Run, during a real Update of an account in Dataverse online: local variables context, service, tracing and target, call stack through LPD.PluginHost.exe](docs/images/vs-breakpoint.png)

How it gets there, in one paragraph: it leaves your registered plugin alone, adds a temporary twin step next to it that forwards the real execution context to your machine, and runs your local build against that context with a debugger attached. You see exactly what the server plugin received, at the moment it received it, whoever triggered the operation.

| | Plug-in Profiler | Live Plugin Debugger |
| --- | --- | --- |
| When | After the fact: record, then replay | Live, during the operation, and replay afterwards |
| What is installed | Profiler solution in the environment | Temporary webhook and twin steps, removed on stop |
| Server execution | The plugin runs through the profiler | The server plugin runs normally; your local copy runs alongside |
| Triggers | Whatever you reproduce | Users, cloud flows, integrations, imports, filtered by caller |
| Fix and retry | Rebuild, replay the same capture | Rebuild, reload, replay the capture or wait for the next real execution |
| Data written by your code | Written | Logged but not written by default (read-only writes) |

## Features at a glance

| Feature | What it gives you |
| --- | --- |
| **Live debugging** | Real execution contexts from Dataverse, delivered to your machine while the operation happens; your local DLL runs with Visual Studio attached. |
| **Zero permanent footprint** | One temporary webhook, one twin step per selected step, their images. All named `[DEBUG-TMP] …`, all deleted on **■ Stop**. |
| **Almost no configuration** | The devtunnel CLI is found, or downloaded (about 25 MB, signed by Microsoft, no administrator rights) and signed in from the tool; the plugin host process starts by itself. |
| **Fidelity per step** | **Comfortable** (asynchronous, PostOperation, no time limit, users never wait) or **Faithful** (synchronous, same stage, just before the original, exact context). |
| **Caller scope** | **My calls only**, **Selected users** (testers, the account of a cloud flow, an application user) or **All calls**. Changeable during a session. |
| **Read-only writes** | Create, Update, Delete… made by your local code are logged with their full content but not executed, with realistic simulated responses. |
| **Live tracing** | `ITracingService` and `ILogger` output appears in the **Tracing** tab as the plugin runs. |
| **Service calls and timeline** | Every call your plugin makes, with request, response, duration and caller; a timeline that flags repeated identical calls and `ColumnSet(true)`. |
| **Target before / after** | The Target as received and as your plugin left it, with added, removed and modified columns highlighted. |
| **Exception stack** | Full stack for technical exceptions, with the first frame of your plugin in bold; click a line to copy `file:line`. |
| **Respond now (200)** | Release a waiting faithful operation before the 60-second limit while you keep debugging. |
| **Captures and replay** | Every execution saved as a `.lpdcapture` file; replay with the recorded service responses or on current data, with your latest build. |
| **Reload after build** | The tool sees your rebuild, reloads the DLL into a fresh host process, and you replay the last capture at once. |
| **Build checks** | Warnings for Release builds, a missing PDB, a PDB that does not match the DLL (ILMerge / ILRepack), and a local version different from the registered assembly. |
| **Crash safety** | Every element is written to a local registry before it is created; leftovers are found and offered for deletion; tunnels are deleted on stop or at the next start. |
| **Tunnel health monitoring** | The tunnel is probed every 30 seconds; a red banner appears when it becomes unreachable, and a dev tunnel is restarted automatically. |
| **Team friendly** | Several developers, or several XrmToolBox instances, can debug the same step at the same time; each session has its own tunnel, key, webhook and twins. |
| **Production aware** | Production environments are flagged in red, and starting a session there asks for an explicit confirmation. |
| **English and French** | The interface follows Windows, or the language you choose. |

## How it works

```mermaid
sequenceDiagram
    autonumber
    participant T as Trigger (user, flow, integration)
    participant D as Dataverse
    participant P as Your server plugin
    participant W as Twin step (webhook)
    participant N as Dev tunnel
    participant X as XrmToolBox (Live Plugin Debugger)
    participant H as LPD.PluginHost.exe + Visual Studio

    T->>D: Create / Update / Custom API…
    D->>P: Runs your registered step as usual
    D->>W: Runs the temporary twin step
    W->>N: POST execution context + secret key header
    N->>X: Relays to localhost
    X->>X: Checks the key, applies the caller scope
    X->>H: Runs your plugin class with the context
    H-->>X: Service calls (executed, blocked or replayed), traces
    H-->>X: Result, Target after execution
    X-->>D: 200 OK (immediately for comfortable twins, at the end for faithful ones)
```

Step by step:

1. **You load your DLL.** The tool starts `LPD.PluginHost.exe`, a separate process that loads a shadow copy of your DLL (so your build output is never locked) and lists every public class implementing `Microsoft.Xrm.Sdk.IPlugin`.
2. **The tool reads the registered steps** of those classes from the environment: message, table, stage, mode, rank, filtering attributes, images, unsecure and secure configuration, impersonating user.
3. **You tick the steps to debug** and choose a fidelity for each one, then click **▶ Start** and confirm the summary of what will be created.
4. **A local listener starts** on `127.0.0.1` (port 5055 by default), and **a public tunnel** is opened to it with Microsoft dev tunnels. The tool calls its own health URL through the tunnel before going further.
5. **A webhook is created** (a `serviceendpoint` with contract *Webhook*, JSON message format) pointing to `https://<tunnel>/lpd/<session id>`. It carries a secret key that is unique to the session, sent by Dataverse in the `x-lpd-key` HTTP header.
6. **For each selected step, a twin step is created**: same message, same table (message filter), same filtering attributes, same impersonating user, same images, but whose handler is the webhook. Its stage, mode and rank depend on the fidelity.
7. **When the operation happens**, Dataverse runs your real plugin as usual and the twin posts the execution context to the tunnel. The listener rejects any request without the right key, identifies the twin, applies your caller scope, and hands the context to the host.
8. **Your plugin runs locally** with the context, a tracing service, an organization service that relays its calls to XrmToolBox, and the other services a plugin expects. Visual Studio, attached to the host, stops on your breakpoints.
9. **Dataverse always gets `200 OK`.** The local run never makes the original operation fail: an exception thrown locally, even an `InvalidPluginExecutionException`, is shown to you but not returned to Dataverse; the real plugin on the server decides the outcome.
10. **When you click ■ Stop**, images, twin steps and the webhook are deleted, the tunnel is closed and deleted from your dev tunnels account, and the listener stops. Captures stay on your disk for replay.

What is created in Dataverse during a session:

| Element | Table | Name | Notes |
| --- | --- | --- | --- |
| Webhook | `serviceendpoint` | `[DEBUG-TMP] LPD <machine> <HH:mm>` | Contract Webhook, authentication *HttpHeader* with the session key, JSON format |
| Twin step | `sdkmessageprocessingstep` | `[DEBUG-TMP] <original step name>` | Handler = the webhook; asynchronous twins have *Delete job if successful* set |
| Twin image | `sdkmessageprocessingstepimage` | Same alias and columns as the original image | A PostImage is not copied to a twin running before PostOperation; a *Both* image becomes a PreImage there |

Every webhook and twin step carries a description such as `LPD session=<id>; machine=<name>; user=<you>; started=<date>; originalStep=<id>`, which is how the tool, and your colleagues' copies of it, recognise them later.

## Installation

### From the Tool Library (recommended)

1. In XrmToolBox, open **Configuration › Tool Library**.
2. Search for **Live Plugin Debugger**.
3. Select it and click **Install**.
4. Restart XrmToolBox when asked. The tool appears in the tools list.

Updates are offered by the Tool Library like for any other tool. The NuGet package id is `HamzaBarrak.XrmToolBox.LivePluginDebugger`.

### Manual installation

Use this when the Tool Library is not reachable, or to try a build you made yourself.

1. Close XrmToolBox.
2. Copy `Plugins\LivePluginDebugger.dll` **and** the `Plugins\LivePluginDebugger` folder (it holds `LPD.Core.dll`, `LPD.Listener.dll`, `LPD.PluginHost.exe` and `LPD.PluginHost.exe.config`) to `%APPDATA%\MscrmTools\XrmToolBox\Plugins`, keeping the same layout:

   ```text
   %APPDATA%\MscrmTools\XrmToolBox\Plugins\
     LivePluginDebugger.dll
     LivePluginDebugger\
       LPD.Core.dll
       LPD.Listener.dll
       LPD.PluginHost.exe
       LPD.PluginHost.exe.config
   ```

3. If the files came from a download (zip, browser), unblock them, otherwise Windows may refuse to load them:

   ```powershell
   Get-ChildItem "$env:APPDATA\MscrmTools\XrmToolBox\Plugins\LivePluginDebugger*" -Recurse | Unblock-File
   ```

4. Start XrmToolBox.

The Dataverse SDK is not shipped with the tool: the tool and its host process use the copy that comes with XrmToolBox.

## Requirements and permissions

### Software

| Requirement | Details |
| --- | --- |
| Windows | With .NET Framework 4.8 (already present on supported Windows versions). |
| XrmToolBox | 1.2026.9.78 or later. |
| Dataverse | Online environments. On-premises works only if the server can reach the tunnel (see [Known limitations](#known-limitations)). |
| A debugger | Visual Studio 2019 or 2022 (any edition, including Community), or VS Code with the C# extension. You attach to a process; the plugin project does not have to be open in a particular version of Visual Studio. |
| Your plugin | Built in **Debug**, with its `.pdb` next to the `.dll`. The tool warns you otherwise. |
| devtunnel CLI | Not needed beforehand: the tool finds it, or offers to download it, and signs it in from the tool (see [First run: dev tunnels](#first-run-dev-tunnels)). |

You need **no administrator rights** on your machine and **nothing to install manually**: no certificate, no URL reservation, no firewall rule. The listener only accepts local connections, and the dev tunnel is an outgoing connection.

### Dataverse privileges

Before creating anything, the tool checks that the connected account holds these privileges, and stops with the list of missing ones if needed (nothing is created in that case):

| Privilege | Used for |
| --- | --- |
| `prvCreateServiceEndpoint` | Creating the session webhook |
| `prvDeleteServiceEndpoint` | Deleting it on stop or during clean-up |
| `prvCreateSdkMessageProcessingStep` | Creating the twin steps |
| `prvDeleteSdkMessageProcessingStep` | Deleting them |
| `prvCreateSdkMessageProcessingStepImage` | Copying the step images to the twins |
| `prvDeleteSdkMessageProcessingStepImage` | Deleting those images |

**System Administrator** has all of them. **System Customizer** is usually not enough: it typically lacks the service endpoint and step image privileges. If your organization does not give you System Administrator on development environments, ask for a custom role with the six privileges above in addition to System Customizer.

Optional privileges:

| Privilege | Without it |
| --- | --- |
| Read on `sdkmessageprocessingstepsecureconfig` (usually administrators only) | The secure configuration of a step cannot be read: the tool asks you to type it, masked, when you start a session, or to leave it empty. |
| `prvActOnBehalfOfAnotherUser` (*Act on behalf of another user*) | Calls your plugin makes with `CreateOrganizationService(userId)` run as you instead of that user, and the call detail says so. |

## Quick start

About five minutes, the first time.

1. **Build your plugin in Debug.** Make sure the `.pdb` sits next to the `.dll` in `bin\Debug`.
2. **Open Live Plugin Debugger** in XrmToolBox and connect to a development environment where your plugin assembly is registered.
3. **Load the DLL.** Click **Browse…** and pick your plugin DLL. Its plugin classes are listed with the steps registered for them in the environment.
4. **Tick the steps** to debug. Select a step to see its details and pick its **Fidelity**: keep **Comfortable** to start.
5. **Keep the caller scope** on **My calls only**.
6. **Click ▶ Start.** Read the summary of what will be created and confirm.

   ![Summary shown before anything is created in the environment](docs/images/start-summary.png)

   On the very first session, the tool may ask to download the devtunnel CLI and to sign it in: accept, sign in in your browser, and the session starts on its own.
7. **Attach Visual Studio.** Click **Attach VS** in the green banner: the host process id is copied to the clipboard. In Visual Studio, **Debug › Attach to Process** (Ctrl+Alt+P), filter on the id, choose code type **Managed (.NET Framework 4.x)**, attach.
8. **Set a breakpoint** in your plugin and **trigger the operation** in Dataverse with your own user (save the record, run the action…). The execution appears in the feed and Visual Studio stops on your breakpoint.
9. **Fix, rebuild.** The tool notices the new build and offers **Reload**; then use **Replay ▾** on the execution to run the same context again with the new code.
10. **Click ■ Stop.** The tool lists what it removed from the environment.

## First run: dev tunnels

Dataverse is in the cloud and your machine is not reachable from the internet, so executions travel through a [Microsoft dev tunnel](https://learn.microsoft.com/azure/developer/dev-tunnels/overview): a public HTTPS address that relays to the local listener. The tool drives the official `devtunnel` command-line tool for you. When you click **▶ Start**, it checks the CLI (**Checking the devtunnel CLI…**) and handles three cases:

| Situation | What happens |
| --- | --- |
| **Installed and signed in** | Nothing to do. The session starts. |
| **Installed, not signed in** | The tool explains that the CLI needs a signed-in account (Microsoft or GitHub) once on this machine and offers to sign in now. Click **Yes**: a sign-in page opens in your browser. The tool waits (**Waiting for the dev tunnels sign-in in your browser…**, up to 5 minutes) and **starts the session automatically** as soon as you are signed in. |
| **Not installed** | The tool offers to download it. **Yes** downloads the official CLI from Microsoft (about 25 MB, no administrator rights) into `%LOCALAPPDATA%\LivePluginDebugger\devtunnel.exe`, then resumes the start, including the sign-in if needed. **No** opens the installation page instead. |

About the download:

- The file comes from Microsoft's official link (`https://aka.ms/TunnelsCliDownload/win-x64`, or `win-arm64` on ARM machines).
- It is kept only if it carries a valid Authenticode signature from Microsoft Corporation; otherwise it is deleted and the tool says so (**the downloaded file is not signed by Microsoft; it was deleted.**).
- If the download fails (proxy, blocked site), the tool offers to open the installation page so you can install the CLI another way.

Where the tool looks for an existing `devtunnel.exe`, in order: the **devtunnel.exe path** setting, the `PATH` of XrmToolBox, the user and machine `PATH` recorded in Windows (so an installation made after XrmToolBox was started is still found), the copy downloaded by the tool, and the usual winget locations (`%LOCALAPPDATA%\Microsoft\WinGet\Links`, `%LOCALAPPDATA%\Microsoft\WinGet\Packages\Microsoft.devtunnel_*`) and `%LOCALAPPDATA%\Microsoft\DevTunnels`.

You can of course install and sign in yourself beforehand:

```powershell
winget install Microsoft.devtunnel
devtunnel user login
```

The tunnels the tool creates are temporary, labelled `lpd`, and allow anonymous access (Dataverse cannot sign in to a tunnel); the session's secret key is what protects them. See [Security and privacy](#security-and-privacy). If your network blocks dev tunnels, use **Tunnel type** `ManualUrl` with your own HTTPS relay (see [Settings](#settings)).

## The window

The screen has a toolbar, an optional banner, three panes (configuration on the left, executions feed in the middle, execution detail on the right) and a status bar.

### Toolbar

| Item | What it does |
| --- | --- |
| **DLL** list | The DLLs recently used with this connection (up to 10 per environment), shown as file name and folder. Pick one to load it. Disabled during a session. |
| **Browse…** | Opens a file dialog to load a plugin assembly (`*.dll`). |
| **▶ Start** | Starts a session with the ticked steps. Enabled when you are connected, a DLL is loaded and at least one step is ticked. |
| **■ Stop** | Stops the session and removes every temporary element from the environment. |
| **⟳ Reload** | Reloads the DLL after a build. The host process is restarted, so the process id changes. The arrow opens **Kill the host and restart it**, for a plugin stuck in an infinite loop. |
| **Attach VS** | Copies the host process id to the clipboard and shows how to attach Visual Studio or VS Code. Enabled when the host is running. |
| **Captures** | **Open capture file…** (import one or several `.lpdcapture` files), **Show saved captures** (loads the 200 most recent captures of the connected environment into the feed), **Open captures folder**, **Clear executions list** (empties the feed, keeps the files), **Delete all captures…** (deletes the files after confirmation). |
| **Clean up** | Searches the environment for temporary elements left by the tool and opens the clean-up dialog (see [Sessions, safety and clean-up](#sessions-safety-and-clean-up)). |
| **Settings** | Opens **Live Plugin Debugger — Settings** (see [Settings](#settings)). |
| **ⓘ Limits** | Shows the known limits of local debugging, in short. |
| **Help** | Opens this page. |

### Configuration panel (left)

- **Plugin classes and registered steps**: a tree with one node per plugin class and one checkbox per registered step. Ticking a class ticks all its steps.
- **Selected step**: the details of the step you click, and its **Fidelity** list.
- **Session**: **Caller scope** and its **Users…** button, and three options: **Read-only writes**, **Break at start of each execution**, **Simulate original stage**. These options are saved as your defaults.
- A yellow box at the bottom lists warnings about the DLL (Release build, PDB, version mismatch, types that could not be loaded).

During a session the steps and their fidelity are locked (the twins exist), as is **Simulate original stage**. The caller scope, **Read-only writes** and **Break at start of each execution** stay editable and apply to the next execution.

### Executions feed (middle)

One line per execution, newest at the top (up to 2,000 lines):

| Column | Content |
| --- | --- |
| **Time** | When the execution was received. |
| **Source** | **Listen** for a live execution; **Replay** for a faithful replay; **Replay\*** for a replay on current data. |
| **Message** / **Table** | The message and primary table. |
| **Step** | The original step name. |
| **Triggered by** | The full name of the user in `InitiatingUserId`. |
| **Duration** | Duration of the local execution. |
| **Status** | See below. |

| Status | Meaning |
| --- | --- |
| **⏳ Queued** | Received, waiting for the execution before it to finish (executions run one at a time). |
| **▶ Running** · **N s** | Running for N seconds; a breakpoint pause looks exactly like this. |
| **▶ Running · N s left** | A faithful execution: Dataverse is waiting, N seconds remain before the 60-second limit. |
| **▶ Running · 60 s exceeded** | The original operation has most likely failed already (webhook timeout). |
| **✓ Success** | The plugin returned normally. |
| **✗ Blocks the operation** | The plugin threw an `InvalidPluginExecutionException`: on the server, this would cancel the operation with that message. |
| **✗ Exception** | Any other exception: a bug, shown with its full stack. |
| **⚠ Host error** | The host could not run the plugin (class not found, host stopped or killed during the run…). |

Hover a line to see its badges: **simulated stage**, **rebuilt > 256 KB**, **N warning(s)**. Right-click a running faithful execution for **Respond now (200)**. Below the list, **N out-of-scope execution(s) ignored** counts the executions filtered out by the caller scope.

### Execution detail (right)

A header with status, message, table, step, source and duration; a box with the exception message, the simulated stage and every warning; the exception stack for technical errors; six tabs (**Context**, **Target**, **Tracing**, **Service calls**, **Timeline**, **Raw**); and the buttons **Replay ▾**, **Export…**, **Open in Event Pipeline Inspector** and, while a faithful execution holds the operation, **Respond now (200)**. See [Execution details](#execution-details).

### Status bar

| Area | Content |
| --- | --- |
| Session | **● Session active · N step(s) · comfortable / faithful / mixed fidelity · caller scope**, or **○ No session · N step(s) selected**, or **○ No session · load a DLL**. |
| Tunnel | The public tunnel URL. Click to copy it. |
| Host | **Host PID N**, the process to attach to. |
| Environment | Environment name and type. A production environment shows **PRODUCTION** in white on red. |
| Leftovers | **0 orphan**, or **⚠ N temporary element(s)** in red. Click to open the clean-up dialog. |

### Banners

A banner under the toolbar tells you what is happening and often carries the button you need:

| Banner | Colour | Button |
| --- | --- | --- |
| **Session active: trigger the operation in Dataverse. Host PID N** (with a note when faithful steps make operations wait, or when "All calls" creates system jobs) | Blue, or yellow with faithful steps | **Attach VS** |
| **… the original operation is waiting for this execution (60 s limit). Respond now to release it; your local debugging goes on.** | Yellow | **Respond now (200)** |
| **<DLL> was rebuilt at HH:mm:ss.** | Blue | **Reload** |
| **DLL reloaded at HH:mm:ss: reattach Visual Studio to the new host process (PID N).** | Blue | **Attach VS** |
| **The host process stopped (crash, infinite loop killed, or closed by Visual Studio). It restarts on the next execution.** | Red, stays until resolved | **Restart now** |
| Tunnel unreachable, tunnel lost, reconnection failed | Red, stays until resolved | **Switch to comfortable** when the session has faithful twins |
| **Tunnel reachable again** / **Tunnel reconnected** | Blue | |
| **N temporary element(s) could not be removed.** | Red | **Clean up** |

Problems that are still going on (host stopped, tunnel unreachable) cannot be dismissed: the banner stays until things are back to normal or the session stops. Other banners close with **✕**.

## Choosing the DLL and the steps

### Loading the DLL

Click **Browse…**, or pick a recent DLL in the **DLL** list. Another XrmToolBox tool can also send a DLL path to Live Plugin Debugger through the XrmToolBox message bus. Loading:

1. Starts (or restarts) `LPD.PluginHost.exe`.
2. Copies the whole output folder of your DLL (`.dll`, `.pdb`, `.exe`, `.config`, `.json`) to a shadow folder under `%TEMP%\LivePluginDebugger\shadow`, and loads the copy. Your `bin\Debug` folder is never locked: you can rebuild at any time.
3. Lists the public, non-abstract classes that implement `IPlugin`. The tooltip of each class shows which constructor will be used: `unsecure,secure`, `unsecure` or `default`.
4. Checks the build (see [Build and PDB checks](#build-and-pdb-checks)).
5. Looks for the steps registered in the environment for those class names (**Looking for registered steps…**).

If no class implements `IPlugin`, the tool says so. Custom workflow activities (`CodeActivity`) are not supported.

### Discovered steps

Each step is shown as `Message · table · stage · mode · rank`, for example `Update · account · Pre · Sync · 1`. Global messages show `(global)` instead of a table, so steps on global Custom API messages are listed like any other step. A class with no step in the environment shows **no step in this environment** and cannot be ticked. Disabled steps are shown in grey with **(disabled)**; you can still tick them, and their twin is created enabled, so you can debug a class whose server step is switched off.

Click a step to see its details under **Selected step**:

- full name, stage, mode and rank;
- **Filtering attributes** (or **(all)**);
- **Images** with their alias and type;
- **Runs in the context of user …** when the step impersonates a user (the twin does the same, so `UserId` is identical);
- **Unsecure configuration**;
- **Secure configuration: read.**, or **not readable with your rights (you will be asked for it).**

![Configuration panel: plugin classes and registered steps, selected step details, fidelity and session options](docs/images/steps-selection.png)

### Version warning

If the version of your local DLL differs from the version of the assembly registered in the environment, the warnings box says **Local DLL version X differs from the registered assembly (Y): the local code is not the deployed code.** This is often fine (you are debugging a fix that is not deployed yet), but keep in mind that the server plugin running alongside is the deployed version.

### Secure configuration

When a selected step has a secure configuration that your account cannot read, **▶ Start** asks for it in a masked **Secure configuration** box. Type it to pass it to your plugin's constructor, or leave it empty. The secure configuration is kept in memory only: it is never written to the session registry, to captures or to logs.

### Recent DLLs

The **DLL** list remembers the last 10 DLLs used with each environment, most recent first. Missing files are skipped. The list is disabled during a session: stop the session before changing the DLL.

## Fidelity: comfortable or faithful

Each step gets its own fidelity, chosen under **Selected step › Fidelity**. The default comes from the **Default fidelity** setting.

| | **Comfortable** (default) | **Faithful** |
| --- | --- | --- |
| UI label | **Comfortable (async, PostOperation, no time limit)** | **Faithful (sync, same stage, 60 s limit)** |
| Twin step | Asynchronous, PostOperation, rank of the original (at least 1) | Synchronous, same stage as the original, rank just before it (original rank − 1, at least 0) |
| Context you receive | Taken after the operation: for a Pre plugin, the Target may contain changes made by Pre plugins, including the server copy of yours | Identical to what the debugged plugin receives |
| Users | Never slowed down | The original operation waits while you are on a breakpoint |
| Time limit | None | 60 seconds, then the operation fails |
| Each execution | Creates a system job (deleted when it succeeds) | No system job |
| Best for | Everyday debugging, shared environments, any trigger | Pre-stage logic that depends on the exact Target, shared variables or a Custom API's outputs |

The panel explains the consequence of your choice for the selected step:

- **Asynchronous PostOperation step: already faithful in comfortable mode.** Nothing to choose: the twin is identical to the original.
- **Context received after the operation: the Target may contain the changes of Pre plugins.** Comfortable on a Pre step.
- **The original operation waits for your breakpoint: it fails after 60 seconds.** Faithful.
- **The original step already has rank N: the twin gets the same rank, so it may run after it.** Faithful, when the original step is already at the lowest rank, so the twin cannot be ranked before it.

### Simulated stage

In comfortable mode, a Pre step's twin runs in PostOperation and asynchronously. With **Simulate original stage** on (the default), the plugin is shown the **original** `Stage` and `Mode`, so code that branches on `context.Stage` or `context.Mode` takes the same path as on the server. The execution is badged **simulated stage**, and the detail says **Simulated stage: received at PostOperation (Async), presented as PreOperation (Sync).** The **Context** tab always shows both the original step and the twin.

The tool also removes the `AsynchronousStepPrimaryName` PostImage that Dataverse adds to every asynchronous step, when your original synchronous step does not have it, so the images match what your plugin really gets.

### Rank 0 and rank 1

A faithful twin must run just before the original step so that it sees the same Target. It takes the original rank minus one. When the original step has rank 1 (the Plugin Registration Tool default), the twin takes rank 0. If Dataverse refuses rank 0, the twin falls back to rank 1; when the twin and the original end up with the same rank, their order is not guaranteed, and every execution carries the warning **Twin and original step share rank N: the twin may run after it (order not guaranteed).** In that case the Target you see may already contain what the server plugin changed.

### The 60-second limit and Respond now

Dataverse waits **60 seconds** at most for a synchronous webhook. With a faithful twin, the tool answers Dataverse only when your local execution ends, so a long pause on a breakpoint holds the user's operation. Past ~60 seconds the operation fails with error `0x80050202` ("The webhook service endpoint is not configured correctly or is not available").

The tool helps you stay inside the limit:

- The **Status** column counts down: **▶ Running · 42 s left**.
- A yellow banner says **Update account: the original operation is waiting for this execution (60 s limit). Respond now to release it; your local debugging goes on.**
- **Respond now (200)** — in the banner, in the detail pane and in the feed's right-click menu — sends `200 OK` to Dataverse at once. The original operation is released and completes; your local execution goes on, detached from it, and you keep debugging as long as you like. The execution records the warning **200 sent to Dataverse before the end (user request)…**.
- When the answer leaves after 60 seconds anyway, the execution records **Answered after 60 seconds: the original operation has most likely failed (webhook timeout).**

![Banner "the original operation is waiting" with Respond now (200)](docs/images/respond-now.png)

If you never want users to wait, turn on **Faithful: respond immediately** in the settings: synchronous twins answer `200` as soon as the context arrives and run your plugin anyway. You still get the exact context, but the execution is detached from the operation (warning **Answered immediately: this execution is detached from the original operation.**).

### Switch to comfortable

If the tunnel becomes unreachable while faithful twins exist, every user operation on those steps would fail after 60 seconds. The red banner then offers **Switch to comfortable**: the tool updates the synchronous twins in place to asynchronous PostOperation, and users are no longer blocked (**Twins switched to comfortable (asynchronous): original operations are no longer blocked.**). If the tunnel cannot be reached during the start and the session has faithful twins, the start is cancelled for the same reason.

On a production environment, starting a session with faithful steps adds **Faithful steps make real users' operations wait while you are on a breakpoint.** to the confirmation.

## Caller scope

The caller scope decides which executions run on your machine. It filters on **`InitiatingUserId`**, the user who triggered the operation, not on the user the step runs as.

| Scope | Executions caught |
| --- | --- |
| **My calls only** (default) | Triggered by the user connected in XrmToolBox. |
| **Selected users** | Triggered by the users you pick with **Users…**: a tester, the account of a cloud flow's connection, the application user of an integration. |
| **All calls** | Every execution of the chosen steps. |

Out-of-scope executions get an immediate `200` from the listener without running any code and without being recorded: other users are never blocked, even by faithful twins. They are counted under the feed: **N out-of-scope execution(s) ignored**. If you expect an execution and it does not show up, look at this counter first.

The note under the list reminds you of the main trap: **Cloud flows and integrations run under their own account: add it in "Selected users" to catch them.**

### Selected users

**Users…** (enabled when **Selected users** is chosen) opens **Caller scope — Selected users**. It lists every enabled user of the environment, **User** and **Application user** alike, with their domain name or application id. Search by name, domain name or application id; checked users are listed first. The selection is saved per environment and reused in later sessions; the panel shows **N user(s) selected.**

![Caller scope — Selected users, with users and application users](docs/images/user-picker.png)

### Cloud flows and integrations

- **Cloud flows**: Dataverse attributes a flow's actions to the **owner of the flow's Dataverse connection**, even when the trigger is set to *Run as: Modifying user*. To catch a flow, select the connection's account, or its application user for a service principal connection, not the user who triggered the flow.
- **Integrations** that impersonate a user (`CallerId`) are attributed to the **impersonated** user: select that user.
- **Integrations** with their own identity (server-to-server) appear as their application user.

### All calls

**All calls** catches every execution of the twin steps, from anyone. With asynchronous twins, **every** execution creates a system job, including those that end up out of scope for another developer's session. The tool warns you when you start (**every execution creates a system job (asynchronous twins, all calls)**) or switch to it during a session (**"All calls" with asynchronous twins: every execution of the twin steps creates a system job, even out of scope. Avoid it on a busy environment.**).

### Changing the scope during a session

Change the scope, or the selected users, at any time: it applies to the next execution, without restarting the session or recreating the twins. The **Default caller scope** setting only sets the scope of the next session.

## Local execution

### The plugin host

Your plugin runs in `LPD.PluginHost.exe`, a separate process started by the tool. A crash, a stack overflow or an infinite loop in your code does not bring XrmToolBox down. The host:

- loads a shadow copy of your DLL and its dependencies, and resolves the Dataverse SDK from XrmToolBox, so a DLL built against another SDK version uses the same, single copy;
- creates the plugin instance with the step's configuration: constructor `(string unsecure, string secure)`, else `(string unsecure)`, else the default constructor;
- creates a new instance for each execution, unless **Reuse plugin instance** is on (then one instance per class and configuration, like the sandbox cache, which reveals shared-state bugs in fields);
- runs executions one at a time, in the order they arrive;
- stops by itself when XrmToolBox closes;
- restarts automatically on the next execution if it stopped.

### Services provided to `IPlugin.Execute`

| Service | Behaviour |
| --- | --- |
| `IPluginExecutionContext` (up to `IPluginExecutionContext7`) | The context received from Dataverse, with `EnvironmentId` and `TenantId` of the connected environment. Values that a webhook does not carry are defaults: `InitiatingUserApplicationId` and `PortalsContactId` empty, `IsPortalsClientCall` and `IsApplicationUser` false, `AuthenticatedUserId` = `InitiatingUserId`. |
| `ITracingService` | Sent live to the **Tracing** tab. |
| `IOrganizationServiceFactory` / `IOrganizationService` | Each call is relayed to XrmToolBox, which executes it with its connection, blocks it (read-only writes) or answers it from a capture (faithful replay). |
| `ILogger` (plugin telemetry) | Each log entry, metric, custom property and activity is written to the **Tracing** tab with kind `log`. |
| `IServiceEndpointNotificationService` | Simulated: the notification is written to the tracing with kind `notification` (**Notification to … : simulated, not sent.**) and not sent. |
| Any other service | `null`, and a `system` trace **Service not simulated: <type> (null returned).** |

The Target and the other context collections are yours to modify, exactly as on the server; the **Target** tab shows what you changed.

### Read-only writes

**Read-only writes** is on by default. Your server plugin already ran and already wrote its data; running your local copy's writes as well would duplicate them. With the option on:

- **Reads run normally** against the environment: `Retrieve`, `RetrieveMultiple`, every message whose name starts with `Retrieve`, `WhoAmI`, `ExecuteFetch`, `FetchXmlToQueryExpression`, `QueryExpressionToFetchXml`, the `Search…` messages and a few metadata and formatting checks (`IsValidStateTransition`, `FormatAddress`, `LocalTimeFromUtcTime`, `UtcTimeFromLocalTime`…).
- **Everything else is treated as a write**: logged with its full request but **not executed**, and answered with a simulated response that lets typed code go on:

| Request | Simulated response |
| --- | --- |
| `Create` | `id` = a fake id whose first bytes read `deb0` (`deb0xxxx-…`), easy to spot in traces |
| `CreateMultiple` | One fake `deb0` id per target |
| `Update`, `Delete`, `SetState`, `Associate`… | The typed SDK response, empty |
| `Upsert` / `UpsertMultiple` | `RecordCreated = false`, `Target` = the target reference (fake id if it had none) |
| `ExecuteMultiple` | `IsFaulted = false`; one response per request when `ReturnResponses` is set, as Dataverse does |
| `ExecuteTransaction` | One simulated response per request, unless `ReturnResponses` is false |
| Custom API or unknown message | An empty response with the request name, **without output parameters** |

Blocked calls are shown in orange in the **Service calls** and **Timeline** tabs (**Blocked (read-only), simulated response**). Turn the option off, in the panel or in the settings, when you really want your local code to write (for example on a scratch environment); the change applies to the next execution.

A Custom API called by your plugin is not a read, so it is blocked too, and its simulated response has no output parameters: code that reads `response["SomeOutput"]` then fails with a missing key. Turn read-only writes off for that execution or replay if you need the real call.

### Impersonation and the SYSTEM context

| Your code calls | The call runs as |
| --- | --- |
| `CreateOrganizationService(context.UserId)`, or any user id | That user, through impersonation, when your account has `prvActOnBehalfOfAnotherUser`. Otherwise as you, with the note **The connected account cannot act on behalf of another user (prvActOnBehalfOfAnotherUser): executed as the connected user.** |
| `CreateOrganizationService(null)` (SYSTEM) | You, the connected user, with the note **SYSTEM context: executed as the connected user.** Your local code cannot act as SYSTEM. |
| Your own user id | You. |

Impersonation uses a dedicated copy of the XrmToolBox connection, so the shared connection of XrmToolBox is never left impersonating anyone. The **Service calls** tab shows the `CallerId` of every call (`SYSTEM (null)` for the SYSTEM context) and the note when the call could not run as requested.

### Differences with the sandbox

Your machine does not apply the sandbox restrictions: network access, time limits and partial trust are not enforced locally. Code that works locally may still hit those limits on the server.

## Debugging in Visual Studio

### Attaching

Click **Attach VS** (toolbar or banner). The id of `LPD.PluginHost.exe` is copied to the clipboard and the tool shows:

- **Visual Studio**: **Debug › Attach to Process** (Ctrl+Alt+P), filter on the PID, code type **Managed (.NET Framework 4.x)**.
- **VS Code**: an `attach` configuration of type `clr` (below).

Step by step in Visual Studio:

1. Open your plugin project (or just the source files: Visual Studio can debug with the `.pdb` and the source alone).
2. **Debug › Attach to Process…** (Ctrl+Alt+P).
3. Type `LPD` in **Filter processes** and select **LPD.PluginHost.exe** (its id is also in the tool's status bar).
4. Check that **Attach to** shows **Managed (.NET Framework 4.x)**, or **Automatic** with managed code, then click **Attach**.
5. Put a breakpoint in your plugin and trigger the operation in Dataverse.

![Visual Studio "Attach to Process" with LPD.PluginHost.exe selected and managed code (.NET 4.x)](docs/images/vs-attach.png)

Attach once per host process. The host keeps its process id for the whole session, until you reload the DLL or kill the host.

### Break at start and Launch debugger

| Option | Where | Effect |
| --- | --- | --- |
| **Break at start of each execution** | Panel and settings | The host calls `Debugger.Break()` just before `Execute`: Visual Studio stops even without a breakpoint; press F11 to step into your plugin. If no debugger is attached, a `system` trace says so and the plugin runs normally. |
| **Launch debugger** | Settings | The host calls `Debugger.Launch()` on the first execution: Windows asks which Visual Studio instance to use, so you do not have to attach by PID. It works again after every reload, and the **Attach VS** buttons are hidden from the banners. |

### Build and PDB checks

When a DLL is loaded, the host checks the build and lists problems in the warnings box:

| Warning | Cause and fix |
| --- | --- |
| **DLL built in Release (optimizations on): variables and breakpoints are unreliable. Build in Debug.** | The JIT optimizer is enabled. Build the Debug configuration. |
| **No PDB next to the DLL: breakpoints will not be hit.** | Copy the `.pdb` with the `.dll`, or point the tool at the build output folder. |
| **PDB does not match the DLL (merged with ILMerge / ILRepack or rebuilt without its PDB?): breakpoints will not bind. Copy the PDB produced with this DLL.** | The PDB identity (GUID and age, for Windows and portable PDBs) recorded in the DLL does not match the PDB. Typical after ILMerge or ILRepack, which produce a new DLL: use the merged PDB. |
| **The PDB date does not match the DLL (merged with ILMerge / ILRepack?)…** | The identity could not be read, and the PDB and DLL are more than 2 minutes apart. |
| **Some types could not be loaded: …** | A dependency is missing from the output folder. |

### Rebuild and reload

The tool watches your DLL. After a build (it waits 1.5 seconds for the build to finish writing), depending on **Reload DLL after build**:

| Value | Behaviour |
| --- | --- |
| `Prompt` (default) | Banner **<DLL> was rebuilt at HH:mm:ss.** with **Reload**. |
| `Automatic` | Reloads at once, unless an execution is in progress (then the banner). |
| `Never` | Nothing; use **⟳ Reload** yourself. |

Reloading restarts the host process with the new build, so the process id changes: reattach Visual Studio (**Attach VS** in the banner), unless **Launch debugger** is on. If an execution is in progress (maybe paused in Visual Studio), the tool asks before reloading, because the restart aborts it. If the new build adds or removes plugin classes and no session is running, the steps are discovered again. During a session the twins stay as they are, and the next executions use the new code.

The usual loop: break, spot the bug, stop debugging, fix, build, **Reload**, then **Replay ▾ › Faithful** on the same execution.

### Kill the host and restart it

A plugin stuck in an infinite loop, or a host that no longer answers, cannot be stopped from Visual Studio without detaching everything. Use the arrow of **⟳ Reload** › **Kill the host and restart it**: the host is killed immediately and restarted with the current DLL (**Host process killed and restarted (PID N): the execution in progress was abandoned.**). The abandoned execution ends as **⚠ Host error**. If you close the host from Visual Studio (Stop Debugging terminates the process), the red banner offers **Restart now**; otherwise it restarts on the next execution.

### VS Code

Add this configuration to `.vscode/launch.json` (C# extension required), start it, and pick `LPD.PluginHost.exe`:

```json
{
  "name": "Attach to LPD host",
  "type": "clr",
  "request": "attach",
  "processId": "${command:pickProcess}"
}
```

You can also paste the PID given by **Attach VS** in `"processId"`.

## Execution details

Select an execution in the feed to see its detail. The header shows status, message, table, step, source (**Listen**, **Replay (faithful)**, **Replay (current data)**) and duration. Below it, a box lists, when relevant:

- **The plugin blocks the operation: <message>** for an `InvalidPluginExecutionException`, or `<exception type>: <message>` for any other exception;
- the simulated stage;
- every warning, prefixed with ⚠ (comfortable context, rank order, 256 KB rebuild, respond now, replay mode…).

### Exception stack

For technical exceptions (anything other than `InvalidPluginExecutionException`) and host errors, the full stack is shown in red under the messages. The first frame of **your** plugin (same root namespace as the plugin class, or else the first frame with a source file outside `System` and `Microsoft`) is in **bold**. Click a line that has a file to copy `file:line` to the clipboard, ready for Visual Studio's **Go To**. A business exception (`InvalidPluginExecutionException`) shows only its message, since that is what the user would see.

![Technical exception with the full stack, the plugin's own frame in bold](docs/images/exception-stack.png)

### Context

A tree of the context presented to the plugin: message, table and id, secondary table, stage and mode (with **[simulated — twin ran at …]** when the stage is simulated), **Original step … · twin …**, depth, `UserId`, `InitiatingUserId` with the user's name, `CorrelationId`, `OperationId`, organization, `IsInTransaction`, `OwningExtension` (your original step, not the twin), `InputParameters`, `OutputParameters`, `SharedVariables`, pre and post images, and the `ParentContext` tree when there is one.

### Target

The Target entity as received (**Received**) and as the plugin left it (**After execution**), column by column. Added columns are green and flagged **added**; modified and removed ones are yellow and flagged **modified** or **removed**. Before the execution ends, the second column reads **(not executed)**. Use it to check what a Pre plugin would have sent to the database.

![Target tab: columns received and after execution, changes highlighted](docs/images/detail-target.png)

### Tracing

Every trace, live, with its time since the start of the execution (**At**), its **Kind** (`trace` from `ITracingService`, `log` from `ILogger`, `notification`, `system` for messages from the tool) and its **Text**. Select lines and press Ctrl+C to copy them.

![Tracing tab with live traces](docs/images/detail-tracing.png)

### Service calls

Every call made through `IOrganizationService`: number, time, duration, a readable summary (`Retrieve account <id> (3 columns)`, `RetrieveMultiple (FetchXML) contact`, `Update account <id> (2 columns)`…) and the result (**OK**, **Fault: …**, **Blocked (read-only), simulated response**, **Replayed from capture**), with ` · ColumnSet(true)` and ` · identical ×N` when relevant. Faults are red; blocked calls, `ColumnSet(true)` and repeated calls are yellow. Select a call to see its `CallerId`, its note, and the full request and response below.

![Service calls tab with a selected call's request and response](docs/images/detail-calls.png)

### Timeline

The execution on a time axis: the plugin bar, one bar per service call (blue executed, orange blocked, purple replayed, red fault) and a mark per trace. Hover a bar for its details. Two patterns are flagged with **⚠** in orange, because they are the most common performance problems in plugins:

- **identical call ×N**: the same request with the same parameters made several times in one execution (a `Retrieve` inside a loop);
- **ColumnSet(true)**: a `Retrieve` or `RetrieveMultiple` asking for all columns.

![Timeline with repeated identical calls and ColumnSet(true) flagged](docs/images/detail-timeline.png)

### Raw

The HTTP headers sent by Dataverse (the session key header is never kept), the body received as indented JSON, the context presented to the plugin when the tool changed it (simulated stage, rebuilt Target), and the exception.

### Buttons

| Button | Action |
| --- | --- |
| **Replay ▾** | **Faithful — recorded service responses** or **On current data — calls executed on the environment**. See [Captures and replay](#captures-and-replay). |
| **Export…** | Saves the execution as a `.lpdcapture` file, after a warning that captures contain environment data. |
| **Open in Event Pipeline Inspector** | Opens the Event Pipeline Inspector tool on the execution's table and message, to see every step of that pipeline. If it is not installed, the tool offers to open the Tool Library page. |
| **Respond now (200)** | Shown while a faithful execution holds the original operation. |

## Captures and replay

### What a capture contains

Every execution is saved, as soon as it arrives and again when it ends, as a `.lpdcapture` file (compressed JSON) named `yyyyMMdd-HHmmss-<message>-<table>-<id>.lpdcapture`. A capture holds:

- the step, class, message, table, record id, initiating user, correlation id and depth;
- the HTTP headers (without the session key);
- the context received, the context presented to the plugin, and the context after execution;
- every service call with its request, response or fault, caller, duration, and whether it was blocked or replayed;
- every trace;
- the status, exception, stack, duration and warnings.

It never contains the secure configuration of the step or the session key. It does contain environment data: record values, user ids.

Captures are stored in the **Captures folder** setting (by default `%APPDATA%\MscrmTools\XrmToolBox\Settings\LivePluginDebugger\Captures`) and purged when the tool opens: those older than **Purge after (days)** (7 by default; `0` keeps them forever) are deleted. If a capture cannot be written (disk full, folder not writable), a banner says **Capture not saved to disk: …**; the execution stays available in the feed until you close the tool.

### Replay

Select an execution (live, replayed or imported) and click **Replay ▾**. The replay runs **the DLL currently loaded**, so it is how you check a fix without waiting for a new real execution. It needs the plugin class to exist in the loaded DLL. The replay appears as a new line in the feed with source **Replay** or **Replay\***.

| Mode | Service calls | Use it to |
| --- | --- | --- |
| **Faithful — recorded service responses** | Answered from the capture, like the Plug-in Profiler. Each call is matched to the first unused recorded call with the same request and parameters, otherwise to the next recorded call of the same type. | Reproduce exactly the same execution, even if the data has changed since, or offline. |
| **On current data — calls executed on the environment** | Executed against the environment as it is now. **Read-only writes** still applies. Needs a connection. | Check the fix against today's data. The code may take another path than the original execution. |

When a faithful replay meets a call that is not in the capture (your fix added a query, for example), the tool asks:

- **Yes**: execute it for real on the environment;
- **No**: return an empty response;
- **Cancel**: stop the replay; the call throws.

The call is then noted **Unrecorded call: executed for real.**, **Unrecorded call: empty response.** or **Unrecorded call: replay stopped.**

### Sharing captures

**Export…** saves a capture where you choose; **Captures › Open capture file…** imports one or several, which you can then inspect and replay with your own build, without access to the original environment for a faithful replay. Captures contain environment data: the tool warns you on export (**A capture contains data from the environment (record values, user ids). Share it only where that is acceptable.**), and you should check a capture before attaching it to an issue.

### Managing captures

| Menu item | Action |
| --- | --- |
| **Show saved captures** | Loads the 200 most recent captures of the connected environment into the feed (all environments when not connected). |
| **Open captures folder** | Opens the folder in Explorer. |
| **Clear executions list** | Empties the feed; files are kept. |
| **Delete all captures…** | Deletes every capture file of the folder, after confirmation. |

Changes to the captures folder or the purge delay made during a session apply when the session stops.

## Sessions, safety and clean-up

The tool's first promise is that it leaves nothing behind.

### Starting a session

When you confirm the summary, the tool:

1. **Checks your privileges** (**Checking privileges…**) and stops if any is missing.
2. **Checks the devtunnel CLI** (dev tunnels only).
3. **Writes the session to a local registry** in `%APPDATA%\MscrmTools\XrmToolBox\Settings\LivePluginDebugger\Sessions`, one JSON file per session.
4. **Starts the local listener** and **opens the tunnel**.
5. **Tests the tunnel end to end** through the public URL. If the listener cannot be reached and faithful twins are selected, the session is cancelled; otherwise a red banner warns that executions may not arrive.
6. **Creates the webhook**, then **each twin step and its images**. Before each creation, the id of the element is written to the registry, so even a crash in the middle of a creation leaves a trace the tool can follow.

The start can be cancelled at any time from the XrmToolBox progress window. If the start fails or is cancelled, everything already created is removed (**Whatever was created has been removed (use Clean up if in doubt).**).

### Stopping

**■ Stop** deletes, in this order, the twin images, the twin steps and the webhook, then closes the tunnel and deletes it from your dev tunnels account, and stops the listener. A summary lists each element with **deleted**, **already gone** or **FAILED**; the registry file is removed only when everything is gone. If something could not be removed, a red banner offers **Clean up**.

The session also stops cleanly, with the same clean-up, when you close the tool (after a confirmation) or change the connection in XrmToolBox (the session is tied to the environment).

### Crash recovery and leftovers

If XrmToolBox crashed, was killed, or lost the connection before stopping, the elements stay in the environment. The tool finds them two ways: its local registry, and a search of the environment for webhooks and steps whose name starts with `[DEBUG-TMP]` and whose description carries the session marker.

- **When you connect**, the tool searches in the background. If leftovers from **this machine** are found, the clean-up dialog opens by itself. The status bar shows **⚠ N temporary element(s)** for the others.
- **Clean up** (toolbar, status bar) always opens the dialog.

![Clean up temporary elements: elements from this machine are pre-selected](docs/images/cleanup.png)

The dialog lists each webhook and twin step with its type, name, machine, user, start date and status:

| Status | Meaning | Selected by default |
| --- | --- | --- |
| **current session** | Your active session in this tool | No, and cannot be selected: stop the session |
| **running in another XrmToolBox** | A session still running in another XrmToolBox instance on this machine | No, and cannot be selected |
| **probable orphan (> 24 h)** | Started more than 24 hours ago | Yes if from this machine |
| **this machine** | Left by a session of this machine that is no longer running | Yes |
| **other machine / user** | Created by a colleague or on another machine (yellow) | No |

Elements from another machine or user may belong to a colleague's running session: checking one asks for an explicit confirmation (**"…" was created on <machine> by <user>. If that session is still running, deleting it will stop that developer's debugging. Delete it anyway?**). Images are removed with their step; steps are deleted before webhooks. Registry entries whose elements no longer exist are removed automatically.

### Several sessions at once

Several developers, or several XrmToolBox instances on one machine, can debug the same step at the same time. Each session has its own tunnel, secret key, webhook path and twin steps, and with **My calls only** each one sees only its own executions. Running sessions of other instances on the same machine are recognised (by process id and start time) and never offered for deletion.

### The tunnel process

- The `devtunnel` process is tied to XrmToolBox through a Windows job object: it ends even if XrmToolBox is killed, so a public tunnel never outlives the tool.
- Killing `devtunnel host` does not delete the tunnel from your account, so the tool deletes it explicitly on stop. Tunnels it could not delete (crash) are recorded in `%LOCALAPPDATA%\LivePluginDebugger\tunnels.txt` and deleted at the next session start, once their process is gone. This also keeps you under the dev tunnels limit on tunnels per account.
- The host process `LPD.PluginHost.exe` stops when XrmToolBox stops.

### Tunnel health monitoring

During a session the tool calls its health URL through the public tunnel every **30 seconds**:

- after **2** consecutive failures, a red banner says **The listener is no longer reachable through the tunnel (…): executions are not arriving. Checking again…**;
- with dev tunnels, after **3** consecutive failures while `devtunnel` is still running, the tunnel is restarted automatically (then again every 10 failures if the problem persists);
- if the `devtunnel` process stops, the tool reconnects at once (**Tunnel lost: reconnecting…**), up to 3 attempts, opens a new tunnel, updates the webhook URL in Dataverse and tests it;
- the first successful check shows **Tunnel reachable again** or **Tunnel reconnected**;
- if reconnection fails, the banner says **Tunnel lost and reconnection failed. Stop the session, or restart it.**

With faithful twins, the red banner offers **Switch to comfortable** so users are not blocked while the tunnel is down.

![Red banner: the listener is no longer reachable through the tunnel](docs/images/tunnel-banner.png)

With a manual URL, the same checks run and the same banners appear, but the tool cannot restart your relay.

## Settings

Open **Settings** in the toolbar. Settings are saved by XrmToolBox and apply to every environment. The three session options of the configuration panel (**Read-only writes**, **Break at start of each execution**, **Simulate original stage**) are the same settings: changing them in the panel changes them here.

![Live Plugin Debugger — Settings](docs/images/settings.png)

### 0. Interface

| Setting | Default | Effect |
| --- | --- | --- |
| **Language** | `Auto` | `Auto` follows Windows, `English`, `French`. Takes effect when the tool is reopened. See [Language](#language). |

### 1. Tunnel

| Setting | Default | Effect |
| --- | --- | --- |
| **Tunnel type** | `DevTunnels` | `DevTunnels`: Microsoft dev tunnels through the devtunnel CLI, managed by the tool. `ManualUrl`: a public HTTPS URL you already relay to the local listener port. Applies to the next session. |
| **devtunnel.exe path** | empty | Full path of `devtunnel.exe`. Leave empty to look in the `PATH` and the usual locations. |
| **Manual public URL** | empty | Used when **Tunnel type** is `ManualUrl`, e.g. `https://my-relay.contoso.com`. Must be HTTPS and the root of the relay, without a path (a URL with a path is refused): the tool appends `/lpd/<session id>`, so your relay must forward every path to `http://localhost:<listener port>`. |
| **Listener port** | `5055` | Local port of the webhook listener (bound to `127.0.0.1` only). With dev tunnels, another free port is used if it is busy. With a manual URL the port must be free, since your relay targets it. |

### 2. Session

| Setting | Default | Effect |
| --- | --- | --- |
| **Default fidelity** | `Comfortable` | Fidelity given to steps when a DLL is loaded. `Comfortable`: asynchronous twin in PostOperation, no time limit. `Faithful`: synchronous twin at the same stage, 60 seconds limit. |
| **Default caller scope** | `Mine` | Caller scope of the next session: `Mine` (**My calls only**), `Users` (**Selected users**), `All` (**All calls**). Does not change a running session. |
| **Read-only writes** | `True` | Writes made by the local plugin are logged but not executed, so the server plugin's effects are not duplicated. |
| **Production warning** | `True` | Asks for confirmation, with a warning icon and **No** as the default button, before starting a session on a production environment. |
| **Simulate original stage** | `True` | In comfortable mode, presents the original `Stage` and `Mode` to the plugin (badge **simulated stage**). |
| **Faithful: respond immediately** | `False` | Synchronous twins answer `200` at once and run the plugin anyway: the original operation is never delayed, but the execution is detached from it. |

### 3. Debugging

| Setting | Default | Effect |
| --- | --- | --- |
| **Reload DLL after build** | `Prompt` | `Prompt`: banner with **Reload**. `Automatic`: reload at once when no execution is in progress. `Never`: no reaction to builds. |
| **Break at start of each execution** | `False` | The host calls `Debugger.Break()` just before `Execute` (a debugger must be attached). |
| **Launch debugger** | `False` | `Debugger.Launch()`: pick the open Visual Studio instance on the first execution. Survives DLL reloads. |
| **Reuse plugin instance** | `False` | Reuses the plugin instance between executions, like the sandbox cache (reveals shared-state issues). |

### 4. Captures

| Setting | Default | Effect |
| --- | --- | --- |
| **Captures folder** | empty | Where captures are saved. Empty = `LivePluginDebugger\Captures` in the XrmToolBox settings folder (by default `%APPDATA%\MscrmTools\XrmToolBox\Settings`). |
| **Purge after (days)** | `7` | Captures older than this are deleted when the tool opens. `0` = never. |

The tool also remembers, without showing them in this dialog: the recent DLLs per environment, the selected users per environment, and whether you have seen the data warning shown on first launch.

## Language

The interface is available in **English** and **French**.

- **Auto** (default) follows the Windows display language: French when Windows is in French, English for any other language.
- Choose explicitly in **Settings › 0. Interface › Language**. The change takes effect when the tool is reopened.

The plugin host follows the same language, including the .NET exception messages and stack traces produced while your plugin runs.

## Security and privacy

During a session, Dataverse sends the execution context of the chosen steps, record data included, through a public tunnel to your machine. The tool shows this warning once, the first time you open it. How that traffic is protected:

- **A secret key per session.** A random 256-bit key is generated for each session and stored in the webhook's authentication settings. Dataverse sends it in the `x-lpd-key` header with every call. The listener compares it in constant time and answers `401` to any request without it, `404` to any path other than the session's.
- **A path per session.** The webhook URL ends with `/lpd/<session id>`: a forgotten webhook from an old session cannot feed a new one.
- **Local-only listener.** The listener is bound to `127.0.0.1`; only the tunnel reaches it.
- **Anonymous, temporary tunnels.** Dataverse cannot sign in to a dev tunnel, so tunnels allow anonymous access and rely on the key. They exist only for the session, are deleted on stop, and cannot outlive XrmToolBox.
- **No secrets on disk.** The session key never appears in captures, logs or the registry. The step's secure configuration is kept in memory only, and typed in a masked box when your account cannot read it.
- **Captures stay local** and are purged after 7 days by default. Exporting one shows a warning.
- **Signed download.** The devtunnel CLI is downloaded only from Microsoft and kept only if it carries a valid Microsoft signature.
- **Your local code does not write by default** (read-only writes).
- **Production is flagged** and needs an explicit confirmation.

Before using the tool on an environment with sensitive data, make sure your organization accepts that the execution context of the chosen steps travels through Microsoft dev tunnels to a developer's machine. Where it does not, use a manual URL with your own relay, or debug on a development copy.

## Known limitations

![Known limits of local debugging, as shown by ⓘ Limits](docs/images/limits.png)

- **Observation, not replacement.** The real plugin keeps running on the server. Changes your local code makes to the Target do not go back to Dataverse, and a local exception does not cancel the operation: a webhook can only answer success or failure, and the tool always answers success.
- **60 seconds for faithful (synchronous) twins.** Past ~60 seconds on a breakpoint, the original operation fails with `0x80050202` ("The webhook service endpoint is not configured correctly or is not available"). Use **Respond now (200)**, comfortable fidelity, or **Faithful: respond immediately**.
- **256 KB.** Dataverse documents that larger contexts are stripped of `ParentContext`, `InputParameters` and images. In our tests, asynchronous webhooks delivered 2.1 MB contexts in full. If a context does arrive stripped (header `x-ms-dynamics-msg-size-exceeded`), the tool rebuilds the Target and the images by reading the record again, so the PreImage is approximate (read after the operation); the execution is badged **rebuilt > 256 KB** and the detail says so.
- **Comfortable mode is after the fact.** For a Pre plugin, the context is the one from after the operation: the Target and `SharedVariables` may already contain the values set by the server plugins, including the server copy of yours, and a Custom API's `OutputParameters` arrive empty. Use **Faithful** to see them as they are.
- **System jobs.** Each execution of an asynchronous twin creates a system job (deleted when it succeeds), including executions out of your scope. Avoid **All calls** with comfortable twins on a busy environment.
- **Rank order.** When a faithful twin cannot be ranked before the original step, they share a rank and their order is not guaranteed.
- **Sandbox restrictions** (network access, time limits, partial trust) are not applied locally.
- **Replay on current data** may follow another path than the original execution.
- **Corporate networks** may block dev tunnels. Use **Tunnel type** `ManualUrl` with your own HTTPS relay to the listener port.
- **On-premises** environments need a tunnel reachable from the Dataverse server.
- **Plugins only.** Custom workflow activities (`CodeActivity`) are not supported, only `IPlugin`. Only classes with a registered step can be debugged live.
- **Context values a webhook does not carry** (`InitiatingUserApplicationId`, `IsApplicationUser`, portal values) have default values locally.
- **The SYSTEM context** (`CreateOrganizationService(null)`) runs as the connected user, and impersonation needs `prvActOnBehalfOfAnotherUser`.

## Troubleshooting and FAQ

**Does the tool install anything in my environment?**
Only during a session: one webhook, one twin step per selected step and their images, all named `[DEBUG-TMP] …`. They are deleted on **■ Stop**, when you close the tool, or when you change the connection. If XrmToolBox crashed, **Clean up** removes them.

**Do I need administrator rights or to install anything?**
No. The devtunnel CLI is downloaded to your user profile if needed, the listener needs no URL reservation, and the plugin host is part of the tool.

**"Your account is missing privileges needed to create the temporary elements"**
Your security role lacks one of the six privileges listed in [Dataverse privileges](#dataverse-privileges); the message names them. Nothing was created. System Administrator has them; System Customizer usually does not.

**The devtunnel CLI cannot be downloaded, or dev tunnels are blocked by my company network.**
Install the CLI another way (`winget install Microsoft.devtunnel`) or set **devtunnel.exe path**. If the tunnel itself is blocked, set **Tunnel type** to `ManualUrl` and **Manual public URL** to an HTTPS relay (reverse proxy, another tunnelling tool) that forwards to `http://localhost:5055`.

**The dev tunnels sign-in did not complete.**
The tool waits 5 minutes for the browser sign-in. Finish signing in, then click **▶ Start** again. You can also run `devtunnel user login` yourself.

**My breakpoint is not hit.**
Check, in order:
1. The execution appears in the feed. If not, see the next question.
2. The warnings box: a **Release** build, a missing PDB or a **PDB does not match the DLL** warning means breakpoints will not bind. Build in Debug and keep the PDB produced with the DLL (after ILMerge or ILRepack, use the merged PDB).
3. Visual Studio is attached to the **current** host: after **Reload** or **Kill the host and restart it**, the PID changes. Use **Attach VS** again, or turn on **Launch debugger**.
4. The code type is **Managed (.NET Framework 4.x)**.
5. The breakpoint is in the same source that built the loaded DLL.
6. Turn on **Break at start of each execution** to stop before `Execute` whatever the breakpoints.

**The operation happens but nothing appears in the feed.**
- Look at **N out-of-scope execution(s) ignored** under the feed: the execution was triggered by someone outside your caller scope. Cloud flows and integrations run under their own account (see [Caller scope](#caller-scope)).
- The step's filtering attributes are copied to the twin: an update that does not touch them does not trigger the step.
- In comfortable mode the twin is asynchronous: the execution arrives when the asynchronous service picks it up, usually within seconds, sometimes longer on a busy environment.
- Check the tunnel: a red banner says when it is unreachable. Click the tunnel URL in the status bar to copy it.

**My cloud flow is not caught.**
Dataverse attributes the flow's actions to the owner of the flow's Dataverse connection, even with *Run as: Modifying user*. Choose **Selected users** and pick that account, or its application user for a service principal connection.

**The user's operation failed with `0x80050202`.**
A faithful twin was held more than ~60 seconds on a breakpoint. Use **Respond now (200)** before the countdown ends, use comfortable fidelity for long sessions, or turn on **Faithful: respond immediately**.

**"Local DLL version X differs from the registered assembly (Y)"**
Your build and the registered assembly have different versions. The live context is still right, but the server plugin running alongside is the deployed one, so its effects (Target in comfortable mode, data written) come from that version.

**"Twin and original step share rank N"**
The faithful twin could not be placed before the original step; it may run after it and see the server plugin's changes. Give the original step a rank of 2 or more if you need a strict order.

**My code throws `KeyNotFoundException` on a response.**
With **Read-only writes**, a blocked Custom API or unknown message returns an empty response without output parameters. Turn read-only writes off for that run, or replay on current data with the option off.

**The plugin is stuck in an infinite loop.**
**⟳ Reload** › **Kill the host and restart it**. The execution ends as **⚠ Host error**; the original operation is not affected (comfortable) or is released when the host dies (faithful).

**"The host process stopped"**
The host crashed (stack overflow…), was killed, or was closed by Visual Studio's Stop Debugging. Click **Restart now**, or just trigger the next execution: the host restarts with the current DLL. Reattach Visual Studio.

**A red banner says the listener is no longer reachable through the tunnel.**
Your network dropped or the tunnel service is unavailable. The tool keeps checking, restarts the dev tunnel by itself, and says **Tunnel reachable again** when things are back. With faithful twins, click **Switch to comfortable** meanwhile.

**The status bar shows "⚠ N temporary element(s)".**
Leftovers exist in the environment, yours or a colleague's. Click it to open the clean-up dialog. Elements from other machines are not selected by default: they may belong to a running session.

**Can several developers debug the same step at once?**
Yes. Each session has its own tunnel, key, webhook and twins. With **My calls only**, each developer sees only their own executions.

**Can I use it on a production environment?**
Yes, with care: the environment is flagged **PRODUCTION**, the start asks for confirmation, and you should prefer **Comfortable** and **My calls only** so that no real user waits and no data is duplicated.

**Does my local plugin write data?**
Not by default: writes are logged and simulated (**Read-only writes**). Reads always run against the environment with your connection.

**Where are the logs?**
In the XrmToolBox log (**Help › Open log file** in XrmToolBox): session steps, tunnel output (`[tunnel]`), listener messages (`[listener]`), rejected requests and clean-up results.

**A capture could not be saved.**
The banner **Capture not saved to disk: …** names the error. Check the **Captures folder** setting and free space. The execution stays in the feed until you close the tool.

**Where are my files?**

| What | Where |
| --- | --- |
| Captures | `%APPDATA%\MscrmTools\XrmToolBox\Settings\LivePluginDebugger\Captures` (or the **Captures folder** setting) |
| Session registry | `%APPDATA%\MscrmTools\XrmToolBox\Settings\LivePluginDebugger\Sessions` |
| Downloaded devtunnel CLI | `%LOCALAPPDATA%\LivePluginDebugger\devtunnel.exe` |
| Tunnel registry | `%LOCALAPPDATA%\LivePluginDebugger\tunnels.txt` |
| Shadow copies of your DLL | `%TEMP%\LivePluginDebugger\shadow` (cleaned automatically) |

## Architecture

| Project | Target | Role |
| --- | --- | --- |
| `LPD.XTB` | net48 | The XrmToolBox tool (`LivePluginDebugger.dll`): user interface, session orchestration, execution engine, replay, executing the plugin's service calls with the XrmToolBox connection. |
| `LPD.Core` | net462 | Model, serialization of contexts and requests, step discovery, twin calculation and registration, privilege check, session registry, orphan search, captures and replay matching, request classification, named-pipe protocol, English and French texts. |
| `LPD.Listener` | net462 | Minimal local HTTP listener, webhook authentication, dev tunnels and manual URL providers, tunnel health monitor, tunnel registry, job object tying `devtunnel` to XrmToolBox. |
| `LPD.PluginHost` | net462 exe | `LPD.PluginHost.exe`: loads the DLL from a shadow copy, checks the PDB, instantiates and runs the plugin, provides the plugin services and relays service calls. |
| `LPD.Tests` | net48 | xUnit tests, including end-to-end runs through the host and real contexts captured from Dataverse. |
| `LPD.DemoPlugins` | net462 | Demo plugins covering the test scenarios (Pre update, business exception, technical exception, retrieve loop, shared variables, Custom API, configurations, infinite loop). |
| `LPD.PocDriver` | console | Triggers the operations a session should catch on a development environment. |

Data flow during an execution:

```mermaid
flowchart LR
    D["Dataverse twin step"] -- "HTTPS POST + x-lpd-key" --> T["Dev tunnel"]
    T --> L["LPD.Listener on 127.0.0.1:5055"]
    L -- "key and scope checked" --> E["LPD.XTB execution engine"]
    E -- "named pipe: load, run" --> H["LPD.PluginHost.exe running your plugin"]
    H -- "service calls, traces" --> E
    E -- "execute / block / replay" --> D2["Dataverse via the XrmToolBox connection"]
    E --> C[(".lpdcapture files")]
    VS[Visual Studio] -. attached .-> H
```

The host never talks to Dataverse itself: every `IOrganizationService` call goes through the named pipe to XrmToolBox, which decides whether to execute it (with impersonation if requested), block it, or answer it from a capture, and records it.

## Building from source

Requirements: Windows, the .NET SDK (any recent version, for `dotnet build`) and the .NET Framework 4.8 developer pack. Visual Studio 2022 opens the solution; Visual Studio 2019 cannot load SDK-style projects built with recent SDKs, but builds with the `dotnet` CLI work, and Visual Studio 2019 can still attach to `LPD.PluginHost.exe` to debug plugins.

```powershell
dotnet build LivePluginDebugger.sln
dotnet test LivePluginDebugger.sln
# Deploy to your local XrmToolBox (close XrmToolBox first)
dotnet build src/LPD.XTB -p:XrmToolBoxPluginsPath="$env:APPDATA\MscrmTools\XrmToolBox\Plugins"
```

The XrmToolBox layout is assembled in `artifacts/Plugins`:

```text
Plugins\LivePluginDebugger.dll
Plugins\LivePluginDebugger\LPD.Core.dll, LPD.Listener.dll, LPD.PluginHost.exe(.config)
```

Tests that open a real dev tunnel are skipped unless `LPD_TUNNEL_TESTS=1` is set (they need a signed-in `devtunnel` CLI).

To build the Tool Library package:

```powershell
dotnet build LivePluginDebugger.sln -c Release
nuget pack src\LPD.XTB\LivePluginDebugger.nuspec -Properties version=1.2026.12.20   # nuget.exe 5.10 or later (embedded icon and readme)
```

The package id is `HamzaBarrak.XrmToolBox.LivePluginDebugger`; its version must match the assembly version in `Directory.Build.props`.

## Contributing

Issues and pull requests are welcome: see [CONTRIBUTING.md](CONTRIBUTING.md). When reporting a problem, include the XrmToolBox and tool versions, the banner or log message, the fidelity and the tunnel type. Never attach a `.lpdcapture` from a real environment without checking its content.

## Changelog

See [CHANGELOG.md](CHANGELOG.md).

## License and author

[MIT](LICENSE) © Hamza BARRAK — [github.com/HamzaBARRAK/LivePluginDebugger](https://github.com/HamzaBARRAK/LivePluginDebugger)
