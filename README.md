# Mika File Manager

English · [简体中文](README.zh-CN.md)

Mika is a Windows file manager built with WinUI 3 and .NET 10. Open two folders side by side, compare their contents, and track copies without leaving the file list. You can search a folder immediately or build an index for searches across multiple locations.

The app currently uses a Simplified Chinese interface. This guide includes the Chinese labels for the main controls.

## Build and run

Use a 64-bit Windows 10 version 2004 or later system with the .NET 10 SDK and Windows App Runtime 1.8 (x64). Mika runs as an unpackaged desktop app.

From the repository root, run these commands in PowerShell.

```powershell
dotnet build Mika.slnx
dotnet test Mika.Tests
dotnet run --project Mika.App
```

To open a specific folder in dark mode for one session, pass the folder and `--dark` after the argument separator.

```powershell
dotnet run --project Mika.App -- "$env:USERPROFILE" --dark
```

## Browse and organize files

- **Dual panes** — Select **双栏** to open a second pane. Each pane keeps its own location, navigation history, selection, and filter. The panes stack vertically when the window is narrower than 940 device-independent pixels.
- **Quick preview** — Select a local file and press **Space**. Use the left and right arrow keys to browse nearby files and **Esc** to close the preview.
- **Workspace** — Press **Ctrl+Shift+P** to collect references to files and folders from different tabs. The session workspace clears when you exit. Removing a reference leaves the original file in place.
- **Folder sizes** — Right-click the **大小** column to calculate sizes on demand, or enable background calculation in settings. A leading ≈ marks an estimate. Hover over it to see counts and skipped items.

### Drag and drop

| Drop target | Default action | Modifier |
| --- | --- | --- |
| A folder or sidebar location | Move | Hold **Ctrl** to copy |
| Empty space in another pane or a list receiving files from another app | Copy | Hold **Shift** to move |
| An insertion line in the same folder | Reorder temporarily | Refresh to restore the default order |

When dropping onto a folder row, aim at the center to move files into it. The top and bottom edges show insertion lines.

## Find files

Use the filter box to narrow the current directory. Press **Ctrl+F** to search filenames in the current folder and its subfolders on a local fixed drive. This search skips reparse points and system items, returns up to 200 matches, and works without an index.

For repeated searches across folders, select **索引搜索**, choose one or more locations separated by semicolons, and select **开始 / 刷新** to build or refresh the index. This mode uses ordinary user permissions and displays up to 5,000 results.

| Example query | Finds |
| --- | --- |
| `ext:zip size:>1GB` | ZIP archives larger than 1 GB |
| `name:config modified:today` | Items with “config” in the name that changed today |
| `type:folder size:>10GB` | Folders larger than 10 GB |
| `regex:^test` | Names beginning with “test” |
| `py:wj` | Names matching the pinyin initials “wj” |
| `fuzzy:abc` | Approximate matches for “abc” |

**File operations on search results affect the original files.** Check the full path before moving or deleting a result.

### Optional NTFS volume search

Right-click **索引搜索** to use the NTFS volume index. It requires volume read access and an existing USN change journal. Mika does not request elevation or create a journal.

The first search reads the Master File Table. Later searches use the change journal to update the index. Mika rebuilds it if the journal changes or the saved position expires. This mode supports USN V2, displays up to 200 results, and records one name per file ID, so some hard links may be missing.

### Natural-language search

Press **Ctrl+Q**, enter a request such as `最近7天修改的 PDF 文件` (“PDF files modified in the last seven days”), and review the proposed scope and filters before selecting **确认查询**. This read-only search returns metadata. If the local Windows language model is unavailable or produces invalid filters, Mika falls back to rule-based matching.

## Transfers and sharing

**Local transfers.** The progress ring appears in the lower-right corner while there are active or unresolved tasks. Click it or press **Ctrl+J** to see the speed graph and individual tasks. Click a running copy to pause it, then click again to continue. Failed copies may require a restart if no usable checkpoint exists. Windows handles move operations, so precise progress and pausing are unavailable for moves.

**Folder sharing.** Right-click a folder and choose **共享此文件夹**. The panel opens with the selected path filled in. Sharing is read-only by default and requires a trusted HTTPS certificate that matches the address. Keep the panel open while sharing. Closing it stops the service.

**Remote devices.** Select the laptop icon beside the app name. Enter the sharing device’s HTTPS address and one-time pairing code to browse and download files over a private network.

## Keyboard shortcuts

| Keys | Action |
| --- | --- |
| **Ctrl+T** / **Ctrl+W** | Open or close a tab |
| **Ctrl+Tab** / **Ctrl+Shift+T** | Switch tabs or reopen a closed tab |
| **F6** | Switch panes |
| **Ctrl+Shift+N** | Create a folder |
| **Ctrl+A** | Select all items |
| **Ctrl+C** / **Ctrl+X** / **Ctrl+V** | Copy, cut, or paste |
| **F2** / **F5** | Rename the selected item or refresh the view |
| **Delete** | Request deletion through Windows. Check any permanent deletion warning before confirming. |
| **Ctrl+F** / **Ctrl+Q** | Search filenames or start a natural-language query |
| **Ctrl+J** | Open the transfer queue when tasks are present |
| **Ctrl+Shift+P** | Open the session workspace |

## Privacy and local storage

Mika stores indexes, favorites, history, layouts, and queue data under `%LOCALAPPDATA%\Mika`. These files can contain plaintext paths, including names from restricted directories. To clear a cached NTFS volume index, close Mika and remove the database for that drive.

Ordinary file search does not use a language model. Natural-language search defaults to local processing. If you choose DeepSeek or OpenCode Go, previewing a query sends your text and a fixed prompt to the provider and may incur charges. Mika does not automatically include the current path, file list, results, or file contents. Avoid entering sensitive information. Provider keys are stored in Windows Credential Manager.

## Project structure

| Directory | Contents |
| --- | --- |
| [Mika.App](Mika.App/) | WinUI 3 interface, window layout, and animations |
| [Mika.Core](Mika.Core/) | Navigation, Windows Shell integration, indexing, and transfer logic |
| [Mika.Tests](Mika.Tests/) | xUnit tests |
| [docs](docs/) | Design notes, manual checks, and service configuration in Chinese |
