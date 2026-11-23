# Xora UDE Manager

**Extensions › Xora › UDE Manager** (Command Window: `Xora.UdeManager [workspace | deploy | activity]`) opens a dockable tool window to register Unified Developer Environments (UDEs), sign in to each one with its own Microsoft account, and deploy X++ packages to one or more of them, with live progress and a local history.

*Connect once. Select a model. Choose a UDE. Deploy confidently.*

## What Microsoft supports, and what Xora uses

Investigated 2026-11-20 against Microsoft Learn (UDE: *debug*, *install & configure tools*, *pipelines*, *FAQ*; PAC CLI: *package*, *auth*, *env*) and the PAC CLI 2.15.1 package itself (`Microsoft.PowerApps.CLI`; command help and message texts read from its `loc/en-US/strings.json`, the binary was not run).

| Capability | Status | How |
|---|---|---|
| Sign in per environment, any account/tenant, MFA, Conditional Access | **Supported** | PAC CLI auth profiles (`pac auth create --name … --environment …`, interactive or `--deviceCode`). Tokens stay in PAC CLI's MSAL cache. |
| Identity, org, linked F&O URL and **ERP version** | **Supported** | `pac env who --environment <url>` (labels `User Email`, `Org URL`, `ERP URL`, `ERP Version`, …). |
| Environment tenant | **Documented behavior** | Anonymous request to the Dataverse Web API → `401` with `WWW-Authenticate: Bearer authorization_uri=…/{tenant}/…`. No token involved. |
| Deploy a package, full or incremental, optional DB sync | **Supported (Preview in PAC CLI)** | `pac package deploy --package-type erp --package <zip> --environment <url> --build-type Full\|Incremental --db-sync None\|Module\|Full [--modules …]`. Status lines: `Deploy started. AsyncOperationId: …`, `Deploy completed successfully.`, `Deploy failed: …`. |
| Database sync only | **Supported (Preview)** | `pac package db-sync --environment <url> --db-sync Full\|Module`. |
| Incremental DB sync | **Not offered** | Needs `--argument-file` with an `IncrementalSyncParameters` contract that is not documented. |
| Compile + package | **Supported (Preview), X++ solution layout only** | `pac package compile --package-type erp --model <M>` needs a folder with `.erp/xpp.json` (`pac package init --package-type erp`) and an X++ SDK (`pac tool xpp install`). Classic `.rnrproj` solutions are not compiled by PAC CLI. |
| Deploy a model installed on this machine (classic VM, no X++ solution folder) | **Supported by documented Microsoft tools** | Package the installed build with Microsoft's `PackagesLocalDirectory\Bin` tools exactly as `C:\DynamicsSDK\GeneratePackage.ps1` does (`CreatePackage.psm1` `New-XppRuntimePackage`, then `Microsoft.Dynamics.AXCreateDeployablePackageBase.dll` `CreateMetadataPackage` + `MergePackage` with `BaseMetadataDeployablePackage.zip`), convert it with `ModelUtil.exe -convertToUnifiedPackage` (Microsoft's UDE FAQ), and deploy the unified package with `pac package deploy --package <folder>\TemplatePackage.dll` (Package Deployer; success line `Package deployed successfully`). Database sync is a separate `pac package db-sync`. Package Deployer runs only in the **Windows (.NET Framework) build** of PAC CLI: PAC CLI itself says "'pac package deploy --package-type dataverse' requires .NET Framework". |
| Visual Studio's *Deploy Models to Online Environment* / *Deploy changes to online environment* | **No public API** | Xora does not call it (no reflection, UI automation or hard-coded command IDs). The Deploy view explains the Microsoft workflow instead. |
| Azure DevOps pipelines | **Supported** | Pipelines REST API 7.1 (`POST {org}/{project}/_apis/pipelines/{id}/runs`, poll the run). The pipeline uses Microsoft's *Create Deployable Package* (v3, "Power Platform Unified Package") and Power Platform Build Tools *Deploy Package* tasks with its own service connection. |
| Deployment history kept by Microsoft | **Not available to Xora** | It is in the environment (*Finance and Operations Package Manager* app › Operation History). Xora's Activity lists only deployments it started. |

Limits stated by Microsoft: UDE is GA from 10.0.39; the user needs the System Administrator role; `EnvironmentNotInReadyState` means retry later; a missing `prvCreatemsprov_fnopackage` privilege needs support; there is no way to choose the UDE's version.

## Setup

1. **Install the Power Platform CLI** (Windows). Easiest: **Install…** in UDE Manager. After you accept the package license, Xora downloads Microsoft's `Microsoft.PowerApps.CLI` package (the Windows build, about 60 MB) from nuget.org and unpacks it into `%LOCALAPPDATA%\Microsoft\PowerAppsCLI\Microsoft.PowerApps.CLI.<version>`, the folder the MSI uses. It needs no administrator rights or Windows Installer, so it works where MSI installs are blocked by policy. `pac.exe` is used only when its Authenticode signature is valid and from Microsoft Corporation. Or install the MSI from <https://aka.ms/PowerAppsCLI> yourself. The cross-platform .NET tool (`Microsoft.PowerApps.CLI.Tool`) can sign in and deploy `pac package compile` ZIPs, but cannot deploy installed models (no Package Deployer). Xora finds it in `%LOCALAPPDATA%\Microsoft\PowerAppsCLI` (newest version), `%USERPROFILE%\.dotnet\tools`, the Power Platform Tools VS Code extension, or `PATH`. Settings › *pac.exe path* overrides it.
2. **Account permissions:** System Administrator in each environment (Microsoft's requirement for UDE deployment).
3. Optional, for pipeline environments: Settings › Azure DevOps (organization URL, project, pipeline ID, the runtime parameter that selects the target, branch, and a PAT with *Build: Read & execute*).

## Register a UDE

1. **Add environment** (or *Connect Environment →* on the empty workspace).
2. Enter the environment's **Dataverse URL** (`https://yourorg-dev.crm.dynamics.com`). An F&O URL (`*.operations.dynamics.com`) is rejected with an explanation; Xora finds the linked F&O URL itself.
3. Optional: name, group (Personal, Internal, Customer, Testing), sign-in method (browser or device code). *More options*: the account you intend to use (a reminder only), a tenant label, and the deployment method.
4. **Connect & sign in.** Xora creates a PAC CLI profile `xora-<id>` for this environment and starts Microsoft's sign-in. Choose the account for *this* environment; the Visual Studio account is never used. Your previously active PAC CLI profile is restored afterwards.
5. Xora then validates: it reads the tenant from the environment and pins it, and runs `pac env who` for the account, org, F&O URL and version. The card shows **Connected** only after this succeeds.

A sign-in proves identity, not permissions. Whether the account can deploy is known only when a deployment runs.

Statuses: **Connected** (validated; "Last checked" shows when), **Sign-in required** (expired or needs MFA/consent), **Error** (with the reason), **Not checked**. On opening, Xora re-checks connections older than 12 hours with `pac env who`, which never opens a sign-in.

## Deploy

1. **Deploy** tab (or *Deploy* on a card).
2. **Source:** the model. The active project's model is suggested; models of the open solution come first, then installed custom models.
3. **Package:**
   - *Installed model* (default when the model has no X++ solution folder): the latest **build** of the model's package on this machine (`PackagesLocalDirectory\<Package>\bin`), packaged with Microsoft's tools and converted to a unified package once, in `%LOCALAPPDATA%\Xora\ude\packages\<deployment>`. It does not compile: if model files were saved after the last build, Readiness warns *Changed since the last build*. Mode is always *Full model* (Package Deployer imports the whole package); *Model tables* sync is the default. Packaging a small model takes about 15 seconds on the reference VM. Microsoft's packaging script creates an empty `AdditionalFiles` folder in the package folder, as it does for any deployable package.
     **Build first** (on by default when the model's D365 project is in the open solution): Visual Studio builds the model's projects first, through the public DTE API (`SolutionBuild.BuildProject` with the project's unique name from the active configuration's solution contexts, because D365 projects expose no path through `Project` automation). It is the same build as *Build* in Solution Explorer, so it respects the project's own settings, such as database sync on build. Nothing is packaged or deployed unless the build succeeds. Without the project in the solution, the last build is packaged and Readiness says so.
   - *Existing package*: a `.zip` from `pac package compile --package-type erp` or the *Create Deployable Package* task with "Power Platform Unified Package". Legacy LCS packages are a different format; convert them with `ModelUtil.exe -convertToUnifiedPackage` (Microsoft FAQ).
   - *Compile & deploy*: available when the model is listed in an X++ solution's `.erp/xpp.json`. It compiles once into a folder Xora owns, then deploys that exact ZIP.
4. **Targets:** one or more environments.
5. **Mode:** *Incremental* (`--build-type Incremental`), *Full model* (`--build-type Full`) or *Sync only*. **Database:** *No sync*, *Model tables* (`--db-sync Module` with the model's package) or *Full sync*.
6. The **Readiness** card and the header pill list real checks: PAC CLI present, every target validated recently, tenant pinned, package exists and is a ZIP, an X++ solution for compiling, missing or custom dependencies from the descriptors, different F&O versions across targets, and tenants. Anything that cannot be checked locally, such as the package-to-environment version match, is shown as information, never as a pass.
7. **What runs** shows the exact PAC CLI command.
8. **Deploy →** opens a confirmation sheet listing each target's URL, tenant ID, account and version, and each target must be ticked. Multiple targets, customer environments and unverified tenants always ask. Visual Studio refuses a deployment whose target tenants were not confirmed, so the check does not rely on the page alone.

### What happens per target

1. **Verify identity and tenant.** The tenant is read from the environment again and must equal the pinned one. Then `pac env who` must answer for the same environment, as the same account that was validated. Otherwise nothing is deployed.
2. **Upload package**, then **Apply changes/package**, then **Synchronize database**. Each stage advances only on PAC CLI's own status line. The async operation ID is kept.
3. **Result:** *Succeeded* only on `Deploy completed successfully.` (or the sync success line). An exit without a result line is **Result unknown**. Cancel stops Xora's waiting, but an operation already submitted may still complete on the server, so it is also **Result unknown**.

Failures show the failing stage, PAC CLI's error, the operation ID, a next step for known errors (Microsoft FAQ), **View log**, **Copy error**, and **Open environment**. *Retry failed environments* pre-fills a new deployment for the targets that did not succeed. It goes through readiness and confirmation again.

### Deploy to several UDEs

Select several targets. The package is prepared and hashed (SHA-256) once, and every target gets that same file. Before each target the hash is checked again; if the file changed on disk, that target fails and nothing is deployed to it. Targets run **one after another** (never in parallel), each under its own PAC CLI profile and account, each with its own result and log. *Stop at the first failure* is on by default. The deployment is *Succeeded* only when every target reported success.

### Classic Visual Studio projects

Microsoft's in-VS deployment (Extensions › Dynamics 365 › Deploy › *Deploy Models to Online Environment*, or the project property *Deploy changes to online environment* = True and build) builds and deploys in one step to the environment Visual Studio is connected to. It has no public API, so Xora does not trigger it. To deploy a classic project with Xora, deploy a package produced by a pipeline (or by `pac package compile` after moving the model into an X++ solution layout).

## Models on this machine

The **Models** tab (`Xora.UdeManager models`) manages the custom models in this development VM's metadata store with Microsoft's `ModelUtil.exe` (Microsoft Learn: *Export and import models*). It does not touch a UDE.

| Action | What Xora runs | How success is checked |
|---|---|---|
| **Export…** | `ModelUtil -export -metadatastorepath=… -modelname=…`, into a temporary folder, then moved to the file you chose | the `.axmodel` exists |
| **Import model…** | Reads the file's descriptor first (model, package, publisher, version, layer), then `ModelUtil -import -metadatastorepath=… -file=…` | the model's descriptor is in the store. ModelUtil exits 0 even when it refuses an existing model, so the exit code is not trusted. |
| **Replace** (importing a model that is installed) | Backup export, then `-delete`, then `-import`. Confirmed by typing the model name. | as above. If the import fails after the delete, the message names the backup to restore. |
| **Delete…** | Backup export, then `ModelUtil -delete …` | the descriptor is gone |

- **Backups** go to `%LOCALAPPDATA%\Xora\ude\model-backups\<model>-<time>.axmodel` before anything is removed.
- **Delete confirmation:** ModelUtil asks *Are you sure you want to delete model … (Y/N)* and needs a real console. It has no supported way to skip that (an undocumented `-force` string exists but does not skip it), so Xora opens ModelUtil in its own console window and you type **Y** there.
- **Files in use:** before a delete or replace, Xora checks whether the package's `bin\*.dll` files are held open. On the reference VM the local AOS holds them, so stop the *World Wide Web Publishing* service and the *Microsoft Dynamics 365 Unified Operations: Batch Management Service* first. Otherwise Xora refuses and changes nothing.
- **Visual Studio can stay open.** After a change, Xora refreshes its own model lists. Visual Studio's *Extensions › Dynamics 365 › Model Management › Refresh models* has no public command or API (it is not among the 5,591 named DTE commands), so Xora lists it as the next step, with *Build models* and *Synchronize database*, instead of automating the menu.
- When the last model of a package is deleted, its package folder with the compiled files stays in place, and Xora names it. Removing it is your decision.
- Writing to `PackagesLocalDirectory` needs Visual Studio running as administrator on a development VM.

## Azure DevOps pipelines (multi-UDE at scale)

Set an environment's **Deploy with** to *Azure DevOps* and give it a **pipeline target value**. Deploying queues the configured pipeline with `templateParameters: { <target parameter>: <value> }` (and the branch, if set), then polls the run. It shows the run's state, its link, and the run's result as the outcome. Azure DevOps approvals and checks apply, and the pipeline's service connection deploys, not your interactive account. A minimal pipeline:

```yaml
parameters:
  - name: environment        # Settings › Target parameter
    type: string
    values: [pos-dev, scm-dev, int-test]
stages:
  - stage: Build             # build once; publish the unified package as an artifact
    jobs: [ { job: build, steps: [ /* X++ build + "Create Deployable Package" v3 (Power Platform Unified Package) + publish */ ] } ]
  - stage: Deploy
    jobs:
      - deployment: deploy
        environment: ${{ parameters.environment }}   # approvals/checks per environment
        strategy: { runOnce: { deploy: { steps: [
          /* Power Platform Tool Installer; Power Platform Deploy Package with the service connection for ${{ parameters.environment }} */
        ] } } }
```

To deploy the **same immutable artifact** to several UDEs, have the pipeline build once and deploy that artifact (or pass a build ID). Xora queues one run per target and tracks each separately. A future step is one run with a list of targets, which needs the pipeline to accept a list.

Mode and database sync are defined by the pipeline (the options are disabled for pipeline targets). Incremental is not offered for pipelines.

## Activity

The Activity view lists deployments started from Xora on this machine, grouped by day. Filter by text (model, environment, account, operation ID), status, environment, model and time. Each record keeps the deployment ID, model, mode, sync, method, package path, size and SHA-256, the source commit (read from `.git`), start and end, per-target account, tenant, result, operation ID, error, suggestion and log. Deployments made elsewhere (Visual Studio, pipelines, other machines) are not listed, and none is presented as known.

## Security

- **Tokens:** Xora never sees, stores or logs Microsoft tokens. PAC CLI keeps them in its MSAL cache, which uses Windows DPAPI. No passwords are handled anywhere.
- **Azure DevOps PAT:** stored with DPAPI (current user) in `%LOCALAPPDATA%\Xora\ude\secrets\ado-pat.bin`. It is never sent back to the page or written to logs.
- **PAC CLI's active profile is global:** PAC CLI has one active profile per Windows user and no per-command profile option. Xora takes a cross-process lock, selects the environment's profile, runs, and restores your previous profile. A `pac` command you run in a terminal *during* a Xora operation can see Xora's profile as active.
- **Command lines:** every value that reaches one is validated. URLs must be HTTPS Dataverse hosts; model names, profile names (`xora-…`) and IDs are pattern-checked; paths must be absolute without quotes.
- **The page:** it runs under a strict CSP (`script-src 'self'`, no network). Every message from it is validated in `UdeBridge`. Only HTTPS environment, Azure DevOps and Microsoft documentation URLs can be opened in the browser.
- **Nothing deploys in the background.** The only automatic network activity is the read-only re-check of stale connections when the window opens.

## Files

| Path | Content |
|---|---|
| `%LOCALAPPDATA%\Xora\ude\environments.json` | Registered environments (no secrets) |
| `…\ude\preferences.json` | Remembered choices per project file (`project:<path>`) or model; never shared between projects |
| `…\ude\history.json` | Last 500 deployments |
| `…\ude\logs\<deployment id>\` | Per-target logs (`<env>.log`, PAC CLI's own `<env>.pac.log`) and `package.log` |
| `…\ude\packages\<deployment id>\` | ZIPs compiled by Xora |
| `…\ude\settings.json`, `…\ude\secrets\` | Settings; DPAPI-encrypted PAT |

## Architecture

| Component | Responsibility |
|---|---|
| `Xora.Ude/UdeModels.cs` | Environment, request, record, stage, preference and settings types |
| `UdeStore`, `SecretStore`, `UdeValidation` | JSON persistence (atomic writes, cross-instance mutex), DPAPI secrets, URL/name/path validation and argument quoting |
| `Pac/PacCli`, `Pac/PacOutput`, `Pac/ProcessRunner` | Locate `pac.exe`, cross-process lock, select-run-restore profiles, process runner with cancellation, parsers for PAC CLI output |
| `Auth/UdeAuthService`, `Auth/TenantDiscovery` | Sign-in per environment, validation (`env who` + tenant), profile removal |
| `Deployment/IUdeDeploymentProvider` | Provider contract: capabilities, planned stages, deploy one target |
| `Deployment/PacDeploymentProvider` | Identity and tenant pre-flight, `pac package deploy`/`db-sync`, stage mapping, FAQ suggestions |
| `Deployment/AzureDevOpsDeploymentProvider` | Queue and poll pipeline runs |
| `Deployment/DeploymentOrchestrator` | One deployment at a time; one immutable package (compile once or chosen ZIP, SHA-256); sequential targets; aggregate result; history |
| `Deployment/ReadinessService` | Pre-deployment checks |
| `Workspace/ModelDiscovery` | Models from `.rnrproj`, installed descriptors (dependencies), `.erp/xpp.json`, recent ZIPs, current commit |
| `Bridge/UdeBridge`, `Bridge/UdePayload` | Page → VS validation; VS → page JSON |
| `Xora.Vsix/UdeManagerToolWindow`, `UdeManagerController` | Tool window, command, glue with Visual Studio (DTE projects, file picker, editor, clipboard, browser) |
| `Xora.Visualization/web/ude/` | The page (`index.html`, `ude.css`, `ude.js`), served by the existing WebView2 host |

A new provider (for example, a future official Visual Studio API) implements `IUdeDeploymentProvider` and is registered in `UdeManagerController`.

## Verification status (2026-11-20)

- 57 unit tests cover the UDE engine: validation, PAC output parsing, `auth list` and `env who`, argument building, bridge rejection, store, DPAPI, readiness, discovery, the Azure DevOps provider against a fake HTTP server, and the orchestrator end to end against a scripted PAC CLI. The orchestrator tests cover two targets with their own profiles and restore, stop on failure, tenant change, account change, expired sign-in, silent exit, cancel and duplicate start.
- The tool window, WebView2 page, command arguments, PAC CLI detection and model discovery (6 models, active project's model suggested) were checked in Visual Studio 2026 (experimental instance).
- **Not verified:** a sign-in and a deployment against a real UDE. The development VM has no UDE, no PAC CLI, and no credentials for one. The PAC CLI output patterns come from PAC CLI 2.15.1's message resources, not from a captured run, so check the first real deployment's log. The Azure DevOps provider was not run against a live organization.
