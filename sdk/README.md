# Mika 声明式插件 SDK v1

复制 python.json 作为模板。修改唯一小写 Id、展示信息和不带点的 Extension，保存为 UTF-8 JSON，最大 16 KiB。单文件即安装包。当前宿主兼容基线 1.0.0，Api 必须为 1，不支持依赖。唯一权限 filter 和入口 extension 允许宿主以指定后缀检索用户当前目录，没有脚本、进程、网络或密钥接口。

在功能中心的插件页安装，核对清单后授权，再执行。撤销授权会禁止运行。使用 --safe-mode 启动禁止执行。调试时运行 dotnet test Mika.Tests --filter FullyQualifiedName~PluginCompatibility 并在 FilterPlugin.Validate 和 InstalledFilter.Run 处设断点。
