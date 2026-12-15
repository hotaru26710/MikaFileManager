# Mika File Manager

English · [简体中文](README.zh-CN.md)

Mika is a Windows x64 file manager. Browse two folders side by side, compare files, rename batches, and track transfers across tabs.

## Install

1. Use Windows 10 version 2004 or later, or Windows 11.
2. Install the [ASP.NET Core Runtime 10 for x64](https://dotnet.microsoft.com/download/dotnet/10.0) and [Windows App Runtime 1.8 for x64](https://aka.ms/windowsappsdk/1.8/latest/windowsappruntimeinstall-x64.exe).
3. Download the archive ending in `win-x64.zip` from [GitHub Releases](https://github.com/hotaru26710/MikaFileManager/releases/latest). Extract the entire archive to a permanent folder and run `Mika.App.exe`. Keep the dependencies and Assets folder alongside the executable.

To upgrade, close Mika and extract the new version to a new folder. If you registered the “Open with Mika” context menu entry, update it under “Startup and tabs” in Settings.

## Interface language

At startup, Mika uses the first supported language in the Windows preferred languages list. It supports English, Japanese, Spanish, Simplified Chinese, and Traditional Chinese for Taiwan and Hong Kong. If no language matches, Mika uses English. Restart Mika after changing the list.

## Everyday tasks

| Task | How to use Mika |
| --- | --- |
| Browse | Check drive space in “This PC”, enter a path in the address bar, or switch locations using tabs, dual panes, and the folder tree. |
| Inspect | Switch between details and icons or open a preview. Hidden files and folders appear translucent when enabled. |
| Organize | Rename a selection, create or extract ZIP archives, or Shift+right-click items in the same folder to open the Windows shell menu. |
| Search | Filter the current folder by name, press Ctrl+F to include subfolders, or index multiple locations. Ctrl+Q accepts queries such as `最近 7 天修改的 PDF 文件` for PDFs modified in the last seven days. |
| Transfer | Copy or move files between panes. Press Ctrl+J to see the queue when tasks are present. |
| Collect | Press Ctrl+Shift+P to group references from multiple folders. Closing Mika clears the workspace and leaves the original files in place. |

Press F5 to refresh. Ctrl+Z can undo eligible renames, same-volume moves, and deletions to the Recycle Bin. Windows shell menu actions are outside Mika’s undo history.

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
- Natural-language search runs locally by default. With a cloud provider selected, previewing a query sends your text and a fixed prompt to that provider and may incur charges. Keys are stored in Windows Credential Manager.
