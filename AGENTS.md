# PS7 ScriptDesk — Codex Repository Instructions

## 0. Assignment control — read first

**Complete the authorized outcome, not just the next checkpoint. No substitution, scope drift, assumed completion or alternate workspace.** Owner-approved scope controls; historical evidence does not authorize new scope. Preserve all security, containment, architectural and explicit approval gates. Stop only the affected route when a gate fails; continue safe independent authorized work.

### A — Workspace and contract

Before investigation beyond preflight, edits, builds or tests, verify Section 2's physical repository, actual command working directory, reparse-point targets, root instructions, solution, authoritative SOW, applicable DevelopmentTools and specified source anchors. Record resolved paths, SHA-256 of instructions/solution/SOW, SOW header/ledger revision, required checkpoint and task-local write probe. For tracked assignments create `PROGRESS.md`: ID/mode, objective, authorized scope/invariants, baseline, required procedures, acceptance criteria, dependencies, deliverables and stop conditions. Retain the full approved contract or its exact on-disk reference. Small tasks apply proportionately; preflight-only work stops at preflight.

Create missing authorized task-specific directories/records yourself after verifying the existing repository and `Codex_Work` boundary. Missing optional history is not a blocker. If a mandatory prerequisite remains unavailable, record exact path/command/error and owner action; never substitute a tree or fabricate evidence.

### B — Autonomous engineering continuation

In implement/fix and authorized review-and-repair modes, Codex owns root-cause diagnosis, implementation, corrective iterations and verification through completion, including additional demonstrated defects in the approved subsystem and directly affected integration boundaries. ChatGPT owns independent architecture/design/review; the owner controls scope and acceptance. Read-only and diagnostic-only tasks do not authorize production repairs, patch updates or runtime replacement.

On an engineering failure: record evidence and affected criteria; distinguish production, test and environment causes; diagnose; make the smallest complete authorized correction; rerun failed or invalidated checks after a concrete fix or verified prerequisite change; continue remaining work. No supplemental prompt for routine in-scope issues. No arbitrary corrective iteration cap, unchanged retries, speculative loops, weakened assertions, silent substitution or security/approval bypass. Section 7's infrastructure and named-pipe limits apply to the affected execution route, not independent work. Record any required architectural decision or expanded authority; continue independent work without guessing. No unrelated features.

**Preservation of accepted functionality — mandatory regression invariant.** Do not remove, disable, hide, narrow or degrade previously accepted capabilities to resolve defects or obtain passing tests. Preserve supported behavior, not unsafe implementation details; investigate native APIs, utilities and established implementations first. Temporary fail-closed restrictions are permitted in isolated development candidates for safety, but are unresolved work, not a completed correction. Restore and verify the affected capability before completion or promotion unless the owner explicitly approves a permanent scope change. If a genuine external blocker prevents safe restoration, report the restriction as outstanding and keep the affected candidate unaccepted. Never re-enable unsafe behavior merely to pass a test.

### C — Identity and promotion

Verify required source/runtime/build identity at the actual execution boundary: resolved paths, versions, hashes, configuration and runtime selection. Maintained/reconstructed source, candidate, staged dependencies, build output, package and loaded runtime are distinct; a version is not provenance. On discrepancy gate dependent tests, diagnose and resolve within authority; never silently substitute. Candidate generation, staging and runtime replacement require applicable explicit authorization. If promotion is conditionally authorized, satisfy every stated gate and rollback requirement, promote, reconcile deployed identities and run required post-promotion checks. No redundant authorization after all conditions pass; no inferred promotion authority. Continue independent work.

### D — Persistent progress and pre-termination audit

In `PROGRESS.md`, maintain criterion/finding | status | evidence/blocker | next action, plus current source/runtime identities, modified paths, build/test results, promotion/rollback state and exact resume point. Preserve the original contract. After compaction, interruption, restart or context change, reread contract/progress, reconcile identities and resume unfinished work without repeating valid results. Checkpoints enable resumption; they do not themselves relaunch Codex.

Before finalizing, reread the contract and reconcile every criterion. **If independently resolvable in-scope implementation, failed tests, incomplete fixtures, verification or documentation remain, continue.** Unavailable hardware, denied approval or a failed route blocks only dependent work. A failed synthetic fixture is not live-platform qualification pending. A plan or report is not implementation. Explicitly reconcile any disabled, hidden or narrowed accepted capability against the baseline and owner-approved scope; unresolved regressions block completion and promotion.

Stop only when: (1) all achievable authorized engineering and mandatory checks are complete or owner-waived, with only owner-controlled acceptance remaining; (2) a read-only/diagnostic/preflight task reaches its boundary; (3) all independent work is complete and remaining work requires a genuine external prerequisite (hardware, indispensable source, credentials, explicit permission, security exception or architectural decision); or (4) a hard environment/session/resource interruption prevents continuation—checkpoint if possible and disclose incomplete work.

Final matrix: criterion | PASS / FAIL / BLOCKED / NOT RUN / OWNER-WAIVED | evidence path or exact reason. Distinguish engineering complete, candidate qualification pending, promotion eligible, promoted, owner UAT pending and accepted. PARTIAL/BLOCKED/FAIL is an evidence status, not permission to stop early. Never advance a dependent stage or mark SOW acceptance without required evidence. Owner UAT requires actual owner confirmation. Section 8 governs deliverables.

## 1. Product and scope

This repository builds **PS7 ScriptDesk** (`PS7ScriptDesk` internally), a Windows 11 WPF application for editing, running, and debugging PowerShell 7.x scripts. It uses .NET 10; inspect the relevant `.csproj` for the exact target framework. Preserve the current layered architecture, packaging model, public contracts, and major dependencies unless the owner explicitly authorizes a change.

**Operating principle:** inspect current source and call paths; make the smallest *complete* change that meets the requested outcome. Always investigate and prefer supported Microsoft/PowerShell/.NET/PSES APIs, operating-system facilities, established reference implementations and existing repository abstractions before custom code. Justify necessary custom behavior; do not add dependencies without authorization. Current source and verified evidence take precedence over history or assumptions. Apply Gate A to missing prerequisites.

## 2. Ownership, safety, and repository boundaries

- **No Git commands or tooling.** Owner uses GitHub Desktop. Preserve unrelated user changes; no reset, revert, discard, broad reformat, rename or removal without authorization.
- No opportunistic refactoring, architecture rewrite, new dependencies, project/namespace/API renames or unrelated UI changes. Reuse sound existing abstractions, commands, services, styles and tests; avoid duplicate execution/state owners. Inspect current files and direct entry points before edits; report material uncertainty. Do not modify generated outputs, caches, third-party code or package artifacts unless required and authorized.
- Never expose secrets or user script contents in evidence or exports. Record unrelated pre-existing failures; do not repair outside scope or bypass gates.

### Containment and preflight

- Exclusive authorized writable task workspace: `C:\Users\rbarn\source\repos\PowerShellStudio\`. Every development command must explicitly use an actual working directory in this tree; resolve physical source/destination paths and reparse points before accessing or writing. Never escape via links or redirection.
- Evidence root: `C:\Users\rbarn\source\repos\PowerShellStudio\docs\LocalOnly_NotForGitHub\Codex_Work`. Verify the existing root and write access; autonomously create missing authorized assignment-specific parent/task directories. Use one unique `<TASK-ID>_<yyyyMMdd_HHmmss>` directory beneath the root or explicitly required task parent, or resume the existing directory. Verify physical absolute containment, including reparse points, with task-local write probe (Gate A).
- Every new assignment prompt must state the absolute evidence root; continuations may reference the existing absolute task path. All discretionary artifacts (scratch files, scripts, fixtures, logs, backups, test sessions, captures, archives, reports, exports) belong in that task directory. Set supported output/temp options accordingly. Source and ordinary builds stay in normal project locations. No root-level evidence, alternate outputs, external temporary directories, Desktop, Downloads or `C:\Users\rbarn\Documents\Codex` (including descendants).
- **Runner exception:** installed DevelopmentTools runners may create their normal unique `DEV-BUILD_*`, `DEV-TEST_*`, `DEV-METRICS_*` directories directly under `Codex_Work`. Preserve original evidence and cite exact paths. Do not modify runners to relocate output. No other workspace or external-storage permission is implied.
- Read-only external access to installed tools, dependencies and necessary diagnostics is permitted. External writes, including required tool/runtime-managed temp files, caches and `%LOCALAPPDATA%`, need explicit owner authorization unless already expressly authorized. Prefer supported repository-local settings; never change production storage merely to satisfy development containment.
- Automatically provisioned Codex session infrastructure is not authority for agent-directed external writes. Use supported workspace settings; report uncontrollable external session-storage requirements and access-denied events. Do not retry denied writes or circumvent restrictions. Never change Defender, Controlled Folder Access, antivirus exclusions, filesystem ownership/permissions or Windows security to obtain access. No elevation or outside-sandbox execution grants external write permission.
- Read applicable instructions; verify repository, task authority, actual authoritative SOW revision and required DevelopmentTools per Gate A. Subordinate instructions/session defaults cannot weaken containment. Resolve genuine conflicts with the owner. If required access remains unavailable, gate affected work, report exact path/error/owner action; never redirect or seek broad permission merely to use an alternate destination.

### Maintained source and retirement

All maintained ScriptDesk/custom PSES source stays in this repository. Sole external maintained-source exception: private AvalonEdit at `C:\Users\rbarn\source\repos\PrivateAvalonEdit`. After accepted replacement and explicit retirement authorization, remove retired source, binaries, exclusive tests/tools, compatibility/restoration paths and implementation recovery archives from project-owned storage. Historical records may describe retirement, not preserve retired implementations. No new retired-code storage. ChatGPT performs architecture/design/independent review; Codex implements, verifies, maintains authorized SOW; owner performs GUI acceptance and Git baselines. No dependency modernization, Git, new external source or external writes implied.

## 3. Task modes and authority

Follow the mode stated in the task. Otherwise infer from the request:

- **Investigate / audit / plan / review-only:** inspect and report; **do not modify files** or repair defects without authorization. Identify evidence, root cause versus hypothesis, affected files, risk, and observable acceptance criteria.
- **Implement / fix:** inspect current behavior, implement the requested end-to-end change across affected layers, and validate it. No placeholders, mock-only fixes, or TODO-only implementations.
- **Review and repair / harden:** review affected paths and acceptance criteria; fix defects covered by the approved repair scope, including demonstrated in-scope discoveries under Gate B. A request to review alone is read-only.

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

For production features exchanging application-owned paths with external processes, review the boundary and use `ExternalProcessPathContract` for packaged physical paths. Distinguish user scripts, chosen exports, installed executable/module paths and internal storage. Owner alone performs MSIX/package/bundle creation, signing, certificates/private keys, installation, installed-package UAT and Store submission. Record installed-MSIX acceptance as `TRANSFERRED TO OWNER — PENDING OWNER VERIFICATION`. Unpackaged tests/synthetic package fixtures do not prove installed acceptance; warm-cache-only verification is insufficient.

### Authoritative verification

Verify `PS7ScriptDesk.slnx`, actual projects/configuration and Windows/.NET 10/PowerShell 7 toolchain. No machine-wide tool/security changes without approval. First read `docs\LocalOnly_NotForGitHub\DevelopmentTools\README.md`. Run the installed authoritative scripts in `C:\Users\rbarn\source\repos\PowerShellStudio\docs\LocalOnly_NotForGitHub\DevelopmentTools` using `C:\Program Files\PowerShell\7\pwsh.exe`:

- `Invoke-ScriptDeskBuild.ps1` for routine compilation (e.g. `-Target Tests`).
- `Invoke-ScriptDeskTests.ps1` for focused automated tests (e.g. `-Filter 'FullyQualifiedName~EditorColorUtilitiesTests'`).
- `Invoke-ScriptDeskMetrics.ps1` for complexity (e.g. `-RelativePath 'PS7ScriptDesk.Shell\MainWindow.xaml.cs'`).

Use `-NoProfile -File` and resolved absolute script paths; check `$LASTEXITCODE`; gate dependent execution on nonzero. Verify runtime loaded by production tests separately from runner interpreter (Gate C). Do not construct alternative routine collectors, load SDK Roslyn assemblies in PowerShell's default assembly context, recreate/modify missing or failing runners without authority, silently switch environments or elevate merely to pass. Exceptional verification outside runners needs specific justification and authorization. Preserve collector methodology and document approved version changes. Rules govern Codex, not owner Visual Studio workflow.

For DEV-ENV-BUILD-03 inspect `result.json` (`Classification`, `ExitCode`, `CallerExitCode`) and logs. `Prepared`, `Running`, `Terminating` are interim states; if command yields, continue observing that invocation/evidence directory until terminal result. Empty early logs are not failure. Follow README for failure/timeout interpretation.

### Production PSES/DAP named-pipe procedure

For verified `FullyQualifiedName~AzPsesDapProductionIntegrationTests`, directly request supported `functions.exec_command` approval with `sandbox_permissions="require_escalated"` when required, not the known failing sandbox attempt. For other filters consult **`docs/LocalOnly_NotForGitHub/DevelopmentTools/Codex_Production_Integration_Registry.md`** only when needed. Preserve exact filter/mode/task/storage restrictions; additional filters require explicit task-specific authorization and successful verification before adding records to registry and DevelopmentTools README. If registry unavailable, do not infer other filter permissions.

Use same signed-in standard user outside sandbox at normal Medium integrity, not administrator or another account. Provide task-specific justification; use installed test runner and intended Release x64 PSES bundle (isolated candidate only as specifically authorized). Stop affected route on denied approval or failure of single approved run. Diagnose/repair independently; focused rerun after concrete correction requires applicable fresh approval, never reuse denied/single-run authority. Retain results, counters, TRX, runner logs and production-integration JSON in task evidence. No exception for ordinary builds, unit tests or metrics. Follow README invocation and acceptance details.

**IFAA-REMOTE-02-R1 task-specific production filters (2026-12-17):** The exact combined filter `FullyQualifiedName~RemoteFilesystemPropertiesProductionIntegrationTests.NativePathRelationUsesFilesystemObjectAncestry|FullyQualifiedName~RemoteFilesystemPropertiesProductionIntegrationTests.NativeHiddenItemsRemainVisibleAndUsableAcrossFilesystemOperations|FullyQualifiedName~RemoteFilesystemPropertiesProductionIntegrationTests.FailedCopyPreservesPartialArtifactAndReportsOutcome` passed 3/3 at normal signed-in standard-user integrity using the installed runner and reconciled task-local candidate Core `692F43CA8C3BBC2BBD086D750BC007FADCA0D91828CB710ED82B293967092EC7`; evidence `docs/LocalOnly_NotForGitHub/Codex_Work/DEV-TEST_20261217_125157_550_f9cf542e`. This is a task-specific record and does not extend authorization beyond these exact filters and assignment conditions; live Linux/macOS behavior and owner acceptance remain pending.

**IFAA-REMOTE-02-R2 current-candidate production filters (2026-12-17):** The same exact combined filter passed 3/3 at normal signed-in standard-user integrity through the installed test runner against PSES candidate Core `A45820F7AF6AA931303ADB5CFF76D26E3738340AEE70D62E29FFF40524C75BF4`; evidence `docs/LocalOnly_NotForGitHub/Codex_Work/DEV-TEST_20261217_133559_604_e44795a5`. This confirms current-candidate Windows ancestry, hidden-item workflows and partial-Copy destination re-protection. It does not establish Linux/macOS Copy or owner GUI acceptance.

### Test discipline

1. Review accidental edits, build smallest appropriate target; solution-wide only if warranted. Run focused relevant tests, prefer existing bounded production-service acceptance runners, avoid duplicate suites/harnesses.
2. For unchanged VSTest/testhost or MSBuild infrastructure stalls, record exact failure, perform at most one targeted diagnostic if justified, stop that stalled route. A materially corrected prerequisite may permit a new focused run subject to approvals. Continue independent work; no repeated unchanged retries, weakened tests or workaround misrepresented as repair.
3. After concrete authorized correction, rerun failed/directly affected checks only; broad regression for requested/high-risk changes. For affected accepted capabilities, verify successful supported operations as well as rejection/failure paths; do not treat tests of a disabled capability as regression acceptance. No separate owner prompt for ordinary in-scope correction. Runner, storage, identity and execution approvals still apply.
4. Record commands, exit codes, test counts, warnings, evidence paths and acceptance results. Distinguish source, compilation, synthetic/unit, live production-service, owner WPF GUI and installed package coverage. No GUI automation or GUI acceptance claim from service tests. Build alone does not prove behavior.

### Risk-based owner UAT

Pure extraction may need no separate GUI UAT if independent review/automation suffice. Ordinary implementation: present one to three consolidated owner scenarios simultaneously; expand for material risks/explicit criteria. Retest failures without repeating unrelated passed cases. Preserve comprehensive milestone/final regression requirements; unrun/waived tests are not PASS.

Interactive terminal changes: test Run/Interrupt recovery without extra Enter, prompt/cursor, echoed input/Backspace for `Read-Host`, native I/O and shared-session continuity. Async/lifecycle: cancellation, repeats, failure/recovery, shutdown and UI-thread cases.

## 8. Documentation, evidence, and file placement

Read only pertinent guidance, affected source/tests, applicable roadmap and latest relevant task evidence. Search symbols/callers before large files; avoid repeated history. Update docs only for affected architecture, build/release, diagnostics, workflows or instructions. No invented missing history. Use Section 2 task directory for all private evidence; production changes and maintained tests in normal project locations. No user data, secrets, private logs or large evidence in public exports. Ordinary small fix: concise final response, no mandatory report file. Tracked migration/investigation/regression or requested evidence: one consolidated `FINAL_REPORT.md` plus indispensable raw evidence.

Authoritative IFAA SOW: `C:\Users\rbarn\source\repos\PowerShellStudio\docs\LocalOnly_NotForGitHub\PS7ScriptDesk_IFAA_SOW.md`. Use separately designated EXPORT SOW for export tasks; never merge. Before any authorized SOW edit, retain exact original bytes as `SOW_BEFORE.md`; after last edit retain `SOW_AFTER.md`; record SHA-256, initial/final revisions and reason. Include both in required `FINAL_REPORT.zip`; never overwrite history or fabricate missing before snapshot. Verify final header and ledger agree.

Verify required deliverables exist at resolved authorized paths and contain current intended evidence; fix references and reconcile hashes. Build review archives from current authoritative source, maintained patches, tests, final candidate inventories and relevant evidence, not stale copies from earlier checkpoints. Reopen each archive and hash its actual identity-bearing entries against the final source/runtime identity records; verify that included tests and results correspond to the claimed candidate, distinguishing prior evidence. Regenerate and recheck any mismatched archive before delivery. Required review archives: `FINAL_REPORT.zip`, `SOURCE_REVIEW.zip` as specified, and `ARCHIVE_SHA256.txt` in the same task directory. Finalize/verify content before hashing; separate external hash file, never embed own final hash or modify archive after hashing. Give exact absolute paths. No convenience external copies. Report unauthorized writes/routing deviations and paths; recover misplaced artifacts into authorized location and verify if authorized, never delete external originals without permission. No administrative completion before required routing/evidence is verified.

## 9. Efficient execution and final response

Keep tool use and context proportional to the question: targeted searches, bounded tests, one coherent implementation, no repeated large suites, no redundant reports. Ask questions only when a consequential decision cannot be resolved from source, evidence, or the task's scope. Do not interrupt work to request information already available.

### Concise assignment contract

Future prompts should state only task-specific information: ID/mode, objective, authorized scope and exclusions, source anchors/baseline if material, required behavior and measurable acceptance, task-specific procedures/approvals, evidence root or resume path, and deliverables/handoff. Incorporate standing instructions by reference (`Follow root AGENTS.md`). Do not restate universal safety, tooling, reporting or continuation rules. If a detailed audit/design is already supplied in an authorized file, reference its exact path and finding IDs instead of duplicating it. Reconcile all criteria; compactness must not omit necessary requirements. Use one cohesive assignment rather than serial micro-repair prompts.

The final response should briefly identify:

- Mode and what changed (exact file paths, or **none** for read-only tasks).
- Acceptance criteria and **actual** build/test commands with outcomes, including unrun checks.
- Diagnostics updated/not changed, with reason (as specified above).
- Remaining risks and any specific owner GUI UAT needed.

Do not paste full source files or repeat the assignment. Apply Gate D before finalizing; report genuine remaining limitations candidly, not as an excuse to leave ordinary engineering unfinished.

## 10. Permanent modular feature development and anti-bloat governance

All substantial features must use cohesive ownership, not enlarge central orchestration. Before coding, specify each permitted change to `MainWindow.xaml.cs`, `MainWindowViewModel.cs`, `App.xaml.cs`, `MainWindow.xaml` or other oversized central files. Limit to approved hosting/composition, menu/command registration, bindings, thin delegation and necessary lifecycle wiring. Keep substantive UI/logic, persistence, command generation, parsing, placeholders, metadata and validation in feature components within appropriate existing projects. Feature owns state, presentation, application logic, validation, lifecycle, persistence, cancellation/async and tests; preserve dependency direction.

No cosmetic partial-class decomposition, moving oversized methods without improved ownership, gratuitous interfaces/wrappers, duplicate infrastructure, new frameworks/DI without approval, cycles, extra assemblies merely for modularity or retired legacy paths. Modularity must improve cohesion, ownership, discoverability or testability. Feature folders such as `Shell/Features/CommandsAddOn`, `Snippets`, `FunctionBuilder` are examples, not mandatory layers or new assemblies.

| Metric | Preferred | Mandatory review threshold |
|---|---:|---:|
| Physical source file length | Under 500 | Over 1,000 |
| Aggregate class length | Under 300 | Over 750 |
| Method length | Under 50 | Over 100 |
| Cyclomatic complexity | 10 or less | Over 20 |
| Method parameter count | 5 or fewer | Over 8 |

Guidelines, not hard caps. Every new threshold exceedance requires justification and independent review. Existing oversized classes are not authorization for growth. For substantial features report before/after central-file physical/nonblank lines; central-class methods/fields; new feature file/class sizes, method complexity, aggregate partial-class metrics, changed dependencies/project references, new threshold exceedances, state/lifecycle ownership and reason for every central addition. Use authoritative metrics runner. Aim for controlled growth, not artificial total-line reduction.

Mandatory architecture gate: Codex performs bounded read-only source/dependency investigation only as assigned, supplies contracts/integration/evidence; ChatGPT determines approved design/boundaries; Codex implements only approved design and verifies/compares complexity; ChatGPT independently reviews compliance; owner performs risk-based UAT, acceptance and GitHub Desktop baseline. If requirements cannot be satisfied, stop affected work for architectural decision; never silently expand central-file scope.

## 11. Repository hygiene and local-only development material

- Keep temporary development folders, generated compiler/build outputs, and unnecessary historical source copies out of repository-root and public production-source locations. Do not add unauthorized root files or directories.
- Keep all Codex task evidence under `docs\LocalOnly_NotForGitHub\Codex_Work\<TASK-ID>_<yyyyMMdd_HHmmss>`. Use approved ignored locations for temporary engineering work; preserve useful historical evidence under `docs\LocalOnly_NotForGitHub\RepositoryArchive\` with original relative paths when relocation is needed.
- Before relocating or removing any path, verify current build, runtime, packaging, test, documentation, and tool dependencies. Preserve legitimate source, required runtime staging, private packages, application resources, licenses, and accepted feature content.
- Do not alter `.gitignore` without owner authorization. Codex performs no Git operations; the owner controls Git and index cleanup.
- Keep development components cohesive, avoid unnecessary architectural bloat, and do not introduce a repository-management framework for hygiene work.
