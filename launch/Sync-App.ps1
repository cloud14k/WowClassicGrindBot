#requires -Version 5.1
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Upload', 'Download')]
    [string]$Direction,
    [string]$InstallRoot = '',
    [string]$SettingsPath = ''
)

$ErrorActionPreference = 'Stop'

function Quote-ProcessArgument([string]$Value) {
    # Windows CommandLineToArgvW quoting, including a trailing backslash.
    if ($Value.IndexOfAny([char[]]@([char]0, [char]10, [char]13)) -ge 0) {
        throw '参数不能包含换行符或空字符。'
    }
    $escaped = [regex]::Replace($Value, '(\\*)"', '$1$1\"')
    $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}

function Find-WinScpGui([string]$ConfiguredPath, [string]$SettingsDirectory, [string]$Root) {
    if (-not [string]::IsNullOrWhiteSpace($ConfiguredPath)) {
        if (-not [IO.Path]::IsPathRooted($ConfiguredPath)) {
            $ConfiguredPath = Join-Path $SettingsDirectory $ConfiguredPath
        }
        # A console executable cannot display the synchronization checklist.
        if ([IO.Path]::GetExtension($ConfiguredPath) -ieq '.com') {
            $ConfiguredPath = [IO.Path]::ChangeExtension($ConfiguredPath, '.exe')
        }
        if (Test-Path -LiteralPath $ConfiguredPath -PathType Leaf) {
            return (Resolve-Path -LiteralPath $ConfiguredPath).Path
        }
        throw "找不到 WinSCP 图形程序：$ConfiguredPath"
    }

    $candidates = @(
        (Join-Path $SettingsDirectory 'WinSCP.exe'),
        (Join-Path $Root 'launch\WinSCP.exe'),
        (Join-Path $PSScriptRoot 'WinSCP.exe')
    )
    foreach ($directory in @(${env:ProgramFiles(x86)}, $env:ProgramFiles) + ($env:PATH -split ';')) {
        if (-not [string]::IsNullOrWhiteSpace($directory)) {
            $candidates += Join-Path $directory 'WinSCP.exe'
            $candidates += Join-Path $directory 'WinSCP\WinSCP.exe'
        }
    }
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }
    throw '找不到 WinSCP.exe。请把 WinSCP.exe 和 WinSCP.ini 放到 launch 目录，或设置 updater.json 的 WinScpPath。'
}

$temporaryIni = $null
$process = $null
try {
    if ([string]::IsNullOrWhiteSpace($InstallRoot)) {
        $InstallRoot = Split-Path -Parent $PSScriptRoot
    }
    $InstallRoot = (Resolve-Path -LiteralPath $InstallRoot).Path
    $appDirectory = Join-Path $InstallRoot 'app'
    if (-not (Test-Path -LiteralPath $appDirectory -PathType Container)) {
        throw "找不到 app 文件夹：$appDirectory"
    }
    if (($Direction -eq 'Upload') -and
        -not (Test-Path -LiteralPath (Join-Path $appDirectory 'espidf.exe') -PathType Leaf)) {
        throw "上传目录缺少 espidf.exe，请先发布程序：$appDirectory"
    }
    if ($Direction -eq 'Download') {
        foreach ($running in @(Get-Process -Name espidf -ErrorAction SilentlyContinue)) {
            if ([string]::IsNullOrWhiteSpace($running.Path) -or
                $running.Path.StartsWith($appDirectory + '\', [StringComparison]::OrdinalIgnoreCase)) {
                throw 'app 中的 espidf.exe 正在运行，请关闭程序后再下载更新。'
            }
        }
    }

    if ([string]::IsNullOrWhiteSpace($SettingsPath)) {
        $SettingsPath = Join-Path $InstallRoot 'launch\updater.json'
    }
    $SettingsPath = (Resolve-Path -LiteralPath $SettingsPath).Path
    $settingsDirectory = Split-Path -Parent $SettingsPath
    $settings = Get-Content -LiteralPath $SettingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $session = [string]$settings.WinScpSession
    $remoteDirectory = [string]$settings.RemoteApplicationDirectory
    if ([string]::IsNullOrWhiteSpace($session) -or $session.StartsWith('/') -or $session.StartsWith('-')) {
        throw 'updater.json 的 WinScpSession 必须是已保存的 WinSCP 站点名称。'
    }
    # Restrict this tool to the remote app subtree; never synchronize its parent.
    if (-not $remoteDirectory.StartsWith('/') -or
        $remoteDirectory.TrimEnd('/').Split('/')[-1] -cne 'app' -or
        $remoteDirectory -match '(^|/)\.\.?(/|$)') {
        throw 'RemoteApplicationDirectory 必须是以 /app 结尾的 FTP 绝对目录。'
    }
    $configuredExe = [string]$settings.WinScpPath
    if ([string]::IsNullOrWhiteSpace($configuredExe)) { $configuredExe = [string]$settings.WinScpComPath }
    $executable = Find-WinScpGui $configuredExe $settingsDirectory $InstallRoot

    $excluded = @(
        '*.pdb', '*.log', 'training-data/', 'logs/',
        'appsettings.json', 'addon_config.json', 'frame_config.json',
        'data_config.json', 'decision-settings.json', 'input-backend.json'
    ) + @($settings.PreservedPaths)
    $excluded = @($excluded | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)
    foreach ($item in $excluded) {
        if ($item -match '[|;\r\n]') { throw "PreservedPaths 包含无效的 WinSCP 文件掩码：$item" }
    }
    $fileMask = '|' + ($excluded -join '; ')

    # WinSCP native preview owns the checklist and applies exactly its selected
    # actions after OK. There is no second synchronize call that can add changes.
    # 64=preview, 1024=size, 4096=mirror (also compare older source files),
    # 2=avoid repeating individual overwrite prompts after checklist approval.
    # Time comparison stays enabled. Delete and selected-only flags stay off.
    $synchronizeParams = 64 + 1024 + 4096 + 2
    $mode = if ($Direction -eq 'Upload') { 0 } else { 1 } # WinSCP smRemote/smLocal
    $caption = if ($Direction -eq 'Upload') { '上传：本地 app → FTP' } else { '下载：FTP → 本地 app' }
    $logDirectory = Join-Path $InstallRoot 'logs\transfer'
    $logPath = Join-Path $logDirectory ("{0}-{1:yyyyMMdd-HHmmssfff}-{2}.log" -f $Direction, (Get-Date), $PID)
    $arguments = @($session, '/newinstance', "/log=$logPath", '/loglevel=0')

    $iniPath = [string]$settings.WinScpIniPath
    if (-not [string]::IsNullOrWhiteSpace($iniPath)) {
        if (-not [IO.Path]::IsPathRooted($iniPath)) { $iniPath = Join-Path $settingsDirectory $iniPath }
        if (-not (Test-Path -LiteralPath $iniPath -PathType Leaf)) { throw "找不到 WinScpIniPath：$iniPath" }
    }
    else {
        $iniPath = @(
            (Join-Path $settingsDirectory 'WinSCP.ini'),
            ([IO.Path]::ChangeExtension($executable, '.ini'))
        ) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    }

    if (-not $PSCmdlet.ShouldProcess("$appDirectory <-> $remoteDirectory", "打开 WinSCP 差异确认窗口：$caption")) {
        exit 0
    }
    [void](New-Item -ItemType Directory -Path $logDirectory -Force)
    if ($iniPath) {
        # Use a private copy so upload/download preferences do not alter the
        # original saved sessions or race with another WinSCP instance.
        $temporaryIni = Join-Path ([IO.Path]::GetTempPath()) ("twinkle14k-{0}.ini" -f [guid]::NewGuid().ToString('N'))
        Copy-Item -LiteralPath $iniPath -Destination $temporaryIni
        $arguments += "/ini=$temporaryIni"
    }
    # rawconfig also works with the existing portable WinSCP 5.13.3; the newer
    # /rawtransfersettings switch is intentionally not required.
    $arguments += @(
        # Saved sites may point at another Windows user's Desktop/Documents.
        # Override the initial directories before login, not just the later
        # /synchronize roots: WinSCP opens its local panel before comparing.
        '/rawsettings',
        "LocalDirectory=$appDirectory",
        "RemoteDirectory=$remoteDirectory",
        '/rawconfig',
        "Interface\SynchronizeMode=$mode",
        "Interface\SynchronizeParams=$synchronizeParams",
        'Interface\CopyParam\TransferMode=0',
        'Interface\CopyParam\PreserveTime=1',
        'Interface\CopyParam\FileNameCase=0',
        'Interface\CopyParam\NewerOnly=0',
        'Interface\CopyParam\Queue=0',
        "Interface\CopyParam\IncludeFileMask=$fileMask",
        '/defaults', '/synchronize', '//', $appDirectory, $remoteDirectory
    )

    Write-Host $caption -ForegroundColor Cyan
    Write-Host "本地目录：$appDirectory"
    Write-Host "FTP 目录：$remoteDirectory"
    Write-Host '正在比较。差异窗口中的左侧是本地，右侧是 FTP；勾选需要传输的项目。'
    Write-Host '点击“确定 / OK”才开始传输；点击“取消 / Cancel”则退出。' -ForegroundColor Yellow
    Write-Host '默认只新增或覆盖程序文件，删除操作不会自动勾选。配置、训练数据、日志和 Json 不参与同步。'
    Write-Host '比较依据：修改时间和大小；来源文件较旧也会列入差异。'
    Write-Host "日志：$logPath"

    $startInfo = New-Object Diagnostics.ProcessStartInfo
    $startInfo.FileName = $executable
    $startInfo.WorkingDirectory = Split-Path -Parent $executable
    $startInfo.UseShellExecute = $true
    $startInfo.WindowStyle = [Diagnostics.ProcessWindowStyle]::Normal
    $startInfo.Arguments = ($arguments | ForEach-Object { Quote-ProcessArgument $_ }) -join ' '
    $process = [Diagnostics.Process]::Start($startInfo)
    if ($null -eq $process) { throw '无法启动 WinSCP。' }
    $process.WaitForExit()
    # Cancellation is handled in WinSCP; do not report it as a successful sync.
    if ($process.ExitCode -gt 1) { throw "WinSCP 异常退出，退出码 $($process.ExitCode)。日志：$logPath" }
}
catch {
    Write-Host "操作未完成：$($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
finally {
    if ($null -ne $process) { $process.Dispose() }
    if ($temporaryIni) { Remove-Item -LiteralPath $temporaryIni -Force -ErrorAction SilentlyContinue }
}
exit 0
