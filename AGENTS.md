# PS7 ScriptDesk — Codex Repository Instructions

## 0. Mandatory assignment control — read first

**No substitution. No assumed completion. No alternate workspace.** These gates apply to every assignment, including resumed sessions. They supplement, not relax, the filesystem, approval, safety, architecture and verification rules below. The current explicit owner-approved assignment governs scope; historical reports, prior prompts and session defaults do not authorize new work. If instructions conflict, stop the affected work and report the conflict.

### Gate A — prove the workspace before work

For tracked assignments, execute the preflight in Section 2 and record the observed results in the task-local `PROGRESS.md` before any investigation beyond preflight, production edit, build or test. For a preflight-only assignment, stop after this gate and return evidence; do not start the underlying engineering task.

- Use an explicit command working directory under `C:\Users\rbarn\source\repos\PowerShellStudio` on **every** development command. Resolve the physical root and inspect reparse-point targets for the relevant paths. Confirm the actual command working directory, not merely a proposed path or a session label.
- Verify the root `AGENTS.md` actually read, the solution, the applicable authoritative SOW and the required DevelopmentTools files using their resolved paths. Record SHA-256 of the instructions, solution and applicable SOW; record actual SOW header/ledger revision and required checkpoint. If the task specifies source anchors, verify those files and symbols in this root, not in a review archive or a historical copy.
- Verify authorized evidence-directory creation and write access using a small task-local file. Never probe write access outside the authorized boundary. Record actual evidence path. A failed prerequisite is BLOCKED; do not proceed against a different tree or create replacement documentation.
- Revalidate identity after changing execution context, resuming a session or encountering inconsistent source/runtime evidence. If preflight cannot run, report the exact failed command, path and error in the response rather than inventing a local report.

### Gate B — establish the assignment contract

Before executing a tracked assignment, record its ID, mode, objective, explicit authorized modifications, mandatory procedure, required runtime/source identity, mandatory deliverables, acceptance criteria and stop conditions in `PROGRESS.md`. Keep this concise. Identify which checks depend on earlier gates. For ordinary small tasks, apply the same checks proportionately without mandatory report creation.

- ChatGPT owns independent root-cause analysis, architectural decisions and approved correction design; the owner authorizes scope and acceptance. Codex executes authorized implementation, bounded verification and explicitly assigned evidence collection. Do not reinterpret an approved correction as a different issue, or declare it already implemented unless every specified source condition is demonstrated in the authoritative tree.
- Never substitute a different runtime, source tree, harness, procedure, test, implementation or deliverable for an explicitly required one without owner authorization. Existing reusable tools are preferred only when they actually satisfy the requested observation and execution path. A surrogate may be reported as supplemental evidence, never as fulfillment of the mandatory check.
- Diagnostic-only authorization permits only the explicitly specified isolated diagnostic work and evidence/SOW updates. No permanent production changes, patch updates, runtime replacement or unrelated repairs. If a required observation cannot be obtained, report the exact missing observation and blocker rather than replacing it with another convenient test.

### Gate C — prove identity before dependent verification

When an assignment depends on a specific runtime or build, verify the identity at the actual execution boundary before interpreting test results. Record the relevant resolved paths, version, hashes, build configuration and runtime selection evidence. Distinguish maintained source, reconstructed source, retained candidate, staged dependencies, build output, package contents and loaded runtime; none automatically establishes another. A version label alone is not source-to-binary provenance.

If the required runtime/source identity differs or cannot be verified, stop dependent tests and report BLOCKED. Continue only independent, explicitly authorized work that cannot conceal or alter the discrepancy. Do not repair staging, regenerate candidates or overwrite runtime files unless expressly authorized. Do not claim installed-application or GUI verification from a service harness.

### Gate D — evidence-based completion

Before final delivery, reconcile every mandatory criterion against actual evidence. Use a concise matrix with criterion, status (PASS / FAIL / BLOCKED / NOT RUN / explicitly WAIVED by owner), and exact evidence path or reason. Distinguish observed behavior from inference and report the actual procedure performed. A build, report, acknowledgment, successful surrogate test or version string does not prove an unrelated acceptance criterion.

An assignment is COMPLETE only when all mandatory criteria are satisfied or explicitly waived by the owner. Otherwise report FAIL, BLOCKED or PARTIAL as appropriate, identify the outstanding requirements, and stop at the authorized boundary. Do not advance a dependent stage, mark a defect resolved, or update the SOW to accepted based on incomplete evidence. Owner UAT is accepted only on actual owner confirmation.

For required archives, finish all content first, verify contents and resolved destinations, then calculate archive hashes into the separate external `ARCHIVE_SHA256.txt`. Never embed an archive's own final hash in that archive or alter it after hashing. Verify SOW header and ledger agree after authorized updates. No new governance framework, helper project or repeated report set is required; use the existing task evidence and runners.

## 1. Product and scope

This repository builds **PS7 ScriptDesk** (`PS7ScriptDesk` internally), a Windows 11 WPF application for editing, running, and debugging PowerShell 7.x scripts. It uses .NET 10; inspect the relevant `.csproj` for the exact target framework. Preserve the current layered architecture, packaging model, public contracts, and major dependencies unless the owner explicitly authorizes a change.

**Operating principle:** inspect the current source and relevant call paths, then make the smallest *complete* change that meets the requested outcome. Current source and verified task evidence take precedence over historical reports or assumptions. Missing optional documentation is not a blocker: do not repeatedly search for it or invent replacements. Missing mandatory instructions, required source, authoritative checkpoints, or verification prerequisites are blockers.

## 2. Ownership, safety, and repository boundaries

- **Never run Git commands or use Git tooling.** The owner performs all Git operations in GitHub Desktop.
- Preserve existing and unrelated user changes. Never reset, revert, discard, broadly reformat, rename, or remove behavior without authorization.
- Do not make opportunistic refactors, architectural rewrites, new dependency additions, project/namespace/API renames, or unrelated UI changes.
- Prefer existing abstractions, commands, services, styles, and tests when sound; avoid duplicate execution paths, state owners, and services.
- Do not modify generated outputs, caches, third-party code, or package artifacts unless explicitly required and justified.
- Before editing a file, inspect its current contents and the directly affected entry points. Report material uncertainty instead of guessing.
- Never expose secrets or user script contents in reports, diagnostics, test artifacts, or public exports.
- If an unrelated pre-existing failure is encountered, record it accurately and continue only independent, authorized work where safe; never bypass a mandatory gate.

### Mandatory filesystem containment

- **The PS7 ScriptDesk repository is the exclusive authorized writable task workspace:** `C:\Users\rbarn\source\repos\PowerShellStudio\`. Do not create, modify, move or delete files or directories outside this boundary without explicit owner authorization.
- Open the repository as the local project and set each development command's working directory to the repository or an appropriate subdirectory. Resolve destination paths before writing; do not use junctions, symbolic links or other redirection to escape the authorized boundary.
- Keep all discretionary task artifacts, including temporary scripts, scratch files, reports, logs, captures, archives, test sessions and exported review packages, inside the unique task evidence directory specified in Section 8. Keep source and ordinary build outputs in their existing authorized project locations.
- Do not use `Documents\Codex`, Desktop, Downloads, external temporary directories or any other location outside the repository for task artifacts unless expressly authorized by the owner.
- Read-only access to installed tools, dependencies and necessary diagnostics outside the repository is permitted when relevant to the task. If an approved tool or production-runtime test necessarily writes to external runtime-managed storage (including temporary files, caches or `%LOCALAPPDATA%`), identify the required destination and obtain explicit owner authorization before running it unless that write is already explicitly authorized. Prefer supported repository-local task-specific storage settings where available; do not change production storage behavior merely to satisfy development containment.
- Distinguish agent-directed writes from automatically provisioned Codex application/session infrastructure. Use supported workspace settings to keep task work inside the repository. If the application requires external writable session storage that cannot be controlled through supported settings, report that limitation and any resulting access-denied events; do not retry blocked writes or attempt to circumvent the restriction.
- Do not change Microsoft Defender, Controlled Folder Access, antivirus exclusions, filesystem permissions, ownership or Windows security settings to obtain access. Report any required exception for the owner's decision.
- These restrictions apply equally to normal sandboxed commands and approved outside-sandbox execution. Approval to execute outside the sandbox is not authorization to write outside the repository. Stop the affected operation if the required filesystem boundary cannot be respected.

### Maintained source containment and retirement

- All maintained ScriptDesk and customized PSES source belongs inside this repository. The explicitly authorized external source exception is the customized private AvalonEdit repository at `C:\Users\rbarn\source\repos\PrivateAvalonEdit`; do not add another external maintained source repository without explicit owner approval.
- After a replacement implementation is accepted and complete retirement is authorized, remove the retired implementation from project-owned maintained storage, including its source, binaries, exclusive tests and tools, compatibility paths, restoration mechanisms, and implementation recovery archives. Historical engineering records may describe completed retirements but must not preserve the retired implementation. Do not create new retired-code storage conventions.
- ChatGPT performs architectural assessments, dependency analysis, design, and implementation planning. Codex performs authorized coding, targeted evidence collection, bounded verification, and authoritative SOW maintenance. The owner controls final GUI acceptance and GitHub baselines.
- Preserve the existing workspace restrictions and the installed DevelopmentTools runner evidence exception. These policies do not authorize Git operations, external writes, dependency modernization, or changes to the AvalonEdit exception.

#### Mandatory workspace preflight and output routing

- Before any assignment work, read the applicable repository instructions, resolve the repository root `C:\Users\rbarn\source\repos\PowerShellStudio`, and validate the task authorization and applicable authoritative SOW revision. Subordinate instructions and session defaults must not weaken these containment requirements; report conflicts before proceeding.
- The **exclusive assignment evidence and deliverable root** is `C:\Users\rbarn\source\repos\PowerShellStudio\docs\LocalOnly_NotForGitHub\Codex_Work`. Verify that it exists and is writable; create one unique task directory named `<TASK-ID>_<yyyyMMdd_HHmmss>` beneath it (or resume the explicitly identified existing directory for the same assignment). Resolve its physical absolute path and verify that it remains beneath the authorized root, including any reparse points.
- Every PS7 ScriptDesk Codex assignment prompt must explicitly state the absolute authorized evidence root `C:\Users\rbarn\source\repos\PowerShellStudio\docs\LocalOnly_NotForGitHub\Codex_Work`; keep every assignment artifact inside a dedicated task subdirectory there.
- **Authoritative-runner evidence exception:** The installed DevelopmentTools build, test, and metrics runners may create their normal unique `DEV-BUILD_*`, `DEV-TEST_*`, and `DEV-METRICS_*` evidence directories directly beneath the authorized `Codex_Work` root. This is the narrow exception to the dedicated task-subdirectory rule for runner-managed outputs. Do not modify the runners to relocate output; retain their original evidence and cite the exact paths in the assignment report. This exception does not authorize arbitrary working directories or external application storage access; those remain subject to the existing explicit authorization requirements.
- Use that absolute task directory for every agent-directed scratch file, experimental fixture, report, log, backup, review archive, and final deliverable. Set supported output and task-local temporary storage options accordingly. Create `PROGRESS.md` there for tracked engineering assignments. Do not use a session-provided `outputs` directory as an alternative or create convenience copies there.
- In particular, `C:\Users\rbarn\Documents\Codex` and all its descendants are prohibited destinations for assignment work products, even if the Codex application advertises them as its default artifact/output location. Automatically provisioned session infrastructure is not authorization to write deliverables there.
- If repository access or the authorized evidence location is unavailable, stop the affected work and report the exact path, error and required owner action. Never silently redirect, bypass the sandbox, or request broader permissions merely to use an alternate output location.
- These rules preserve the existing explicit authorization requirements for external writes, including tool-managed caches and runtime storage, and the normal authorized locations for production source and ordinary build outputs. They do not grant new external write permissions.

## 3. Task modes and authority

Follow the mode stated in the task. Otherwise infer from the request:

- **Investigate / audit / plan / review-only:** inspect and report; **do not modify files** or repair defects without authorization. Identify evidence, root cause versus hypothesis, affected files, risk, and observable acceptance criteria.
- **Implement / fix:** inspect current behavior, implement the requested end-to-end change across affected layers, and validate it. No placeholders, mock-only fixes, or TODO-only implementations.
- **Review and repair / harden:** review affected paths and acceptance criteria; fix only defects covered by the expressly approved repair scope. A request to review alone is read-only.

Prefer one cohesive implementation, not multiple speculative passes. When broader changes are essential, explain why a narrower fix would be incorrect or unsafe.

## 4. Console/editor/debugger architecture — enduring contract

The goal is a native-feeling, independent PowerShell console, with clear responsibilities:

- **Editor:** owns documents, text, selection, and editor UI. It submits Run File, Run Selection, and Debug requests; it does not synthesize console prompts, cursor placement, or interactive input echo.
- **PowerShell/PSES/ConPTY:** owns the shared interactive session, execution state, working directory, functions/variables, native application input/output, `Read-Host`, interruption, and recovery.
- **Terminal renderer (xterm):** renders the correctly ordered VT stream. Do not strip terminal-control bytes by naive substring filtering or break screen-state semantics.
- **Debugger:** preserves distinct debugging semantics, breakpoint behavior, stepping, and call-stack/variable state. Do not conflate Run and Debug.

**Migration state is not permanent policy.** Before changing a path, identify the *currently active* production routing, retired paths, experimental gates, and remaining acceptance gaps in source and recent applicable evidence. Do not revive a retired legacy path, silently promote an experimental one, or create a separate PowerShell session to bypass an issue.

For execution, input, terminal, or debugging changes, trace request admission, process/session lifecycle, streams, VT output, cancellation, prompt/readiness signaling, teardown, and UI state restoration. Preserve execution paths and temporary-file semantics; prevent duplicate output, hidden command echo, races, and lost input. Check recovery after failure or interruption, repeated invocation, and session continuity.

## 5. WPF, editor, and behavioral correctness

- Trace all relevant entry points: toolbar, menu, keyboard, context menu, programmatic requests, settings, and startup restoration.
- Preserve keyboard/focus behavior, accessibility semantics, binding/command routing, and persisted preferences.
- Reuse existing templates, resource dictionaries, and theme conventions. Consider resize, DPI scaling, and relevant enabled/disabled/error states; avoid unnecessary hard-coded dimensions.
- Never block the UI thread. Respect dispatcher, cancellation, async, and process-lifecycle ownership.
- Consider success, failure, cancellation, timeout, re-entry, shutdown, null state, disposal/unsubscription, and ordering races where applicable.
- Do not hide exceptions silently or change behavior outside the stated acceptance criteria.
- Screenshots and explicit measurements are requirements for the affected UI; avoid unrelated visual changes.

## 6. Developer diagnostics — proportionate and safe

For behavior or state-machine changes, **consider** whether existing diagnostics need to be updated or stale events removed. Add diagnostic events where they materially help explain faults, important transitions, rejected actions, lifecycle events, or race/timing behavior. Use correlation IDs and durations for multi-stage asynchronous operations when useful. Avoid routine per-character, per-frame, and entry/exit spam.

- Logging is best-effort: it must not block, crash, alter behavior, or materially slow normal operation. Disabled-mode overhead must be negligible.
- Never log full scripts, raw terminal buffers, complete selections/commands, passwords, tokens, private keys, or environment dumps. Prefer lengths, counts, hashes, and carefully sanitized bounded metadata; omit content previews when unsafe.
- Keep developer diagnostics separate from normal application logs, under `%LOCALAPPDATA%\PS7ScriptDesk\DeveloperDebugging\` where applicable.
- In the final response state **either** `Developer diagnostics updated: <reason>` **or** `Developer diagnostics not changed: <reason>`.

## 7. Build, testing, and acceptance — bounded by risk

Any production feature that exchanges application-owned filesystem paths with an external process must review that boundary and use `ExternalProcessPathContract` for physical paths when packaged. Keep user-owned scripts, chosen export destinations, installed executable/module paths, and internal-only storage distinct. The owner is responsible for MSIX package/bundle generation, signing, certificates/private keys, installation, installed-package UAT and Store submission. Codex must not perform those actions; record installed-MSIX acceptance as `TRANSFERRED TO OWNER — PENDING OWNER VERIFICATION` until the owner completes it. Unpackaged tests and synthetic package fixtures do not establish installed-package acceptance. Warm-cache verification alone is insufficient.

Solution: `PS7ScriptDesk.slnx` (verify actual projects/configuration). Use the existing Windows/.NET 10/PowerShell 7 toolchain; do not alter machine-wide tooling or security settings without approval.

### Mandatory Codex development verification

When verification is required, first read `docs\LocalOnly_NotForGitHub\DevelopmentTools\README.md`. Use the installed authoritative runners in `C:\Users\rbarn\source\repos\PowerShellStudio\docs\LocalOnly_NotForGitHub\DevelopmentTools`: `Invoke-ScriptDeskBuild.ps1` for routine ScriptDesk compilation, `Invoke-ScriptDeskTests.ps1` for focused automated tests, and `Invoke-ScriptDeskMetrics.ps1` for source complexity measurements. Invoke them with `C:\Program Files\PowerShell\7\pwsh.exe`. Do not construct alternative routine build, test, or metric collectors.

Examples (check `$LASTEXITCODE` after each command; stop on nonzero):

```powershell
& 'C:\Program Files\PowerShell\7\pwsh.exe' -NoProfile -File 'C:\Users\rbarn\source\repos\PowerShellStudio\docs\LocalOnly_NotForGitHub\DevelopmentTools\Invoke-ScriptDeskBuild.ps1' -Target Tests
& 'C:\Program Files\PowerShell\7\pwsh.exe' -NoProfile -File 'C:\Users\rbarn\source\repos\PowerShellStudio\docs\LocalOnly_NotForGitHub\DevelopmentTools\Invoke-ScriptDeskTests.ps1' -Filter 'FullyQualifiedName~EditorColorUtilitiesTests'
& 'C:\Program Files\PowerShell\7\pwsh.exe' -NoProfile -File 'C:\Users\rbarn\source\repos\PowerShellStudio\docs\LocalOnly_NotForGitHub\DevelopmentTools\Invoke-ScriptDeskMetrics.ps1' -RelativePath 'PS7ScriptDesk.Shell\MainWindow.xaml.cs'
```

Keep verification bounded and forward-only: do not automatically retry a failed command, silently switch execution environments, or request elevation merely to obtain a passing result. Record actual exit codes, test counts, and evidence paths. Do not load SDK Roslyn assemblies into PowerShell's default assembly load context. Preserve the installed collectors and their methodology; document any future approved version change. If a runner is missing or fails, report the exact blocker; do not recreate or modify it. Any exceptional verification outside these runners requires specific justification and authorization. Existing bounded-testing and failure-stop policies below still apply. These requirements govern Codex verification only, not the owner's normal Visual Studio workflow.

#### Production PSES/DAP integration execution context

For the verified production integration filter `FullyQualifiedName~AzPsesDapProductionIntegrationTests`, Codex should directly request its supported `functions.exec_command` approval path with `sandbox_permissions="require_escalated"` whenever the test is required; do not first reproduce the known sandbox named-pipe access failure. Additional production integration test filters may be added to this approved procedure only after explicit task-specific authorization and successful verification in the approved execution context; document each verified addition in this section and the DevelopmentTools README. Until then, do not assume this exception applies to other filters. The required execution context is the same signed-in standard user outside the Codex sandbox at the normal Medium mandatory integrity level; do not request administrator elevation or switch accounts. Supply a task-specific justification, use the existing DevelopmentTools test runner and Release x64 production PSES bundle, and stop if approval is denied or the single approved run fails. Preserve the test result, counters, TRX, runner logs and production-integration JSON in the task evidence folder. This exception does not change the ordinary sandboxed procedure for builds, unit tests or metrics. See `docs\LocalOnly_NotForGitHub\DevelopmentTools\README.md` for the invocation and acceptance details.

**IFAA-REMOTE-01A-R5 verified additions (2026-12-15):** The exact filters `FullyQualifiedName~NativeClearScreenProductionIntegrationTests.NativeClearPreservesEditingAndSharedExecutionAcrossMixedCycles` (1/1, DEV-TEST_20261215_091708_065_36093d38) and `FullyQualifiedName~NativeClearWebViewProductionIntegrationTests.NativeConsoleAndRendererStaySynchronizedAcrossMixedCycles` (1/1, DEV-TEST_20261215_095248_509_4e6d6732) passed through the installed runner at normal signed-in user integrity against PowerShell 7.7.1 and staged PSES 4.7.0 patch 031. The WPF test used owner-authorized application diagnostics storage and task-local WebView2 data. These exact filters are authorized for the supported named-pipe procedure. They establish local native behavior and renderer coordination, with simulated remote viewmodel coverage. Live SSH and owner GUI acceptance remain pending.

**IFAA-PSES-01B verified addition (2026-12-02):** `FullyQualifiedName~B2PsesCanonicalDebuggerTests` passed 1/1 against the isolated customized 4.7.0 candidate through the installed DevelopmentTools runner at normal signed-in user integrity with task-local temporary storage. Its named-pipe run may use the same approval path for explicitly authorized PSES integration work, with `PS7SD_B1_PSES_ROOT` set to the intended module root and evidence retained in the task directory. This verification does not extend the exception to other filters or claim production staging/package acceptance.

**IFAA-REVIEW-02-R8 verified addition (2026-12-10):** `FullyQualifiedName~PsesStructuredExecutionInterruptTests.ProductionPsesStructuredInterruptsRecoverReadHostSecureStringSleepAndNativeChild` passed 1/1 through the installed DevelopmentTools runner at normal signed-in user integrity against owner-selected PowerShell 7.7.1 and staged customized PSES 4.7.0. The filter exercises interruption recovery for plain and secure `Read-Host`, `Start-Sleep`, and a native child. Evidence: `Codex_Work/DEV-TEST_20261210_120819_513_62d0c5df`. This filter is now included in the supported named-pipe production integration procedure; it does not certify successful interactive input echo or package/GUI acceptance.

**IFAA-REVIEW-02-R8 verified addition (2026-12-10):** `FullyQualifiedName~PsesLiveCompletionProductionIntegrationTests.StructuredTerminatingError_IsReportedFailedAndSessionRecovers` passed 1/1 through the installed DevelopmentTools runner against owner-selected PowerShell 7.7.1 and staged customized PSES 4.7.0. It confirms terminating editor-script errors report Failed and the same PSES session accepts a successful follow-up. Evidence: `Codex_Work/DEV-TEST_20261210_121413_317_21f4878e`.

**IFAA-REVIEW-02-R8 verified addition (2026-12-10):** `FullyQualifiedName~PsesLiveCompletionProductionIntegrationTests.ConsoleStateIsVisibleToAuthoritativeLiveCompletionAndPersistsAcrossExecution` passed 1/1 through the installed DevelopmentTools runner against owner-selected PowerShell 7.7.1 and staged customized PSES 4.7.0. It verifies console-created variables, objects, object mutation, an editor-created variable, and a console-defined function remain visible through live completion and editor execution. Evidence: `Codex_Work/DEV-TEST_20261210_121449_789_bc8bdb86`.

**IFAA-REVIEW-02-R8-FINAL verified additions (2026-12-11):** The exact current-candidate idle-shutdown filter `FullyQualifiedName~AzPsesDapProductionIntegrationTests.IdleShutdown_AdmitsExitAndStopsOwnedProcessWithoutFallback` passed within `DEV-TEST_20261211_075714_476_e5bd7357`; the enclosing class was 3/4 and the remaining debugger-preservation test passed isolated 1/1 at `DEV-TEST_20261211_080009_688_1f60442c`. `FullyQualifiedName~PsesStructuredExecutionInterruptTests.ProductionPsesDirectPromptCancellationStopsOrdinaryAndSecureReadHost` passed 1/1 at `DEV-TEST_20261211_075615_126_608f4e3d`; `FullyQualifiedName~PsesStructuredExecutionInterruptTests.ProductionPsesStructuredInterruptsRecoverReadHostSecureStringSleepAndNativeChild` passed 1/1 at `DEV-TEST_20261211_080525_130_0b8a59d7`. `FullyQualifiedName~PsesLiveCompletionProductionIntegrationTests.StructuredTerminatingError_IsReportedFailedAndSessionRecovers|FullyQualifiedName~PsesLiveCompletionProductionIntegrationTests.ConsoleStateIsVisibleToAuthoritativeLiveCompletionAndPersistsAcrossExecution` passed 2/2 at `DEV-TEST_20261211_081611_878_a3563412`. All used the supported DevelopmentTools runner at normal signed-in user integrity with the final Release x64 PSES bundle and owner-selected PowerShell 7.7.1. These specific filters are authorized for this assignment and do not certify package/GUI acceptance.

**IFAA-PROFILE-01 verified additions (2026-12-11):** The following exact filters passed through the installed DevelopmentTools test runner at normal signed-in user integrity using the verified staged Release x64 PSES 4.7.0 bundle and owner-selected PowerShell 7.7.1: `FullyQualifiedName~PowerShellProfilesProductionIntegrationTests.NativeProfilesLoadInOrderOnceAndDotSourceInTheSameSession` (1/1; native path, default-off behavior, native load order, function/alias/parameter/custom-argument completion, Run File/Run Selection shared state, debugger Step Into of a profile function, same-session dot-source, and next generation; evidence `Codex_Work/DEV-TEST_20261211_185309_153_0c4806c4`); `FullyQualifiedName~PowerShellProfilesProductionIntegrationTests.NativeRemoteSignedPolicyBlocksAnUntrustedCurrentHostProfile` (1/1; task-local Zone.Identifier fixture, actual RemoteSigned behavior; evidence `DEV-TEST_20261211_185413_796_16a3c2c5`); and `FullyQualifiedName~PowerShellProfilesProductionIntegrationTests.ProfileFreeRestartSuppressesOnlyOneGeneration` (1/1; preference/file preserved, one suppressed generation, normal loading resumed; evidence `DEV-TEST_20261211_185443_328_108ac179`). These filters are authorized for the supported named-pipe production procedure. They do not establish Group Policy or signed-profile cases, owner GUI behavior, installed-package acceptance, or runtime-switch coverage.

For the DEV-ENV-BUILD-03 result schema, inspect `result.json` and its `Classification`, `ExitCode`, and `CallerExitCode` alongside the captured logs. `Prepared`, `Running`, and `Terminating` are interim states, not PASS or FAIL. If the command interface yields before completion, wait on that invocation and inspect the same evidence directory; do not infer a failed build from an initially empty binary log. See `DevelopmentTools\README.md` for failure and timeout interpretation.

**IFAA-PROFILE-01 final-candidate verified additions (2026-12-12):** At normal signed-in user integrity using the supported DevelopmentTools runner, verified PSES 4.7.0 candidate source tree `51dab78c1cd8bffe1ff9c068d8aea435331140edbb0087cb56f3e92dc7895519`, PSES core/bridge assembly SHA-256 `D58920AE3EFB1FD8BD24792B4C772C5CEA06108B06EA2C7AF946E44FBD2078CB`, and owner-selected PowerShell 7.7.1, these exact filters passed: `FullyQualifiedName~PowerShellProfilesProductionIntegrationTests.NativeProfilesLoadInOrderOnceAndDotSourceInTheSameSession` (1/1; four native profile scopes/path properties/order/precedence, shared profile state, Run File/Run Selection, same-session dot-source, saved-file no-reload, one debugger cycle, custom prompt/PSReadLine/readiness; `DEV-TEST_20261212_013147_279_4cbde988`, using task-local bit-for-bit PowerShell copy and candidate PSES root); the same filter with task-local Unicode/spaced `USERPROFILE` (1/1; `DEV-TEST_20261212_011708_418_ba3631cb`); `FullyQualifiedName~PowerShellProfilesProductionIntegrationTests.NativeRemoteSignedPolicyBlocksAnUntrustedCurrentHostProfile|FullyQualifiedName~PowerShellProfilesProductionIntegrationTests.ProfileFreeRecoveryCancelsHangingProfileStartupAndStartsExactlyOneReplacement|FullyQualifiedName~PowerShellProfilesProductionIntegrationTests.ProfileFreeRestartSuppressesOnlyOneGeneration` (3/3; `DEV-TEST_20261212_003511_470_f0c719a6`); `FullyQualifiedName~PsesStructuredExecutionInterruptTests.ProductionPsesStructuredInterruptsRecoverReadHostSecureStringSleepAndNativeChild|FullyQualifiedName~PsesStructuredExecutionInterruptTests.ProductionPsesDirectPromptCancellationStopsOrdinaryAndSecureReadHost` (2/2; task-local app-data and R3 sentinel paths; `DEV-TEST_20261212_003325_387_7cac64a9`); and `FullyQualifiedName~PsesLiveCompletionProductionIntegrationTests.StructuredTerminatingError_IsReportedFailedAndSessionRecovers|FullyQualifiedName~PsesLiveCompletionProductionIntegrationTests.ConsoleStateIsVisibleToAuthoritativeLiveCompletionAndPersistsAcrossExecution` (2/2; task-local app-data; `DEV-TEST_20261212_003416_443_76c0301b`). A separate five-cycle debugger extension failed before its first DAP pipe connection (`DEV-TEST_20261212_010610_747_d2518ea8`, `DEV-TEST_20261212_012934_647_d45bafb4`) and does not extend the verified coverage. These exact filters do not authorize Restricted-policy startup or fixed-path DAP diagnostic filters, and do not certify installed-package or GUI acceptance. The Restricted-policy filter timed out before `StartSessionAsync` returned and remains unverified; fixed-path production diagnostic tests remain subject to external-storage authorization.

**IFAA-REMOTE-01B-02-R7 verified addition (2026-12-17):** `FullyQualifiedName~RemoteFilesystemPropertiesProductionIntegrationTests.NativePropertiesReadApplyReadBackAndRejectStaleIdentity` passed 1/1 through the installed DevelopmentTools runner at normal signed-in user integrity against the promoted Release x64 PSES 4.7.0.0 patch-037 runtime and PowerShell 7.7.1. Evidence: `Codex_Work/DEV-TEST_20261217_070527_610_7d9a3053`. It covers Windows native property retrieval, apply/read-back and stale identity rejection on a task-local fixture. This exact filter is authorized for the supported named-pipe procedure; no other filter is implied. It does not establish owner WPF GUI or installed-package acceptance.

1. Review changed files for accidental edits; build the smallest appropriate affected target. Use a solution-wide build only when warranted.
2. Run focused tests relevant to the change. Prefer existing **bounded production-service acceptance runners** for console/session behavior; avoid unnecessary new harnesses and duplicate suites.
3. For VSTest/testhost or MSBuild infrastructure stalls, record the exact failure, perform **at most one** targeted diagnostic if justified, then stop that route and report the blocker. Do not repeatedly retry, weaken tests, or present a workaround as a platform repair.
4. Re-run only the failing or directly affected checks after a concrete fix; reserve broad regression for requested or high-risk changes.
A focused rerun is permitted after an explicitly authorized correction to a demonstrated implementation or test-environment failure, limited to the affected check. Repeated unchanged execution, unrestricted retries, and speculative diagnostic loops remain prohibited. This standing clarification does not grant assignment-specific approval for any verification run.
5. State precise coverage: source inspection, compilation, synthetic/unit test, live production-service test, and **owner-operated WPF GUI UAT are different levels**. Do not claim GUI acceptance from service-level results or use GUI automation.
6. Check newly introduced warnings and state which acceptance criteria passed, failed, or remain unverified. A successful build alone does not prove runtime behavior.

### Risk-based owner UAT

- Pure utility extraction may need no separate GUI UAT when independent review and automated coverage are sufficient.
- Ordinary implementation assignments should present one to three consolidated owner UAT scenarios simultaneously.
- Avoid repeating behavior already adequately covered by automated tests. Expand manual testing only for identified material risks or explicit acceptance requirements.
- Isolate and retest failing behavior without repeating unrelated scenarios that passed.
- Preserve comprehensive milestone and final regression requirements.
- Record actual outcomes. Waived or unexecuted tests are not PASS.

For interactive terminal changes, check Run/Interrupt restoration **without an extra Enter**, prompt/cursor placement, echoed input and Backspace for `Read-Host`, native input/output, and continuity of the shared session. For async/lifecycle changes, test relevant cancellation, repeat, failure/recovery, shutdown, and UI-thread cases.

## 8. Documentation, evidence, and file placement

- Read only pertinent, existing guidance: this file, directly affected source/tests, applicable current roadmap, and latest relevant task evidence when available. Search symbols/callers before opening large files. Do not repeatedly summarize project history.
- Update documentation only when the change affects documented architecture, build/release, diagnostics, workflows, or developer instructions. Do not create missing historical documents as placeholders.
- **Never place task reports, logs, temporary test sessions, captures, or evidence in the repository root.** Put task-local artifacts in one unique subfolder under:

  `C:\Users\rbarn\source\repos\PowerShellStudio\docs\LocalOnly_NotForGitHub\Codex_Work\<TASK-ID>_<yyyyMMdd_HHmmss>`

- Keep production changes and checked-in tests within their normal project directories. Keep user data, private logs, secrets, and large evidence out of public source exports.
- Generate only evidence needed to substantiate the task. A brief ordinary fix requires a concise final response, **not** a mandatory report file. For architecture migrations, investigations, regressions, or tasks requesting evidence, prefer one consolidated `FINAL_REPORT.md` in the private task folder, plus only indispensable raw outputs.

### Mandatory SOW snapshots and deliverable validation

- The authoritative IFAA SOW is `C:\Users\rbarn\source\repos\PowerShellStudio\docs\LocalOnly_NotForGitHub\PS7ScriptDesk_IFAA_SOW.md`. Use the separately designated authoritative EXPORT SOW for export assignments; do not overwrite or merge the two workstreams.
- For every assignment authorized to modify a SOW, preserve the exact original bytes as `SOW_BEFORE.md` before the first edit and the final bytes as `SOW_AFTER.md` after the last edit, in the assignment evidence directory. Record both SHA-256 hashes, starting and ending revision numbers, and the reason for the revision. Include both snapshots in `FINAL_REPORT.zip`; never overwrite historical snapshots. If an assignment has already begun and the original snapshot is missing, report that limitation rather than fabricate it.
- Before reporting completion, verify that every required deliverable exists at its resolved absolute path within the authorized assignment directory, that archives contain the intended current assignment evidence, and that file and archive hashes match the reported values. Correct internal report references to the authoritative paths.
- When review archives are required, place `FINAL_REPORT.zip`, `SOURCE_REVIEW.zip` and `ARCHIVE_SHA256.txt` in the same authorized assignment directory. Provide their exact absolute paths in the final response. Never export them to session-default output folders for presentation.
- Report any unauthorized writes or routing deviations, including the actual affected paths. Recover misplaced deliverables into the authorized directory and verify integrity when authorized; do not delete external originals without explicit owner approval. Do not report administrative completion until required evidence is correctly located and verified. This does not require unnecessary archives for ordinary fixes that do not request them.

## 9. Efficient execution and final response

Keep tool use and context proportional to the question: targeted searches, bounded tests, one coherent implementation, no repeated large suites, no redundant reports. Ask questions only when a consequential decision cannot be resolved from source, evidence, or the task's scope. Do not interrupt work to request information already available.

The final response should briefly identify:

- Mode and what changed (exact file paths, or **none** for read-only tasks).
- Acceptance criteria and **actual** build/test commands with outcomes, including unrun checks.
- Diagnostics updated/not changed, with reason (as specified above).
- Remaining risks and any specific owner GUI UAT needed.

Do not paste full source files or declare completion when material acceptance remains unverified. Report partial completion candidly.

## 10. Permanent modular feature development and anti-bloat governance

These requirements apply to all future substantial feature work, not only the current Commands, Snippets, Function Builder, or ISESteroids roadmap. They supplement the product, architecture, bounded verification, and approval rules above.

### Central orchestration boundaries

- Do not place substantive new feature implementation in `MainWindow.xaml.cs`, `MainWindowViewModel.cs`, `App.xaml.cs`, or another already oversized central orchestration class.
- `MainWindow.xaml` must not accumulate complete feature-specific UI implementations that belong in dedicated controls.
- Central-file edits are limited to approved feature hosting/composition, menu and command registration, binding integration, thin event delegation, and necessary lifecycle wiring. The implementation specification must identify every permitted central-file change before coding.
- Feature logic, feature-specific persistence, command generation, snippet parsing, placeholder management, metadata processing, and validation belong in cohesive feature components outside main-window classes.

### Independent feature ownership

Each substantial feature must own cohesive presentation components, feature state, application logic, validation, resource lifecycle, persistence where applicable, cancellation/asynchronous operations, and focused behavioral tests. Use feature-specific directories within appropriate existing projects. Potential organization includes `Shell/Features/CommandsAddOn`, `Shell/Features/Snippets`, and `Shell/Features/FunctionBuilder`; place application and PowerShell components in existing projects according to actual responsibility and dependency direction. These names are proposals, not authorization to add unnecessary layers or assemblies.

### No cosmetic decomposition

Do not hide MainWindow responsibilities in partial-class files, move oversized methods without improving responsibility ownership, create gratuitous interfaces or wrappers, duplicate existing infrastructure, introduce new frameworks or dependency-injection systems without authorization, create circular dependencies, add assemblies merely to claim modularity, or reintroduce retired legacy infrastructure. Modularity must improve actual cohesion, ownership, discoverability, or testability.

### Complexity guidelines

Apply these review guidelines to all newly implemented features:

| Metric | Preferred | Mandatory review threshold |
|---|---:|---:|
| Physical source file length | Under 500 | Over 1,000 |
| Aggregate class length | Under 300 | Over 750 |
| Method length | Under 50 | Over 100 |
| Cyclomatic complexity | 10 or less | Over 20 |
| Method parameter count | 5 or fewer | Over 8 |



These are engineering review guidelines, not arbitrary hard caps. Every new threshold exceedance requires technical justification and independent review. An existing oversized class is not authorized to grow merely because it already exceeds a threshold.

### Required before-and-after feature metrics

For every substantial feature assignment, report central-file physical and nonblank line changes; central-class method and field changes; new feature file and class sizes; new method complexity; aggregate partial-class metrics; changed production dependencies; new or changed project references; new threshold exceedances; state ownership and lifecycle boundaries; and the reason for every central-file addition. Use the authoritative `DevelopmentTools\Invoke-ScriptDeskMetrics.ps1` runner. Features naturally add source; the objective is controlled, justified growth, not artificial reduction of total repository size.

### Mandatory architectural review gate

Before implementing a substantial feature:

1. Codex performs bounded, read-only source and dependency investigation only as explicitly assigned, supplying evidence ChatGPT cannot directly obtain.
2. Codex supplies existing contracts, integration points, and relevant evidence.
3. ChatGPT determines the implementation design and approved boundaries.
4. Codex implements only the authorized design and completes focused verification and complexity comparison.
5. ChatGPT independently reviews the implementation and architectural compliance.
6. The owner performs risk-based UAT and approves acceptance.
7. The owner establishes the GitHub Desktop baseline.

If the proposed implementation cannot satisfy these modularity requirements, stop for an architectural decision. Do not silently expand the allowed central-file scope.

## 11. Repository hygiene and local-only development material

- Keep temporary development folders, generated compiler/build outputs, and unnecessary historical source copies out of repository-root and public production-source locations. Do not add unauthorized root files or directories.
- Keep all Codex task evidence under `docs\LocalOnly_NotForGitHub\Codex_Work\<TASK-ID>_<yyyyMMdd_HHmmss>`. Use approved ignored locations for temporary engineering work; preserve useful historical evidence under `docs\LocalOnly_NotForGitHub\RepositoryArchive\` with original relative paths when relocation is needed.
- Before relocating or removing any path, verify current build, runtime, packaging, test, documentation, and tool dependencies. Preserve legitimate source, required runtime staging, private packages, application resources, licenses, and accepted feature content.
- Do not alter `.gitignore` without owner authorization. Codex performs no Git operations; the owner controls Git and index cleanup.
- Keep development components cohesive, avoid unnecessary architectural bloat, and do not introduce a repository-management framework for hygiene work.



**IFAA-PROFILE-01-R1 verified addition (2026-12-12):** The owner explicitly authorized `FullyQualifiedName~PowerShellProfilesProductionIntegrationTests.NativeRestrictedPolicyBlocksAutomaticAndManualProfileInvocation` in both profile-autoload modes and authorized task-local DeveloperDiagnostics storage. This exact filter passed 1/1 with profiles disabled (`DEV-TEST_20261212_092107_241_c9d15f0a`) and enabled (`DEV-TEST_20261212_092147_748_fd72fdc7`) at normal signed-in user integrity against the task candidate PSES 4.7.0 source tree SHA-256 `fb8c3b09e30f8475879a4b375515bcb0e92e0a5d3fee1b9292e98baecfcda814`, Core/bridge SHA-256 `67E8E18B9EFEA0D01D10D01282FB1FAEA480F62E6A2E103BD537FDE085C2EE42`, and owner-selected PowerShell 7.7.1. It verified startup, native `Restricted` policy, automatic-profile blocking, manual dot-source blocking, and clean shutdown in both modes. The source correction preloads trusted `Microsoft.PowerShell.Security` during PSES bootstrap before native policy restoration; see R1 trace evidence. This addition authorizes only this exact filter and mode pair. It does not certify AllSigned/signed-profile, Group Policy, installed-package, or GUI acceptance.

**IFAA-PROFILE-01-R2 verified additions (2026-12-12):** At normal signed-in user integrity through `Invoke-ScriptDeskTests.ps1`, against final staged customized PSES 4.7.0 source tree SHA-256 `c0f6573fe927b3433ba8a78c93f4faa9387ea308c80747fd1ef8a36c395708f5`, Core SHA-256 `854C88F3E24D1ED9FC716A8823E7DA7537BBA7BF1D58E61D62D1D968A05C2018`, and PowerShell 7.7.1, these explicitly authorized filters passed:

- `FullyQualifiedName~AzPsesDapProductionIntegrationTests.AuthoritativePsesSession_PreservesMigratedDebuggerBehaviorAcrossDap` passed 1/1 with profiles disabled (`DEV-TEST_20261212_165921_861_05362e9b`) and enabled (`DEV-TEST_20261212_170027_435_3044fcce`). Each run completed five debugger cycles with one stable process ID and generation, coordinated interruption and exact follow-up command integrity/output, structured interruption, Run File/Run Selection recovery, persistent session state, profile load counter preservation and graceful shutdown.
- `FullyQualifiedName~AzPsesDapProductionIntegrationTests.SameFileBreakpoint_StopRunDebugAgainAndNaturalRun_PreservesAuthoritativeSession` passed 1/1 (`DEV-TEST_20261212_165812_261_c515b423`).
- `FullyQualifiedName~PowerShellProfilesProductionIntegrationTests.NativeSecureReadHostProfileReceivesInputBeforeReadinessWithoutDisclosure` passed 1/1 after fixture-helper refactoring (`DEV-TEST_20261212_174654_772_0de170b6`) using a disposable synthetic credential; the evidence contains only boolean verification and no secret.
- `FullyQualifiedName~PowerShellProfilesProductionIntegrationTests.NativeSecureProfileStartupCancellationRecoversWithProfileFreeGeneration` passed 1/1 (`DEV-TEST_20261212_173950_928_cfd31265`), preserving the saved preference and recovering into a usable profile-free generation.
- `FullyQualifiedName~PowerShellProfilesProductionIntegrationTests.NativeAllSignedPolicyBlocksUnsignedProfilesAndProcessScopeTakesPrecedence` passed 1/1 (`DEV-TEST_20261212_171226_248_bfeaf08a`) with process-scoped AllSigned, unsigned task-local profiles, and no machine/user policy or trust changes.
- `FullyQualifiedName~AzPsesDapProductionIntegrationTests.IdleShutdown_AdmitsExitAndStopsOwnedProcessWithoutFallback` passed 1/1 (`DEV-TEST_20261212_173157_087_f4fe0689`); task-local shutdown trace confirms native key-read cancellation, ordered PSES teardown and no fallback.
- `FullyQualifiedName~PsesStructuredExecutionInterruptTests.ProductionPsesStructuredInterruptsRecoverReadHostSecureStringSleepAndNativeChild`, `FullyQualifiedName~PsesLiveCompletionProductionIntegrationTests.StructuredTerminatingError_IsReportedFailedAndSessionRecovers`, and `FullyQualifiedName~PsesLiveCompletionProductionIntegrationTests.ConsoleStateIsVisibleToAuthoritativeLiveCompletionAndPersistsAcrossExecution` passed within 3/3 (`DEV-TEST_20261212_170302_040_374ce957`). `FullyQualifiedName~PsesStructuredExecutionInterruptTests.ProductionPsesDirectPromptCancellationStopsOrdinaryAndSecureReadHost` passed 1/1 (`DEV-TEST_20261212_170421_839_25d1a77c`) after correcting its task-local evidence path from a directory to a file.
- Native profile load/order, RemoteSigned, profile-free recovery/restart, and ordinary pre-readiness profile input passed 5/5 (`DEV-TEST_20261212_171632_582_91dcb24d`). Exact filters: `PowerShellProfilesProductionIntegrationTests.NativeProfilesLoadInOrderOnceAndDotSourceInTheSameSession`, `NativeRemoteSignedPolicyBlocksAnUntrustedCurrentHostProfile`, `ProfileFreeRecoveryCancelsHangingProfileStartupAndStartsExactlyOneReplacement`, `ProfileFreeRestartSuppressesOnlyOneGeneration`, and `NativeInteractiveReadHostProfileCanReceiveInputBeforeStartupCompletes`.

These additions authorize only the exact filters and modes named above. They do not certify signed-profile or enforced Group Policy behavior, WPF GUI, installed-package acceptance, Clear Console WPF routing, metadata GUI actions, or owner UAT.


**IFAA-REMOTE-01A-R2 verified addition (2026-12-14):** `FullyQualifiedName~ExperimentalRunSelectionPsesIntegrationTests.DirectRunSelection_DotSourcesIntoSharedPsesSessionAndPreservesRequestIdentity` passed 1/1 through the installed DevelopmentTools runner at normal signed-in user integrity using the verified staged Release x64 PSES 4.7.0 runtime (maintained source tree `ce31f38ec02b7edcf667e3f6c79ceced87936ced0ccfbdb3c41b61ab3758d650`, Core/bridge SHA-256 `5597C2D3195FE7EF4152AF54E8404A07AFC1AC2EA2980DAC4AE992CC3CBFE923`) and owner-selected PowerShell 7.7.1; evidence: `DEV-TEST_20261214_163644_975_9958c451` (1 passed, 1 failed in the same run; the Run File filter failed its output assertion and is not added). This exact Run Selection filter is authorized for the named-pipe production procedure. It does not establish remote-runspace behavior, owner GUI acceptance, or successful editor-initiated Run File.
