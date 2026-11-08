# Xora — Prototype Testing Guide (0.1.0-preview)

Xora's Method Map shows the real callers, calls, Chain of Command wrappers, event handlers and overrides of an X++ method. The data comes from your local cross-reference database, read-only.

## 1. Prerequisites

- **Visual Studio 2022** (17.x) with the **Finance and Operations (Dynamics 365)** tools. The reference VM has tools 7.0.8199.32.
- A D365 development configuration with a **populated cross-reference database**. On this VM that is `DYNAMICSXREFDB` on `localhost`.
- The Microsoft Edge **WebView2 Runtime**. Windows and Visual Studio normally provide it.
- **Visual Studio 2026 is the test target.** The VSIX installs on VS 2022, VS 2026 and later. Run these tests in VS 2026, in an active (connected) desktop session.
- **UDE:** not tested yet.

## 2. Install

**Option A: experimental instance (recommended for a first look; keeps your normal VS clean).**
Xora is already deployed to the VS 2026 experimental instance on this VM. Start it with:

```
"C:\Program Files\Microsoft Visual Studio\18\Professional\Common7\IDE\devenv.exe" /rootsuffix Exp
```

or run `tools\start-experimental.ps1` in the repo.

**Option B: install the VSIX.**

1. Close all Visual Studio 2022 windows.
2. Double-click `C:\Users\Hardik.p\Downloads\Xora.vsix`.
3. Select **Visual Studio Professional 2026** (and/or 2022) and click **Install**.
4. Start Visual Studio and check **Extensions › Manage Extensions › Installed**. You should see **Xora — X++ Developer Intelligence 0.1.0 (Preview)**.

To uninstall, go to **Extensions › Manage Extensions › Installed › Xora › Uninstall**.

## 3. Launch Xora

| Entry point | How |
|---|---|
| Editor right-click | Open any X++ class (Application Explorer → double-click a class → **View code**). Right-click inside a method → **Xora › Show Method Map**. |
| Main menu | **Extensions › Xora › Show Method Map** uses the method under the caret. |
| Method finder | **Extensions › Xora › Find Method…**, or **Ctrl+K** inside the Method Map. |
| Command Window | `Xora.ShowMethodMap /Classes/SalesFormLetter/Methods/run` |

Maps open in the **Xora** tab. **Show Element Map** works the same way (see §6a).

> The first navigation in a new VS session can take about 15–20 seconds while the D365 tools load. After that it is near-instant.

## 4. Select a method

- **From the editor:** put the caret anywhere inside the method body. Xora finds the enclosing class and method.
- **From the finder:** type `Class.method` as a prefix (e.g. `SalesFormLetter.ru`). Results appear almost immediately.
  - Typing only a class name lists its methods.
  - Typing `.methodName` searches method names across all classes. This takes a few seconds.
  - Use ↑ ↓ to move, **Enter** to map, **Esc** to close.

## 5. Use the graph

| Action | How |
|---|---|
| Pan / zoom | Drag the background / mouse wheel |
| Fit, center | **F** / **C**, or the toolbar buttons |
| Select | Click a node. Its neighbourhood is highlighted and the details panel updates. |
| Expand callers / calls | Click **‹** (left) or **›** (right) beside the selected node, the panel buttons, or **←** / **→** |
| Collapse | Click **−** beside the node or **Hide callers / Hide calls** |
| More results | Click a dashed **+N more** node |
| Highlight | Type in **Highlight in map** (or press **/**); **Enter** cycles through matches |
| Re-focus | Panel → **Focus map here**. **Back** returns (toolbar ‹ or **Alt+←**). |
| Layout | Toolbar button or **L**: mind map ↔ layered |
| Details panel | Toolbar button or **D** |

**Legend:**

| Element | Meaning |
|---|---|
| Slate | Callers |
| Teal | Calls |
| Amber (under the focus) | **CoC** wrappers |
| Violet (dotted) | **Event handlers** |
| Periwinkle (dashed) | **Overrides** |
| Blue ring on a node | Custom (non-Microsoft) code |
| Dashed connector | Back-reference (cycle) |

**Interpretation:** the map shows static references recorded at the last build. Dynamic calls are not shown, and overrides are possible, not guaranteed, runtime targets.

## 6. Test navigation

1. **Double-click a node.** The method opens in the X++ editor with the caret on its declaration.
2. **Double-click a connector.** The calling method opens at the exact call line, with the called method name selected.
3. **Panel → Open source.** Same as double-clicking the node.
4. A small toast at the bottom confirms the result, or explains why a method could not be located.

## 6a. Element Map (classes, tables, forms, entities and more)

**Open it:**
- **Extensions › Xora › Show Element Map**, or right-click in the X++ editor → **Xora › Show Element Map**. This maps the class, table or form open in the editor.
- **Finder (Ctrl+K):** type a name such as `CustTable` and pick an item tagged **Element Map**.
- **Method Map panel:** **Element map · Owner**.

**What you see:**
- The element is in the middle.
- **Left: what depends on it.** Derived classes, CoC extensions, extensions, event handlers, related tables, forms, data entities, queries, menu items, code references, security.
- **Right: what it depends on.** Base class, interfaces, extends, relations, uses, data types, configuration.

**Interact:**
- Click a **group** to collapse or expand it. Dashed groups with "+" start collapsed.
- Click **+N more** to page.
- **Double-click** an element to open it: classes in the code editor, other elements in their designer.
- Panel → **Element map here** re-centres on that element.
- On the focus element, the panel lists its **methods**. Click one to open its Method Map, and use the filter box to narrow the list.

**Suggested checks:**

| # | Test | Expected |
|---|---|---|
| E1 | Element Map `CustTable` (table) | Forms (142), Related from (590), Relations (62), Data entities (58), CoC (4), Extensions (27), Event handlers (2) |
| E2 | Element Map `SalesFormLetter` (class) | Base `FormLetterServiceController`, derived `SalesFormLetter_Invoice`…, menu items |
| E3 | Open the `CustTable` form in the editor → right-click → Show Element Map | Base `FormRun`, form extensions, event handlers, menu items |
| E4 | Double-click `CustTable` (table) in a map | Table designer opens |
| E5 | Method Map on a table method (`CustTable.insert`) and on a form data source method (`CustTable` form → `CustTable.active`) | Real callers and calls; double-click navigates to the method |

## 7. Suggested test script

| # | Test | Expected |
|---|---|---|
| 1 | Map `SalesFormLetter.run` from the editor | ~22 callers / 38 calls. Lane: overrides `FormLetterServiceController.run`, CoC `SalesFormLetterLTM_Extension.run` and `QMSSalesFormLetter_Extension.run`, handlers `salesFormLetter_Pre_run` and `evtPreSalesFormLetterRun`, overridden by `SalesFormLetter_Invoice.run` and `RevRecSalesFormLetter_RevenueInvoice.run` |
| 2 | Select `SalesFormLetter_Invoice.run` → **‹** | Its callers appear, including CoC `SalesFormLetter_InvoiceAppSuite_Extension.run` (amber) |
| 3 | Custom method `HPRecordMapRelationIndex.ensureBuilt` | Custom callers (blue ring, *Custom* chip). A stale-xref notice for `clear` is expected and genuine. |
| 4 | Many callers: `Global.error` (finder: `Global.error`) | Loads in about 1 s with "+N more" nodes |
| 5 | No callers: `HPRecordMapTimingProbe.main` | No caller column; calls only |
| 6 | Cycles | Expand a few levels around `SalesFormLetter.run`. Repeated methods appear once; cycles are dashed. |
| 7 | Missing method: Command Window `Xora.ShowMethodMap /Classes/SalesFormLetter/Methods/notThere` | "not found in the cross-reference database" notice |
| 8 | Theme | **Tools › Theme › Light**, then back to Dark. The graph follows. |
| 9 | Right-click caption | The editor submenu reads **Xora** (please confirm; see report §8) |
| 10 | Unavailable database | **Tools › Options › Xora › Method Map › Database override** = `NOPE` → Show Method Map. An error card appears with Retry and Find a method. Clear the override afterwards. |

## 8. Settings

**Tools › Options › Xora › Method Map:**

| Setting | Default |
|---|---|
| Depth | 2 |
| References per node | 20 (deeper levels show a quarter) |
| Maximum nodes | 250 |
| Hide test models | On |
| Query timeout | 30 s |
| Server / database / metadata-folder overrides | Empty (auto-detect) |

## 9. Troubleshooting

| Symptom | What to check |
|---|---|
| "Cross-reference database unavailable" | SQL Server / LocalDB is running, your Windows user can read the database, and the server/database in the D365 configuration (or the Xora overrides) are correct. **Retry** after fixing. |
| "… has no cross-reference data" or a stale warning | Build the model with cross-references enabled, then reopen the map. |
| Finder opens instead of a map | The active editor isn't X++, or the caret isn't inside a method. |
| Navigation is slow the first time | The D365 tools package is loading; later navigations are fast. |
| Method opens but the caret isn't on it | The method declaration couldn't be matched (unusual formatting). The toast says so. |
| Blank map window | The WebView2 Runtime is missing. The window explains this. |
| Logs | **View › Output › Xora**, or `%LOCALAPPDATA%\Xora\logs\xora-YYYYMMDD.log` |
| Diagnostics | **Extensions › Xora › Diagnostics** writes environment, xref, D365 tools and editor-context details to the Output pane and `%LOCALAPPDATA%\Xora\logs\diagnostics.txt` |
| Local data to reset | `%LOCALAPPDATA%\Xora` (logs, WebView2 cache). Nothing is sent anywhere. |

## 10. Rebuilding from source

```powershell
cd C:\Users\Hardik.p\source\repos\Xora
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Configuration Release -Test    # VSIX + 60 tests
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Configuration Debug -Deploy   # deploy to the experimental hive
```
