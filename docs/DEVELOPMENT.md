# Developing Xora

## Supported Visual Studio versions

The VSIX targets **Visual Studio 2022 (17.x), Visual Studio 2026 (18.x) and later** (`InstallationTarget [17.0,)`, amd64).
It is compiled against the Visual Studio 17.0 SDK, which Visual Studio 2026 loads unchanged. **Test in Visual Studio 2026.**
Re-run the checks below on every new Visual Studio major version before relying on it.

## Prerequisites

- Visual Studio 2026 (and/or 2022) with the **Visual Studio extension development** workload and the **Finance and Operations** tools.
- .NET SDK (for `dotnet test`).
- A D365 development configuration with a cross-reference database (DYNAMICSXREFDB).

## Working in VS Code

1. Open the folder `Xora` in VS Code and install the recommended extensions (C# Dev Kit, C#, PowerShell).
2. **Build:** `Ctrl+Shift+B` runs **Xora: Build (Debug) + deploy to VS 2026 experimental instance**.
   The build uses Visual Studio's MSBuild through `build.ps1`, so Visual Studio must be installed even if you never open its IDE.
3. **Run:** *Terminal › Run Task › Xora: Start VS 2026 experimental instance*. This starts VS 2026 with its separate "Exp" profile, where the deployed Xora build is installed.
4. **Debug C#:** *Run and Debug › Attach to experimental VS (Xora)* and pick the `devenv.exe` of the experimental instance.
5. **Debug the graph page:** in Debug builds, right-click inside the Xora window → *Inspect* (Edge DevTools).
6. **Tests:** *Terminal › Run Task › Xora: Run tests*, or the Test Explorer (C# Dev Kit). Integration tests use the local DYNAMICSXREFDB read-only and are marked Inconclusive when it isn't reachable.
7. **Release VSIX:** run the task **Xora: Build Release VSIX + run tests** → `src\Xora.Vsix\bin\Release\Xora.vsix`.
8. **VS 2022 toolchain check:** run the task **Build VSIX with VS 2022 toolchain**.

The classic VSIX project (`src/Xora.Vsix/Xora.Vsix.csproj`) may show limited IntelliSense in VS Code. The build is unaffected.

## Command line

```powershell
.\build.ps1 -Configuration Release -Test        # VSIX + tests (newest Visual Studio = VS 2026)
.\build.ps1 -Configuration Debug -Deploy        # deploy to the VS 2026 experimental instance
.\build.ps1 -VisualStudio 2022                  # build with the VS 2022 toolchain
.\tools\start-experimental.ps1                  # start VS 2026 experimental instance
```

## Useful commands inside Visual Studio (Command Window)

```
Xora.Show /Classes/SalesFormLetter/Methods/run          (Impact of a method)
Xora.Show /Tables/CustTable                             (Impact of an element)
Xora.Show /Tables/CustTable/Fields/CustGroup            (Impact of a field; also FieldGroups/…, Indexes/…, Relations/…)
Xora.Show /Forms/CustTable/Controls/Grid                (Impact of a form control; also DataSources/…)
Xora.Show /Enums/SalesStatus/EnumValues/Invoiced        (Impact of an enum value)
Xora.Show /Classes/SalesFormLetter flow                 (Flow)
Xora.Show /Tables/CustTable /Tables/SalesTable /Classes/SalesFormLetter   (Relations: two or more paths)
Xora.ShowHistory /Tables/CsInvLenTrns                   (History of an element, local Git)
Xora.ShowHistory /Tables/CsInvLenTrns /Tables/CsInvLenTrns/Methods/insert   (History with a part preselected)
Xora.ShowHistory /Tables/CsInvLenTrns FieldGroups/AutoReport
Xora.PerformanceLens                                    (Performance Lens; shows the active project's model, waits for Scan)
Xora.PerformanceLens project                            (scan only the active project's elements)
Xora.PerformanceLens I4C                                (scan an installed model by name)
Xora.ModelDependencies                                  (dependency graph of the active project's model)
Xora.ModelDependencies ApplicationSuite                 (a model or package by name)
Xora.Diagnostics page perf                              (DEBUG: logs the Performance Lens state to the Xora output)
Xora.Diagnostics page perfopen - index-leading-key      (DEBUG: selects the first finding of a rule and opens its source)
Xora.Diagnostics page mg                                (DEBUG: logs the model graph state)
Xora.Diagnostics flow /Forms/CustTable
Xora.Diagnostics impact /Tables/CustTable/FieldGroups/Classification
Xora.Diagnostics map /Classes/SalesFormLetter/Methods/run   (the former Dependencies map; no longer a tab)
Xora.Diagnostics
Xora.Diagnostics navigate /Tables/CustTable/Methods/insert
```

## Performance Lens and Model Dependencies

- Both read only metadata files: they use a metadata-only session (environment, model catalog, element locator) and work without the cross-reference database. Navigation (`open`) uses the same session, so Open source works even when DYNAMICSXREFDB is unavailable; Show flow still needs it.
- The scan runs in `PerformanceLensService` (Xora.Analysis/Performance) over `AxMetadataRepository` (one per scan; caches tables, views and extension indexes). Rules only report what the source or metadata establishes; anything else becomes a `CoverageGap`.
- `XppQueryScanner` is a small tokenizer/parser for select statements, not an X++ compiler. Extend it with a test in `XppQueryScannerTests` first.
- Verified metadata shapes (reference VM, PU 10.0.x): `AxModelInfo` descriptors (`ModelModule`, `ModuleReferences`, `ModelReferences`), `AxTable`/`AxTableExtension` `Fields` and `Indexes/AxTableIndex/Fields/AxTableIndexField/DataField`, `SaveDataPerCompany`, `TableType`, `CacheLookup`; `AxView`/`AxDataEntityView` `ViewMetadata/DataSources` (`AxQuerySimpleRootDataSource`, `AxQuerySimpleEmbeddedDataSource`, `JoinMode`, `Ranges`) or `<Query>`; `AxForm` root `DataSources/AxFormDataSource` (`Table`, `JoinSource`, `LinkType`), design controls with `i:type` (`AxFormGridControl`, `AxFormTabPageControl`) and `DataMethod`; `AxFormExtension` root `DataSources`. D365 projects are `.rnrproj` with `<Model>` and `<Content Include="AxClass\Name">`.
- The page's payloads are built by `PerformancePayload` and `ModelGraphPayload` (Xora.Visualization), so tests can produce the exact JSON the page reads.
- The trace format is documented in the README (*Runtime trace import*); the sample is `docs/samples/xora-trace-sample.csv` and is bundled in the VSIX under `samples\`.

## Tests

- `XppQueryScannerTests`, `PerformanceLensTests`, `TraceImportTests` and `ModelDependencyTests` build sanitized metadata on the fly with `MetadataFixture` (descriptors, tables, table extensions, views, forms, classes and `.rnrproj` files with the real XML shapes) in a temporary folder.
- `MetadataIntegrationTests` (category Integration) scan the largest custom model installed on the machine and build its dependency graph; they need no database and are Inconclusive when no metadata folder exists. They write a summary to `%TEMP%\xora-perf-scan.txt` and the page payloads to `%TEMP%\xora-*.json`.

## Encoding

Source files are UTF-8. Do not edit them with Windows PowerShell 5.1 `Get-Content`/`Set-Content`. They read BOM-less UTF-8 as ANSI and corrupt characters such as `—`, `›` and `…`.
