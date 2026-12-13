# Mika 第一批验收记录

**结论为部分交付。** 本次以代码、无界面测试和发布输出为验收依据。未启动 GUI，所有交互、动画、布局和系统编解码行为都需人工验证。禁止用真实个人文件测试移动、覆盖和删除。

## 功能与兼容性

| 模块 | 已实现且通过自动测试 | 已实现但需要人工验证 | 部分实现或未实现 |
|---|---|---|---|
| 搜索 | SQLite 建库、增量删除、中文三元组、嵌套汇总、组合语法、拼音及首字母 | 多范围、排除、收藏和历史、暂停、重建、排序、定位、原文件操作 | MFT/USN 由右键入口单独使用。普通扫描在首次使用和释放分栏后重建。没有统一自动切换后端。历史只保存表达式。5000 条截断后排序 |
| 大小 | 层级计数、硬链接去重、文件占用、长路径、空目录 | 逻辑与已分配字节、占比、缓存失效、大小排序 | 列表对受影响的一级目录重算，独立于索引。搜索汇总可能重复计入硬链接。分配量、稀疏、压缩、网络和移动卷未逐项实测。不可读及链接会跳过 |
| 传输 | 保留两份、复制与哈希、暂停/继续、取消、中断源文件保护、占用失败单项重试、恢复前缀与源变化校验、Shell 基本操作 | 队列、优先顺序、并发、历史、速度图、限速、冲突策略、重启后恢复副本 | 移动执行交给 Shell，控制及进度受系统限制。冲突策略按批次，未逐项弹窗。缺少 HDD/SSD 实测调度。没有断电原子性保证 |
| 标签及分栏 | 历史恢复、递归同名异内容检测 | 拖放排序、固定、分组标记、复制、跨标签复制、最近关闭、栏内标签、四栏拖动、F6、同步导航、对比计划 | 栏内标签为菜单快照，移动需当前栏有后台标签。分组仅文字标记。同步导航到同一路径。仅比较前两栏，选中文件单向复制，不自动删除、不复制空目录，链接会停止比较 |
| 预览 | 读取限制、损坏 ZIP、JSON 格式化、7z 只列目录、OBJ 三角面、拒绝外部 glTF 缓冲区 | 图片缩放、旋转、EXIF、音视频控制及缩略图、PDF、侧栏和独立窗口、Office 文本、代码、TAR、RAR、STL 和内嵌 glTF/GLB | 未全量隔离解码。Markdown 仅标题分级，代码使用通用关键词。无旧版 Office 排版、完整材质、场景节点变换和超大模型。大文本只显示首段 |
| 受环境限制未验证 | — | — | 未取得额外卷权限，未修改 USN、权限、系统默认项或注册表。未验证真实卷拔出、权限拒绝、磁盘耗尽、真实断电、跨物理磁盘、RAR 样本、冷启动、FPS、空闲内存 |

## 代码路径和数据流

1. `Mika.Core/TreeScan.cs` 迭代枚举、检查链接和离线标志。普通索引 `Catalog.cs` 按范围与排除规则生成 SQLite 文件。事务内维护 items 和 FTS5 trigram，变更先累积到集合，下次查询同步，监听失败时重扫。未达到三字符时使用扫描。每次展示前复查父目录可见性。原 `VolumeIndex.cs` 保留 MFT、USN V2 和游标重建，卷权限模式仍会在明文库保存原始文件名，不能视作跨用户安全隔离。
2. `NameQuery.cs` 组合条件按 AND。正则单次匹配超时 50 ms。界面防抖 160 ms，执行取消并串行化数据库更新。搜索结果进入 `Browser.ShowResults`，共用 ListView、预览及文件操作。`FolderUsage.cs` 从 Windows 句柄读取分配信息与文件标识，目录级缓存和监听在 `BrowserPane.Usage.cs`。不同一级目录间硬链接可能分别计入。
3. `MainWindow.Workspace.cs` 管理顶层标签与网格，`tabs.json` 在正常关闭时记录路径、历史、大小排序、比例和后台栏内标签。显式启动参数优先，启动时跳过包含 UNC 主路径的标签。关闭时异常退出可能丢失本次布局。对比由 `Workspace.cs` 生成差异，再由 `MainWindow.Compare.cs` 确认计划。
4. `BrowserPane.Transfers.cs` 管理进程内队列和 `transfers.json`。普通复制用 CopyFileEx 写同目录随机临时文件，验证主数据流后提交。移动使用 Shell。续传只用于选择保留两份的普通单文件，拒绝加密、稀疏、多流文件，核对时间、长度、已有前缀和完整哈希。中断保留 .partial，恢复需手动选择；未开启续传的异常中断可能遗留 .part。恢复操作只创建副本。重要 ACL、备用流、特殊元数据请使用系统兼容路径并复核。历史记录无跨进程协调。
5. `BrowserPane.Preview.cs` 只允许本地普通文件，系统流解码，不把 HTML 当网页。图片上限 4000 万像素，图片和 PDF 文件上限 128 MiB，文本 128 KiB，代码最多 1000 行。视频缩略图每栏 12 项。Office XML 禁止 DTD，ZIP 容器上限 64 MiB，目录最多 5000 项。可选 7-Zip 只调用 l 命令，6 秒超时。资源限制属于应用层检查，不能替代进程沙箱。对不可信复杂文件仍需谨慎。模型上限 8 MiB、3000 面。
6. 错误分别显示在状态栏、对话框和任务详情。尚缺统一持久化日志、跨进程队列锁、缓存清理策略及强隔离。设置继续使用原 ManagerSettings。用户给出的三处未提交响应式布局改动及截图未纳入新提交。

## 实测与复现

Windows x64，AMD Ryzen 5 9600X，内存约 31.2 GiB，F 盘 KINGSTON SNV3S1000G NVMe，.NET SDK 10.0.400。Release 全量运行 81 项通过，耗时 37.6257 秒。测试输出目录下 Fixtures 使用随机子目录，本轮结束后剩余 0 项。未运行 Computer Use。测量为单机单轮观测，未清空系统缓存，不能作为稳定分位数或其他设备的承诺。

| 项目 | 最终实测 | 范围 |
|---|---:|---|
| 100 个真实空文件 | 88.76 ms | 首次 Browser.Navigate，含首次运行开销 |
| 1 万个真实空文件 | 10.31 ms | 后台枚举、构造记录、排序，不含绘制 |
| 10 万个真实空文件 | 154.94 ms | 同上，需核对绑定和滚动卡顿 |
| 10 万条索引写入 | 1768.26 ms | SQLite、三元组和目录监听初始化 |
| 百万条命中 | 4.60 / 4.17 ms | 十万真实路径和九十万模拟条目，两个具体 ASCII 文件名，取首项含路径复核 |
| 百万条无匹配 | 0.80 / 0.61 ms | 同一缺失词连续两次 |
| 64 MiB 单文件复制及 SHA-256 | 94.45 ms | 同卷零填充，前两轮 402.08 / 418.20 ms，缓存和负载可能影响，未隔离原因 |

初版无匹配为 228.23 / 234.04 ms，改用 FTS5 后显著降低。写入时间由初版 530.26 ms 增长。实际界面需额外计算 160 ms 防抖、增量更新、最多 5000 项复核和排序；**没有证明端到端首屏 100 ms**。未测百万真实目录、超大稀疏文件、机械盘或网络吞吐、混合负载、空闲 200 MB、冷启动 1 秒或 60 FPS。中断测试采用令牌取消、损坏前缀和重新创建任务，未强制杀进程或断电。权限和磁盘耗尽需要专用隔离环境。符号链接与 Junction 目前只做代码检查，硬链接有实际测试。

## 构建、回归和发布

需 Windows x64、.NET 10 SDK、Windows App Runtime 1.8 x64。当前是非打包 WinUI 应用，发布为依赖框架的目录，必须保留同目录 DLL、资源及子目录，无签名安装包。以下命令从仓库根目录运行。

```powershell
dotnet restore Mika.slnx
dotnet build Mika.slnx -c Release --no-restore
dotnet test Mika.Tests -c Release --no-build --filter "Category!=Scale"
$env:MIKA_SCALE='1'
dotnet test Mika.Tests -c Release --no-build --logger "console;verbosity=detailed"
Remove-Item Env:MIKA_SCALE
dotnet run --project Mika.App -c Release
dotnet publish Mika.App -c Release -r win-x64 --self-contained false -o bin/Batch1-Release
.\bin\Batch1-Release\Mika.App.exe
```

独立数据生成器和断言见 `Mika.Tests/ScaleTests.cs`、`Mika.Tests/FeatureTests.cs`。压力测试创建十万个零长度文件和模拟数据库，默认不执行。已有测试使用原项目的临时目录策略。

## 人工 UI 验收清单

仅使用本项目下自建的空白测试目录，例如 `bin\ManualQA\A` 和 `bin\ManualQA\B`。添加可丢弃的不同内容同名文件、中文名、空目录、小图片、可信 PDF、音视频和模型。以 A 为启动目录。所有步骤均待人工验收。

1. 在“索引搜索”输入 A、B 的完整路径，用分号分隔，排除 A 下一个子目录。开始后切换 `py:wj`、`type:folder size:>1B`、`name:*.txt`、无效正则。检查排除、错误和收藏、清历史、暂停恢复、重建。添加、改名、删除测试项后刷新核对。显示结果后用菜单定位，按空格预览，复制到 B。
2. 在设置打开统计，检查悬停计数、占比、大小排序、右击重算。切换分配空间，关闭统计。切换主题及缩放，验证键盘焦点、分隔条、窄窗口、减少动画及原有临时拖拽排序。
3. 新建、复制、固定标签，验证 Ctrl+W 与 Ctrl+Shift+T。切换左右、上下、四栏，拖动分隔条，F6 切换。通过菜单建立栏内标签并移到下一栏。拖文件到标签，核对复制目标。正常关闭再无参数启动，验证布局和历史。
4. 对比前两栏并打开哈希，核对仅左右、大小、内容和日期。选中文件先取消计划，确认目标无变化。再次选择并确认，核对仅计划文件改变、无删除。不要选真实目录。
5. 在 A 向 B 粘贴复本。Ctrl+J 暂停、调序、取消、重试，查看速度和错误。分别检查跳过、保留两份、较新覆盖、明确覆盖和 Shell 回退。选择单个普通文件开启续传，限速后取消，重新打开任务重试，使用 Get-FileHash 核对。检查源仍存在。
6. 空格、Esc、方向键、独立窗口、侧栏依次测试。检查图片旋转及 EXIF、视频播放拖动与音量、PDF 翻页、代码换行和 JSON、Office 文本、压缩目录及模型旋转。切换损坏文件和不支持格式后应显示原因。离开标签后检查文件可否重新命名。
7. 用性能分析工具另测首次绘制、滚动帧率和静置内存。重点记录 10 万项绑定、大图解码、视图切换、长时间队列等场景。不要为测试修改操作系统权限、注册表或默认管理器。

## 依赖和许可

依据当前还原的 NuGet 元数据。新增直接依赖 TinyPinyin.Net 1.0.2，其 NuGet 元数据未声明许可，[上游项目](https://github.com/hueifeng/TinyPinyin.Net) 标记 MIT。7-Zip 为可选外部可执行文件，未随应用分发，使用本机安装版本的许可。系统 PDF、图像、媒体和 Shell 依赖 Windows 组件。分发前应保留许可文本并复核实际打包内容。

| NuGet 组件 | 许可表达式或包内文件 |
|---|---|
| CommunityToolkit.Mvvm/8.4.0 | MIT |
| coverlet.collector/6.0.4 | MIT |
| Microsoft.CodeCoverage/17.14.1 | MIT |
| Microsoft.Data.Sqlite.Core/10.0.10 | MIT |
| Microsoft.Data.Sqlite/10.0.10 | MIT |
| Microsoft.NET.Test.Sdk/17.14.1 | MIT |
| Microsoft.TestPlatform.ObjectModel/17.14.1 | MIT |
| Microsoft.TestPlatform.TestHost/17.14.1 | MIT |
| Microsoft.Web.WebView2/1.0.3179.45 | LICENSE.txt |
| Microsoft.Windows.SDK.BuildTools.MSIX/1.7.20250829.1 | sdk_license.txt |
| Microsoft.Windows.SDK.BuildTools/10.0.26100.8249 | https://aka.ms/WinSDKLicenseURL |
| Microsoft.WindowsAppSDK.AI/1.8.76 | license.txt |
| Microsoft.WindowsAppSDK.Base/1.8.251216001 | license.txt |
| Microsoft.WindowsAppSDK.DWrite/1.8.25122902 | license.txt |
| Microsoft.WindowsAppSDK.Foundation/1.8.260527000 | license.txt |
| Microsoft.WindowsAppSDK.InteractiveExperiences/1.8.260525001 | license.txt |
| Microsoft.WindowsAppSDK.ML/1.8.2197 | license.txt |
| Microsoft.WindowsAppSDK.Runtime/1.8.260529003 | license.txt |
| Microsoft.WindowsAppSDK.Widgets/1.8.251231004 | license.txt |
| Microsoft.WindowsAppSDK.WinUI/1.8.260528001 | license.txt |
| Microsoft.WindowsAppSDK/1.8.260529003 | license.txt |
| Newtonsoft.Json/13.0.3 | MIT |
| SQLitePCLRaw.bundle_e_sqlite3/2.1.11 | Apache-2.0 |
| SQLitePCLRaw.core/2.1.11 | Apache-2.0 |
| SQLitePCLRaw.lib.e_sqlite3/2.1.11 | Apache-2.0 |
| SQLitePCLRaw.provider.e_sqlite3/2.1.11 | Apache-2.0 |
| System.Numerics.Tensors/9.0.0 | MIT |
| TinyPinyin.Net/1.0.2 | 上游 MIT，见上文 |
| xunit.abstractions/2.0.3 | https://raw.githubusercontent.com/xunit/xunit/master/license.txt |
| xunit.analyzers/1.18.0 | Apache-2.0 |
| xunit.assert/2.9.3 | Apache-2.0 |
| xunit.core/2.9.3 | Apache-2.0 |
| xunit.extensibility.core/2.9.3 | Apache-2.0 |
| xunit.extensibility.execution/2.9.3 | Apache-2.0 |
| xunit.runner.visualstudio/3.1.4 | Apache-2.0 |
| xunit/2.9.3 | Apache-2.0 |

## 后续验证优先级

1. 使用专用测试机核验 ACL 变更、设备掉线、空间耗尽、断电后任务和索引一致性。先补强预览沙箱、压缩包内存上限和权限变化时的缓存清理，再扩大默认自动扫描范围。
2. 对 HDD、SSD、多卷及网络共享分别做缓冲区和并发对照，再决定自适应策略。目前保守默认并发 1，可手动调至 4。优化大量任务入队时的历史写入。
3. 对搜索按首批流式呈现和完整排序分开计时，避免全量复核拖慢首屏。继续补齐可视栏内标签、分组管理和文档渲染。

## 提交记录

从初始提交 227c528 到当前版本的完整记录可用 `git log --reverse --oneline 227c528..HEAD` 获取。以下为验收文档提交之前的阶段记录。

```text
0d3bc37 01 记录架构与基线验证
8c39eb4 02 共享可取消目录遍历
ece97d6 03 SQLite 普通目录索引与增量失效
1c1d29e 04 多范围搜索与条件历史
18ebfa4 05 文件夹大小及变更监听
31e05fb 06 布局、标签恢复与递归对比
9f78eec 07 独立传输队列和安全复制
3f09309 08 本地受限预览和侧栏
2f617e4 09 目录对比计划、任务刷新及索引汇总
7821264 10 主题切换、跨标签复制与受限模型预览
b77c3c0 11 目录与百万索引压力测试
b745487 12 优化三元组索引、栏内标签和断点续传
5952ada 12b 隔离归档目录读取并补充媒体元数据
```
