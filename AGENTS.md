# PS7 ScriptDesk — Codex Repository Instructions

## 1. Product and scope

This repository builds **PS7 ScriptDesk** (`PS7ScriptDesk` internally), a Windows 11 WPF application for editing, running, and debugging PowerShell 7.x scripts. It uses .NET 10; inspect the relevant `.csproj` for the exact target framework. Preserve the current layered architecture, packaging model, public contracts, and major dependencies unless the owner explicitly authorizes a change.

**Operating principle:** inspect the current source and relevant call paths, then make the smallest *complete* change that meets the requested outcome. Current source and verified task evidence take precedence over historical reports or assumptions. Missing documentation is not a blocker: do not repeatedly search for it or invent replacements.

## 2. Ownership, safety, and repository boundaries

- **Never run Git commands or use Git tooling.** The owner performs all Git operations in GitHub Desktop.
- Preserve existing and unrelated user changes. Never reset, revert, discard, broadly reformat, rename, or remove behavior without authorization.
- Do not make opportunistic refactors, architectural rewrites, new dependency additions, project/namespace/API renames, or unrelated UI changes.
- Prefer existing abstractions, commands, services, styles, and tests when sound; avoid duplicate execution paths, state owners, and services.
- Do not modify generated outputs, caches, third-party code, or package artifacts unless explicitly required and justified.
- Before editing a file, inspect its current contents and the directly affected entry points. Report material uncertainty instead of guessing.
- Never expose secrets or user script contents in reports, diagnostics, test artifacts, or public exports.
- If an unrelated pre-existing failure is encountered, record it accurately and continue only where safe.

### Mandatory filesystem containment

- **The PS7 ScriptDesk repository is the exclusive authorized writable task workspace:** `C:\Users\rbarn\source\repos\PowerShellStudio\`. Do not create, modify, move or delete files or directories outside this boundary without explicit owner authorization.
- Open the repository as the local project and set each development command's working directory to the repository or an appropriate subdirectory. Resolve destination paths before writing; do not use junctions, symbolic links or other redirection to escape the authorized boundary.
- Keep all discretionary task artifacts, including temporary scripts, scratch files, reports, logs, captures, archives, test sessions and exported review packages, inside the unique task evidence directory specified in Section 8. Keep source and ordinary build outputs in their existing authorized project locations.
- Do not use `Documents\Codex`, Desktop, Downloads, external temporary directories or any other location outside the repository for task artifacts unless expressly authorized by the owner.
- Read-only access to installed tools, dependencies and necessary diagnostics outside the repository is permitted when relevant to the task. If an approved tool or production-runtime test necessarily writes to external runtime-managed storage (including temporary files, caches or `%LOCALAPPDATA%`), identify the required destination and obtain explicit owner authorization before running it unless that write is already explicitly authorized. Prefer supported repository-local task-specific storage settings where available; do not change production storage behavior merely to satisfy development containment.
- Distinguish agent-directed writes from automatically provisioned Codex application/session infrastructure. Use supported workspace settings to keep task work inside the repository. If the application requires external writable session storage that cannot be controlled through supported settings, report that limitation and any resulting access-denied events; do not retry blocked writes or attempt to circumvent the restriction.
- Do not change Microsoft Defender, Controlled Folder Access, antivirus exclusions, filesystem permissions, ownership or Windows security settings to obtain access. Report any required exception for the owner's decision.
- These restrictions apply equally to normal sandboxed commands and approved outside-sandbox execution. Approval to execute outside the sandbox is not authorization to write outside the repository. Stop the affected operation if the required filesystem boundary cannot be respected.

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

Any production feature that exchanges application-owned filesystem paths with an external process must review that boundary and use `ExternalProcessPathContract` for physical paths when packaged. Keep user-owned scripts, chosen export destinations, installed executable/module paths, and internal-only storage distinct. Each production release requires genuine clean MSIX installation verification of startup and initial IntelliSense metadata generation; unpackaged tests and synthetic package fixtures do not establish installed-package acceptance. Warm-cache verification alone is insufficient.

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

For the DEV-ENV-BUILD-03 result schema, inspect `result.json` and its `Classification`, `ExitCode`, and `CallerExitCode` alongside the captured logs. `Prepared`, `Running`, and `Terminating` are interim states, not PASS or FAIL. If the command interface yields before completion, wait on that invocation and inspect the same evidence directory; do not infer a failed build from an initially empty binary log. See `DevelopmentTools\README.md` for failure and timeout interpretation.

1. Review changed files for accidental edits; build the smallest appropriate affected target. Use a solution-wide build only when warranted.
2. Run focused tests relevant to the change. Prefer existing **bounded production-service acceptance runners** for console/session behavior; avoid unnecessary new harnesses and duplicate suites.
3. For VSTest/testhost or MSBuild infrastructure stalls, record the exact failure, perform **at most one** targeted diagnostic if justified, then stop that route and report the blocker. Do not repeatedly retry, weaken tests, or present a workaround as a platform repair.
4. Re-run only the failing or directly affected checks after a concrete fix; reserve broad regression for requested or high-risk changes.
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

  `C:\Users\rbarn\source\repos\PowerShellStudio\docs\LocalOnly_NotForGitHub\Codex_Work\<TASK-ID>`

- Keep production changes and checked-in tests within their normal project directories. Keep user data, private logs, secrets, and large evidence out of public source exports.
- Generate only evidence needed to substantiate the task. A brief ordinary fix requires a concise final response, **not** a mandatory report file. For architecture migrations, investigations, regressions, or tasks requesting evidence, prefer one consolidated `FINAL_REPORT.md` in the private task folder, plus only indispensable raw outputs.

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

1. Codex performs bounded, read-only source and dependency investigation.
2. Codex supplies existing contracts, integration points, and relevant evidence.
3. ChatGPT determines the implementation design and approved boundaries.
4. Codex implements only the authorized design and completes focused verification and complexity comparison.
5. ChatGPT independently reviews the implementation and architectural compliance.
6. The owner performs risk-based UAT and approves acceptance.
7. The owner establishes the GitHub Desktop baseline.

If the proposed implementation cannot satisfy these modularity requirements, stop for an architectural decision. Do not silently expand the allowed central-file scope.

## 11. Repository hygiene and local-only development material

- Keep temporary development folders, generated compiler/build outputs, and unnecessary historical source copies out of repository-root and public production-source locations. Do not add unauthorized root files or directories.
- Keep all Codex task evidence under `docs\LocalOnly_NotForGitHub\Codex_Work\<TASK-ID>`. Use approved ignored locations for temporary engineering work; preserve useful historical evidence under `docs\LocalOnly_NotForGitHub\RepositoryArchive\` with original relative paths when relocation is needed.
- Before relocating or removing any path, verify current build, runtime, packaging, test, documentation, and tool dependencies. Preserve legitimate source, required runtime staging, private packages, application resources, licenses, and accepted feature content.
- Do not alter `.gitignore` without owner authorization. Codex performs no Git operations; the owner controls Git and index cleanup.
- Keep development components cohesive, avoid unnecessary architectural bloat, and do not introduce a repository-management framework for hygiene work.
