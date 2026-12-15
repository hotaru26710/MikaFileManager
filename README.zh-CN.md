# Mika 文件管理器

[English](README.md) · 简体中文

Mika 是一款适用于 Windows x64 的文件管理器。可以并排浏览两个目录、比较文件、批量重命名，也可以跨目录搜索和管理传输任务。

## 下载与安装

1. 使用 Windows 10 版本 2004 或更高版本，或 Windows 11。
2. 安装 [.NET 10 的 ASP.NET Core Runtime（x64）](https://dotnet.microsoft.com/download/dotnet/10.0) 和 [Windows App Runtime 1.8（x64）](https://aka.ms/windowsappsdk/1.8/latest/windowsappruntimeinstall-x64.exe)。
3. 从 [GitHub Releases](https://github.com/hotaru26710/MikaFileManager/releases/latest) 下载文件名以 `win-x64.zip` 结尾的压缩包。完整解压到固定目录，运行 `Mika.App.exe`。请保留同目录下的依赖文件和 Assets 文件夹。

升级时先退出 Mika，将新版解压到新目录。如果启用过「用 Mika 打开」，请在设置的「启动与标签页」中更新该入口。

## 界面语言

Mika 启动时按 Windows 首选语言列表的顺序选择第一种支持的语言，包括简体中文、繁体中文（台湾、香港）、英语、日语和西班牙语。没有匹配项时使用英语。调整首选语言后，重启 Mika 即可生效。

## 常用功能

| 任务 | 操作 |
| --- | --- |
| 浏览目录 | 从「此电脑」查看磁盘容量，在地址栏输入路径。使用标签页、双栏或目录树切换位置。 |
| 查看文件 | 切换详情和图标视图，预览文件。开启显示隐藏项后，隐藏文件和文件夹会半透明显示。 |
| 整理文件 | 选中多项后重命名，或右键压缩、解压 ZIP。按 Shift 并右击同一目录中的项目可打开 Windows 系统菜单。 |
| 查找文件 | 输入名称筛选当前目录。按 Ctrl+F 搜索子目录，或用索引搜索多个位置。按 Ctrl+Q 可输入「最近 7 天修改的 PDF 文件」等条件。 |
| 管理传输 | 在双栏之间复制或移动文件。有任务时按 Ctrl+J 查看队列。 |
| 暂存项目 | 按 Ctrl+Shift+P 打开工作区，集中查看不同目录的文件引用。退出后工作区清空，原文件保留。 |

按 F5 刷新目录。Ctrl+Z 可撤销部分重命名、同卷移动和移入回收站的操作。通过系统菜单执行的操作不进入 Mika 撤销历史。

## 从源码运行

在 Windows x64 上安装 .NET 10 SDK 和上述运行环境，在仓库根目录执行以下命令。

```powershell
dotnet restore Mika.slnx
dotnet test Mika.Tests -c Release
dotnet run --project Mika.App -c Release
```

如需部署到另一台电脑，执行以下命令并将整个 `bin/publish` 目录复制到已安装运行环境的目标电脑。

```powershell
dotnet publish Mika.App -c Release -r win-x64 --self-contained false -p:DebugType=None -p:DebugSymbols=false -o bin/publish
```

## 搜索与数据存储

- NTFS 全盘索引需要卷读取权限和已启用的 USN 日志。权限不足时可使用目录筛选或普通索引。
- 设置、历史、队列和索引存放在 `%LOCALAPPDATA%\Mika`，其中可能包含明文路径。
- 自然语言搜索默认在本机处理。选用云端服务后，预览查询会向所选服务发送输入的文本和固定提示词，可能产生费用。密钥保存在 Windows 凭据管理器中。
