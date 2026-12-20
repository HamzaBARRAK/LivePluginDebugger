# Changelog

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
