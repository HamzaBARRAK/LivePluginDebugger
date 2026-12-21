# Changelog

## 1.2026.12.21

Support for every plugin shape Dataverse runs, and local execution of workflow activities and Custom API main plugins.

- Plugins derived from a base class: the `PluginBase` of `pac plugin init`, the Developer Toolkit one, custom bases on
  several levels, generic ones included. Only classes with a public constructor Dataverse can use are listed.
- The host always provides the Dataverse SDK and the .NET Framework: a copy shipped with the plugin is never loaded,
  whatever its version. A plugin built against SDK 8.x with the SDK in its `bin` folder was not detected and failed with
  an `InvalidCastException`. Clear messages for an SDK conflict, a newer SDK and a missing constructor.
- Plugin packages (`.nupkg`) with their dependent assemblies, extracted per session; the steps show their package, and the
  package is suggested when the DLL was loaded; warning when a package is older than the DLL built next to it.
- PDBs looked up next to the DLL or package, then in a new **Symbols folder** setting, checked by identity.
- **Local execution** window: custom workflow activities with their inputs read from the workflow (fixed values, values
  of a real record, typed values) through Xrm.Workflow.Core, run with `IWorkflowContext`; Custom API main plugins with
  typed request parameters and their outputs checked against the definition. Both can be captured from Dynamics with a
  temporary step (workflow trigger, Custom API message as `AllowedCustomProcessingStepType` allows). The local execution
  always comes in addition to the real one.
- Writes blocked by default and listed in a new **Writes the code would have made** tab. **Allow real writes** asks for
  confirmation, shows a permanent warning and is never saved; a read-only Custom API can be treated as a read for the
  session.
- `IServiceEndpointNotificationService`: visible warning, the execution goes on. Context values a webhook does not carry
  are reported once in the tracing.
- Secure configuration not readable with the user's role: optional value kept for the session only.
- Sample plugins of every supported shape, used by the automated tests.
- Checked on a real environment: Dataverse allows no step on `ExecuteWorkflow` (on-demand workflow runs are run with
  "Run now", workflows are captured on create, update and delete) and refuses plugin classes with a generic base
  class; the step of a Custom API main plugin (stage 30) is shown greyed; devtunnel account commands wait 60 seconds;
  money and decimal values shown without trailing zeros.

## 1.2026.12.20

First public version.

- Listen mode: temporary webhook and twin steps, Microsoft dev tunnels or a manual HTTPS URL.
- Fidelity per step: Comfortable (asynchronous, PostOperation) or Faithful (synchronous, same stage, rank just before the
  original).
- Caller scope: my calls, selected users (for example a cloud flow's account), all calls; changeable during a session.
- Local execution in a separate host process with Visual Studio attached; read-only writes; impersonation; live tracing.
- Capture of every execution, faithful replay and replay on current data, export and import.
- Execution timeline with repeated calls and `ColumnSet(true)` flagged.
- DLL reload after a rebuild, with replay of the last capture.
- Crash safety: local registry written before each creation, orphan detection and clean-up, tunnels deleted on stop or at the
  next start, `devtunnel` tied to XrmToolBox.
- Privilege check before anything is created.
- English and French interface.
