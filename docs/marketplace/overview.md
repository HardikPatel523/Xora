# Xora — X++ Developer Intelligence

*Visual Intelligence for X++ developers* on Dynamics 365 Finance & Operations and Supply Chain Management.

Xora adds an **Xora** window to Visual Studio that answers the questions you ask before changing X++ code: what does this affect, how does this code flow, how are these components related, who changed this and when, where could this model be slow, and what depends on this model.

## Features

### Impact
Everything a change to a method, element, field, field group, control, EDT or enum value can affect, followed level by level up to the **entry points a tester can run**: menu items, forms, data entities, services, batch jobs, reports, workflows and tests. Every item shows the chain from your change to it. Chain of Command wrappers, event handlers and interface or base-class dispatch are included and labelled. Copy the list for a test plan or a pull request.

### Flow
Every method of a class, table or form with its code. Expand a method into the methods it calls, in source order, with the possible implementations of interface and abstract calls.

### Relations
Enter up to 20 components and see how they relate: direct links and the elements in between, with the actual references behind each line.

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

**Trace import (preview):** import observed X++ and SQL timings from a documented CSV format to see hotspots, a call tree, and observed timings next to matching findings.

### Model & Package Dependencies
Select a model or package and see what it depends on and what depends on it, directly or transitively, from the installed model descriptors. Click a line to see the descriptor entries behind it. Unresolved references, ambiguous names and package cycles are flagged.

## Getting started

- Right-click in the X++ editor and choose **Xora › Show in Xora**, or use **Extensions › Xora**: *Show in Xora*, *Show History*, *Performance Lens*, *Find Unused Code*, *Model Dependencies*, *Find Element or Method…*
- Switch views with the tabs at the top of the Xora window: Impact, Flow, Relations, History, Performance, Models.

## Requirements

- Visual Studio 2022 or 2026 with the Dynamics 365 Finance and Operations development tools.
- A development configuration with a cross-reference database (DYNAMICSXREFDB) for Impact, Flow, Relations and unused code; build with cross-references enabled.
- Installed metadata (PackagesLocalDirectory) for Performance Lens and Model Dependencies; local Git for History.
- Microsoft Edge WebView2 Runtime (installed with Visual Studio).

## Privacy

Xora runs entirely on your machine. It has no telemetry and no backend, and makes no network calls. It reads the cross-reference database with read-only queries and reads metadata, Git history and imported traces locally. It never changes code, metadata, indexes or the database.

## Preview

Xora is a preview. Static analysis shows what *can* be affected or slow according to the cross-reference data and metadata at the last build; dynamic calls (reflection, SysExtension) are not visible. Performance findings are candidates to investigate: validate them with representative data and an execution plan or trace before changing code or adding an index. Before deleting unused code, search for calls made by name at runtime and for callers in models that are not installed on your machine. Rules marked *Preview* are heuristics with weaker evidence.
