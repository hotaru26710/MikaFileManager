# Mika File Manager

English · [简体中文](README.zh-CN.md)

Mika is a Windows x64 file manager. Browse two folders side by side, compare files, rename batches, and track transfers across tabs.

## Install

1. Use Windows 10 version 2004 or later, or Windows 11.
2. Install the [ASP.NET Core Runtime 10 for x64](https://dotnet.microsoft.com/download/dotnet/10.0) and [Windows App Runtime 1.8 for x64](https://aka.ms/windowsappsdk/1.8/latest/windowsappruntimeinstall-x64.exe).
3. Download the archive ending in `win-x64.zip` from [GitHub Releases](https://github.com/hotaru26710/MikaFileManager/releases/latest). Extract the entire archive to a permanent folder and run `Mika.App.exe`. Keep the dependencies and Assets folder alongside the executable.

To verify the download, run `Get-FileHash .\Mika-v1.2.0-win-x64.zip -Algorithm SHA256` in PowerShell and compare the hash with the `.sha256` file on the same release page.

To upgrade, close Mika and extract the new version to a new folder. If you registered the “Open with Mika” context menu entry, update it under “Startup and tabs” in Settings.

## Interface language

At startup, Mika uses the first supported language in the Windows preferred languages list. It supports English, Japanese, Spanish, Simplified Chinese, and Traditional Chinese for Taiwan and Hong Kong. If no language matches, Mika uses English. Restart Mika after changing the list.

## Everyday tasks

| Task | How to use Mika |
| --- | --- |
| Browse | Check drive space in “This PC”, enter a path in the address bar, or switch locations using tabs, dual panes, and the folder tree. |
| Navigate | Use Alt+Left/Right for history, Alt+Up for the parent, or Ctrl+L to enter a path. While a folder loads, press Esc or click Stop to keep the previous list. You can also open a different location directly. |
| File menus | Press Shift+F10 or the Menu key in the file list to open Mika’s context menu. Shift+right-click items in the same folder to open the Windows shell menu. |
| Inspect | Switch between details and icons or open a preview. In Details, use **View → Group by** or right-click a blank area to group by date modified, type, or size. Click a heading to select its group, or Ctrl+click to add or remove it. Hidden files and folders appear translucent when enabled. |
| Properties | Press Alt+Enter for file size, space on disk, dates, or selection totals. For folders, choose **Calculate size and contents** to start a scan. Esc closes the panel. **Advanced Windows properties** opens the system property sheet for one item. |
| Organize | Create folders, rename, or start text documents and archives directly in the list. Rename a selection, or compress and extract ZIP archives from the context menu. |
| Search | Ctrl+E or F3 filters the current folder. Enter or Ctrl+F includes subfolders. Ctrl+Q accepts natural language queries. Edit a query while searching, or press Esc to continue in the background. The floating button at the bottom right restores the search. |
| Transfer | Paste, drag, or transfer between panes. Press Ctrl+J to pause, cancel, retry, or resolve conflicts. |
| Collect | Press Ctrl+Shift+P to group references from multiple folders. Closing Mika clears the workspace and leaves the original files in place. |

F5 refreshes the folder while keeping filters and visible selections. Ctrl+Z can undo eligible file copies, renames, same-volume moves, and deletions to the Recycle Bin. Third-party shell extensions are outside Mika’s undo history.

### File operations

Press F2 to rename one item. For files, Mika selects the name before the extension. Select multiple items in one folder and press F2 to preview new names. Use `{name}` for the original name and `{n}` for a sequence number. Mika keeps file extensions. Press Esc during renaming to stop after the current item. Ctrl+Z undoes the completed changes for eligible batches of up to 4,096 items.

Right-click and choose “Compress to ZIP” or “Extract to new folder”. Watch progress in the status bar and press Esc to cancel. Mika verifies the result before publishing it and never overwrites an existing item. Extracted files retain the ZIP’s Windows security zone. ZIP archives store only the main data stream of each file. Use another format to back up NTFS alternate data streams.

Press Ctrl+C to copy or Ctrl+X to cut, then Ctrl+V in the destination folder. Cut icons dim. Press Esc in the file list to cancel the cut before pasting. Mika stops a move if the original file has been replaced since you cut it. Mika clears its cut data only after the whole move succeeds.

Choose Copy to folder or Move to folder from the context menu. Navigate to a destination in the same pane and select Copy here or Move here below the address bar. Ctrl+L edits the path. Esc cancels the pending selection.

When dragging to another folder in Mika, items move within the same drive or share and copy across drives. Mixed or unknown sources default to copy. Hold Ctrl to copy, Shift to move, or Alt or Ctrl+Shift to create shortcuts. Drag between rows in Details to reorder temporarily.

Set concurrent transfers in Settings → File operations or in the Ctrl+J queue. All windows share this setting (1–4, default 2), and Mika remembers it after restart.

When you undo a copy, Mika checks the copies before sending them to the Recycle Bin. Press Esc or click Stop during verification to leave the files in place. Ctrl+Y restores those same copies. If undo stopped partway through, Ctrl+Y restores just the copies Mika verified in the Recycle Bin. Undo stops if a copy has changed. Folders, files with alternate data streams, replacements, and batches over 4,096 items are excluded.

Mika keeps both copies by default. It adds a number to the new name and shortens the base name if needed to keep the file extension. In Settings → File operations, choose Skip or Ask each time for matching names. You can apply a choice to the remaining name conflicts in that batch. Dismissing a prompt leaves the task in Ctrl+J. Interrupted transfers wait for your review after restart. A retry keeps existing files. If the original item or destination folder was replaced, an older record lacks file IDs, or a partial result is uncertain, check both folders before starting a new transfer.

In a two-pane comparison, select files and a direction to copy missing items. Enable SHA-256 comparison to find changes even when size and date match, including changes in alternate data streams. Mika lists existing files for review and checks both files again before replacing one. If either has changed, compare the folders again.

When you close the last window, Mika waits for active transfers. Choose Keep open to cancel closing. Resume or cancel paused tasks first. Resolve any new conflicts in the queue.

Delete sends items to the Recycle Bin. If recycling is unavailable, Mika stops. If only part of a batch is recycled, Undo restores the items Mika can verify from that batch. You can enable a confirmation in Settings → File operations. Shift+Delete and deleting from the Recycle Bin require confirmation and cannot be undone. For a folder, Mika checks the contents before asking. Press Esc to stop the check. If items change, review the folder again.

Cross-volume moves verify each file before removing its source. Mika verifies alternate streams on NTFS files. Read-only or encrypted files, streams on folders, and storage that cannot verify streams can prevent a move. Links and cloud placeholders are excluded from this transfer path. A canceled folder transfer can leave completed files in the destination.

## Run from source

Install the .NET 10 SDK and the runtimes listed above on Windows x64. Run these commands from the repository root.

```powershell
dotnet restore Mika.slnx
dotnet test Mika.Tests -c Release
dotnet run --project Mika.App -c Release
```

To deploy to another PC, install the runtimes on that PC and copy the entire `bin/publish` folder produced by this command.

```powershell
dotnet publish Mika.App -c Release -r win-x64 --self-contained false -p:DebugType=None -p:DebugSymbols=false -o bin/publish
```

## Search and local data

- NTFS volume indexing requires volume read access and an active USN journal. Folder filtering and ordinary indexing are available without volume access.
- Settings, history, queues, and indexes under `%LOCALAPPDATA%\Mika` may contain plaintext paths.
- Right-click a file and choose **File versions** to save a version or restore a previous one. Mika adds a number if the original name is taken. Right-click a folder or its background to find versions of deleted files in that folder or enable automatic protection before deletion or replacement.
- When you delete protected files, Mika saves their versions first. Press Esc during backup to stop the deletion. Completed snapshots are kept.
- Local snapshots preserve file contents and NTFS alternate data streams. Older snapshots restore only the verified main stream. If an older backup carries a download marker, its restored copy is marked as restricted. Snapshots exclude permissions, EFS-encrypted files and cloud placeholders.
- Natural-language search runs locally by default. With a cloud provider selected, previewing a query sends your text and a fixed prompt to that provider and may incur charges. Keys are stored in Windows Credential Manager.
