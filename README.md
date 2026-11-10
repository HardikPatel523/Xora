# Xora — X++ Developer Intelligence

*Visual Intelligence for X++ Developers.* A Visual Studio extension for Dynamics 365 Finance & Operations / SCM developers.

**Status: 0.6.1-preview prototype.** One entry point, **Xora › Show in Xora** (X++ editor right-click or Extensions menu), and three tabs:
- **Dependencies:** who uses it and what it uses.
  - **For a method:** callers, calls, Chain of Command wrappers, event handlers and overrides.
  - **For an element** (class, table, form, data entity, view, query, map, EDT, enum, extension, menu item, security object): its dependents and dependencies, grouped by category.
  - Each card shows the access level or element kind, the name, and the class or module.
- **Flow:** every method of a class, table or form A–Z, one line each (access and name).
  - Click a card to open its full signature, class and code in place.
  - Use `›` to see the methods it calls, in source order, and keep expanding to follow the flow.
  - Everything starts collapsed.
- **Relations:** enter any number of components (classes, tables, forms, data entities, …; up to 20) and see how they relate.
  - Direct links between them, plus "in-between" elements that connect two or more of them.
  - Lines show the kind (relation, uses, form uses, extends, CoC, …) and the number of references.
  - Click a line to list the actual references, and click one to open the source at that line.
- **Copy map as image** (camera button, P): the whole map as a high-resolution PNG on the clipboard.
- **Impact Analysis:** planned.

## Build

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Configuration Release -Test   # -> src\Xora.Vsix\bin\Release\Xora.vsix
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Configuration Debug -Deploy  # deploy to the VS 2026 experimental instance
```

The VSIX supports **Visual Studio 2022, Visual Studio 2026 and later**. Development and testing use **Visual Studio 2026**: `build.ps1` picks the newest installed Visual Studio, and `-Deploy` installs into its experimental instance. You need the *Visual Studio extension development* workload and the .NET SDK. For VS Code, see [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md).

## Layout

| Project | Responsibility |
|---|---|
| `Xora.Core` | Graph contract (`AnalysisGraph`, nodes, edges, confidence), `ElementPath`, `IXRefSource`, `IModuleClassifier` |
| `Xora.Environment` | Discovers the D365 dev configuration (legacy `DynamicsDevConfig.xml`; UDE `XPPConfig` JSON, which is not yet validated) |
| `Xora.XRef` | Read-only DYNAMICSXREFDB access (`XRefSql` holds every statement) |
| `Xora.Metadata` | Model catalog (custom vs Microsoft, test models), element files, X++ source scanner |
| `Xora.Analysis` | `MethodMapService`: callers, calls, CoC, handlers, overrides, paging, limits. `ElementMapService`: element-level dependents and dependencies, grouped by category. `StructureMapService`: methods with code previews, expandable into their calls |
| `Xora.Navigation` | Editor context and navigation; `D365ToolsAdapter` is the only (reflection-based) touch point with the D365 tools |
| `Xora.Visualization` | WebView2 host, validated message bridge, bundled graph app (`web/`) |
| `Xora.Vsix` | Package, commands, tool window, options, controller |
| `tests/Xora.Tests` | Unit tests and integration tests against the local DYNAMICSXREFDB (read-only) |

## Identity

- VSIX Id: `Xora.XppDeveloperIntelligence.00d1acd9-cd1d-409c-8f2f-b402bc12334f`. **Never change it**: upgrades depend on it.
- Package GUID `52d29363-de4d-4121-9ff4-6d4d9f234cf6`; command set `3c568d12-d1a9-430c-ab02-23b03ff2dc4b`.
- Publisher is a temporary development value until the final publisher is approved.

## Principles

- Local only. Xora has no telemetry, no backend, and makes no network calls; graph assets are bundled.
- It issues read-only, parameterized, cancellable SQL only.
- It does not redistribute Microsoft assemblies. WebView2 and the D365 tools are used from the existing installation.
- It never presents static references as guaranteed runtime behavior.

Screenshots: `docs/screenshots`. Third-party licenses: `THIRD-PARTY-NOTICES.txt`.
