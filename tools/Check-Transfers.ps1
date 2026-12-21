# Compile a private WinUI test host without modifying the production project or profile.
param([switch] $CompareExplorer, [switch] $MeasureSelection, [switch] $MeasureBatch, [switch] $CompareShellCopy, [switch] $MeasureBrowser, [switch] $MeasureListSelection, [switch] $MeasureStartup, [switch] $CompareStartup, [switch] $KeepHost, [switch] $SkipRecycleBin)
$ErrorActionPreference = 'Stop'
if ($CompareShellCopy) { $MeasureBatch = $true }
if ($CompareStartup) { $MeasureStartup = $true }
$modes = @($MeasureStartup, $MeasureBrowser, $MeasureListSelection, $CompareExplorer, $MeasureBatch, $MeasureSelection)
if (@($modes | Where-Object { $_ }).Count -gt 1) { throw 'Select one benchmark mode' }
if ($MeasureStartup) { $MeasureBrowser = $true }
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root ('bin/TransferCheck-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $project | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'Mika.App/Assets') -Destination $project -Recurse
$encoding = [Text.UTF8Encoding]::new($false)
Get-ChildItem (Join-Path $root 'Mika.App') -File | Where-Object Extension -In '.cs','.xaml','.csproj' | ForEach-Object {
    $source = [IO.File]::ReadAllText($_.FullName)
    $source = $source.Replace('../Mika.Core/', '../../Mika.Core/')
    $source = $source.Replace('System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData)', 'AppContext.BaseDirectory')
    $source = $source.Replace('Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)', 'AppContext.BaseDirectory')
    $source = $source.Replace('"Mika.OpenFolder"', '"Mika.Test." + Environment.ProcessId')
    $source = $source.Replace('window.Activate();', 'window.Activate(); window.AppWindow.Hide();')
    $source = $source.Replace('LoadSettings();', 'LoadSettings(); if (MikaApplication.WindowsOpen.Count == 0) Root.Loaded += ProbeTransfers;')
    if ($MeasureStartup) {
        $marks = switch ($_.Name) {
            'App.xaml.cs' {
                $source = $source.Replace('Mika.Core.UiText.Initialize(', 'StartupTiming.Mark("app"); Mika.Core.UiText.Initialize(')
                [ordered]@{ 'InitializeComponent();'='appXaml'; 'OpenWindow(null);'='activate'; 'Scheduler.Start();'='scheduler' }
            }
            'MainWindow.xaml.cs' {
                [ordered]@{ 'InitializeComponent();'='windowXaml'; 'LoadSettings();'='settings'; 'InitializeQueue();'='queue'; 'CurrentSession?.Active.RestoreJobs();'='restore' }
            }
            'BrowserPane.xaml.cs' {
                [ordered]@{ 'InitializeComponent();'='paneXaml'; 'Root.DataContext = Model;'='bindings' }
            }
        }
        if ($marks) {
            $source = $source.Replace('InitializeComponent();', 'StartupTiming.Mark("beforeXaml"); InitializeComponent();')
            foreach ($anchor in $marks.Keys) {
                if (!$source.Contains($anchor)) { throw "Missing timing anchor $anchor" }
                $source = $source.Replace($anchor, $anchor + ' StartupTiming.Mark("' + $marks[$anchor] + '");')
            }
        }
    }
    if ($source.Contains('SpecialFolder.LocalApplicationData')) { throw "Unexpected profile access in $($_.Name)" }
    [IO.File]::WriteAllText((Join-Path $project $_.Name), $source, $encoding)
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'TransferProbe.cs') -Destination $project
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'BrowserProbe.cs') -Destination $project
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ExplorerProbe.cs') -Destination $project
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'SelectionProbe.cs') -Destination $project
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ClipboardProbe.cs') -Destination $project
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'BatchProbe.cs') -Destination $project
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ShellCopyProbe.cs') -Destination $project
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'SearchProbe.cs') -Destination $project
$variants = if ($CompareStartup) { @('IL', 'ReadyToRun') } else { 'default' }
$hosts = @()
foreach ($variant in $variants) {
    $publish = Join-Path $project $(if ($variant -eq 'default') { 'out' } else { "out-$variant" })
    $options = @()
    if ($CompareStartup) { $options += "-p:PublishReadyToRun=$($variant -eq 'ReadyToRun')" }
    dotnet publish (Join-Path $project 'Mika.App.csproj') -c Release -r win-x64 --self-contained false -p:NuGetAudit=false @options --artifacts-path (Join-Path $project "obj/artifacts-$variant") -o $publish
    if ($LASTEXITCODE) { throw 'Test host build failed' }
    if ($CompareStartup) {
        $size = (Get-ChildItem -LiteralPath $publish -Filter '*.dll' -File | Measure-Object -Property Length -Sum).Sum
        $reader = [System.Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead((Join-Path $publish 'Mika.App.dll')))
        try {
            $native = $reader.PEHeaders.CorHeader.ManagedNativeHeaderDirectory.Size -gt 0
            if ($native -ne ($variant -eq 'ReadyToRun')) { throw "Unexpected compilation mode for $variant" }
        } finally { $reader.Dispose() }
        "BENCH publish variant=$variant dllBytes=$size"
    }
    if ($SkipRecycleBin) { New-Item -ItemType File -Path (Join-Path $publish 'skip-recycle-bin') | Out-Null }
    if ($CompareShellCopy) { New-Item -ItemType File -Path (Join-Path $publish 'compare-shell-copy') | Out-Null }
    if ($MeasureBatch) { New-Item -ItemType File -Path (Join-Path $publish 'measure-batch') | Out-Null }
    if ($MeasureListSelection) { New-Item -ItemType File -Path (Join-Path $publish 'measure-list-selection') | Out-Null }
    if ($MeasureSelection) { New-Item -ItemType File -Path (Join-Path $publish 'measure-selection') | Out-Null }
    if ($CompareExplorer) { New-Item -ItemType File -Path (Join-Path $publish 'compare-explorer') | Out-Null }
    $target = $publish
    if ($MeasureStartup) { New-Item -ItemType File -Path (Join-Path $publish 'measure-startup') | Out-Null }
    if ($MeasureBrowser) {
        $target = Join-Path $publish 'launch-files'
        New-Item -ItemType Directory -Path $target | Out-Null
        for ($i = 0; $i -lt 1000; $i++) {
            [IO.File]::Open((Join-Path $target ('file{0:D4}.txt' -f $i)), [IO.FileMode]::CreateNew).Dispose()
        }
    }
    $hosts += [pscustomobject]@{ Variant=$variant; Publish=$publish; Target=$target; Log=(Join-Path $publish 'probe.log') }
}
$timeout = if ($MeasureBrowser -or $MeasureBatch) { 600000 } elseif ($MeasureSelection) { 360000 } else { 180000 }
$last = if ($CompareStartup) { 16 } elseif ($MeasureBrowser) { 6 } else { 0 }
for ($iteration = 0; $iteration -le $last; $iteration++) {
    if ($CompareStartup -and $iteration -gt 0) { [array]::Reverse($hosts) }
    foreach ($run in $hosts) {
        $publish, $target, $log = $run.Publish, $run.Target, $run.Log
        $expected = 'PASS'
        if ($MeasureBrowser) {
            [IO.File]::WriteAllText((Join-Path $publish 'measure-browser'), $iteration.ToString(), $encoding)
            $expected = "PASS browser $iteration"
        }
        $process = Start-Process -FilePath (Join-Path $publish 'Mika.App.exe') -ArgumentList ('"' + $target + '"') -WorkingDirectory $publish -WindowStyle Hidden -PassThru
        if (!$process.WaitForExit($timeout)) { $process.Kill(); throw 'Test host timed out' }
        if ($process.ExitCode -ne 0 -or !(Test-Path -LiteralPath $log) -or (Get-Content -LiteralPath $log -Tail 1) -ne $expected) {
            if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Encoding utf8 }
            throw ('Transfer UI check failed, exit 0x{0:X8}' -f $process.ExitCode)
        }
        $process.Dispose()
    }
}
foreach ($run in $hosts) {
    if ($CompareStartup) {
        Get-Content -LiteralPath $run.Log -Encoding utf8 | ForEach-Object { "$_ variant=$($run.Variant)" }
    } else { Get-Content -LiteralPath $run.Log -Encoding utf8 }
}
# Keep failed hosts for diagnosis. Remove only this run's generated project,
# never a previously existing directory, a junction, or the published Mika app.
if (!$KeepHost) {
    $binPath = (Resolve-Path -LiteralPath (Join-Path $root 'bin')).Path
    $testPath = (Resolve-Path -LiteralPath $project).Path
    $testFolder = Get-Item -LiteralPath $testPath -Force
    if ($testFolder.Parent.FullName -ne $binPath -or $testPath -ne [IO.Path]::GetFullPath($project) -or
        $testFolder.Name -cnotmatch '^TransferCheck-[a-f0-9]{32}$' -or
        $testFolder.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected test project path' }
    if (Get-ChildItem -LiteralPath $testPath -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1) {
        throw 'Test project contains a reparse point'
    }
    Remove-Item -LiteralPath $testPath -Recurse -Force
}
