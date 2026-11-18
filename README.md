# Xora — X++ Developer Intelligence

*Visual Intelligence for X++ Developers.* A Visual Studio extension for Dynamics 365 Finance & Operations / SCM developers.

**Status: 0.8.3-preview prototype.** One entry point, **Xora › Show in Xora** (X++ editor right-click or Extensions menu), plus **Xora › Show History**, and four tabs:
- **Impact:** everything a change can affect, followed upward level by level to the entry points a tester can run.
  - **What you can analyse:** a method, a whole element (class, table, form, data entity, view, query, map, EDT, enum, extension, menu item, …), or any named part of it: a field, field group, index, relation, data source, control, mapping or enum value. Pick it in the left column.
  - **What is followed:** callers of methods; code and metadata that use fields, field groups, controls and data sources; fields typed by an EDT or enum; EDTs that extend it; views and queries over it; derived classes.
  - **Interfaces and base classes:** callers that call the interface or base method (where Find References on the implementation finds nothing) count as callers of the implementation, labelled *possible*. An interface or base method lists its implementations and overrides.
  - **Chain of Command and event handlers:** a wrapper or handler counts as the method it wraps or subscribes to (labelled *derived*).
  - **Entry points to retest:** menu items, forms (with the menu items that open them), data entities, services, batch and SysOperation classes, reports, workflows and tests.
  - Every item says why it is affected: the chain from your change to it, with each step clickable. **Open** goes to the line where it uses the previous item.
  - **Show flow** on an item opens one Flow with the whole chain from that item down to your change, every step expanded and highlighted. Steps that are not plain calls are labelled (*implements*, *wraps* for CoC, *handles* for event handlers).
  - **Custom only** (U), **Copy as list** (for a test plan or pull request), **Show flow** of the target (S), **Analyse impact of this**.
  - Limits: 8 levels, 1,500 items, 250 dependents per item (entry points and custom code first). The page says when a limit was hit.
- **Flow:** every method of a class, table or form A–Z, one line each (access and name).
  - Click a card to open its full signature, class and code in place.
  - Use `›` to see the methods it calls, in source order, and keep expanding to follow the flow.
  - A call to an interface or abstract method lists its possible implementations right after it (custom code first).
  - Everything starts collapsed, except a chain opened from Impact: its cards are open, with the line that calls the next step highlighted.
  - After each action (expand, collapse, open code) the view moves to show what changed, zooming out only as far as needed.
  - Zoom bar at the bottom right: **−** / **+** (keys − and +) and **Fit** (F) to see the whole map beside the details panel.
- **Test code:** when the target is in a test model, its callers in test models are shown and followed (they are hidden only when the target is production code; Tools › Options › Xora).
- **Relations:** enter any number of components (classes, tables, forms, data entities, …; up to 20) and see how they relate.
  - Direct links between them, plus "in-between" elements that connect two or more of them.
  - Lines show the kind (relation, uses, form uses, extends, CoC, …) and the number of references.
  - Click a line to list the actual references, and click one to open the source at that line.
- **History** (**Xora › Show History**, or the History tab): who changed the element, when, and what changed, from your local Git repository.
  - Pick the whole element or one part: a method, the declaration, a field, field group, index, relation, data source, control or the properties.
  - Commits that changed that part are listed newest first (uncommitted changes on top), with author and date.
  - Select a commit to see the part before and after, and the commit's message and files. On "Whole element", the element's whole X++ code (declaration and all methods) is shown with that commit's changes.
  - **Changes only / Whole code:** only the changed lines with 3 lines around them, or all of the code with the changes highlighted in place (W). Use ↑/↓ or N / Shift+N to jump between changes.
  - **Side by side / Inline:** before and after in two columns, or one column with removed (−) and added (+) lines (I). Both choices are remembered.
  - **Copy hash** and **Open in Azure DevOps** (the commit page from the repository's own remote).
  - Read-only: Xora runs only `git log`, `git show`, `git cat-file` and `git remote get-url`; it never changes the repository or Git settings.
  - From the X++ editor the method under the caret is preselected. Designer nodes (fields, field groups, …) have no Xora right-click, because that needs Microsoft's designer DLLs; open History for the element and pick the part instead.
- **Copy map as image** (camera button, P): the whole map as a high-resolution PNG on the clipboard.
- Static analysis only: Impact shows what *can* be affected according to the cross-reference database at the last build. Dynamic calls (reflection, SysExtension, SysOperation services started by their controller) are not visible.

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
| `Xora.Analysis` | `ImpactService` / `ImpactPaths`: Impact (dependents up to entry points; CoC, handlers, interface/base dispatch; parts). `StructureMapService`: Flow, methods with code previews, expandable into their calls and possible implementations. `ElementMapService` (used by Relations) and `MethodMapService` (former Dependencies map) |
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
