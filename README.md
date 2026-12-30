# Xora — X++ Developer Intelligence

*Visual Intelligence for X++ Developers.* A Visual Studio extension for Dynamics 365 Finance & Operations / SCM developers.

**Status: 0.12.2-preview prototype.** Entry points: **Xora › Show in Xora** (X++ editor right-click or Extensions menu), **Xora › Show History**, **Extensions › Xora › Performance Lens**, **Extensions › Xora › Find Unused Code**, **Extensions › Xora › Trace Explorer** (see [Trace Explorer](#trace-explorer-etl)), **Extensions › Xora › Model Dependencies** **Extensions › Xora › UDE Manager** (its own window; see [UDE Manager](#ude-manager)) and **Extensions › Xora › Model Management** (its own window; see [Model Management](#model-management)), and six tabs in the Xora window (Impact, Flow, Relations, History, Performance, Models):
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
- **Performance** (**Extensions › Xora › Performance Lens**, or the Performance tab): a model-level performance review, and unused code (**Extensions › Xora › Find Unused Code**). See [Performance Lens](#performance-lens) and [Unused code](#unused-code).
- **Models** (**Extensions › Xora › Model Dependencies**, or the Models tab): what a model or package depends on and what depends on it. See [Model & Package Dependencies](#model--package-dependencies).
- **Copy map as image** (camera button, P): the whole map as a high-resolution PNG on the clipboard.
- Static analysis only: Impact shows what *can* be affected according to the cross-reference database at the last build. Dynamic calls (reflection, SysExtension, SysOperation services started by their controller) are not visible.

## Performance Lens

Open it, confirm the scope, choose **Scan**. No runtime trace is needed; Performance Lens reads the model's element XML (read-only) and does not need the cross-reference database. Under **Look for**, choose **Performance issues**, **Unused code** (needs the cross-reference database; see [Unused code](#unused-code)) or both.

- **Scope.** The default is the model of the active D365 project (the project selected in Solution Explorer, else the project of the active document, else the startup project; its `.rnrproj` names the model). The resolved model is shown before you scan. If it cannot be resolved, or you want another one, pick any installed model (custom models first). **Only the active project's elements** limits the scan to the classes, tables, forms, views, entities, maps and form extensions listed in the project.
- **What is reported.** Code and metadata owned by the scope, including its extensions of standard elements (form extensions; table-extension indexes count for every lookup). Standard and dependent metadata is read to resolve tables, indexes, views, queries and forms.
- **Progress and cancel.** The scan shows files done / total and can be cancelled; a cancelled scan keeps what it found. On the reference VM a 6,300-file model with 41,000 methods scans in about 10 seconds.
- **Coverage.** The left column counts files, methods, selects analysed, forms and every gap: unreadable files, unsupported patterns (`||` where clauses, functions on fields, untyped buffers, selects on views), failed metadata resolutions (table or field not found) and dynamic queries (`new Query()`, `addDataSource`, `addRange`). Gaps are listed, never guessed.

### Rules

| Rule | Category | What the scanner establishes |
|---|---|---|
| `index-gap` | Index coverage | A static select's predicate fields are in **no** declared index of the table (table and table-extension indexes, plus the implicit RecId index). |
| `index-leading-key` | Index coverage | Indexes contain predicate fields, but **none starts** with a constrained field; names the closest index and its unconstrained leading key. |
| `select-in-loop` | Loops | A `select` (or nested `while select`) inside a `while select`, `while`, `for` or `do` body; says when its where clause uses the outer loop's buffer (one query per row). |
| `lookup-in-loop` | Loops | `Table::find…/exist…` inside a loop on an uncached table, when its arguments come from the loop's own buffer or are provably unchanged by the loop. |
| `repeated-lookup` | Loops | The same `Table::find…(args)` twice in one method with no assignment to the arguments in between. |
| `broad-fetch` | Record fetch | All fields of an uncached table selected, but the method reads at most three of them and the buffer never leaves the method. |
| `missing-firstonly` | Record fetch | A plain `select` (not `while select`) without `firstonly`, no `next` on the buffer, no aggregate, and its equality predicates do not cover a unique index, so more than one row can match. |
| `forupdate-unused` | Record fetch | `select forupdate` into a buffer declared in the method that is never written: no method is called on it, no field is assigned, it is not passed on or returned. Medium severity with `pessimisticlock`. |
| `write-in-loop` | Writes and transactions | `insert()`/`update()`/`delete()` (or `do…`, `write()`) on a table buffer inside a loop; groups the calls per buffer and loop, says when the loop updates its own rows (an `update_recordset` candidate), and names an overridden `insert`/`update`/`delete` that would make a set-based rewrite run row by row too. |
| `setbased-downgrade` | Writes and transactions | `insert_recordset`/`update_recordset`/`delete_from` on a table that overrides `insert`/`update`/`delete`, with no `skipDataMethods(true)` on the buffer before it: the platform runs it one record at a time. Other downgrade causes (database log, alerts, delete actions, CoC or event handlers in other models) are listed as unverified. |
| `dialog-in-transaction` | Writes and transactions | `Box::…`, `prompt()`, or `run()`/`wait()` on a `Dialog…`/`FormRun` variable between `ttsbegin` and the matching `ttscommit`/`ttsabort` in one method: locks are held while the user decides. |
| `form-deep-join` | Forms | A form query (a root data source and everything joined into it, with the tables behind views and entities) joins 8 or more tables. |
| `form-nested-view` | Forms | A data source in a form query reads a view or entity that is built on other views. |
| `form-startup-queries` (preview) | Forms | 4 or more queries can run when the form opens (root data sources plus Active/Delayed linked data sources). Tab and grid counts are context only. |
| `form-display-method` | Forms | A grid column is bound to a display/edit method (form, data source or table) that runs a select or a table lookup: it runs per visible row. |
| `form-repeated-query` (preview) | Forms | `executeQuery`/`research` on the same data source more than once in init/run/activate, inside a loop, or in another data source's `active()`. |
| `form-unconstrained-root` (preview) | Forms | A root data source joined to 3+ others with no range in the form code (low confidence: callers may add a dynamic link). |

**Preview** marks the parts with weaker evidence: the three form heuristics above (code can change what runs at startup; callers can add dynamic links) and trace import (the native Trace Parser export could not be verified). Preview findings carry a Preview badge and can be hidden with **Include preview rules**; treat them as pointers for review.

Index coverage compares predicates with the **ordered keys** of each index: equality and `in` predicates extend the usable prefix, a range (`<`, `>=`, `like 'A*'`) ends it, `!=` and leading-wildcard `like` do not help. Join keys count (SQL Server chooses the join order). Per-company tables get DataAreaId from the kernel; `crossCompany` lowers confidence. A candidate key order (equality fields first, then one range field) is suggested only when the lookup and metadata are fully understood. Xora never creates indexes.

### Reading a finding

- Every finding shows the element and source line, rule, **severity** (what it may cost if real) and **confidence** (how sure the scanner is that the pattern is there; not that it is slow), the evidence, the likely consequence, a concrete next step and how to verify it.
- **What is established** separates declared index coverage (from metadata), physical index presence and optimizer usage. The last two stay *unverified* unless a trace or plan shows them.
- **Open source** goes to the reported line in the X++ editor; **Open designer** opens the table, form or form extension; **Show flow** opens the method's Flow (needs the cross-reference database).
- Filter by category, severity, confidence and text. **Copy as Markdown** (one finding) and **Copy report (Markdown)** (the filtered list) are for a pull request or a team discussion.
- Findings are candidates for investigation. Validate with representative data and an actual execution plan or trace before changing code or adding an index (an index adds write and storage cost).

### Trace Explorer (.etl)

**Extensions › Xora › Trace Explorer** (or **Performance Lens › Trace › Import trace…** with an `.etl` file) opens a D365 F&O trace as captured on the server. Command Window: `Xora.TraceExplorer C:\traces\capture.etl` imports a file directly.

- **Decoding:** the `.etl` is read with the Windows ETW consumer API (`OpenTrace`/`ProcessTrace`) and each payload is decoded field by field from the AOS instrumentation manifests (`…\AOSService\webroot\bin\Monitoring\*.man`, or the folder in *Tools › Options › Xora › Trace Explorer*). Trace Parser and Microsoft decoding libraries are not used. Events of the X++ execution provider (`XppMethodEnter`/`XppMethodExit`) and of the AOS provider (`AosSqlStatementExecutionLatency`, `AosSqlStatementInputBind`, `AosSqlRowFetchLatency`, `AosSessionManagementInfo`) are read; others are ignored. Events that do not match the local manifests (another build) are counted and reported.
- **Tree:** calls are rebuilt from enter/exit events per process and thread, in execution order, under *Session → Request*. SQL statements hang under the method that ran them, with their binds (in placeholder order, from `sqlColumnId`) and row fetches. Calls without an exit are closed at the trace end (or when the thread moves to another request) and marked *no exit*; exits without an entry (calls running when the trace started) are counted. Runs of 3+ identical sibling calls are grouped. Model = the folder in the traced source path (`xppSource://Source/<Model>\AxClass_X.xpp`).
- **Values:** *captured* values are SQL binds and literals from the trace, mapped to columns by parsing the statement. *Inferred* values are method parameters only, never local variables: shown when the method's local source compares a table field directly to the parameter (`where t.Field == _param`), the parameter is never assigned in the method, and the method's own statements bound exactly one distinct value to that column. Each inferred value carries this evidence. The local source may differ from the traced build.
- **Privacy:** everything stays local; nothing is uploaded and nothing is deployed to the customer environment. User ids are shown as aliases and values that look personal (by column name: names, e-mail, phone, address, bank/tax ids, …; or by pattern: e-mail, SID, IBAN, card, phone) are masked until revealed, per value or for the whole trace (*Tools › Options › Xora › Value masking*: PersonalData, AllValues, Off). Masked values are not sent to the page until revealed. The index lives in `%LOCALAPPDATA%\Xora\traces\<random>`: node and bind records contain only numbers; strings are AES-256 encrypted with a key that exists only in memory. It is deleted when the trace is closed or replaced, or Visual Studio exits; leftovers from a crash are deleted at the next import. Trace contents are never written to the Xora log.
- **Scale:** records are written to memory-mapped files (the OS file cache holds them, not Visual Studio's memory); the page loads children in pages of 200 and draws only the visible rows. A 1 GB trace (17 million events, 7.5 million calls) indexes in under a minute on a warm file cache.
- **Code view** (details panel › *Code*, the default for method calls): the method's local source with the selected call laid over it. Inferred parameter values sit on the signature. Each SQL statement the call ran sits after the select it came from (matched by table; repeated statements aggregated with time, fetches, the first run's captured values and how many runs had other values), or on the `insert()`/`update()`/`delete()`/`*_recordset` line. Each method it called sits on the line that calls it (by name, preferring a line naming the class or a variable of that type; implicit `Dispose()` on its `using` line), with count and time; click to jump to it in the tree. Lines that ran SQL or calls are marked, those with ≥ 10% of the call's time highlighted. What no line accounts for (kernel/framework calls, or a local source that differs from the traced build) is listed under *not placed*. On the customer trace used for testing, 95% of statements and calls were placed.
- **Hotspots and findings:** the X++ and SQL hotspot lists and the correlation with Performance Lens findings work for `.etl` imports too.

### Runtime trace import, CSV (preview)

The **Trace** view also imports observed timings from a documented CSV: **Xora trace CSV v1**.

- UTF-8 (BOM optional), comma-separated, RFC 4180 quoting (quoted fields may contain commas, quotes `""` and line breaks), one header row. Header names are case-insensitive; spaces and underscores are ignored.
- **Required:** `Type` (`X++` or `SQL`), `Name` (an X++ method such as `CustTable::find`, `SalesFormLetter.run`, `Dynamics.AX.Application.SalesFormLetter::run`, or the SQL text) and one inclusive duration: `InclusiveMs`, `InclusiveUs`, `DurationMs` or `DurationUs`.
- **Optional:** `ExclusiveMs`/`ExclusiveUs`, `MaxMs`/`MaxUs`, `Count`, `Statement` (SQL text when `Name` is a label), `Caller` (the X++ method that ran a SQL row), `CallId` and `ParentId` (event hierarchy).
- **Units:** `…Ms` is milliseconds, `…Us` microseconds (converted ÷ 1000). Everything is shown in milliseconds. Numbers use a dot as decimal separator.
- **Events or aggregates:** without `Count`, every row is one event: count = events with the same name, total and max over those events, average = total ÷ count. With `Count`, rows are pre-aggregated: durations are totals over Count calls, rows with the same name are summed, and max is shown only if a Max column exists.
- **Hotspots:** X++ and SQL lists sorted by total (inclusive) duration or by count, with average, maximum and exclusive time where the file has them. SQL text is shown as is. A SQL row is linked to an X++ caller only when the file says so (`Caller`, or a `ParentId` pointing to an X++ event). A call tree is shown only with `CallId`/`ParentId` on individual events.
- **Source mapping:** the original trace name is kept. A name resolves when exactly one class, table, form, view, entity or map has that method (**Open**, **Show flow**); otherwise it is shown as *ambiguous* (with candidates) or *unresolved* (kernel/system methods, inherited methods).
- **With a scan:** when a resolved X++ hotspot is the method of a finding, the finding shows the observed calls and timings. That is observed activity, not proof that the finding is the cause or that a fix would help.
- **Errors:** missing columns, durations without a unit, non-numeric or negative values, binary files (for example `.etl`) and files where most rows cannot be read are rejected with a message that says what to fix; single bad rows are skipped and listed. Files up to 512 MB / 5 million rows are read in the background and can be cancelled.
- **Preparing the CSV:** in Trace Parser, copy or export the X++ methods grid and the SQL grid (or query the trace database) and keep a type column, the method/statement name, call count and inclusive/exclusive durations; name the columns as above and state the unit in the header (`InclusiveMs`). Any other tool works if it produces these columns.
- **Sample:** [`docs/samples/xora-trace-sample.csv`](docs/samples/xora-trace-sample.csv) (sanitized: standard method names, parameterized SQL). It is also bundled: **Trace › Open sample**.
- Trace contents are untrusted display data and stay on your machine.

## Unused code

**Extensions › Xora › Find Unused Code** opens Performance Lens with only **Unused code** ticked (Command Window: `Xora.FindUnusedCode [project | model name]` scans at once). Tick it together with **Performance issues** for one combined report. It needs the cross-reference database; without it the scan reports why and the performance findings are unaffected.

- **What is checked.** Root methods of the classes and tables in scope (the model, or the active project's elements), and the classes themselves. A method is **unused** when the cross-reference database records no call, type reference or metadata reference to it from anywhere else (recursive calls to itself are ignored), or when its only callers are themselves unused (*called only by unused code*, medium confidence). A class is unused when nothing outside it references the class or any of its methods. **Used only by test code**: every reference comes from a test model.
- **Left out, because code the database does not show can run them** (counted in Coverage, per reason): overrides and interface implementations (base classes and interfaces read from metadata, transitively, plus recorded MethodOverride references; a base type missing from metadata leaves the class's instance methods out), Chain of Command wrappers (`[ExtensionOf(classStr/tableStr(...))]` methods whose name exists on the target; methods an extension adds are checked on both the extension and the target), all methods of extensions of forms, data sources, controls, views and entities, methods with any attribute (event handlers, data members, service operations, tests, …), delegates, kernel and framework methods (`new`, `main`, `TypeNew` (the static constructor), `insert`, `validateWrite`, data entity methods such as `insertEntityDataSource`, …), static methods of classes created by name, and service operations.
- **Created by name.** Menu items, services, workflow types/approvals/tasks/providers and tiles of the custom models name classes the runtime creates by name; the cross-reference database does not record those links (verified for menu item → class and service → class), so Xora reads that metadata. A class that code references only by name or type (for example `classNum` stored in a mapping table), while nothing outside calls its methods, is treated the same way.
- **Confidence.** High: no recorded reference and none of the signals below. Medium: the class is created by name, a method of that name is called on a variable elsewhere in the scanned code (possibly a late-bound call through `Common`, `Object` or `anytype`, which is not recorded), display/edit methods (bound by name in form, report and entity metadata), only unused callers, the class extends or implements another type (factories, SysExtension), the class has a static `main` (may run from a URL through `SysClassRunner` or a batch job), or the element is not in the cross-reference database yet.
- **Not visible:** calls made by name at runtime (`DictClass`, `callStatic`, reflection, class ids in data), and callers in models that are not installed on this machine. Every finding lists these as unverified; search for the name before deleting. On the reference VM, unused code alone for a 6,300-file model takes about 13 seconds (3 s reading files, 10 s of cross-reference lookups); at most 5,000 findings are listed, most certain first.

## Model & Package Dependencies

Select a model or package and see what it depends on, what depends on it, and where the metadata is incomplete: useful before changing a shared model or package.

- **Source:** the installed model descriptors (`<metadata folder>\<Package>\Descriptor\*.xml`, `AxModelInfo`) under Xora's metadata folders, the same ones the rest of Xora uses (Tools › Options › Xora › Metadata folders override). The view says which folders were read and when; **Refresh** re-reads them after installing or changing models.
- **Nodes:** packages (square) and models (rounded) are kept apart; custom vs Microsoft uses Xora's classifier (publisher). Default selection: the active D365 project's model.
- **Edges and their evidence:** *references* — a model lists a package in `ModuleReferences`; *references model* — `ModelReferences`; *depends on* — package → package, derived only when a model of the first package references the second; *contains* — package → model (`ModelModule`). Arrows point from the dependent to what it depends on. Click a line to see each descriptor entry behind it and **Open descriptor** (read it only).
- **Dependencies / Dependents** and **Direct / Transitive**. Transitive continues at package level and draws the first path to each item plus every cycle edge (the view says how many further lines are hidden; **Center on this** shows an item's own relationships). Levels are laid out left to right; large levels wrap into columns.
- **Flags:** references to packages or models that are not installed (red, dashed), ambiguous model names (the same model name in several packages), a package installed in more than one folder, unreadable descriptors, `ModelModule` that does not match the package folder, and package cycles (red).
- **Bounded:** at most 120 items around the selection; the view says how many more are reachable.
- **Metadata requirements:** on a cloud-hosted/OneBox VM, PackagesLocalDirectory (from web.config or the default paths). In UDE, the custom metadata folder (`ModelStoreFolder`) and the reference (Microsoft) metadata folders from the XPPConfig file; if only one is found, Microsoft packages can show as *not installed*. UDE detection is implemented but not yet validated.
- Read-only: the graph never builds, synchronizes the database or deploys.

## Model Management

**Extensions › Xora › Model Management** opens a separate window for the custom models in this development VM's metadata store, using Microsoft's `ModelUtil.exe`:

- **Export** a model to an `.axmodel` file.
- **Import** a model. Xora shows the file's model, package, publisher and version first.
- **Replace** a model: importing one that is already installed backs it up, deletes it and imports the new one, after you type the model name.
- **Delete** a model, after a backup and the typed model name.

Backups go to `%LOCALAPPDATA%\Xora\ude\model-backups`.

**Delete confirmation.** ModelUtil asks *Are you sure (Y/N)* in its own console window, and you type **Y** there. It has no supported way to skip this.

**How results are checked.** Xora checks every outcome against the store, not ModelUtil's exit code. ModelUtil reports success even when it refuses to import over an existing model.

**Files in use.** If the package's binaries are in use by the local AOS or batch service, Xora refuses and changes nothing. Stop those services first.

**Visual Studio can stay open.** Its *Refresh models* has no public API, so Xora lists it as a next step after a change.

This window changes the metadata store. Xora's analysis windows stay read-only.

## UDE Manager

**Extensions › Xora › UDE Manager** opens a dockable window with three views:

- **Workspace:** your Unified Developer Environments as cards. Each card shows the account that actually signed in, the tenant (read from the environment and pinned), the F&O application version, and the connection status from a real check.
- **Deploy:** model (suggested from the active project), a package (or *compile & deploy* for X++ solution folders), one or more targets, Incremental / Full / Sync only, and database sync. The view also shows readiness checks, the exact command, a confirmation that lists each tenant, and live per-target stages.
- **Activity:** searchable history of the deployments started from Xora, with logs, operation IDs and retry.

Each environment signs in with its own Microsoft account, independent of Visual Studio's account, through a Power Platform CLI auth profile (MFA and Conditional Access apply; tokens stay in PAC CLI's protected cache). Deployment uses the documented `pac package deploy --package-type erp` (or an Azure DevOps pipeline). Visual Studio's own *Deploy to online environment* has no public API and is not automated. Models installed on a classic development VM deploy directly: Xora packages the latest build with Microsoft's own packaging tools, converts it to a unified package (`ModelUtil.exe -convertToUnifiedPackage`) and deploys it with Package Deployer. The package holds only runtime content: folders of the package that are a workspace (`.git`, `.vs`, `.claude`, folders with Visual Studio solutions or projects) are left out and listed in the log. It shows on the environment as *Xora - &lt;model&gt;* (`Xora_<package>`) with a description of what was deployed. A build waits for Visual Studio to release the package's files when it is building the same package. Requires the [Power Platform CLI](https://aka.ms/PowerAppsCLI) for Windows. When it is missing, UDE Manager installs Microsoft's Windows build for your user, after you accept its license. It needs no administrator rights.

Full guide, Microsoft capability findings, security and limitations: [docs/UDE-MANAGER.md](docs/UDE-MANAGER.md).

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
| `Xora.Metadata` | Model catalog (descriptors with their module and model references; custom vs Microsoft, test models), element files, `AxMetadataRepository` (tables with extension fields and indexes, views/queries/entities as data source trees, forms with extension data sources and grids), `D365ProjectFile` (.rnrproj), X++ source scanner and `XppQueryScanner` (select statements, predicates, joins, loops, static lookups) |
| `Xora.Analysis` | `ImpactService` / `ImpactPaths`: Impact (dependents up to entry points; CoC, handlers, interface/base dispatch; parts). `StructureMapService`: Flow, methods with code previews, expandable into their calls and possible implementations. `ElementMapService` (used by Relations) and `MethodMapService` (former Dependencies map). `Performance/`: Performance Lens rules (`PerformanceLensService`, `IndexCoverage`, `PerformanceScope`), unused code (`UnusedCodeService`) and trace import (`TraceCsvParser`, `TraceNameResolver`, `TraceCorrelation`). `Models/`: `ModelDependencyService` (model and package graph, cycles) |
| `Xora.Navigation` | Editor context and navigation (including a line offset inside a method); `ProjectAccess` finds the active D365 project through DTE; `D365ToolsAdapter` is the only (reflection-based) touch point with the D365 tools |
| `Xora.Visualization` | WebView2 host, validated message bridge, payloads for the page (`ImpactPayload`, `PerformancePayload`, `ModelGraphPayload`), bundled graph app (`web/`) |
| `Xora.Ude` | UDE Manager engine (no Visual Studio dependency): environments, history and preferences store, DPAPI secret store, PAC CLI runner and output parsing, per-environment auth, tenant discovery, deployment providers (PAC CLI, Azure DevOps), sequential multi-target orchestrator, readiness checks, model discovery, page message validation |
| `Xora.Vsix` | Package, commands, tool windows, options, controllers (`MethodMapController` with `.Performance` and `.Models` parts; `UdeManagerController`) |
| `tests/Xora.Tests` | Unit tests (Performance Lens, trace import and model graph use sanitized metadata fixtures written by `MetadataFixture`) and integration tests against the local DYNAMICSXREFDB and installed metadata (read-only) |

## Identity

- VSIX Id: `Xora.XppDeveloperIntelligence.00d1acd9-cd1d-409c-8f2f-b402bc12334f`. **Never change it**: upgrades depend on it.
- Package GUID `52d29363-de4d-4121-9ff4-6d4d9f234cf6`; command set `3c568d12-d1a9-430c-ab02-23b03ff2dc4b`.
- Publisher: Hardik Patel (Visual Studio Marketplace publisher ID `HardikPatel523`).

## Principles

- Local only. Xora has no telemetry and no backend; graph assets are bundled. The analysis features make no network calls. UDE Manager contacts only the environments and the Azure DevOps organization you register, through PAC CLI and HTTPS, and only for your actions (plus a read-only re-check of stale connections when its window opens).
- It issues read-only, parameterized, cancellable SQL only. Performance Lens and Model Dependencies read metadata files and imported traces only; they never change code, metadata, indexes or the database.
- It does not redistribute Microsoft assemblies. WebView2 and the D365 tools are used from the existing installation.
- It never presents static references as guaranteed runtime behavior.

Screenshots: `docs/screenshots`. Third-party licenses: `THIRD-PARTY-NOTICES.txt`.
