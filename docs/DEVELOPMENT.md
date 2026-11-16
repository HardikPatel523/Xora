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
Xora.Diagnostics flow /Forms/CustTable
Xora.Diagnostics impact /Tables/CustTable/FieldGroups/Classification
Xora.Diagnostics map /Classes/SalesFormLetter/Methods/run   (the former Dependencies map; no longer a tab)
Xora.Diagnostics
Xora.Diagnostics navigate /Tables/CustTable/Methods/insert
```

## Encoding

Source files are UTF-8. Do not edit them with Windows PowerShell 5.1 `Get-Content`/`Set-Content`. They read BOM-less UTF-8 as ANSI and corrupt characters such as `—`, `›` and `…`.
