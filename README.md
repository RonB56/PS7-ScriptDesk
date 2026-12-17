<div align="center">

<img src="png/PS7ScriptDesk-Banner.png" alt="PS7 ScriptDesk — A modern PowerShell 7 integrated scripting environment" width="100%">

### The familiar ISE experience. Built for modern PowerShell.

[![Microsoft Store](https://img.shields.io/badge/Get%20it%20from-Microsoft%20Store-0078D4?style=for-the-badge&logo=microsoftstore&logoColor=white)](https://apps.microsoft.com/detail/9N8C4LMQXMF6)

![PowerShell](https://img.shields.io/badge/PowerShell-7.x-0078D4?style=flat-square&logo=powershell&logoColor=white) ![Windows](https://img.shields.io/badge/Windows-x64-0078D4?style=flat-square) ![License](https://img.shields.io/badge/License-Freeware-226B45?style=flat-square)

[Overview](#overview) · [Development News](#latest-development-news) · [Features](#features) · [Screenshots](#a-closer-look) · [EXE Export](#exe-export) · [REST API Export](#rest-api-export) · [Installation](#installation) · [Support](#support) · [License](#license)

</div>

---

## Overview

**Write. Run. Debug. Deploy.**

PS7 ScriptDesk brings the familiar integrated scripting workflow of Windows PowerShell ISE to modern PowerShell 7. Designed for system administrators, developers and automation professionals, it combines a dedicated script editor, interactive console and debugger in a single Windows desktop application.

Develop scripts, test automation, troubleshoot problems and package supported scripts for deployment without switching between separate development tools.

<a href="png/Screenshots/MainWindow-Dark.png"><img src="png/Screenshots/MainWindow-Dark.png" alt="PS7 ScriptDesk dark theme with PowerShell script and integrated console" width="100%"></a>

## Latest Development News

**December 17, 2026 — Remote PowerShell Development and Administration**

One of the most significant upgrades to PS7 ScriptDesk is approaching completion: integrated remote PowerShell development and administration.

The objective is to provide the familiar PowerShell ISE experience while working directly with remote computers, without requiring users to leave the ScriptDesk environment.

### Remote PowerShell capabilities

- Native PowerShell remoting integration over SSH.
- Graphical connection management with persistent, searchable saved connections and quick access to recently connected computers.
- Integrated Connect/Disconnect controls and prominent identification of the active remote computer.
- Automatic recognition of manually established PowerShell remote sessions.
- Interactive remote PowerShell console and execution of selected PowerShell code on the connected remote computer.
- Remote filesystem browsing and navigation.
- Opening, editing and saving remote PowerShell scripts.
- Remote file and directory management.
- Remote file properties, Linux ownership and access control list (ACL) management.
- Protection against unintended local execution or saving of remote documents.
- Remote connection interruption, disconnection and recovery handling.

Development testing has included live connections to a Linux-based Raspberry Pi running PowerShell 7.7.1, with extensive testing of remote execution, filesystem operations, connection management and Linux permissions. The initial remote PowerShell foundation successfully completed 83 acceptance tests, and the latest focused Linux ACL acceptance testing has passed.

Additional verification, reliability testing and final release preparation are underway. Windows PowerShell remoting through WinRM requires further endpoint validation.

**Release status:** Remote PowerShell development is undergoing verification and has not yet been announced as a public release. The Microsoft Store download continues to provide the currently released version.

### What's next?

- Integrated HEX editor and universal file editing capabilities.
- Remote PowerShell script debugging.
- Integrated graphical PowerShell form designer.

PS7 ScriptDesk remains focused on providing a dedicated, modern PowerShell scripting environment, leveraging native Microsoft PowerShell functionality wherever practical. The application remains free to use.

---

## Features

<table>
<tr>
<td width="50%" valign="top">
<h3>📝 Advanced script editor</h3>
PowerShell syntax highlighting, multi-cursor editing, code folding, search, replace and code navigation.
</td>
<td width="50%" valign="top">
<h3>💡 IntelliSense</h3>
Discover commands, parameters and .NET types with intelligent code completion.
</td>
</tr>
<tr>
<td valign="top">
<h3>⌨️ Integrated console</h3>
Run entire scripts or selected code in an interactive PowerShell 7 session.
</td>
<td valign="top">
<h3>🐞 Integrated debugger</h3>
Set breakpoints, step through scripts and inspect variables and call stacks.
</td>
</tr>
<tr>
<td valign="top">
<h3>📚 Script snippets</h3>
Insert reusable code from Microsoft and ScriptDesk snippet collections.
</td>
<td valign="top">
<h3>🛠️ Command Builder</h3>
Explore commands and parameters with the graphical PowerShell Command Builder.
</td>
</tr>
<tr>
<td valign="top">
<h3>📦 EXE export</h3>
Package PowerShell scripts as executable applications using a dedicated export wizard.
</td>
<td valign="top">
<h3>🌐 REST API export</h3>
Configure supported PowerShell functions as REST API endpoints using a dedicated wizard.
</td>
</tr>
</table>

---

## A closer look

Select any screenshot to view it at full resolution. Screenshots show different application builds and PowerShell runtime versions.

### Make the editor your own

Choose a theme and customize editor colors for a comfortable scripting experience. Use multi-cursor editing, code folding and IntelliSense to navigate and edit scripts efficiently.

<table>
<tr>
<td width="50%" valign="top"><b>Light theme</b><br><a href="png/Screenshots/MainWindow-Light.png"><img src="png/Screenshots/MainWindow-Light.png" alt="Light theme" width="100%"></a></td>
<td width="50%" valign="top"><b>ISE Blue theme</b><br><a href="png/Screenshots/MainWindow-IseBlue.png"><img src="png/Screenshots/MainWindow-IseBlue.png" alt="ISE Blue theme" width="100%"></a></td>
</tr>
</table>

### IntelliSense and multi-cursor editing

<table>
<tr>
<td width="50%" valign="top"><b>.NET member completion</b><br><a href="png/Screenshots/IntelliSense.png"><img src="png/Screenshots/IntelliSense.png" alt=".NET member completion" width="100%"></a></td>
<td width="50%" valign="top"><b>Multi-cursor editing</b><br><a href="png/Screenshots/MultiCursor.png"><img src="png/Screenshots/MultiCursor.png" alt="Multi-cursor editing" width="100%"></a></td>
</tr>
</table>

### Test and troubleshoot interactively

Run scripts or selected code in the integrated console. When you need to investigate a problem, use the debugger to set breakpoints and inspect execution step by step.

<a href="png/Screenshots/Debugger.png"><img src="png/Screenshots/Debugger.png" alt="Debugger paused at a breakpoint with variable inspection" width="100%"></a>

### Discover commands and reuse code

Explore PowerShell commands through the graphical Command Builder, and insert reusable snippets directly into your editor.

<table>
<tr>
<td width="50%" valign="top"><b>Microsoft PowerShell Command Builder</b><br><a href="png/Screenshots/CommandBuilder.png"><img src="png/Screenshots/CommandBuilder.png" alt="Microsoft PowerShell Command Builder" width="100%"></a></td>
<td width="50%" valign="top"><b>Searchable snippet library and code preview</b><br><a href="png/Screenshots/Snippets.png"><img src="png/Screenshots/Snippets.png" alt="Searchable snippet library and code preview" width="100%"></a></td>
</tr>
</table>

## EXE Export

Package PowerShell scripts for Windows deployment with a guided export wizard. Choose from portable, console, graphical, ARM64, small executable and custom deployment presets. Configure application details, platform, dependencies and advanced options before reviewing the export.

<a href="png/Screenshots/ExportEXE.png"><img src="png/Screenshots/ExportEXE.png" alt="EXE Export Wizard showing deployment presets" width="100%"></a>

## REST API Export

Publish supported PowerShell functions as REST API endpoints. Configure routes, HTTP methods, parameter bindings and authentication requirements, then use the local testing and publishing workflow.

<a href="png/Screenshots/ExportAPI.png"><img src="png/Screenshots/ExportAPI.png" alt="REST API Export Wizard showing detected functions and endpoint configuration" width="100%"></a>

---

## Installation

<div align="center">

[![Microsoft Store](https://img.shields.io/badge/Download%20PS7%20ScriptDesk-Microsoft%20Store-0078D4?style=for-the-badge&logo=microsoftstore&logoColor=white)](https://apps.microsoft.com/detail/9N8C4LMQXMF6)

**Free to use.**

</div>

PS7 ScriptDesk is a Windows desktop application built around PowerShell 7 and .NET 10. Refer to the Microsoft Store listing for current system requirements and supported devices.

## Support

Have a question, found a bug or have an idea for an improvement? Visit [GitHub Issues](https://github.com/RonB56/PS7-ScriptDesk/issues).

When reporting a problem, include your application version, Windows version, steps to reproduce and relevant error messages. Remove credentials and other sensitive information before posting.

## License

PS7 ScriptDesk is proprietary freeware with publicly available source code for inspection. It is not open-source software under an OSI-approved license.

See the [PS7 ScriptDesk Freeware and Source-Available License](License.txt) for permitted use and restrictions, [Third-Party Notices](THIRD-PARTY-NOTICES.txt) for component licensing, and the [Privacy Policy](PRIVACY.md).

PS7 ScriptDesk is independently developed and is not an official Microsoft product.

---

<div align="center">

**PS7 ScriptDesk — Write. Run. Debug. Deploy.**

[Microsoft Store](https://apps.microsoft.com/detail/9N8C4LMQXMF6) · [GitHub Issues](https://github.com/RonB56/PS7-ScriptDesk/issues)

</div>
