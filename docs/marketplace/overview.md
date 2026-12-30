# Xora — X++ Developer Intelligence

*Visual Intelligence for X++ developers* on Dynamics 365 Finance & Operations and Supply Chain Management.

Xora adds an **Xora** window to Visual Studio that answers the questions you ask before changing X++ code: what does this affect, how does this code flow, how are these components related, who changed this and when, where could this model be slow, and what depends on this model.

## Features

### Impact
Everything a change to a method, element, field, field group, control, EDT or enum value can affect, followed level by level up to the **entry points a tester can run**: menu items, forms, data entities, services, batch jobs, reports, workflows and tests. Every item shows the chain from your change to it. Chain of Command wrappers, event handlers and interface or base-class dispatch are included and labelled. Copy the list for a test plan or a pull request.

![Impact of table FMVehicle](screenshots/01-impact.png)

### Flow
Every method of a class, table or form with its code. Expand a method into the methods it calls, in source order, with the possible implementations of interface and abstract calls.

![Flow of class FMTotalsEngine](screenshots/02-flow.png)

### Relations
Enter up to 20 components and see how they relate: direct links and the elements in between, with the actual references behind each line.

![Relations between FleetManagement components](screenshots/03-relations.png)

### History
Who changed an element, or a single part of it (a method, field, field group, index, control, …), when, and what changed, from your local Git repository. Side-by-side or inline diffs. Read-only.

### Performance Lens
A static performance review of a model, or of the elements of your active project, without a runtime trace:

- **Index coverage** of static `select` statements: the predicate fields compared with the ordered keys of the declared table and table-extension indexes (equality vs range, join keys, company scoping). Points out the closest index and the leading key the lookup does not constrain.
- **Selects and table lookups inside loops**, repeated lookups, broad record fetches, single-record selects without `firstonly` and `forupdate` selects that never write.
- **Writes and transactions**: insert/update/delete row by row in a loop (with the set-based alternative), `insert_recordset`/`update_recordset`/`delete_from` that the platform silently runs row by row because the table overrides `insert`/`update`/`delete`, and dialogs inside a transaction.
- **Forms, views and queries**: the path form → data source → view/query → tables, deep joins, nested views and grid display methods that query the database for every row.
- **Unused code** (*Extensions › Xora › Find Unused Code*, or tick it under *Look for*): methods and classes that nothing references, and methods used only by tests. Overrides, interface implementations, Chain of Command wrappers, event handlers and other attributed methods, kernel methods, service operations and classes created by menu items are left out, so what remains is worth a look.

Every finding has its evidence, likely consequence, a concrete next step and how to verify it. Severity and confidence are shown separately. What the scanner cannot understand (dynamic queries, OR conditions, missing metadata) is listed as a coverage gap, never guessed. Open the source at the reported line or the designer, filter, and copy findings as Markdown.

![Performance Lens: a select inside a while select](screenshots/04-performance-lens-loop-finding.png)

![Performance Lens: a grid display method that queries per row](screenshots/05-performance-lens-form-finding.png)

### Trace Explorer
Open a D365 F&O trace (`.etl`) as it was captured on the server (*Extensions › Xora › Trace Explorer*, or *Performance Lens › Trace › Import trace…*) and walk through what really ran: every X++ method call and SQL statement, nested in execution order, by session and request.

- **Execution tree** with duration, self time and a share-of-parent bar on every call; repeated calls (a loop calling `InventTable::find` 128 times) collapse into one row you can expand.
- **SQL statements** under the method that ran them, with the operation, table, preparation and fetch time.
- **Captured values**: the SQL bind values and literals recorded in the trace, matched to their columns (`ACCOUNTNUM = US-004`).
- **Inferred parameter values**: when a method's own select compares a field to an unmodified parameter (`where custTable.AccountNum == _custAccount`), Xora shows `_custAccount ≈ US-004`, drawn dashed with its evidence. Inferred values are never shown as traced data or as local variables.
- **Search** by class, method, statement or value; **filter** by user, session and model, hide SQL or short calls.
- **Code view**: select a method call and see its source with what that call did on each line: its parameter values on the signature, each select with the SQL time, rows and captured values under it, and every method it called with call count and time (click to jump to it in the tree).
- **Details panel** with timing, captured and inferred values, the statement with its values, totals across the trace, and **Open in editor** for methods in your local metadata.
- Built for large traces: decoded and indexed on disk (millions of events), only visible rows are drawn.

**Privacy:** traces are decoded on your machine with the AOS instrumentation manifests; nothing is uploaded and nothing is deployed to the customer environment. User ids and values that look personal are masked until you reveal them (configurable in *Tools › Options › Xora*). The index is encrypted with a key that exists only in memory and is deleted when you close the trace.

![Trace Explorer: code view of a call with the SQL values and call timings on its lines](screenshots/13-trace-explorer.png)

![Trace Explorer: a statement with its captured values, a masked personal value and the SQL with values](screenshots/14-trace-explorer-sql-values.png)

![Trace Explorer: the inferred parameter on the signature and the captured value under the select](screenshots/15-trace-explorer-inferred-values.png)

**Trace CSV (preview):** you can also import observed X++ and SQL timings from a documented CSV format to see hotspots and observed timings next to matching findings.

![Trace import with the bundled sample](screenshots/06-trace-import.png)

### Model & Package Dependencies
Select a model or package and see what it depends on and what depends on it, directly or transitively, from the installed model descriptors. Click a line to see the descriptor entries behind it. Unresolved references, ambiguous names and package cycles are flagged.

![Direct dependencies of model FleetManagement](screenshots/07-model-dependencies.png)

![Transitive dependencies of model FleetManagement](screenshots/08-model-dependencies-transitive.png)

### UDE Manager (preview)
A dedicated window (*Extensions › Xora › UDE Manager*) for your Unified Developer Environments. Register several UDEs, each signed in with its own Microsoft account and tenant through the Power Platform CLI. Deploy a model package to one or more of them: full or incremental, with or without database synchronization. On a classic development VM, deploy the latest build of an installed model directly: Xora builds it with Microsoft's model build (no earlier build needed), packages it with Microsoft's own tools and converts it to a unified package. The package holds only runtime content (source control, tool and Visual Studio project folders of the package are left out) and shows on the environment as *Xora - &lt;model&gt;* with what was deployed. If Visual Studio is building the same package, Xora waits for it instead of colliding with it.

Before each deployment, Xora checks that the target's tenant and account are still the ones you registered. Progress shows only the stages the CLI reports. A deployment counts as succeeded only when the service confirms it. Every run is kept in a searchable history with its log. For team or CI deployments, UDE Manager can queue your Azure DevOps pipeline instead.

![UDE Manager: environments, each with its own account and tenant](screenshots/09-ude-manager-workspace.png)

![Deploy an installed model: built first, packaged once, deployed to two UDEs](screenshots/10-ude-manager-deploy-installed-model.png)

![Deployment activity with per-environment results](screenshots/11-ude-manager-activity.png)

### Model Management
Export, import, replace and delete the models of a development VM with Microsoft's ModelUtil, in their own window. Xora takes a backup before anything is removed, checks every result against the metadata store, and lists Visual Studio's Refresh models and Build models as next steps.

![Model Management: replace a model with a backup first](screenshots/12-model-management.png)

## Getting started

- Right-click in the X++ editor and choose **Xora › Show in Xora**, or use **Extensions › Xora**: *Show in Xora*, *Show History*, *Performance Lens*, *Find Unused Code*, *Trace Explorer*, *Model Dependencies*, *Find Element or Method…*
- Switch views with the tabs at the top of the Xora window: Impact, Flow, Relations, History, Performance, Models.

## Requirements

- Visual Studio 2022 or 2026 with the Dynamics 365 Finance and Operations development tools.
- A development configuration with a cross-reference database (DYNAMICSXREFDB) for Impact, Flow, Relations and unused code; build with cross-references enabled.
- Installed metadata (PackagesLocalDirectory) for Performance Lens and Model Dependencies; local Git for History.
- Trace Explorer: a trace captured on the server (`.etl`) and the AOS instrumentation manifests (`…\AOSService\webroot\bin\Monitoring`, present on development VMs; another folder can be set in Tools › Options).

- Microsoft Edge WebView2 Runtime (installed with Visual Studio).
- UDE Manager: the Power Platform CLI (UDE Manager installs Microsoft's Windows build for you after you accept its license, or get it from https://aka.ms/PowerAppsCLI) and the System Administrator role in each environment, or an Azure DevOps pipeline for pipeline deployments.

## Privacy

Xora has no telemetry and no backend. Its analysis runs entirely on your machine and makes no network calls. Only UDE Manager connects out, and only to the environments and Azure DevOps organization you register, when you ask it to. Sign-in tokens stay in the Power Platform CLI's encrypted cache, and an Azure DevOps token is stored encrypted for your Windows account. Xora reads the cross-reference database with read-only queries and reads metadata, Git history and imported traces locally. Imported traces are decoded and indexed on this machine only, never uploaded; their index is encrypted and deleted when the trace is closed. It never changes code, metadata, indexes or the database.

## Preview

Xora is a preview. Static analysis shows what *can* be affected or slow according to the cross-reference data and metadata at the last build; dynamic calls (reflection, SysExtension) are not visible. Performance findings are candidates to investigate: validate them with representative data and an execution plan or trace before changing code or adding an index. Before deleting unused code, search for calls made by name at runtime and for callers in models that are not installed on your machine. Rules marked *Preview* are heuristics with weaker evidence.
