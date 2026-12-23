# Changelog

## 1.2026.12.24

- **Fix: steps of parallel wait branches.** In **Local execution › Workflow activity**, a custom activity placed in a
  parallel branch of a wait (a wait with several branches, the first one met continues) was not found: the workflow
  was listed, but without its step, so its inputs could not be computed from the record. Every branch of a wait is now
  read.
- Xrm.Workflow.Core 1.2026.12.24 (merged into the tool's DLL, as before); nothing else changes.

## 1.2026.12.23

Works on any network where XrmToolBox can connect to Dataverse: a network diagnostic, the Dataverse relay, and a manual
URL that is tested before it is used.

- **Network diagnostic.** When the dev tunnel does not work, the tool finds the cause (service name not resolved,
  service blocked, tunnel servers blocked, public address blocked from this machine, temporary failure) and shows a
  message for the IT department, ready to copy: what fails, the error, the domains to allow for outbound HTTPS only
  (from the Microsoft page "Dev tunnels security", kept in `tunnel-domains.txt` and replaceable without a new
  version), the cluster of the machine and every check made. It then offers the other connection modes; the tool never
  switches by itself.
- **Dataverse relay**, a third connection mode with no tunnel: a relay plugin writes each execution context into a
  Dataverse table, encrypted for the session (AES-256 and HMAC-SHA256, keys wrapped with the session's RSA public key,
  private key in memory only), as the session user and only for calls in the caller scope; the tool reads its own
  rows every second through the XrmToolBox connection and deletes them at once. Installed once per environment after
  confirmation (publisher Hamza BARRAK Tools, prefix `hbtools`; solution `LPD-relay-infra`; user-owned table
  `hbtools_relaymessage` without audit or change tracking; plugin `LPD.RelayPlugin` embedded in the tool), with checks
  that never touch what is not ours, a schema version, repair of missing columns only, and version rules for the shared
  relay plugin (never downgraded, updated only when no other relay session is active). Contexts up to 32 MB (text
  column, then file column); the real delay of each execution is shown.
- **Faithful setting through the relay**: a synchronous round trip is not possible (measured: in PreOperation the
  tool's answer stays blocked until the operation ends, and the record is locked meanwhile), so it is "capture, then
  local run": an asynchronous twin for operations that succeed, and a PreValidation twin whose input is run locally
  when the operation failed (direct calls). Option, off by default and documented as relying on a behavior Microsoft
  does not document: capture at the original stage with `ExecuteMultiple`, failures and nested calls included.
- **Connection mode always shown** in the status bar; one click to use the relay for an environment, a manual URL, or
  dev tunnels again. "Always use this mode for this environment" is kept per environment.
- **Manual URL window** with **Test the URL** (the listener is called through the address, as Dataverse will), HTTPS
  and public addresses only; clear messages naming the URL and the local port when it cannot be reached, at start and
  during the session.
- **Privileges checked before anything happens**, in every mode, including the privileges on the relay table; a user
  without them gets the list and nothing is created.
- **Settings › Restore defaults.**
- **Language**: dialog buttons, numbers, dates and network errors follow the language of the tool, whatever the
  settings of Windows; the devtunnel CLI output is decoded in the code page of its console.
- Clean-up covers the relay (steps, rows left by a crashed session, session solutions, and the shared infrastructure,
  never checked by default); summaries name items in plain words; only one clean-up window at a time.
- Xrm.Workflow.Core 1.2026.12.23 (merged into the tool's DLL, as before).
- Checked on a real environment: dev tunnels blocked through the hosts file, the relay installed, used in comfortable
  and faithful modes (A and B, with a plugin failing in PostOperation), the context of an application user, the call
  scope, a crash of XrmToolBox, a user without privileges, and the manual URL with a real-time breakpoint, a wrong
  address and a relay that stops and comes back.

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
