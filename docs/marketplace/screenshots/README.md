# Marketplace screenshots

Taken from the Xora 0.9.0 build in Visual Studio 2026 (dark theme), cropped to the Xora window. Every element shown belongs to Microsoft's FleetManagement sample model, so the images contain no customer code.

| File | Shows |
|---|---|
| `01-impact.png` | Impact of table FMVehicle: entry points to retest (menu items, forms) and every affected item by level |
| `02-flow.png` | Flow of class FMTotalsEngine with `totals` expanded into the methods it calls |
| `03-relations.png` | Relations between FMRental, FMVehicle, FMCustomer, the FMRental form and FMTotalsEngine |
| `04-performance-lens-loop-finding.png` | Performance Lens on model FleetManagement: a select inside a while select, with evidence, consequence, next step and what is established |
| `05-performance-lens-form-finding.png` | A grid display method that queries per row, with its form → grid → method path |
| `06-trace-import.png` | Trace view (preview) with the bundled sample: X++ hotspots, resolved methods, timings |
| `07-model-dependencies.png` | Direct dependencies of model FleetManagement |
| `08-model-dependencies-transitive.png` | Transitive dependencies of model FleetManagement |
| `09-ude-manager-workspace.png` | UDE Manager workspace: four sample environments (Contoso, Fabrikam, a pipeline target), each with its own account and tenant |
| `10-ude-manager-deploy-installed-model.png` | Deploying the installed FleetManagement model to two UDEs: built first, readiness, the exact commands |
| `11-ude-manager-activity.png` | Deployment history: running, succeeded and failed deployments |
| `12-model-management.png` | Model Management: a replace (backup, delete, import) with its next steps |
| `13-trace-explorer.png` | Trace Explorer: execution tree of a sales invoice posting; code view of a (fictional) Contoso extension method with each call's time and the SQL values on its lines |
| `14-trace-explorer-sql-values.png` | Trace Explorer: a statement's captured values, a masked personal value and the SQL with its values |
| `15-trace-explorer-inferred-values.png` | Trace Explorer: CustTable::find with its inferred parameter on the signature and the captured value under its select |

`09`–`12` are the real UDE Manager and Model Management pages (Xora 0.11.6) rendered at the same size with sample data only: Microsoft's FleetManagement model names and Contoso/Fabrikam sample environments. No real environment, account or customer model appears.

`13`–`15` are the real Trace Explorer page (Xora 0.12.0) rendered the same way by `tools/marketplace/render-screenshots.ps1` with `mock-trace.js`: a fictional trace of the Contoso demo company USMF with standard application names, a made-up Contoso extension class and made-up values. No customer trace or data appears.
