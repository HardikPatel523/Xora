# Xora — Prototype Technical Report

**Product:** Xora — X++ Developer Intelligence ("Visual Intelligence for X++ Developers")
**Version:** 0.1.0-preview (VSIX manifest version `0.1.0`, marked *Preview*)
**Date:** 2026-11-07
**Scope:**
- **Method Map:** callers, calls, CoC wrappers, event handlers and overrides.
- **Element Map:** added in update 2 (§0). It is the Class Map generalised to tables, forms, entities and other elements.
- **Impact Analysis:** not implemented.

---

## 0o. Update 17: test-code targets, open path cards, auto-reveal, zoom bar, WebView2 fallback (2026-11-18, 0.8.3)

**Fixes:**
- **Impact of test code showed nothing.** Every caller of a method in a test model (I4CTestSuite helpers called by I4CTestSuite tests) was hidden by "exclude test models". When the target itself is in a test model, test-model callers are now followed like normal code. Tests are still found through `TestCall` and `SysTestCase`. When tests really are hidden, the page says how many and where the option is, instead of "nothing references this".
- **Superseded requests logged as failures.** A cancelled SQL command surfaces as `SqlException` ("Operation cancelled by user"). `SqlXRefSource.QueryAsync` now rethrows it as a cancellation, which every caller already drops quietly.
- **Xora window empty in a second Visual Studio.** WebView2 cannot share a data folder between two runtime versions (two VS instances, or a runtime update while one is open): RPC_E_DISCONNECTED. `GraphHostView` retries with a folder for its own process (`…\WebView2-<pid>`), using a fresh control.

**Flow:**
- A chain opened from Impact opens its cards and highlights, in each caller, the first code line that calls the next step (text match on the shown code). It then frames the last caller, with its call line, next to the change.
- `revealCards` brings changed cards into view after expand, collapse and open/close code. It pans, and zooms out only as needed, to no less than 35 %.
- Zoom bar: − / percentage / + / Fit (keys −, +, F). Fit and zoom use the area beside the details panel.

**Verified:**
- Unit tests: 279 pass, including a test-model target whose test-model callers are followed and the hidden-test count.
- Harness (16 checks): open path cards; call lines marked, none for an inserted *implements* step; the change and the caller's call line in view; zoom 0.76; + / − / Fit (the whole map beside the panel); opening an off-screen card brings it into view; no JS errors.
- VS 2026 experimental instance, real data, with your own VS 2026 holding the WebView2 folder on runtime .46 while the test instance used .60:
  - the fallback was logged and the page loaded;
  - Impact of `syncReferencePurchaseOrder`, then Show flow on `importLength`: `insert` opens with `this.syncReferencePurchaseOrder(DatabaseLogType::Insert);` highlighted beside the open change, zoom 85 %.

**Not verified:** the test-model fix in VS itself (it is covered by unit tests; your log and the database query confirm the cause).

---

## 0n. Update 16: Show flow follows the Impact chain (2026-11-16, 0.8.2)

**What it does:** **Show flow** on an Impact item opens a single Flow covering the chain from that item down to the change. For example: `importLength → doImport → doImportData ⇒ SalesQuotation.doImportData → readFromLines → insertIntoAttribSetLine → createAttribSetLine → insert → syncReferencePurchaseOrder`.
- Every method on the chain is expanded into its calls.
- The path cards are highlighted and the last card (the change) is selected.
- The view ends on the change, at 45 % zoom at most.
- Steps that are not recorded calls are inserted under their parent and labelled: *implements* (base-class or interface call), *wraps* (Chain of Command) and *handles* (event handler).

Before, Show flow opened only the item's own element, with one level of calls.

**How:**
- The page sends `flowPath{ids, links}`: the run of methods from the item towards the target, and the Impact relation of each step.
- `BridgeProtocol` validates it: method paths only, at most 40; links are lowercase words, one fewer than the methods.
- `StructureMapService.BuildPathAsync` loads the calls of each step and inserts the steps it cannot find among them.

**Also fixed:** Flow opened from Impact or History did not fit its view. Those views hide the graph canvas, and Cytoscape kept its 0×0 size. `setMode` now calls `cy.resize()`.

**Verified:**
- Unit tests: 278 pass, including path build (call, base/interface and CoC steps) and `flowPath` bridge validation (accepted and rejected messages).
- Harness: a 9-step path opened from Impact. Before the resize fix: zoom 1.00, 2 of 9 path cards visible. After: zoom 0.45, the change and the 4 steps before it visible, the inserted step labelled.
- VS 2026 experimental instance, real data: Impact of `CsAtrAttribSetLine.syncReferencePurchaseOrder`, then Show flow on `CsAtrImportFromExcelBase.importLength`. The 9-step path was built in 281 ms (48 cards), with `CsAtrImportFromExcel_SalesQuotation.doImportData` labelled *implements*, the change selected and zoom 0.45.

---

## 0m. Update 15: Show in Xora reads the code editor, not the Output window (2026-11-16, 0.8.1)

**Problem:** right-click › Show in Xora on a method sometimes opened the empty finder. The log said `Editor context: no X++ editor (content type Output)`.
- Xora asked `IVsTextManager.GetActiveView` for the editor, which returns the last active *text view*.
- Tool windows such as Output are text views too.
- So whenever the Output pane was the last text view with focus (Xora's own Diagnostics command activates it), the X++ editor was not found.

**Fix:** `EditorAccess.GetActiveSnapshot` reads the active document window's text view first (`IVsMonitorSelection` › `SEID_DocumentFrame` › `VsShellUtilities.GetTextView`). It falls back to the last active text view only when that is not X++. The log now says which view was used and what was skipped: `from=document window (skipped Output)`.

**Verified (VS 2026 experimental instance, real data):** with the X++ file open, the caret in `CsAtrAttribSetLine.syncReferencePurchaseOrder` and the Xora window closed, Show in Xora opened that method's Impact (56 items, under 1 s). The log reported `from=document window`.

**Not verified:** the exact focus state from the report (text focus inside the Output pane) could not be produced by automation. DTE's window list from PowerShell does not expose the Output window.

---

## 0l. Update 14: Impact replaces Dependencies (2026-11-11, 0.8.0)

**What changed:**
- **Tabs:** Impact · Flow · Relations · History. The Dependencies tab is gone. **Show in Xora**, `Xora.Show <path>` and every "focus" from the page now open Impact. The old map is still reachable for diagnostics (`Xora.Diagnostics map …`).
- **Impact** answers "if I change this, what can be affected, and what do I retest?":
  - **Targets:** a method, an element, or any named part: a field, field group, index, relation, data source, control, mapping or enum value. The left column lists the element's parts from its source file.
  - **How it walks:** level by level up through recorded references:
    - callers;
    - code and metadata that use the part;
    - fields typed by an EDT or enum (`Table/T/TableFieldString/F?ExtendedDataType`);
    - EDTs that extend it;
    - views and queries;
    - derived classes.
  - **Derived links:**
    - Chain of Command: an `[ExtensionOf]` class with a method of the same name counts as the wrapped method.
    - Event handlers: an attribute plus a `methodStr` on the same line counts as the method subscribed to.
    - **Calls through a base class or interface:** recorded `MethodOverride` links, followed one hop at a time, up to the method callers actually use. Example: `PurchEditLines.pack` reaches `SysPackable.pack` and its callers. This is the case where Find References on the implementation finds nothing.
  - **Kept out:**
    - sibling overrides, and the `super()` calls of other overrides of a base method reached this way;
    - security, labels and configuration keys.
  - **Entry points:**
    - menu items (`MenuItem*/X?Object`);
    - forms, including the menu items that open them, and code in forms;
    - data entities;
    - services (`Service/S/ServiceOperation/op`);
    - batch and SysOperation classes (base class `RunBaseBatch`, `SysOperationServiceController` or `SysOperationServiceBase`), plus the menu items that start them;
    - reports and workflows;
    - tests (test models, `TestCall`, or classes derived from `SysTestCase`).
  - **"Why" chain:** every item records the item it was reached from, and the page shows the chain.
  - **Limits:** 8 levels, 1,500 items, 250 dependents per item (entry points and custom code first). Notices say when a limit was hit.
- **Flow:** a call to an interface or abstract method lists its possible implementations right after it (recorded `MethodOverride`, custom code first, at most 12). They are marked *implements X*, with a dashed border.

**How (read-only):**
- `XRefSql.Referencing`: every reference to a set of name ids (uses the `References_TargetId` index).
- `XRefSql.NamesEndingWith`: every spelling of a part under an element.

Both are parameterized SELECTs and are covered by the read-only statement test. `ImpactPaths` holds the path rules. They were verified on DYNAMICSXREFDB PU73:
- fields: `/Tables/T/Fields/F` and `Table/T/TableField<Type>/F`;
- field groups: `/Tables/T/TableFieldGroups/G` and `Table/T/TableFieldGroup/G`;
- indexes: `/Tables/T/TableIndexs/I`;
- controls: `/Forms/F/Controls/C` and `Form/F/FormDesign/…/<Type>Control/C`;
- data sources: `/Forms/F/DataSources/DS` and `Form/F/FormDataSourceRoot/DS`;
- enum values: `/Enums/E/EnumValues/V` and `Enum/E/EnumValue/V`.

**Certain first, possible after:**
- Recorded references (plus CoC and handlers) are followed to the end first.
- Calls through a base or interface method are followed afterwards, with whatever the limits leave. They never push certain dependents out of the result.
- Items reached only that way are marked *possible*, and their entry points are listed apart ("+N possible").
- The final entry-point pass (batch classes, the menu items that start classes) runs even after the item limit is reached.

**Verified:**
- **Unit tests:** 267 (235 pass, 32 database tests skipped).
- **DB integration tests:** 84 Impact, Flow and bridge tests pass against DYNAMICSXREFDB, run elevated. Results:
  - `SalesFormLetter.run`: 62 certain entry points (40 menu items, 17 batch/SysOperation classes, 5 forms) and 559 possible, 6.8 s.
  - Field `CustTable.CustGroup`: 247 entry points (167 forms, 24 data entities).
  - Field group `CustTable.Classification`: the CustTable form.
  - Control `CustTable.Credit_CreditMax`: the CredMan extension code that uses it.
  - Index `CustTable.AccountIdx`: 70 entry points.
  - Data source `CustCollectionsContact`: 17 items, including the `CredMan` form extension.
  - `PurchEditLines.pack`: reaches `SysPackable.pack` and 21 callers through the interface.
  - Flow under a call to `SysPackable.pack`: 6 implementations.
- **Harness (headless Edge, real input):**
  - Impact: 43/43 checks. Tabs, targets, entry groups, possible entry points, the why-chain, Open and call site, Show flow, Analyse impact of this, Custom only, Copy as list, keys ↑/↓/Enter/S/Backspace, light theme, 760 px width.
  - History and Relations harness suites still pass.
- **VS 2026 experimental instance, real data:** `Xora.Show` opened Impact for a field group, a control, an interface implementation and a method. The page reported its targets, items and why-chain, and Flow opened. That run was before the certain/possible split, so the split itself was verified by unit, integration and harness tests, not inside VS.

**Not verified:** VS 2022 (compiles against the 17.x SDK as before), and a manual click-through by a person.

---

## 0k. Update 13: diff views — changes only / whole code, side by side / inline (2026-11-10, 0.7.1)

**What it does:**
- **Changes only / Whole code:** the History diff shows either the changed lines with 3 lines of context (as before), or the whole method/part with the changes highlighted in place.
  - Whole code scrolls to the first change.
  - ↑/↓ buttons (N / Shift+N) step through the change blocks ("1 of 2").
- **Side by side / Inline:** two columns, or one column where a changed line appears as − (old) above + (new).
- **Header:** sticky, with a `+added −removed` line count.
- **Remembered:** both choices persist in the page's local storage; keys W and I toggle them.
- **Whole element:** for a commit on "Whole element", the element's whole X++ code (declaration and all methods in file order) is shown with that commit's changes, under the list of changed parts.

**How:**
- `HistoryService.GetDiffAsync` now returns every line (`LineDiff.WholeText`); the page folds for "changes only", so switching views needs no round-trip.
- The pseudo part `Source` (already a valid part key for the bridge) joins the code parts in file order (`ElementPart.Order`, set by `ElementPartReader`).

**Verified:**
- 182 unit tests (161 pass, 21 database tests skipped). New: whole-text diff; `Source` part, which covers modified, unchanged on a relabel, and added in the first commit.
- 39/39 harness checks, 14 of them new: whole-element code diff, stat, defaults, whole code without folding, next/previous and wrap-around, inline rows and markers, remembered choices, W/I keys.

**Not verified:** in Visual Studio itself (no VS run for this update).

## 0j. Update 12: History per element and per part (2026-11-10, 0.7.0)

**What it does:** **Xora › Show History** (X++ editor right-click, Extensions menu, or the fourth tab, **History**) shows who changed an element, when, and what changed.
- **Parts:** the element is split into parts: declaration, each method, properties, and each named item of its collections (fields, field groups, indexes, relations, delete actions, mappings, data sources, controls, design). "Whole element" lists every commit.
- **Commits:** the commits that changed the selected part, newest first, with author, date and a kind badge (added / modified / removed). Uncommitted changes appear on top as "Uncommitted changes".
- **Change:** selecting a commit shows the part before and after, side by side (line numbers, X++ highlighting, unchanged runs folded). On "Whole element" it lists the parts the commit changed (click one to see it), plus the commit message and files.
- **Actions:** Copy hash; Open in Azure DevOps (the commit page from the repository's own `origin` remote, https only, credentials stripped); ↑/↓ moves through commits; Dependencies/Flow/Relations tabs open the selected method or the element.
- **Command Window:** `Xora.ShowHistory <element> [part]`.

**How:**
- **Version control:** only local Git. All custom models on the reference VM (I4C, I4D, I4CTestSuite) are Git repositories, so TFVC was not needed.
- **`GitVersionControl`** runs read-only subcommands only (`log`, `show`, `cat-file`, `remote get-url`), enforced by an allow-list and a unit test.
  - Each call adds `-c safe.directory=<repo>` (repositories owned by another account), `core.fsmonitor=false` and `GIT_OPTIONAL_LOCKS=0`.
  - It runs without a shell, with a timeout and cancellation. Global Git configuration is never changed.
- **`HistoryService`** loads up to 400 commits of the element's XML (`git log --follow`), reads every version with one `cat-file --batch`, and splits each into parts (`ElementPartReader`). Comparing neighbouring versions tells which parts each commit changed.
  - The oldest loaded commit of a truncated history claims no changes.
  - Snapshots are cached (4 elements).
- **`LineDiff`:** LCS line diff with prefix/suffix trimming, a size cap, and 3 lines of context.
- **Bridge:** four new validated messages: `history{id,part?}`, `historyDiff{id,part,hash}`, `commitDetail{id,hash}` and `openCommit{id,hash}`. Part keys and hashes are matched against strict patterns (`WORKING` is never opened).
- **Fix:** the Relations component bar could show outside Relations (`display:flex` overrode `hidden`).

**Verified:**
- 180 unit tests: 159 pass and 21 are skipped (the database integration tests, which need elevation). New tests cover:
  - line diff;
  - part reader;
  - Git guard, quoting and commit URL;
  - history service with a fake repository;
  - bridge validation;
  - an integration test on the real I4C repository.
- **Real I4C repository, `/Tables/CsInvLenTrns`:** 182 commits and 258 parts. A per-part diff and the commit's files load, and the Azure DevOps commit URL is built.
- **VS 2026 experimental instance:** both commands registered (`Xora.ShowHistory`, `Xora.ShowHistoryFromEditor`). `Xora.ShowHistory /Tables/CsInvLenTrns` loaded 182 commits and 258 parts in 1.5 s. A standard element (`SalesFormLetter`, not in Git) reports "no local Git history".
- **Harness:** 25/25 interaction checks, including:
  - tab seeding with the focused method;
  - grouping and the removed-part style;
  - commit → changed parts, message and files;
  - part → filtered commits and diff rows;
  - escaping;
  - ↑/↓, the filter, Open in Azure DevOps, and leaving History.

**Not verified:**
- The rendered History page inside VS. The VS start window covered the IDE during the automated run, so there is no screenshot.
- The editor right-click itself; it uses the same visibility rule as "Show in Xora".
- Opening the commit page in a browser.

## 0i. Update 11: Relations view (2026-11-08, 0.6.0)

**What it does:** a third tab, **Relations**, shows how a set of components relate.
- **Entering components:** search box with autocomplete; the finder (Ctrl+K) adds too while Relations is open; methods count as their element. Up to 20 components; the current element seeds the list.
- **What it shows:** direct links between the components, plus up to 8 "in-between" elements that connect two or more of them.
- **Lines:** coloured by kind and labelled from the dependent's side ("relation to", "uses", "form uses", "extends", "CoC extension of", "handles events of"…) with the reference count.
- **Clicking a line** lists the individual references (method · line → member · kind); clicking a code reference opens it at that line.
- **Panels:** a component panel offers Remove, Dependencies and Flow; an in-between panel offers "Add to components".
- **Command Window:** `Xora.Show <path> <path> …` (two or more paths).

**How:**
- `RelationsService` reuses the Element Map's link collection per component (`ElementMapService.GetRelatedAsync`, three at a time).
- In-between candidates are elements in the lists of two or more components, ranked by:
  1. components connected;
  2. components connected through specific (non-"uses") links;
  3. references;
  4. custom code (tie-break).
- Data types, security and other-metadata links, plus about 40 ubiquitous framework classes, are never connectors.
- **Line details:** one new read-only SELECT, `XRefSql.ReferencesBetween`, added to the SQL guard test.
- **Bridge:** two new validated messages, `relations{ids}` (1–20 valid paths) and `relationDetail{id,target,requestId}`.

**Verified:**
- 126 unit tests (17 new: service, bridge validation, SQL guard).
- 12/12 harness interaction checks (tab seeding, search, adding and removing components, link → references → open at line).
- **Real database (elevated), CustTable/SalesTable/SalesFormLetter/SalesLine:**
  - 4.2 s, with 8 direct links, e.g. `SalesTable —relation to ×81→ CustTable`, `SalesLine —relation to ×141→ SalesTable`.
  - SalesFormLetter→SalesLine lists 17 references.
- **VS 2026, InventTable/SalesLine/PurchLine:** 3.3 s, rendered with links and panel.

**Not verified:** the in-between ranking change (specific links first, 8 by default) was made after the VS run; it is unit-tested only.

## 0h. Update 10: per-card handles, selectable code (2026-11-08, 0.5.1)

**Per-card handles:** every card now has its own expand/collapse buttons (`‹` callers, `›` calls, `−` hide), clickable without selecting the card.
- They replace the single pair of buttons that only followed the selected card.
- They live in the card layer, so they move and scale with their card.
- ← and → still act on the selected card.

**Open Flow cards — only the header opens and closes them.** The body (class line, code, footer) takes its own pointer events:
- A click selects the card without collapsing it, and dragging selects code text.
- Ctrl+C copies the selection. Right-click copies the selection, or the whole method when nothing is selected.
- A "Copy code" button is in the panel, and double-clicking the footer opens the source.
- The mouse wheel over a card body still zooms the map.

**Verified** in headless Edge with synthetic mouse and keyboard input, 13 of 13 checks:
- A handle on a non-selected card loads its calls (Flow) and callers (Dependencies).
- A click and a drag in code keep the card open, and the drag selects text.
- Ctrl+C and right-click put the expected text on the clipboard (read back).
- A header click still collapses the card.

**Not verified:** Ctrl+C inside Visual Studio, where VS's own key handling comes first. Right-click and "Copy code" do not depend on it.

## 0g. Update 9: one entry point, two views — Dependencies and Flow (2026-11-08, 0.5.0)

**What changed:**
- **One command, "Xora › Show in Xora"** (X++ editor right-click and Extensions menu). It opens the method under the caret, otherwise the class/table/form.
  - Command Window: `Xora.Show <path>` and `Xora.Show <path> flow`.
  - `ShowMethodMap`, `ShowElementMap` and `ShowStructureMap` were removed (verified: no longer registered).
- **Two views, switched with a Dependencies | Flow tab** in the toolbar (S still toggles).
  - **Dependencies** merges the former Method Map (a method: callers, calls, CoC, handlers, overrides) and Element Map (an element: grouped dependents and dependencies). They were already one window and code path; the merge is in naming and presentation.
  - **Flow** is the former Structure Map. Panel, finder, options and messages were renamed to match; Tools › Options › Xora is now "General" with "Dependencies" and "Flow" groups.
- **Dependencies cards in the Flow style:** HTML cards over the graph.
  - Method card: access chip + name, class · module below. Element card: kind chip + name, module below.
  - A coloured left edge shows the relationship; CoC, handler and override nodes get a badge; the focus is highlighted.
  - Connectors and group pills stay on the canvas.
- **Access modifiers for Dependencies:** `AccessResolver` reads the element XML in parallel (shared parsed-file cache with Flow) for method nodes, on builds and expansions. No new SQL.
- **Image export for Dependencies:** connectors and pills are drawn by Cytoscape, then the cards on top with the same transform. Cytoscape's devicePixelRatio factor is now divided out, so the size cap holds on scaled displays.

**Verified (VS 2026 experimental instance, real DYNAMICSXREFDB, elevated run):**
- New commands registered; old ones gone.
- `Xora.Show` on `SalesFormLetter.run`: 101 nodes, access known for 94/94 method nodes. 668 ms on the first map (about 0.3 s more, for reading the XML), 373 ms on the next.
- `Xora.Show /Tables/CustTable`: element cards around the groups.
- Flow tab and `Xora.Show … flow` work.
- Show in Xora from the editor with the caret on `run` opens its Dependencies.
- Export: 6,651 × 6,468 px (method) and 4,926 × 8,505 px (table).
- 20/20 integration tests and 109 unit tests pass.

## 0f. Update 8: name-only cards and "copy map as image" (2026-11-08, 0.4.0)

**Structure Map cards:**
- A collapsed card shows only the access chip and the method name.
- Opening a card switches its header to the full signature (modifiers, return type, parameters), followed by the class line and the code.
- The root shows its name collapsed and its full declaration when open.

**Copy map as image:** a new toolbar button (camera icon, key P).
- It renders the **whole** map, not just the visible part, as a PNG on the clipboard at up to 3× resolution, so text stays readable when zoomed in.
- Size is capped at 32,000 px per side and 160 MP. Larger maps are scaled down and the toast says so.
- Method and Element Map: Cytoscape's full-graph PNG export.
- Structure Map: drawn by Xora on a canvas (cards, chips, badges, X++-coloured code, connectors), because its cards are HTML. It shares the X++ tokenizer with the cards.
- Local only: canvas → blob → `navigator.clipboard.write`. No new bridge message, network access or host code.

**Verified:** in headless Edge served from localhost, a real (synthetic) click on the button put a PNG on the clipboard. It was read back and inspected: Structure Map 8,520 × 2,073 px with off-screen cards included; sample Method Map 1,716 × 1,269 px. Not yet tested inside VS 2026.

## 0e. Update 7: method names always visible on collapsed cards (2026-11-08, 0.3.2)

**Collapsed cards:** `access modifiers ReturnType name(parameters)`, with no class prefix and no module badge (custom code is a small dot; hover shows the module).
- The method name never shrinks.
- Long parameter lists and return types are cut with "…".
- The return type no longer flex-shrinks. A sub-pixel shrink under the zoom transform had shown "boole…" for `boolean`.

**Open cards:** a line under the signature shows the class (and nested form member) and the module.

**Verified:** in headless Edge with long real-world names; a DOM check confirmed no method name is cut.

## 0d. Update 6: calls into test models are no longer hidden (2026-11-08, 0.3.1)

**Bug:** in a class from a test model (here I4CTestSuite: models whose name contains "Test"), methods calling each other showed "no calls" and could not be expanded. For example, `reserveAndCutLengths` calls `reserveLengths` and `cutLengths`. "Hide test models" also filtered call *targets*, and these targets are in the same test model.

**Fix:** the filter now applies to callers only, in the Method Map (upstream). Calls are always shown in both the Method Map and the Structure Map. Production code cannot call into test models, so filtering calls could only ever hide test code's own calls. The Structure Map no longer shows the test-model notice. Covered by two new unit tests (107 pass).

## 0c. Update 5: Structure Map cards collapsed to signatures (2026-11-08, 0.3.0)

**What changed:**
- **Collapsed cards:** every card starts collapsed to one line, the method signature: access modifier (coloured chip; a faded "public" when none is written), other modifiers, return type, `[Owner.]name(parameters)`. The root shows the one-line element declaration.
- **Opening a card:** a click (or Space, or "Show code" in the panel) opens the full method inside the card. The card widens and the tree reflows. A double-click still opens the source, and `›` still shows the calls.
- **Line limit:** the whole method is sent with the map, up to "Expanded code lines" (Tools › Options › Xora, default 400). This replaces "Code preview lines".
- **`MethodSignature` parser (Xora.Core):** skips doc comments, `/* */` blocks, attributes (also multi-line ones), macro lines and leading `using …;`. It handles multi-line and defaulted parameters.

**Verified:**
- 105 unit tests pass.
- The signature parser was run over 3,973 real methods in 12 large elements (SalesFormLetter, SalesTable, PurchTable, CustTable form…): 0 failures.
- Collapsed and open layouts were checked in headless Edge.
- Fixed: a layout started while another was animating was lost (two quick clicks), so cards stayed in their old places. Running layouts are now stopped first.

**Not verified:** this version has not been run against the real database inside VS 2026. The data path is unchanged since Update 4, which was verified.

## 0b. Update 4: Structure Map (2026-11-08)

**What was added:**
- A third view, **Structure Map**. It shows every method of a class, table or form A–Z as a card with its first lines of code (5 by default, Tools › Options › Xora › Structure Map). Longer methods end with "… +N more lines".
- Expanding a card (`›`) shows the methods it calls, in the order of their first call site, each with its own code. You can keep expanding. Opening it from a method shows that method's element with the method already expanded.
- **Data:**
  - Code comes from the element XML files: root methods, the class declaration, and form data source, data source field and control methods.
  - Calls come from the existing downstream MethodCall query. No new SQL.
- **Entry points:**
  - Extensions › Xora › Show Structure Map, and the X++ editor right-click
  - `Xora.ShowStructureMap <path>` and `Xora.Diagnostics structure <path>`
  - The toolbar toggle (S), and a "Structure map" button in the Method Map and Element Map panels
- **Bridge:** `focus` has an optional `view: "structure"`. There is a new `calls{id, instance}` message. Both are validated and covered by tests.

**Verified:**

| Check | Result |
|---|---|
| Debug build (VS 2026 toolchain) and VS 2022 toolchain build | ✅ |
| 90 unit tests pass, including 27 new ones (code preview, XML reader, service on the fake xref, bridge validation, payload) | ✅ |
| XML reader on real files: `SalesFormLetter` 179 methods (34 ms, then cached); `CustTable` form 174 methods incl. data source, field and control methods; `CustTable` table 222 methods | ✅ |
| Page in headless Edge with a stubbed host: cards, code highlighting, tree connectors, expand → `calls` message → new cards placed one column right, selection, light/dark | ✅ |
| All 20 integration tests against DYNAMICSXREFDB (run elevated; SQL Server admits only the elevated token) | ✅ |
| `SalesFormLetter.run`: 179 methods, `run` expanded with 38/38 calls in source order; ~0.2–0.3 s | ✅ |
| `CustTable` form: 174 methods; control 39/39, data source 42/42, data source field 49/49 methods resolved in xref | ✅ |

**Verified in the VS 2026 experimental instance (DTE automation and DEBUG page hooks, screenshots):**

| Check | Result |
|---|---|
| Structure Map from a method: class opened with the method expanded; 218 cards, 0 unsynced | ✅ |
| Expand `FormletterService.run`: 35 calls, 99 ms; cards placed one column right | ✅ |
| Open source from a card: D365 editor opens with the caret on the method (`SysOperationController.isInBatch`, line 1249) | ✅ |
| Show Structure Map from the X++ editor (method under the caret) | ✅ |
| S toggle from a Method Map and from an Element Map; `CustTable` table (222 methods) | ✅ |

**Field-method paths:** xref records them as `/Forms/F/DataSources/DS/DataFields/Field/Methods/m` (verified with a read-only query). An earlier build used `Fields` and showed "calls unknown" for all 49 of them. Fixed and covered by the integration test.

**Bug found and fixed:** cards stopped following the canvas when `requestAnimationFrame` stalled. The sync now runs inside Cytoscape's per-frame `render` event.

**Not verified:**
- Real mouse and keyboard use by a person. All interaction was driven by commands and hooks.

**Limitations:**
- Calls are static references from the last build.
- Dynamic calls, Chain of Command wrappers and event handlers are not part of the Structure Map. Use the Method Map for CoC, handlers and overrides.
- A method appears again under every caller that calls it. Recursion is marked, and a recursive card is not expanded further.
- Up to 150 calls are loaded per method.

## 0a. Update 3: Visual Studio 2022 + 2026 (and later) support (2026-11-08)

**Changes:**
- The VSIX now installs on **VS 2022, VS 2026 and later** (`InstallationTarget [17.0,)`, amd64). It is compiled against the 17.0 SDK, which VS 2026 loads unchanged.
- `build.ps1` uses the **newest installed Visual Studio (VS 2026)** by default. `-Deploy` installs into the VS 2026 experimental instance, and `-VisualStudio 2022` builds with the VS 2022 toolchain.
- Added a VS Code workspace (`.vscode/`), `tools/start-experimental.ps1`, `docs/DEVELOPMENT.md` and git files.
- **From now on, all testing happens in VS 2026.**

**Verified:**

| Check | Result |
|---|---|
| Release VSIX builds with the VS 2026 toolchain and with the VS 2022 toolchain | ✅ |
| 83/83 automated tests | ✅ |
| Xora loads in VS 2026 18.10 (experimental instance) | ✅ |
| D365 tools found in VS 2026 (`Tools.ProjectSystem.17.0`, 7.0.8199.32) | ✅ |
| Environment, model catalog and xref detected; schema known | ✅ |
| Method Map (`SalesFormLetter.run`) built in VS 2026 | ✅ |
| Element Map (`CustTable`, 104 nodes, 2.3 s) built in VS 2026 | ✅ |
| Custom-method map built in VS 2026 | ✅ |
| Database-unavailable path in VS 2026 | ✅ |

**Not yet verified in VS 2026:** the WebView2 graph window rendering and responding, and editor navigation placing the caret on the method. These checks ran while the Windows remote-desktop session was **disconnected**: `quser` showed "Disc", idle 8 h, and screen capture failed with "handle is invalid". With no attached desktop, the graph page never reported ready and the D365 editor view was never created. The same checks passed in VS 2022 while the session was connected. **Re-run them in VS 2026 with an active desktop session** (testing guide §5–§6a) before calling VS 2026 fully verified.

**VSIX:** 382,849 bytes, SHA-256 `C5174C35424BE189B077244684C13D69E47AC08D868A166F2D3DE7D9773A7E38`.

## 0. Update 2: Element Map and table/form support (2026-11-07)

**What was added:**

1. **Element Map** (`ElementMapService`). Pick any element and see what depends on it (left) and what it depends on (right). Results are grouped into categories, each opened with up to 6 items and a "+N more" pager.
   - **Upstream (left):** derived classes, implemented by, CoC extensions, metadata extensions, event handlers, related-from tables, forms, data entities, queries & views, menu items & menus, referenced in code, security*, other metadata*.
   - **Downstream (right):** base class, implements, extends, relations, uses, data types*, configuration & security*.
   - Groups marked * open collapsed. Click a group to expand or collapse it.
   - Element kinds: classes, tables, forms, views, maps, data entities (incl. composite/aggregate), queries, reports, EDTs, enums, table/form/enum/view/entity/query/menu/security extensions, menu items, menus, privileges, duties, roles, policies, configuration keys, services, tiles, workflows (`ElementKinds`).
2. **Two xref path systems merged.** X++ references use `/Tables/CustTable`; metadata references (provider "Metadata") use `Table/CustTable`, `Form/F/FormDataSourceRoot/...`, `Table/T/TableRelation...`. Both are normalised to one element id.
3. **Entry points:**
   - **Extensions › Xora › Show Element Map**
   - X++ editor right-click **Xora › Show Element Map**, for the class, table or form in the editor
   - The finder: typing a plain name lists elements first, with an "Element Map" tag
   - From a Method Map node: **Element map · Owner**
   - From an Element Map: the panel lists the element's methods, and clicking one opens its Method Map
   - Command Window: `Xora.ShowElementMap /Tables/CustTable`
4. **Opening elements:** classes open in the X++ editor; tables, forms, entities and other elements open in their D365 designer (`NavigationUtil.OpenDesigner`, reflection, with fallback).
5. **Method Map for table and form methods:** verified (see below).

**Verified in VS 2022 (experimental instance, with screenshots in `docs/screenshots`):**

| Check | Result |
|---|---|
| Element Map `CustTable` (table) | 14 groups / 3,850 related elements: 4 CoC, 27 extensions, 2 handlers, 590 related-from, 142 forms, 58 entities, 256 queries, 2,215 code, 62 relations, 170 uses, 293 types. ~1.1–2.6 s. |
| Element Map `SalesFormLetter` (class) | Base, 8 derived, 2 interfaces, 9 CoC, 4 handlers, 32 menu items; 0.56 s |
| Element Map `CustTable` (form, from the editor caret) | 10 CoC, 13 extensions, 8 handlers, 23 menu items, base `FormRun`, 4 interfaces, 303 uses; 0.92 s |
| Group collapse/expand, "+N more" paging | 8 ms (cached) |
| Open class in editor, open table in the D365 designer | ✅ |
| Method Map navigation and caret context for table methods | ✅ `CustTable.insert`, line 893 |
| Same, form methods | ✅ `CustTable.init`, line 220 |
| Same, form control methods | ✅ `AddressBooks.jumpRef`, nested class detected |
| Same, form data source methods | ✅ `CustTable.active`; Method Map from caret 0.4 s |

**Performance:**
- The first Element Map in a session loads a handler index once (~24k rows, ~1 s). Later maps take 0.07–1.5 s.
- An event-handler query that originally took 4.7 s was replaced by this cached index.

**Tests:** 83 automated tests pass (Debug and Release), including real-database Element Map tests for a table, class, form, data entity, EDT and custom class.

**VSIX:** `Downloads\Xora.vsix`, 382,347 bytes, SHA-256 `F4B12528D1E92D449BD8A6E97FF644C9F11C7A2AB68C16E50B72BC6AB743B5D8`.

**Limitations specific to the Element Map:**
- **Counts are references to the element itself.** Code that touches only a member (e.g. a field) without a type reference is not counted.
- **Event-handler detection covers attribute-based handlers.** Handlers wired at runtime (`eventHandler(...)`) are not detected.
- **Not every metadata relationship is in xref.** For example, form controls bound to EDT fields are aggregated under the form, not listed per control.
- **"Extends" for `[ExtensionOf]` classes depends on the attribute being recorded in xref.**
- **Not yet manually tested:** the Element Map for EDTs, enums, menu items and security objects. These were verified by integration tests only.

**Superseded earlier statements:** §1 and §8 below said Class Map was not implemented and that navigation was verified only for classes. Both are superseded by this section.

| Item | Location |
|---|---|
| Solution | `C:\Users\Hardik.p\source\repos\Xora\Xora.sln` |
| VSIX (Release, update 3, VS 2022 + 2026) | `C:\Users\Hardik.p\Downloads\Xora.vsix`: 382,849 bytes, SHA-256 `C5174C35424BE189B077244684C13D69E47AC08D868A166F2D3DE7D9773A7E38` |
| Build script | `C:\Users\Hardik.p\source\repos\Xora\build.ps1` |
| Screenshots | `C:\Users\Hardik.p\source\repos\Xora\docs\screenshots\` |

---

## 1. Summary

The first milestone has been met on the reference VM (VS 2022 17.14, D365 tools 7.0.8199.32 / PU73, legacy dev configuration). The verified flow:

1. A developer opens `SalesFormLetter.run` in the X++ editor.
2. They run **Xora → Show Method Map** (Extensions menu or editor right-click).
3. Xora identifies the class and method under the caret and builds the map from **real cross-references in DYNAMICSXREFDB**.
4. The map shows callers on the left, calls on the right, and Chain of Command wrappers, event handlers and overrides stacked under the focus.
5. Nodes expand and collapse.
6. Double-clicking a node opens the method in the D365 X++ editor. Double-clicking an edge opens the exact call-site line.

All of this was exercised in a VS 2022 **experimental instance** and captured in screenshots. Section 6 lists which parts were checked by automated DTE/WebView test hooks and which by screenshot.

Three things are not done or not proven:
- **UDE and VS 2026 are untested.** The manifest targets VS 2022 only, `[17.0,18.0)`.
- **The Application Explorer context menu is not implemented.**
- **The editor context-menu caption fix is not visually re-verified.** See §8.

---

## 2. Architecture

```
Xora.Vsix ──► Xora.Navigation ──► (reflection) D365 tools NavigationUtil
   │      ──► Xora.Visualization ──► WebView2 (VS's own copy) ──► web/app.js + Cytoscape.js
   │      ──► Xora.Analysis ──► Xora.Core (graph contract, IXRefSource, IModuleClassifier)
   │      ──► Xora.XRef (SqlXRefSource, read-only) ──► DYNAMICSXREFDB
   │      ──► Xora.Metadata (ModelCatalog, ElementFileLocator, XppSourceScanner)
   └──────► Xora.Environment (DynamicsDevConfig.xml / XPPConfig JSON / registry)
```

| Project | Key types | Notes |
|---|---|---|
| Xora.Core | `ElementPath`, `AnalysisGraph`, `GraphNode`, `GraphEdge`, `Relation`, `EdgeKind`, `Confidence`, `IXRefSource`, `IModuleClassifier`, `ISourceMethodProvider` | The shared contract that Class Map and Impact Analysis will reuse. Nodes are identified by xref paths. |
| Xora.Environment | `EnvironmentDetector`, `DevelopmentEnvironment` | Legacy: HKCU `…\AX7\Development\Configurations` → `DynamicsDevConfig.xml`, plus the `web.config` package dir. UDE: `CurrentMetadataConfig` / `XPPConfig\*.json`, read leniently (**untested**). Options can override everything. |
| Xora.XRef | `XRefSql`, `SqlXRefSource`, `MethodSearchQuery` | All SQL lives in one class. See §4. |
| Xora.Metadata | `ModelCatalog`, `ElementFileLocator`, `AxSourceReader`, `MetadataMethodProvider`, `XppSourceScanner` | Custom vs Microsoft comes from the descriptor publisher. Test models are any package or model whose name contains "Test". |
| Xora.Analysis | `MethodMapService`, `Classification`, `GraphBuilder`, `MethodMapOptions` | Builds graphs and fragments, classifies D365 relationships, handles paging, limits, cycles and stale detection. |
| Xora.Navigation | `D365ToolsAdapter`, `EditorAccess`, `XppNavigator` | The adapter is the **only** place that touches D365 tools. It is late-bound and isolated. |
| Xora.Visualization | `GraphHostView`, `BridgeProtocol`, `GraphPayload`, `web/` | WebView2 host, a hardened bridge, and the bundled graph app. |
| Xora.Vsix | `XoraPackage`, `CommandHandlers`, `MethodMapController`, `MethodMapToolWindow`, `XoraOptions`, `XoraLog` | In-process VSSDK AsyncPackage (.NET Framework 4.8). |

**Extensibility for later modules.** Class Map and Impact Analysis plug in as new services next to `MethodMapService`. They consume the same `IXRefSource` and emit the same `AnalysisGraph`. The web app already renders any `AnalysisGraph` (nodes, edges, relation, confidence), so a new module needs a service, a command and a node/edge style. No changes to the host, bridge or data layer are needed.

---

## 3. Implementation details

### 3.1 X++ editor context (verified)
- The D365 code editor edits `…\PackagesLocalDirectory\bin\XppSource\<Model>\AxClass_<Name>.xpp`. Its MEF content type is `X++`. Both were verified at runtime.
- `EditorAccess` takes the active `IWpfTextView`. `XppSourceScanner` then finds the root class, any nested class (form control or data source) and the enclosing method, using a brace-aware scan.
- The element kind comes from the file-name prefix (`AxClass_`, `AxTable_`, `AxForm_`). Candidate xref paths are resolved against the database.
- If the editor isn't X++, or the caret isn't inside a method, Xora opens the **method finder** instead. That fallback was verified.

### 3.2 Navigation (verified)
- `D365ToolsAdapter` creates `Microsoft.Dynamics.Framework.Tools.ProjectSystem.Navigation.NavigationUtil(IServiceProvider)` **by reflection** and calls `OpenXppSourceFileFromXml(xmlFile, line, column, true)`.
- Xora does not compile against, or ship, any D365 assembly.
- After opening, Xora places the caret on the method declaration it finds in the editor text. This works regardless of the D365 tools' own line handling.
- **Finding:** xref `Line` values are 1-based line numbers in that `.xpp` document. Call-site navigation matched the recorded line directly (`callSiteMatched=True`).
- **Fallback:** if the adapter fails (for example the API changed), Xora opens the element XML with VS's registered editor and reports it.

### 3.3 Cross-reference engine (verified on real data)
- **Schema used:**
  - `Names(Id, Path, ModuleId)`
  - `References(SourceId, TargetId, Kind, Line)`
  - `Modules(Id, Module)`
  - `DBVersion` (1.0.0.10 is "known"; any other version shows a warning)
- **Callers and calls:** one batched query per level and direction, using `ROW_NUMBER() OVER (PARTITION BY anchor)` for per-node paging and `COUNT(*) OVER` for totals.
  - Custom modules rank first.
  - Test modules are excluded (option).
  - Downstream results include methods only.
- **Overrides:** `Kind = 10 (MethodOverride)` in both directions. A `super()` call that duplicates an override is folded into the override edge.
- **Chain of Command:** `Kind 7 → /Classes/ExtensionOf` plus `Kind 2 →` the element on the same source line identify the `[ExtensionOf]` class. A method with the same name in that class is a CoC wrapper. Confidence: *Derived*.
- **Event handlers:** a `MethodCall` reference whose source line also has an attribute reference to one of `PreHandlerFor`, `PostHandlerFor`, `SubscribesTo`, `DataEventHandlerAttribute` or `Form*EventHandlerAttribute`. Confidence: *Derived*.
- **Cycles and repeats:** nodes and edges are de-duplicated (`GraphBuilder`). Recursion is drawn as a self-loop. Back-edges are drawn dashed.
- **Limits:**
  - Depth 1–4 (default **2**).
  - References per node 3–200 (default 20). Levels ≥ 2 load a quarter of that, minimum 4.
  - Maximum nodes 20–2000 (default 250).
  - Above a limit, Xora shows "+N more" nodes and pages them on click.
- **Stale or missing data:**
  - If the focus is not in xref, Xora says so. It also checks the source XML to say whether the method exists but was never built with cross-references.
  - **Stale detection:** "methods in source that make calls but aren't in xref" and "recorded methods no longer in source".
  - **Verified:** methods with empty bodies are never recorded. A first version produced false positives for these, which was fixed.
  - The HPRecordMap warning on the reference VM is genuine: `clear` is still in xref but gone from source.

### 3.4 Interactive Method Map (verified)
- **Stack:** WebView2 (VS 2022's own `PrivateAssemblies` copy 1.0.2903.40, compile-only reference), **Cytoscape.js 3.34.4** and **cytoscape-dagre 4.0.1**. Both are MIT-licensed, bundled locally and loaded from no CDN.
- **Mind-map layout:**
  - Deterministic column layout with barycentric ordering.
  - The focus is centered; callers are to the left (−1, −2…) and calls to the right.
  - CoC wrappers, handlers and overrides form a lane under the focus.
  - Connectors are smooth cubic S-curves.
- **Layered layout:** alternative (dagre).
- **Interactions:**
  - Pan, zoom, fit (F), center (C), layout toggle (L), panel (D).
  - Highlight search (/) with match count and Enter to cycle.
  - Selection highlights the neighbourhood; ‹ › handles expand, − collapses.
  - "+N more" paging, Back (Alt+←), method finder (Ctrl+K).
  - Double-click a node to open the method; double-click an edge to open the call site.
  - Collapsible details panel showing relationships, counts, notes on confidence, and a static-analysis disclaimer.
- **Themes:** dark and light. Colours are synchronized from the VS theme on load and on `ThemeChanged`. The canvas uses VS's tool-window background.

### 3.5 Security and privacy
- **WebView2:**
  - Virtual host `xora.local` mapped to the extension's `web` folder.
  - All other navigations, requests (403), popups and host objects are blocked.
  - CSP is `default-src 'none'; script-src 'self'`.
  - Messages are accepted only from that origin.
  - The user data folder is `%LOCALAPPDATA%\Xora\WebView2`.
  - DevTools are enabled only in Debug builds.
- **Bridge:** `BridgeProtocol` whitelists message types, validates ids against the xref-path regex, caps sizes, and drops unsafe optional fields. Covered by unit tests.
- **SQL:**
  - Windows authentication, `ApplicationIntent=ReadOnly`, `READ UNCOMMITTED`.
  - Parameterized values only; command timeouts; cancellation via `SqlCommand.Cancel`.
  - A unit test fails if any statement contains INSERT, UPDATE, DELETE, MERGE, EXEC, DDL or similar.
- **Data:** no telemetry, no network calls, no backend.
  - Logs (`%LOCALAPPDATA%\Xora\logs`) contain paths and timings only.
  - The `Diagnostics` report includes the text of the caret line for troubleshooting. It stays local.

---

## 4. Build status

| Step | Result |
|---|---|
| `build.ps1 -Configuration Release -Test` (VS 2022 MSBuild 17.14) | **Succeeded**. `Xora.vsix` produced. |
| Unit and integration tests | **60 / 60 passed** (Debug and Release) |
| VSIX contents | Xora assemblies, `web/` app, vendor JS + licenses, icon, notices. **No Microsoft or WebView2 DLLs.** |
| Debug VSIX in VS 2022 experimental hive | Loaded. All functional checks below. |

The Release VSIX was built and inspected. The interactive checks were run with the Debug build, which is identical except for DEBUG-only test hooks. The Release VSIX itself has **not** been installed into an IDE.

---

## 5. Measured performance (reference VM, local SQL Server 2022)

| Operation | Result |
|---|---|
| Map `SalesFormLetter.run`, depth 2 | 94–101 nodes / 105 edges, **325–628 ms** end-to-end (engine 320–576 ms) |
| Map `Global::error` (30,633 callers), depth 1 | 26 nodes, **842 ms** (SQL-side paging) |
| Map custom `HPRecordMapRelationIndex.ensureBuilt` | 14 nodes, 422 ms |
| Expansion (server) | **22–61 ms**; ~400–450 ms including the layout animation |
| Method finder, prefix (`SalesFormLetter.r`) | **23–27 ms** |
| Method finder, name contains (`.name`) | ~3–7 s (table scan; debounced and cancellable) |
| Navigation, first in a VS session | ~15–20 s (one-time load of the D365 tools package) |
| Navigation, later | 56–135 ms (same document); ~1 s (another class) |
| Session start (environment, 179 packages, xref status) | 272 ms |

---

## 6. Verified functionality and tests performed

**Automated tests (`tests/Xora.Tests`, 60 tests):**
- Path parsing and validation
- SQL read-only guard
- LIKE escaping and search parsing
- Environment detection (legacy XML, UDE JSON, overrides)
- Method Map engine on an in-memory xref with the same semantics as the SQL: callers and calls, cycles, CoC, handlers, overrides, paging, custom-first ordering, test-model exclusion, depth and node limits, missing focus, stale detection, deeper-level CoC
- X++ scanner (methods, braces in strings, nested form control classes)
- Bridge validation (malformed, oversized and injection attempts)
- Payload naming

**Integration tests against the real DYNAMICSXREFDB (read-only):**

| Case | Result |
|---|---|
| `SalesFormLetter.run` | 22 callers and 38 calls (test models hidden); CoC `SalesFormLetterLTM_Extension.run` and `QMSSalesFormLetter_Extension.run`; handlers `SalesFormLetterLTMEventHandler.salesFormLetter_Pre_run` and `CsMpvAutoAdjustPriceEntity.evtPreSalesFormLetterRun`; overrides `FormLetterServiceController.run`; overridden by `SalesFormLetter_Invoice.run` and `RevRecSalesFormLetter_RevenueInvoice.run`; second levels both ways |
| Custom method `HPRecordMapRelationIndex.ensureBuilt` | Callers `HPRecordMapService.relationsFor`, `HPRecordMap.init`, `HPRecordMap.tableLookup`; marked *Custom* |
| Many callers: `Global::error` | Paged with "+N more" |
| No callers: `HPRecordMapTimingProbe.main` | 0 callers, 21 calls |
| Unknown method | Notice, no exception |
| Unavailable database | Error surfaced |
| Cancellation | `OperationCanceledException` |
| Expansion and search timings | See §5 |

**In Visual Studio 2022 (experimental instance), driven through DTE automation and DEBUG-only page test hooks, with screenshots:**

| Check | Result |
|---|---|
| Package loads; Extensions › Xora commands run | ✅ |
| Commands available in an X++ editor (`ShowMethodMap`, `ShowMethodMapFromEditor`, `FindMethod`, `Diagnostics`) | ✅ |
| X++ editor right-click shows the Xora submenu | ✅ (seen; caption showed "XoraContext", fixed afterwards, see §8) |
| Caret in `SalesFormLetter.run` → class, method and candidate path detected | ✅ |
| Navigation to `SalesFormLetter.run` (line 1779), a call site (line 1789, matched), a custom class method | ✅ |
| Real graph for `SalesFormLetter.run` rendered, focus centered, lanes coloured | ✅ screenshot |
| Select, expand (adds nodes, CoC classified in the expansion), "+N more", collapse, highlight search, layered layout, light theme, method finder | ✅ test-hook logs + screenshots |
| Graph double-click → `open` → method (`SalesFormLetter.lateSelection`, line 810); edge → call site | ✅ |
| Custom-method map | ✅ screenshot |
| Missing method | ✅ notice |
| Database unavailable | ✅ error state with Retry / Find a method |
| No X++ editor → finder fallback | ✅ |

**Not manually verified by a person:** real mouse interaction (actual double-clicks, dragging, wheel zoom, keyboard shortcuts inside the WebView). The same code paths were driven programmatically. Please run the testing guide.

---

## 7. Compatibility risks

| Dependency | Status | Risk and mitigation |
|---|---|---|
| DYNAMICSXREFDB schema | Undocumented internal storage | Version check (`DBVersion`); unknown versions show a warning. All SQL is isolated in `XRefSql`. |
| `NavigationUtil` (D365 tools) | Public type, undocumented usage | Late-bound in `D365ToolsAdapter` only, with a fallback to VS's editor. Re-test on every tools update. |
| `.xpp` document path, `X++` content type | Observed behaviour | Used only for context and kind detection; the logic falls back to trying candidates. |
| `CrossReferenceKind` values, attribute names | Verified on PU73 | Constants in one place. |
| WebView2 | VS's own copy, binding-redirected (VS 2022 1.0.2903.40; VS 2026 redirects to 1.0.3967.48) | Compile-only reference to 1.0.2903.40; nothing is shipped. **Untested on VS 2026.** |
| VS 2026 | Not tested | Manifest is limited to `[17.0,18.0)` until tested. |
| UDE | Detection implemented, not tested | LocalDB server names and multiple metadata roots are supported in code. Needs a UDE machine. |

---

## 8. Limitations and known issues

- **Prototype scope:** Method Map only. No Class Map or Impact Analysis.
- **Application Explorer:** no context-menu integration. The entry points are the Extensions menu, the X++ editor right-click and the method finder.
- **Context-menu caption:** the editor submenu first appeared as "XoraContext". The VSCT `CommandName` was removed so it shows "Xora". That fix is built into the delivered VSIX but was **not visually re-checked**: the automated right-click was blocked because another window held the foreground.
- **Static analysis only:**
  - Dynamic dispatch is not shown: `callObject`, `SysExtension`, `classStr` factories, menu items, form/table method dispatch by name, raised delegates.
  - Overrides mark *possible* runtime targets, not guaranteed ones.
  - The UI states this in the focus panel.
- **Handler detection:** covers attribute plus method-reference on the same source line. Delegate-subscriber detection when the focus is a delegate is implemented through the same rule but not specifically tested.
- **CoC, handler and override lanes** are computed for the focus. Expansions classify CoC, handler and override **edges** but don't add lanes.
- **Forms and tables:** element-kind detection and candidate paths are implemented. Navigation and context were exercised **only for classes**.
- **Stale detection:** root-level class and table methods only, and heuristic (a method body containing a call).
- **Test-model exclusion:** by name ("Test"). ATL helper classes that live in non-test models (for example `AtlEntitySalesOrder`) still appear.
- **Method finder:** "contains" search takes seconds (table scan of 5.5 M names).
- **First navigation per VS session** waits for the D365 tools package to load (~15–20 s).
- **Default window docking:** document tab (MDI). An existing hive keeps its saved layout.
- **Options page:** settings are read from `XoraOptions`. The Tools › Options page UI was not visually checked, and setting it through DTE automation failed with a cast error. The database override was therefore tested through an in-memory DEBUG hook.
- **Not code-signed.** Publisher identity is still temporary.
- **Test environment note:** while automating the first launch of the experimental hive, a click intended for "Skip and add accounts later" triggered VS's sign-in flow. I terminated that experimental VS process immediately. No credentials were entered. The main VS profile was not touched.
- **Left running:** the experimental instance (`devenv /rootsuffix Exp`) was left open with the Debug build deployed in its isolated hive.

---

## 9. Next steps

1. **Manual pass** of the testing guide (real mouse/keyboard), including the context-menu caption.
2. **UDE validation:** XPPConfig discovery, LocalDB xref, multiple metadata roots. Then **VS 2026 validation**, and widen the manifest to `[17.0,19.0)` once it passes.
3. **Forms and tables:** verify context and navigation for form control / data source methods and table methods.
4. **Application Explorer** entry point: an optional D365 add-in (`IDesignerMenu` on `IClassItem` / `IMethod`) behind the adapter.
5. **Method finder:** an optional in-memory method-name index for instant "contains" search.
6. **Export** (PNG/SVG, using our own SVG serializer; `cytoscape-svg` is GPL and excluded) and a "copy as path" action.
7. **Impact Analysis and Class Map** on the same `IXRefSource` + `AnalysisGraph` contract.
8. **Release engineering:**
   - Code signing and the final publisher identity.
   - Marketplace listing (Preview) with `PRIVACY.md`.
   - CI on a self-hosted agent with the D365 tools (needed only for the integration tests; the build itself needs no D365 DLLs).
