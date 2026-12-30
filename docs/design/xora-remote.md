# Xora Remote — run Xora's model and UDE operations from a phone

Status: design, not started · 2026-12-29

## Goal

Sign in on a phone and, for every development machine that has Xora:

- see whether the machine is online, what is running on it, and how recent operations ended;
- run the operations Xora runs in Visual Studio today:
  - **UDE Manager**: environments, sign-in state, validate, readiness, deploy (incremental, full, sync only, with DB sync none/module/full), cancel, retry, history and logs;
  - **Model Management**: export the model file, import, replace (with backup), delete;
  - **Build** a model;
  - **DB sync** of the machine's own database (new: Xora does not do this today);
- get a notification when an operation ends or needs an answer.

Code views (Trace Explorer, Method Map, Performance Lens, Find Unused Code, history) stay in Visual Studio. They need the source and the editor.

## Why it needs an agent on each machine

The work cannot run on the phone or in the cloud. It depends on what is on the machine:

| Operation | Depends on (today) | Where |
|---|---|---|
| Environments, history, logs | `%LOCALAPPDATA%\Xora\ude\*.json`, logs | `UdeStore` |
| Environment sign-in | PAC CLI profiles, tokens in PAC's MSAL cache for the Windows user | `UdeAuthService` |
| Deploy | PAC CLI or the Azure DevOps pipeline, packaging from the metadata store | `DeploymentOrchestrator`, `InstalledModelPackager` |
| Build | `DynamicsSDK\Metadata\BuildMetadata.proj` + MSBuild; DTE fallback | `MetadataModelBuilder`, `UdeManagerController.Build` |
| Model export/import/replace/delete | `ModelUtil.exe`, the metadata store | `ModelManagementController` (in the VSIX) |
| DB sync | `SyncEngine.exe` in `PackagesLocalDirectory\bin`, the local AxDB | new |

So the phone sends commands, a relay passes them on, and an agent on each machine runs them with the existing engine.

```
 Phone: Xora Remote web app (installed to the home screen), Entra ID sign-in
        │  HTTPS
        ▼
 Relay (Azure): API · Web PubSub · machine registry · audit log · Web Push
        ▲  WebSocket opened by the agent, outbound 443 only
        │
 Xora Agent (each dev machine, runs as the signed-in Windows user)
        └── Xora.Ude engine: UDE operations · model operations · build · sync
```

## Components

### 1. Xora Agent (new project `src/Xora.Agent`, net48, tray app)

- **Runs as the developer's Windows user.** It starts at logon from a Run key (installed by the VSIX, or a small MSI). It cannot be a LocalSystem service, because PAC profiles, the MSAL cache, DPAPI secrets and `%LOCALAPPDATA%` all belong to the user.
- **Hosts the engine without Visual Studio.** It references `Xora.Ude`, `Xora.Environment` and `Xora.Metadata`, finds MSBuild with `vswhere.exe` (no DTE), and finds the metadata store, DynamicsSDK and ModelUtil the way the VSIX does.
- **Accepts only a fixed command list.** It accepts the messages `UdeBridge` already validates, plus the model, build and sync commands below. Nothing else runs, and there is no shell command.
- **Heartbeat** every 30 s: machine name, Xora version, VS running or not, current operation and stage, metadata store, DynamicsSDK found or not.
- **Tray menu:** paired account, *Pause remote control* (refuses every command until resumed), *Unpair*, open logs.
- **Streams progress and logs** of running operations to the relay, in the same shape the UDE page uses today (`UdePayload`).

### 2. Engine refactor (prerequisite, also makes the VSIX simpler)

The agent and the VSIX must run the same code.

- **Model operations:** move the logic of `ModelManagementController` (export, import, replace with backup, delete, checks against the store) into a VS-free `Xora.Ude.Models.ModelOperations` service. The VSIX controller then only handles UI.
- **Build:** move the choice of build into `Xora.Ude.Deployment.HeadlessModelBuilder` (MetadataModelBuilder + vswhere MSBuild). The VSIX keeps its DTE fallback as a second `IModelBuilder`. When the agent finds no DynamicsSDK, it reports "build needs Visual Studio on this machine" and does not try DTE.
- **Delete:** today delete runs in ModelUtil's own console so the developer answers its Y/N prompt. Remotely, the phone asks for confirmation (type the model name), and the agent runs ModelUtil with redirected input and answers `Y` itself. A backup is still exported first, and the result is still checked against the store.
- **Import file:** the phone cannot browse the machine's disk freely. It offers (a) files in the machine's model backup and drop folders (`%LOCALAPPDATA%\Xora\ude\model-backups`, plus one configurable drop folder), and (b) upload from the phone (`.axmodel` only, at most 200 MB, parsed and validated by the agent before anything changes).
- **Refresh models:** Visual Studio has no public command for its *Refresh models*. After a remote import, replace or delete, the result says so, and when VS is open on that machine the VSIX shows a notification to refresh models.

### 3. One operation at a time per machine (VS and phone)

The phone and Visual Studio must not build, import or sync on the same machine at the same time.

- A machine-wide operation lock: a named mutex plus `%LOCALAPPDATA%\Xora\ude\operation.json`, holding the operation, who started it (VS or remote) and when. `UdeStore` already uses a named mutex for its files. This extends it to operations.
- The VSIX checks the lock before it starts a deploy, model operation or build, and shows "Running from Xora Remote: <operation>" with a link to its log.
- The agent refuses when VS reports a build in progress. The VSIX writes that state to the same file.

### 4. DB sync (new capability)

- Runs `SyncEngine.exe -syncmode=<fullall|partiallist> -metadatabinaries=<PackagesLocalDirectory> -connect="<AxDB connection>" [-synclist=<tables/modules>]` with the store and connection that `Xora.Environment` finds.
- Shows the same stages and live log as a deploy. Reports the result from SyncEngine's exit code and its log.
- Full sync on a dev VM takes a long time, so the phone shows elapsed time and can cancel it. Cancel stops the process and warns that the database may be partly synced.
- The same feature becomes available in the VSIX (a *Sync database* action next to Build), so both sides stay the same.

### 5. Relay (Azure)

- **ASP.NET Core API on App Service** (or Functions), **Azure Web PubSub** for the agent and phone sockets, **Table Storage** for machines, pairings and the audit log, **Web Push** for notifications.
- **Sign-in:** Entra ID, InnoVites tenant only (single-tenant app registration). Phone sign-in uses MSAL.js.
- **Pairing a machine:** the tray app shows *Pair with phone* and a 6-digit code valid for 5 minutes. You enter it on the phone. The relay then binds that machine to your Entra object id and issues the agent a credential (a client certificate kept with DPAPI for the Windows user). No machine appears without this step.
- **Commands:** the relay forwards a command only from the Entra user the machine is paired to. It wraps the command in a short-lived signed envelope (user oid, machine id, command id, expiry 60 s), and the agent checks the signature, the user and the expiry before it runs anything.
- **What the relay stores:** machine status, operation summaries and the audit log, plus the logs of running operations while they stream. It never holds PAC tokens, the Azure DevOps token or model files. An uploaded model file passes through and is not stored.

### 6. Phone app (PWA)

- It reuses the existing pages (`src/Xora.Visualization/web/ude`, the Model Management page) with a responsive layout and a transport that talks to the relay instead of WebView2. The message shapes stay the same, so one page code base serves VS and the phone.
- **Screens:**
  - Machines: online or offline, what is running, last result.
  - Machine detail with tabs: UDE, Models, Build & Sync, History.
  - Live operation view: stages, log, cancel.
  - Settings: notifications, paired machines.
- **Environment sign-in from the phone** uses PAC's device code flow, which `UdeAuthService.SignInAsync(deviceCode: true)` already supports. The phone shows the code and opens `microsoft.com/devicelogin`, and the token ends up in PAC's cache on the machine.
- **Notifications:** operation finished, failed, or waiting for confirmation. Web Push works on Android and on iOS 16.4+ once the PWA is added to the home screen.

## Security

Any action on the phone runs code on a machine that has access to UDE environments. The rules:

1. **Entra ID only**, InnoVites tenant, MFA as the tenant's Conditional Access requires.
2. **Explicit pairing.** A machine is visible and controllable only by the user who paired it. Sharing with teammates is out of scope for v1.
3. **Fixed command list** in the agent, every argument validated by the existing `UdeValidation`. No paths outside the store and Xora's folders, and no free text passed to a command line.
4. **Confirmation by risk:**
   - Read-only commands (status, logs, readiness): no confirmation.
   - Deploy, build, sync, import: confirm on the phone.
   - Deploy to an environment marked production or sandbox, replace, delete, full DB sync: type the environment or model name, and sign in to Entra again if the last sign-in is older than 15 minutes.
5. **Secrets stay on the machine.** PAC tokens stay in PAC's cache, and the Azure DevOps token stays in `SecretStore` (DPAPI).
6. **Audit log** of every command: who, which machine, what, when, result, client IP. It is kept 1 year, can be read on the phone, and can be exported.
7. **Kill switches:** *Pause remote control* in the tray, *Unpair* on the phone or in the tray, and revoking the machine's credential in the relay.
8. **ISO 27001:** the relay is a new system in scope. It needs an asset register entry, a data-flow diagram (this document), an access review of pairings, and log retention.

## Phases

| Phase | Delivers | Rough effort |
|---|---|---|
| 0. Engine refactor | `ModelOperations` and `HeadlessModelBuilder` in `Xora.Ude`, operation lock, VSIX uses them | 1 week |
| 1. Agent + relay + pairing | Tray agent, relay, Entra sign-in, pairing, machines list with live status and history | 2 weeks |
| 2. UDE from the phone | All UDE Manager operations, device-code sign-in, live deploy view, notifications, confirmations, audit | 2 weeks |
| 3. Models, build, sync | Export/import/replace/delete, model build, DB sync (also added to the VSIX), upload | 2 weeks |

Each phase can ship by itself. Phase 0 also benefits the VSIX alone.

## Open decisions

1. **Hosting:** which Azure subscription hosts the relay. The running cost is small (App Service B1, Web PubSub free/standard tier, Table Storage), but someone has to own it.
2. **DB sync** is new. Should it go into the VSIX too, as proposed?
3. **Teammates:** only your own machines (v1 as designed), or should a team lead also see the team's machines later?
