# Live Plugin Debugger for XrmToolBox

**Debug Dataverse plugins step by step in Visual Studio, live, while the real operation happens in your environment — whoever or whatever triggers it.**

On-premises, you attached Visual Studio to the CRM server and stopped on your breakpoint while a user saved the record. Dataverse online runs plugins in a sandbox you cannot attach to. Live Plugin Debugger brings that experience back: trigger the operation the way it really happens (a user, a cloud flow, an integration, an import) and Visual Studio stops on your breakpoint with the real execution context.

This package is an **XrmToolBox tool**. Install it from XrmToolBox: **Configuration › Tool Library**, search for **Live Plugin Debugger**, click **Install**.

## How it works

1. Pick your plugin DLL (Debug build with its `.pdb`) and tick the registered steps to follow.
2. Click **Start**: the tool creates a temporary webhook and temporary "twin" steps (`[DEBUG-TMP] …`), opens a Microsoft dev tunnel to your machine and starts a local plugin host.
3. Attach Visual Studio to `LPD.PluginHost.exe` and trigger the operation in Dataverse.
4. Click **Stop**: everything is removed from the environment.

Nothing permanent is installed. The dev tunnel CLI is downloaded and signed in on first use if needed.

## Features

- Any plugin shape: `IPlugin` directly, `PluginBase` of `pac plugin init`, Developer Toolkit and custom bases, plugin packages (`.nupkg`) with dependent assemblies, merged assemblies
- Local execution of custom workflow activities (inputs read from the workflow and a real record) and Custom API main plugins, run now or captured from Dynamics
- Comfortable (asynchronous) or faithful (synchronous, same stage) fidelity per step
- Caller scope: my calls, selected users (for example a cloud flow's account), all calls
- Writes blocked by default and listed ("Writes the code would have made"), so the server plugin's effects are not duplicated
- Capture of every execution, faithful replay and replay on current data
- Execution timeline, tracing, service calls with repeated calls and `ColumnSet(true)` flagged
- Crash-safe clean-up of temporary elements, several developers on the same step
- English and French interface

## Documentation

Full documentation, screenshots, requirements and troubleshooting: https://github.com/HamzaBARRAK/LivePluginDebugger

License: MIT · Author: Hamza BARRAK
