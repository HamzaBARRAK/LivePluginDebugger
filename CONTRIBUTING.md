# Contributing

Thanks for helping improve Live Plugin Debugger.

## Reporting a problem

Open an issue with:

- the XrmToolBox and tool versions (*About* in XrmToolBox, or the NuGet package version);
- what you did, what you expected and what happened;
- the message shown in the banner or in the XrmToolBox log (*Help › Open log file*);
- whether the session used Comfortable or Faithful fidelity, and the tunnel type.

Never attach a `.lpdcapture` file from a real environment without checking it: captures contain environment data.

## Building and testing

Requirements: Windows, the .NET SDK (any recent version, used for `dotnet build`) and the .NET Framework 4.8 developer pack.
Visual Studio 2022 opens the solution; Visual Studio 2019 does not load SDK-style projects built with recent SDKs.

```powershell
dotnet build LivePluginDebugger.sln
dotnet test LivePluginDebugger.sln
# Deploy to your local XrmToolBox (close XrmToolBox first)
dotnet build src/LPD.XTB -p:XrmToolBoxPluginsPath="$env:APPDATA\MscrmTools\XrmToolBox\Plugins"
```

Tests that open a real dev tunnel are skipped unless `LPD_TUNNEL_TESTS=1` is set (they need a signed-in `devtunnel` CLI).

`samples/LPD.DemoPlugins` holds demo plugins to register in a development environment, and `tools/LPD.PocDriver` is a console
tool that triggers the operations a session should catch (`LPD.PocDriver.exe <url>` lists its commands).

## Pull requests

- One topic per pull request, with tests when the change has logic that can be tested without Dataverse.
- Keep the style of the surrounding code. User-visible texts go through `Tr.T` / `Tr.F` with an entry in both
  `src/LPD.Core/Resources/<Area>.resx` (English) and `<Area>.fr.resx` (French); `LocalizationTests` checks this.
- Anything created in Dataverse must be written to the session registry first and removed on stop: crash safety is the
  tool's first promise.
