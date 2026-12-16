# Usage

## Build and Installation

Project configurations correspond to the Revit year: `R20` … `R27`. Plain `Debug`/`Release` build for Revit 2025.

```powershell
# Release build for Revit 2022
dotnet build src\RevitIntelligentChat.Plugin\RevitIntelligentChat.Plugin.csproj -c "Release R22"

# Debug build is installed immediately to %APPDATA%\Autodesk\Revit\Addins\2022\
dotnet build src\RevitIntelligentChat.Plugin\RevitIntelligentChat.Plugin.csproj -c "Debug R22"
```

### MSI Installation

Download the MSI for the required Revit version from [GitHub Releases](https://github.com/mahach666/RevitIntelligentChat/releases), or build it from source:

```powershell
dotnet build src\RevitIntelligentChat.Plugin\RevitIntelligentChat.Plugin.csproj -c "Release R22"
dotnet build installer\RevitIntelligentChat.Installer.wixproj -c Release -p:RevitYear=2022 -p:ProductVersion=0.1.0
msiexec /i installer\bin\x64\Release\RevitIntelligentChat-0.1.0-R22.msi
```

The package is per-user (`Scope="perUser"`), installs without administrator rights into `%APPDATA%\Autodesk\Revit\Addins\<year>` and can be removed with **Apps & features** or `msiexec /x RevitIntelligentChat-0.1.0-R22.msi`. Packages for different Revit years have separate UpgradeCodes and can be installed side by side.

Manual installation of a Release build for the required version `NN`:

1. Copy `src\RevitIntelligentChat.Plugin\bin\Release\<year>\RevitIntelligentChat.addin` to `%APPDATA%\Autodesk\Revit\Addins\<NN>\`.
2. Copy `RevitIntelligentChat.dll`, `RevitIntelligentChat.pdb`, the `bridge\` folder (and `deps.json`/`runtimeconfig.json` for `net8.0`/`net10.0`) to `%APPDATA%\Autodesk\Revit\Addins\<NN>\RevitIntelligentChat\`.
3. Launch Revit. A **RevitIntelligentChat** tab with a **Chat with AI** button appears on the ribbon.

The `.addin` manifest references `RevitIntelligentChat\RevitIntelligentChat.dll`; `revit.exe` must have permission to read that folder. If Revit shows a warning about an unsigned add-in, allow it to load (for local debugging the add-in is unsigned).

## First Launch

1. Open a model and click **Chat with AI**.
2. The dockable panel opens on the right (if panel registration fails, a separate window opens). Theme and language default to "Same as Revit": dark theme if enabled in Revit 2024+, and the Revit UI language; the language can be changed in **Settings → General**, and the ribbon button and tooltip labels update accordingly.
3. In chat settings (gear icon), select a provider and model:
   - OpenAI-compatible API (OpenAI, OpenRouter, OpenCode Go/Zen, custom gateway, local model) — key and, if needed, base URL;
   - or browser sign-in via OpenRouter;
   - or an external CLI agent in the external engines module (if configured).
4. Keys and history are stored in `%LOCALAPPDATA%\RevitIntelligentChat\` and encrypted with the current user's DPAPI.

On first launch, chat opens in **With confirmation** mode: write tools are visible to the model, but each change shows a card.

## Access Modes

Toggle below the input field (cycles, `Shift+Tab`):

| Mode | What the model can do |
|---|---|
| Read-only | Read tools only; write tools are hidden and rejected even if the model calls them |
| With confirmation | All groups; every change requires card confirmation |
| No confirmations | No cards for regular changes; can only be enabled by the user in **Settings → General** and is not remembered between sessions. Deletion, cleanup, open/save/close, synchronization, and export are always confirmed |

The confirmation card shows what will change and to what extent (for example, the list of elements, before/after values, sheets, and export paths). Declining returns a message to the model that the operation was rejected.

After the Revit transaction is applied, it can be undone with the usual `Ctrl+Z` (one transaction per tool call).

## Tool Groups

In settings, the **Access** tab, you can enable or disable 8 groups: `read`, `edit`, `documentation`, `families`, `analysis`, `mep`, `links`, `documents`. A disabled group is not shown to the model and its calls are rejected. Catalog of all tools — [tools.md](tools.md).

## `sN` Datasets

Read tools that return many rows (lists of elements, categories, views, sheets, schedules, checks, clashes, quantities) publish the result to a dataset `s1`, `s2`, … The response to the model includes columns, the row count, and the first 25 rows. The model then works with the dataset using the `datasets` module tools:

- `set_view` — paged viewing, column selection, sorting;
- `set_transform` — filtering, grouping, join/difference of datasets, derived columns;
- `set_export` — export to CSV/XLSX/JSON into an allowed folder (with confirmation).

Write tools accept `set: "s1"` instead of `elementIds`:
- for bulk tools (`delete_elements`, `set_parameters`, etc.), the `id` column is used;
- for `set_parameters` — the `elementId`/`id`, `parameter`, `value` columns (and `clear`).

## Files and Folders

Tools that read and write files (`load_family`, `export_document`, `save_document_as`, `open_document`) validate the path through the NetIntelligentChat file policy. If the folder is not allowed, the chat shows a card with options "Allow for this chat", "Always allow", or "Decline". Folder and permission settings are in **Settings → Access → Files**: you can allow reading any folder without questions (writing still requires an allowed folder and confirmation).

## EzRag Knowledge Base

EzRag is a local RAG server with MCP over HTTP. The chat supports it as a standard MCP extension and can connect it in a couple of steps.

1. Start EzRag (Docker Compose or `dotnet tool`). By default, the web UI and MCP are available at `http://localhost:8765`, the MCP path is `/mcp`. The access key is shown on the **Connect** tab (on first open).
2. Upload documents in the web UI and click **Index**.
3. In the Revit chat, open **Settings → Extensions → Add a knowledge base…**.
4. Specify the address `localhost:8765` (can be `http://host:8765` or the full `…/mcp`) and the access key. The **Check** button tests the connection and lists the tools.
5. Click **Add** — an MCP server named `ezrag` is created (`ezrag2` if the name is taken), the key is stored in an encrypted `Authorization: Bearer …` header, the "knowledge base" flag is enabled, and the confirmation mode is set to "no questions only for read-only tools".

Once connected, the knowledge base becomes the preferred source: the system prompt requires searching documents first and citing the file and page; if the server exposes `get_rules`, organization rules are loaded into the prompt once at connection time.

Available EzRag tools (with the server prefix, e.g. `ezrag_`): search, read file, list files, get a page/drawing image, and `get_rules`. Images are returned to the model as images. For details, see the EzRag and NetIntelligentChat documentation (`docs/extensibility.md`).

## Revit Version Limitations

- **Revit 2020–2021**: `create_ceilings` returns a clear error (the API of these versions has no `Ceiling.Create` with a profile); `create_floors` works via `NewFloor`. PDF export (`export_document` with `format: "pdf"`) is unavailable — images, DWG, DXF, IFC, gbXML are available.
- **Revit 2020–2024**: deleting worksets via `manage_worksets` is supported only from Revit 2025.
- **Revit 2023–2025**: Newtonsoft.Json 13.0.1 is already loaded in the Revit process — the assembly is compiled against and works with it (see [architecture.md](architecture.md#newtonsoftjson-compatibility)).
- **Revit 2027**: uses `net10.0-windows` and API package `2027.2.0`; live startup was verified on Revit 2027.2 (27.2.0.39) — chat opens, the agent calls tools, and the log has no assembly version conflicts.

## Troubleshooting

- **No tab/button**: check that the `.addin` is in the root of `%APPDATA%\Autodesk\Revit\Addins\<year>\` and the DLL is in the `RevitIntelligentChat\` subfolder. Revit journal: `%LOCALAPPDATA%\Autodesk\Revit\Autodesk Revit <year>\Journals\journal.*.txt` (search for `RevitIntelligentChat`, `API_ERROR`).
- **Chat does not start**: see `%LOCALAPPDATA%\RevitIntelligentChat\startup-failure.txt` and `logs\chat-YYYYMMDD.log`.
- **`MissingMethodException` Newtonsoft.Json error**: means an incompatible 13.x assembly is loaded; the current plugin version compiles against 13.0.1 and uses only compatible methods. If the error persists, check whether the plugin DLL was replaced by an old build.
- **`Assembly version conflict` for System.Net.Http in the journal**: the warning relates to other add-ins (Revit and third-party plugins); our add-in builds against 4.0.0.0 and does not create this conflict.
- **Settings/history are not reset**: delete `%LOCALAPPDATA%\RevitIntelligentChat\` with Revit closed (secrets will need to be re-entered afterwards).

### Codex: intermittent certificate errors on Windows

A successful **Check the program** reply does not rule out intermittent
`SELF_SIGNED_CERT_IN_CHAIN` failures. The model check and the repeated TLS
checks are different. If the organization's CA is already trusted by Windows,
use that store **without disabling TLS verification**.

- In Codex's **External engine** settings, add an environment variable
  `NODE_OPTIONS` with the value `--use-system-ca`. If `NODE_OPTIONS` already
  exists, append the flag to its existing value rather than replacing it.
  Save the settings and run **Check the program** again. Start a new chat if
  an existing session is still using the old engine process.
- Alternatively, with Revit not running and Codex already selected, run
  `.\scripts\Set-CodexWindowsCa.ps1` from the repository root. It checks Node.js
  capability, changes only the Codex environment, and makes a backup of
  `settings.json` beside the original. It does not import any certificates.
- Node.js 22.18 supports the flag even though it does not support the
  `NODE_USE_SYSTEM_CA` environment variable. On versions without the flag,
  update Node.js. If the CA is not in Windows' trusted store, ask your IT team
  for the approved configuration instead of skipping certificate checks.
