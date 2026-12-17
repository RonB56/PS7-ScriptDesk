# PS7 ScriptDesk HEX editor

`PS7ScriptDesk.HexEditor` is a reusable Windows WPF class library containing the EncodeID byte viewer and in-place overwrite editor. It exposes `PS7ScriptDesk.HexEditor.Controls.HexEditorControl` as a `UserControl`; it is not wired into the ScriptDesk shell in this assignment.

## Architecture and hosting

- `HexEditorControl` owns the three-row character/high-nibble/low-nibble presentation, byte navigation, editing input, zoom, and the interaction with its view model.
- `RawBytePageSource` opens a short-lived asynchronous read handle for each 64 KiB page request. The component does not keep the source file open while viewing.
- `ByteEditSession` holds sparse byte changes and undo/redo transactions. `HexFileSaveService` performs same-length overwrite saves and copy-on-save-as.
- Text-aware logical rows are optional. A host may pass `HexTextLayoutOptions` after its own encoding detector has identified text, encoding name, and endianness. This library does not detect encodings or reference EncodeID or ScriptDesk services.

Minimal host usage:

```csharp
var hexEditor = new HexEditorControl();
hexEditor.DirtyStateChanged += (_, _) => SaveCommand.IsEnabled = hexEditor.CanSave;
hexEditor.OperationFailed += (_, error) => ShowOperationError(error);
container.Children.Add(hexEditor);
await hexEditor.OpenFileAsync(path);
// Host decides whether and when to save, save-as, or discard.
await hexEditor.SaveAsync();
hexEditor.CloseDocument(discardChanges: true); // use true only after the host has chosen to discard
hexEditor.Dispose();
```

`OpenFileAsync` opens in view mode. `SaveAsync` writes sparse overwrites to the opened path; `SaveAsAsync` writes a copy to another path and leaves the current document and dirty state intact. `CloseDocument()` refuses to discard dirty edits unless the host explicitly passes `discardChanges: true`. `Dispose()` also refuses to silently discard dirty edits. The host must close or save before disposing.

The only public project dependency is the .NET Windows Desktop/WPF framework. The project has no `PackageReference` and no project reference to EncodeID or another ScriptDesk layer. The assembly targets `net10.0-windows10.0.26100.0`, nullable enabled, Windows Desktop SDK. Future ScriptDesk adoption should use a normal project reference from the owning UI project and explicitly decide which host command surfaces invoke this control; production integration is outside this assignment.

## Source provenance and mapping

Extraction date: 2026-12-16. Read-only source root: `C:\Users\rbarn\source\repos\EncodeID`.

| EncodeID source | Extracted source | Purpose |
| --- | --- | --- |
| `EncodeID.Core/HexViewer.cs` | `HexViewer.cs` | Offset parsing, row presentation, hit testing, keyboard navigation, responsive layout, line layout, and 64 KiB page reads. |
| `EncodeID.Core/HexEditing.cs` | `HexEditing.cs` | File snapshot, sparse edit/undo/redo state, guarded overwrite save, and Save As copy. |
| `EncodeID/HexViewerWindow.xaml.cs` | `Controls/HexEditorControl.xaml.cs` | Existing WPF input, navigation, viewport synchronization, view/edit mode, and view model, adapted from a top-level window to a hostable control. EncodeID detection and diagnostic hooks were removed; `HexTextLayoutOptions` is the bounded replacement for the detector result. |
| `EncodeID/HexViewerWindow.xaml` | `Controls/HexEditorControl.xaml` | Existing three-row WPF presentation adapted to `UserControl`; EncodeID theme and tooltip types were replaced with local neutral resources. |

The complete dependency closure is those four files plus WPF and the .NET base libraries. No EncodeID startup, main window, detector engine, settings, scan services, storage services, third-party packages, or build outputs are required. The EncodeID repository contains `THIRD-PARTY-NOTICES.txt` but no license file or source-specific license declaration was found during this extraction. No third-party source or package was copied. The owner should retain the assignment authorization and confirm ownership/transfer rights for the EncodeID source before external publication.

## Retained behavior and limits

Retained: paged byte display, 64-bit offsets, printable ASCII/dot character view, high and low nibble rows, character and nibble overwrite editing, selection, keyboard and mouse navigation, edit/view modes, Ctrl+Z/Ctrl+Y, offset/line navigation, zoom, dirty tracking, same-length save, Save As copy, external-file-change checks, and text-aware logical rows when host hints are supplied.

The inspected implementation contains no search, clipboard copy/paste, insert/delete editing, or binary template/analysis features; these were not added. Its existing line-aware index builder reads the complete file into memory. Binary offset-mode display remains paged; large text-aware files can therefore require memory proportional to file size. The editor performs overwrite edits only and preserves the opened file length.

## Minimal future ScriptDesk integration plan

After separate production-integration authorization, add a project reference from the ScriptDesk UI project that owns the HEX tool surface. Keep file selection, confirmation prompts, save/discard decisions, command routing, and ScriptDesk settings in the host. Instantiate `HexEditorControl` in the host's existing content region, pass optional text layout hints only when the host already has them, subscribe to `DirtyStateChanged` and `OperationFailed`, and route host Save/Save As/close lifecycle through the public methods. Do not change the existing ScriptDesk editor, console, debugger, remote subsystem, or PSES to adopt this component. Add the component to normal application dependency staging only after separate packaging authorization.

## Build and verification

Build from the repository with the installed .NET SDK and Windows Desktop targeting packs. The ScriptDesk DevelopmentTools build runner currently supports only the Shell and Tests projects, so direct library-project compilation is used for this independent assembly check. The project has no external packages; when the network-blocked NuGet audit endpoint prevents restore, a package-free build may set `NuGetAudit=false` for this project only. Do not suppress audit in package-bearing projects.

The task evidence directory contains the independent verification host and its run instructions. It uses generated byte fixtures and references only this library. Run the repository's normal Shell build after adding this project to the solution to check solution regressions; no Shell project reference or production integration is part of this extraction.

## Maintenance procedure

1. Make future HEX editor corrections directly in this library; the extracted source is authoritative for ScriptDesk.
2. Add or update focused component checks and run them with the independent verification host. Include byte-for-byte/hash checks for any save-path change and exercise open/view-without-write, overwrite, read-only, external-change, and lifecycle cases.
3. Build the library for the supported Windows target and build the destination solution using the installed DevelopmentTools runner. Do not copy DLLs from EncodeID or add an external synchronization/update mechanism.
4. Keep the library free of host state and runtime dependencies. A host-specific adapter belongs in that host, not in this project.
5. Before updating a framework dependency or adding a package, verify its supported Windows/.NET versions, license, transitive dependencies, and whether WPF already supplies the required functionality. Update notices only when a third-party dependency is actually introduced.
6. Future ScriptDesk integration should use a standard project reference and run focused component, Shell, and relevant regression checks. Package distribution is handled by the normal ScriptDesk build only after separate production-integration authorization.
