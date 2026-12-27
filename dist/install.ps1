<#
================================================================
 SimplePlanes 2 简体中文汉化 · 安装器

 作者    白杨木 (baiyangmuzz)
 QQ 群   1128992783
 项目    https://github.com/baiyangmuzz/SP2Chinese

 功能：
   [1] 检查更新并安装  —— 官方 raw / jsDelivr 多源校验拉取 manifest 与词库
   [2] 卸载汉化        —— 清理插件文件，BepInEx 本体不受影响
   [3] 回滚到历史版本  —— 自动保留最近 3 次安装记录

 说明：
   - 网络请求一律走系统自带 curl.exe（PowerShell 的 .NET TLS 栈
     与 hosts 劫持型加速器反代握手会失败，curl 无此问题）
   - 所有下载均以 manifest 记录的 SHA256 校验完整性
   - 游戏目录自动定位：注册表 → 全部 Steam 库 → 弹窗 → 手输
================================================================
#>

param(
    [string]$GameDir,
    [switch]$Yes,
    [switch]$Silent,
    [switch]$Uninstall,
    [switch]$TestUpdate,
    [switch]$NoGui
)

$ErrorActionPreference = 'Stop'
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$PackRoot = $ScriptDir
$Payload = Join-Path $PackRoot 'payload'

# manifest.json 的签名公钥（RSA-2048 / SHA-256）。与 tools/manifest_sig.py、
# src/ManifestSignature.cs 保持一致。
$script:ManifestPublicKeyXml = '<RSAKeyValue><Modulus>reDvLDpv6ojen8LRfYBb1MvVhuzhVwB05r8m8BsZjrIs7dmsfdK2xhWe8fuy+xPvCkjFwPM98AOukYiDrSmjL9Kwbhp/oP9klJCtDGxqL7NtpG7Wnl7gGBYmVEHKRouXLTIKyGEBvcbloP5QE8fV1E2WduXleDLm8NyCeGvuP4pvprua3w2nI/pQNofxPQ18jHzmXFm9tg0iF0cWWK9MvZsOfv2vJKf2PootRzNnI77aQVB6FTRDZSJIWpUI7LYQJ0jrjeoTfIvu+48KgvxkkHDRfksyt4G2BZDs0ePL2qwJxZWZ+BOi3IXGzj7NOCmql6ZmWjW8rTgw7h7zs1rpnQ==</Modulus><Exponent>AQAB</Exponent></RSAKeyValue>'

# 非诊断模式需要管理员权限写入 Program Files 下的游戏目录；
# 在 PowerShell 侧用强类型参数重新提权，避免经由 cmd.exe 拼接原始参数引发转义注入。
if (-not $TestUpdate) {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        $psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $relaunch = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $MyInvocation.MyCommand.Path)
        if ($GameDir)   { $relaunch += @('-GameDir', $GameDir) }
        if ($Yes)       { $relaunch += '-Yes' }
        if ($Silent)    { $relaunch += '-Silent' }
        if ($Uninstall) { $relaunch += '-Uninstall' }
        if ($NoGui)     { $relaunch += '-NoGui' }
        try {
            Start-Process -FilePath $psExe -ArgumentList $relaunch -Verb RunAs
            exit 0
        }
        catch {
            Write-Warning '请求管理员权限失败，请右键以管理员身份运行。'
            exit 1
        }
    }
}

# 单实例互斥：与单文件 EXE 安装器共用同一互斥锁名称，防止双安装器并发改动同一游戏目录。
$script:InstanceMutex = $null

# 图形界面：WinForms 窗体（仅依赖系统自带 PowerShell 5.1 + .NET Framework）。
# 无人值守开关（-Silent / -Yes / -Uninstall / -TestUpdate）一律走纯控制台路径，
# 保证 CI、脚本调用与老用户的行为完全不变。-NoGui 可强制回退到旧版数字菜单。
$UseGui = (-not $Silent -and -not $Yes -and -not $Uninstall -and
           -not $TestUpdate -and -not $NoGui -and
           [Environment]::UserInteractive)
if ($UseGui -and -not (Test-Path (Join-Path $ScriptDir 'Gui.ps1'))) { $UseGui = $false }

# GUI 模式下长等待期间泵一下消息循环，避免窗口变「未响应」。
$script:PumpUi = $null

$ownsMutex = $false
try {
    $script:InstanceMutex = New-Object System.Threading.Mutex($false, 'Local\SP2Chinese.Setup.Instance')
    try { $ownsMutex = $script:InstanceMutex.WaitOne(0) }
    catch [System.Threading.AbandonedMutexException] { $ownsMutex = $true }
    if (-not $ownsMutex) {
        $msg = '另一个汉化安装器正在运行，请先关掉它再试。'
        if ($UseGui) {
            Add-Type -AssemblyName System.Windows.Forms | Out-Null
            [void][System.Windows.Forms.MessageBox]::Show($msg, 'SimplePlanes 2 汉化',
                [System.Windows.Forms.MessageBoxButtons]::OK,
                [System.Windows.Forms.MessageBoxIcon]::Warning)
        }
        else { Write-Warning $msg }
        exit 1
    }
}
catch {
    Write-Warning ('创建单实例互斥锁失败：' + $_.Exception.Message)
}


function Wait-Key([string]$msg = '按回车关闭窗口') {
    Write-Host ''
    Read-Host ("  " + $msg)
}

function Write-Head($text) {
    $line = '  ' + ([string][char]0x2550) * 54
    Write-Host ''
    Write-Host $line -ForegroundColor DarkCyan
    Write-Host ('    >>  ' + $text) -ForegroundColor Cyan
    Write-Host $line -ForegroundColor DarkCyan
}

function Write-Ok($text)    { Write-Host ('  +  ' + $text) -ForegroundColor Green }
function Write-Warn2($text) { Write-Host ('  !  ' + $text) -ForegroundColor Yellow }
function Write-Err($text)   { Write-Host ('  x  ' + $text) -ForegroundColor Red }

# 单行原地刷新进度条：20 格，每 5% 刷新一次，文件间 25ms 间隔使推进平滑
$script:LastBarPct = -1
function Show-Bar([int]$pct, [string]$text) {
    if ($script:Silent -or $script:GuiMode) { return }
    if ($pct -gt 100) { $pct = 100 }
    $step = [int]($pct / 5) * 5
    if ($step -eq $script:LastBarPct) { return }
    $script:LastBarPct = $step
    $w = 20
    $filled = [int][math]::Round($w * $pct / 100)
    $bar = ([string][char]0x2588) * $filled + ([string][char]0x2591) * ($w - $filled)
    $label = $text
    if ($label.Length -gt 40) { $label = $label.Substring(0, 40) }
    $label = $label.PadRight(42)
    Write-Host ("`r  {0} {1,3}%  {2}  " -f $bar, $pct, $label) -NoNewline -ForegroundColor Cyan
}
function Hide-Bar {
    if ($script:Silent -or $script:GuiMode) { return }
    $script:LastBarPct = -1
    Write-Host ""
}


function Get-SteamLibraries {
    $libs = New-Object System.Collections.Generic.List[string]
    $steam = $null

    foreach ($key in @('HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam')) {
        if (-not (Test-Path $key)) { continue }
        $props = Get-ItemProperty $key -ErrorAction SilentlyContinue
        if ($props -and $props.SteamPath)  { $steam = $props.SteamPath;  break }
        if ($props -and $props.InstallPath){ $steam = $props.InstallPath; break }
    }

    if ($steam) {
        # 注册表习惯给正斜杠（d:/steam），vdf 给反斜杠，统一后再去重，免得同一个库试两遍
        $steam = $steam.Replace('/', '\').TrimEnd('\')
        if (-not $libs.Contains($steam)) { $libs.Add($steam) }

        $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
        if (Test-Path $vdf) {
            $text = Get-Content $vdf -Raw -Encoding UTF8
            foreach ($m in [regex]::Matches($text, '"path"\s+"([^"]+)"')) {
                $p = $m.Groups[1].Value.Replace('\\', '\').TrimEnd('\')
                if ($p -and -not $libs.Contains($p)) { $libs.Add($p) }
            }
        }
    }
    return $libs
}

function Test-GameDir([string]$dir) {
    if ([string]::IsNullOrWhiteSpace($dir)) { return $false }
    if (-not (Test-Path (Join-Path $dir 'SimplePlanes 2.exe')))  { return $false }
    if (-not (Test-Path (Join-Path $dir 'SimplePlanes 2_Data'))) { return $false }
    return $true
}

function Find-GameDir {
    $tried = New-Object System.Collections.Generic.List[string]

    # 1) Steam 库（注册表 + libraryfolders.vdf）
    foreach ($lib in Get-SteamLibraries) {
        $candidate = Join-Path $lib 'steamapps\common\SimplePlanes 2'
        $tried.Add($candidate) | Out-Null
        if (Test-GameDir $candidate) { return $candidate }
    }

    # 2) 所有本地盘符下的常见位置
    foreach ($drive in (Get-PSDrive -PSProvider FileSystem -ErrorAction SilentlyContinue)) {
        foreach ($rel in @('steamapps\common\SimplePlanes 2', 'SteamLibrary\steamapps\common\SimplePlanes 2',
                           'Steam\steamapps\common\SimplePlanes 2', 'Games\SimplePlanes 2',
                           'SimplePlanes 2')) {
            $candidate = Join-Path $drive.Root $rel
            $tried.Add($candidate) | Out-Null
            if (Test-GameDir $candidate) { return $candidate }
        }
    }
    return $null
}

$script:DetectedGameDir = $null
$script:DetectDone = $false

function Get-DetectedGameDir {
    # 首页状态和安装流程共用一次扫描结果，避免每次重扫全部盘符
    if (-not $script:DetectDone) {
        $script:DetectedGameDir = Find-GameDir
        $script:DetectDone = $true
    }
    return $script:DetectedGameDir
}

function Select-GameFolderViaDialog {
    <#
      原生文件夹选择窗口。比让人去找地址栏粘贴友好得多，尤其是群友里
      不知道自己游戏装在哪块盘的那些。

      两条实现路径：先试 WinForms（Windows 10/11 的现代对话框），
      失败再退回 Shell.Application 的 BrowseForFolder；都不可用时返回 $null，
      由调用方转成粘贴路径。
    #>
    $start = $null
    foreach ($lib in Get-SteamLibraries) {
        $candidate = Join-Path $lib 'steamapps\common'
        if (Test-Path $candidate) { $start = $candidate; break }
    }

    try {
        Add-Type -AssemblyName System.Windows.Forms -ErrorAction Stop
        $dialog = New-Object System.Windows.Forms.FolderBrowserDialog
        $dialog.Description = '请选择 SimplePlanes 2 的安装文件夹（里面应当有 SimplePlanes 2.exe）'
        $dialog.ShowNewFolderButton = $false
        if ($start) { $dialog.SelectedPath = $start }
        $result = $dialog.ShowDialog()
        $chosen = $dialog.SelectedPath
        $dialog.Dispose()
        if ($result -eq [System.Windows.Forms.DialogResult]::OK) { return $chosen }
        return $null                       # 用户取消
    }
    catch {
        # WinForms 装不出来（精简系统 / 被策略拦住），换 COM
    }

    try {
        $shell = New-Object -ComObject Shell.Application
        $folder = $shell.BrowseForFolder(0, '请选择 SimplePlanes 2 的安装文件夹', 0, $start)
        if ($folder -ne $null) { return $folder.Self.Path }
    }
    catch {
        # 两条路都不可用
    }
    return $null
}

function Ask-GameDir {
    # 无人值守（测试 / 脚本调用）时绝不弹窗、绝不等待输入，直接失败交给调用方处理
    if ($Silent) { return $null }

    Write-Host ''
    Write-Host '  没能自动找到游戏目录。' -ForegroundColor Yellow
    Write-Host '  不知道装在哪？Steam 里右键游戏 → 管理 → 浏览本地文件，地址栏就是。' -ForegroundColor DarkGray

    if (-not $Silent) {
        Write-Host ''
        Write-Host '  回车打开文件夹选择窗口，或输入 p 改为粘贴路径：' -ForegroundColor Yellow -NoNewline
        $choice = Read-Host
        if ($choice -notmatch '^[Pp]') {
            for ($i = 0; $i -lt 3; $i++) {
                $picked = Select-GameFolderViaDialog
                if (-not $picked) { break }                 # 用户点了取消
                if (Test-GameDir $picked) { return $picked }
                Write-Err '选中的文件夹里没有 SimplePlanes 2.exe，请选游戏根目录。'
                Write-Host '  （不是里面的 SimplePlanes 2_Data，也不是 Steam 的 common 文件夹）' -ForegroundColor DarkGray
            }
            if (-not $picked) { Write-Host '  已取消选择，改为手动粘贴。' -ForegroundColor DarkGray }
        }
    }

    Write-Host ''
    Write-Host '  把游戏文件夹路径粘贴进来（拖动文件夹到窗口也行）：' -ForegroundColor Gray
    for ($i = 0; $i -lt 5; $i++) {
        $typed = Read-Host '  游戏目录'
        if ([string]::IsNullOrWhiteSpace($typed)) { continue }
        $typed = $typed.Trim('"').Trim("'").TrimEnd('\')
        if (Test-GameDir $typed) { return $typed }
        Write-Err '这个目录里没有 SimplePlanes 2.exe，再试一次。'
    }
    return $null
}

function Get-GameProcess([string]$dir) {
    $procs = @(Get-Process -Name 'SimplePlanes 2' -ErrorAction SilentlyContinue)
    if ($procs.Count -eq 0) { return @() }

    # 同一台电脑可能运行多份游戏，只处理所选安装目录。
    $full = [IO.Path]::GetFullPath((Join-Path $dir 'SimplePlanes 2.exe'))
    $hit = @()
    foreach ($p in $procs) {
        $path = $null
        try { $path = $p.Path } catch { $path = $null }
        if (-not $path) { throw '无法确认正在运行的游戏路径，请先退出游戏。' }
        if ([string]::Equals($path, $full, [StringComparison]::OrdinalIgnoreCase)) { $hit += $p }
    }
    return $hit
}


function Read-BuildFile([string]$pluginDir) {
    $p = Join-Path $pluginDir 'dict.build'
    $v = 0
    if (Test-Path $p) {
        try { [void][long]::TryParse((Get-Content $p -Raw).Trim(), [ref]$v) } catch {}
    }
    return $v
}

function Get-PayloadBuild {
    return Read-BuildFile (Join-Path $Payload 'BepInEx\plugins\SP2Chinese')
}

function Read-LoadedVersion([string]$pluginDir) {
    $p = Join-Path $pluginDir 'loaded-build.txt'
    if (-not (Test-Path $p)) { return '' }
    try {
        $line = (Get-Content $p -Raw).Trim()
        if (-not $line) { return '' }
        return ($line -split "`t")[0].Trim()
    } catch { return '' }
}

function Get-InstalledInfo([string]$dir) {
    $pluginDir = Join-Path $dir 'BepInEx\plugins\SP2Chinese'
    $info = [ordered]@{
        HasBepInEx     = Test-Path (Join-Path $dir 'BepInEx\core\BepInEx.dll')
        HasPlugin      = Test-Path (Join-Path $pluginDir 'SP2Chinese.dll')
        HasDict        = Test-Path (Join-Path $pluginDir 'dictionary_zh_cn.tsv')
        PluginDir      = $pluginDir
        InstalledBuild = Read-BuildFile $pluginDir
        InstalledVer   = Read-LoadedVersion $pluginDir
    }
    return $info
}

function Show-Status {
    $statusDir = $null
    if ($GameDir -and (Test-GameDir $GameDir)) { $statusDir = $GameDir }
    elseif ($script:DetectedGameDir -and (Test-GameDir $script:DetectedGameDir)) { $statusDir = $script:DetectedGameDir }
    else { $statusDir = Get-DetectedGameDir }

    $dirText = '未自动找到（选择功能后再定位）'
    $installedText = '未安装汉化'
    if (Test-GameDir $statusDir) {
        $dirText = $statusDir
        $ii = Get-InstalledInfo $statusDir
        if ($ii.HasPlugin) {
            $verText = if ($ii.InstalledVer) { 'v' + $ii.InstalledVer } else { '已安装（版本未记录）' }
            $buildText = if ($ii.InstalledBuild -gt 0) { '词库 build ' + $ii.InstalledBuild } else { '词库 build 未知' }
            $installedText = $verText + '，' + $buildText
        }
    }

    Write-Host ('    >  安装包    v{0}  词库 build {1}' -f $script:PackageVersion, $script:PackageBuild) -ForegroundColor Gray
    Write-Host ('    >  游戏目录  {0}' -f $dirText) -ForegroundColor Gray
    Write-Host ('    >  已装版本  {0}' -f $installedText) -ForegroundColor Gray
    Write-Host ''
}


# 只信任项目自身的分发域名（Gitee、GitHub raw 与 jsDelivr 官方节点），并强制校验 RSA-2048 签名。
# 网络不通时静默降级到随包版本，不信任第三方未受控镜像。
function ConvertTo-SafeProxyUrl([string]$rawHostPort) {
    if ([string]::IsNullOrWhiteSpace($rawHostPort)) { return $null }
    $t = $rawHostPort.Trim()
    if ($t -notmatch '^([A-Za-z0-9.-]+|\[[0-9A-Fa-f:]+\]):(\d{1,5})$') { return $null }
    $port = [int]$Matches[2]
    if ($port -lt 1 -or $port -gt 65535) { return $null }
    return ('http://' + $t)
}

function Get-SystemProxy {
    # 读 Windows 的 IE/WinINET 代理设置（如 "127.0.0.1:8080" 或 "http=...;https=..."），严格校验 host:port。
    try {
        $reg = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
        if ($reg.ProxyEnable -ne 1 -or -not $reg.ProxyServer) { return $null }
        $sv = [string]$reg.ProxyServer
        if ($sv -match '(?:^|;)https=([^;]+)') { return (ConvertTo-SafeProxyUrl $Matches[1]) }
        if ($sv -match '(?:^|;)http=([^;]+)')  { return (ConvertTo-SafeProxyUrl $Matches[1]) }
        return (ConvertTo-SafeProxyUrl $sv)
    } catch {}
    return $null
}

function Get-ManifestUrls {
    $jd = "gh/baiyangmuzz/SP2Chinese@main/manifest.json"
    return @(
        "https://gitee.com/baiyangmuzz/sp2-chinese/raw/master/manifest.json",
        ("https://fastly.jsdelivr.net/" + $jd),
        ("https://cdn.jsdelivr.net/" + $jd),
        "https://raw.githubusercontent.com/baiyangmuzz/SP2Chinese/main/manifest.json"
    )
}

function Get-DictionaryUrls {
    $gitee = "https://gitee.com/baiyangmuzz/sp2-chinese/raw/master/dictionary_zh_cn.tsv"
    $raw = "https://raw.githubusercontent.com/baiyangmuzz/SP2Chinese/main/dictionary_zh_cn.tsv"
    $jd  = "gh/baiyangmuzz/SP2Chinese@main/dictionary_zh_cn.tsv"
    return @(
        $gitee,
        $raw,
        ("https://fastly.jsdelivr.net/" + $jd),
        ("https://cdn.jsdelivr.net/" + $jd)
    )
}

# 按 Windows CommandLineToArgvW 规则转义参数，正确处理空格、双引号与末尾反斜杠。
function Quote-CurlArg([string]$a) {
    if ($null -eq $a) { return '""' }
    if ($a.Length -gt 0 -and $a -notmatch '[\s"]') { return $a }
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append('"')
    $bs = 0
    for ($i = 0; $i -lt $a.Length; $i++) {
        $c = $a[$i]
        if ($c -eq '\') {
            $bs++
        }
        elseif ($c -eq '"') {
            [void]$sb.Append('\', $bs * 2 + 1).Append('"')
            $bs = 0
        }
        else {
            if ($bs -gt 0) { [void]$sb.Append('\', $bs); $bs = 0 }
            [void]$sb.Append($c)
        }
    }
    if ($bs -gt 0) { [void]$sb.Append('\', $bs * 2) }
    [void]$sb.Append('"')
    return $sb.ToString()
}

function Test-AllowedDictUrl([string]$url) {
    try {
        if ([string]::IsNullOrWhiteSpace($url)) { return $false }
        if ($url.Contains('..') -or $url.Contains('\') -or
            $url.IndexOf('%2e', [StringComparison]::OrdinalIgnoreCase) -ge 0 -or
            $url.IndexOf('%5c', [StringComparison]::OrdinalIgnoreCase) -ge 0) {
            return $false
        }
        $u = [Uri]$url
        if (-not $u.IsAbsoluteUri -or $u.Scheme -ne 'https' -or -not $u.IsDefaultPort) { return $false }
        if (-not [string]::IsNullOrEmpty($u.UserInfo) -or
            -not [string]::IsNullOrEmpty($u.Query) -or
            -not [string]::IsNullOrEmpty($u.Fragment)) {
            return $false
        }
        $h = $u.Host.ToLowerInvariant()
        $p = $u.AbsolutePath
        if ($h -eq 'raw.githubusercontent.com' -or $h -eq 'github.com') {
            return $p.StartsWith('/baiyangmuzz/SP2Chinese/', [StringComparison]::OrdinalIgnoreCase)
        }
        if ($h -eq 'gitee.com') {
            return $p.StartsWith('/baiyangmuzz/sp2-chinese/', [StringComparison]::OrdinalIgnoreCase)
        }
        if ($h -eq 'cdn.jsdelivr.net' -or $h -eq 'fastly.jsdelivr.net') {
            return ($p.StartsWith('/gh/baiyangmuzz/SP2Chinese/', [StringComparison]::OrdinalIgnoreCase) -or
                    $p.StartsWith('/gh/baiyangmuzz/SP2Chinese@', [StringComparison]::OrdinalIgnoreCase))
        }
        return $false
    }
    catch { return $false }
}

function Invoke-Curl([string]$url, [string]$outFile, [int]$connectTimeout = 3, [int]$maxTime = 20, [string]$proxy = $null) {
    $curlExe = Join-Path $env:SystemRoot 'System32\curl.exe'
    if (-not (Test-Path -LiteralPath $curlExe)) { $curlExe = 'curl.exe' }
    $base = @('-s', '--connect-timeout', [string]$connectTimeout, '-m', [string]$maxTime)
    if ($proxy) { $base += @('-x', $proxy) }
    $argv = $base + @('-o', $outFile, '--', $url)
    if ($script:PumpUi) {
        # GUI 模式下不能直接 & curl 阻塞 UI 线程（下载最长 120 秒，窗口会变未响应）。
        $argLine = ($argv | ForEach-Object { Quote-CurlArg ([string]$_) }) -join ' '
        $p = Start-Process -FilePath $curlExe -ArgumentList $argLine -NoNewWindow -PassThru
        while (-not $p.HasExited) {
            & $script:PumpUi
            Start-Sleep -Milliseconds 100
        }
        $code = $p.ExitCode
        return ($code -eq 0 -and (Test-Path $outFile) -and (Get-Item $outFile).Length -gt 0)
    }
    & $curlExe @argv 2>$null
    return ($LASTEXITCODE -eq 0 -and (Test-Path $outFile) -and (Get-Item $outFile).Length -gt 0)
}

# 字节下载：manifest / 签名文件都必须按原始字节校验，并限制最大体积防 DoS。
function Get-BytesViaCurl([string]$url, [int]$connectTimeout = 2, [int]$maxTime = 6, [int]$maxBytes = 262144) {
    $tmp = [IO.Path]::GetTempFileName()
    try {
        $proxy = Get-SystemProxy
        if (-not (Invoke-Curl -url $url -outFile $tmp -connectTimeout $connectTimeout -maxTime $maxTime -proxy $proxy)) { return $null }
        if (Test-Path $tmp) {
            $len = (Get-Item $tmp).Length
            if ($len -gt 0 -and $len -le $maxBytes) { return [IO.File]::ReadAllBytes($tmp) }
        }
        return $null
    }
    catch { return $null }
    finally { Remove-Item $tmp -Force -ErrorAction SilentlyContinue }
}

function Test-ManifestSignature([byte[]]$manifest, [byte[]]$sigFile) {
    if ($null -eq $manifest -or $null -eq $sigFile -or $sigFile.Length -eq 0 -or $sigFile.Length -gt 4096) { return $false }
    $rsa = $null
    try {
        $sig = [Convert]::FromBase64String([Text.Encoding]::ASCII.GetString($sigFile).Trim())
        $rsa = New-Object System.Security.Cryptography.RSACryptoServiceProvider
        $rsa.PersistKeyInCsp = $false
        $rsa.FromXmlString($script:ManifestPublicKeyXml)
        return $rsa.VerifyData($manifest, [System.Security.Cryptography.CryptoConfig]::MapNameToOID('SHA256'), $sig)
    }
    catch { return $false }
    finally { if ($rsa) { $rsa.Dispose() } }
}

function ConvertFrom-Utf8Bytes([byte[]]$bytes) {
    if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) {
        return [Text.Encoding]::UTF8.GetString($bytes, 3, $bytes.Length - 3)
    }
    return [Text.Encoding]::UTF8.GetString($bytes)
}

function Get-VerifiedManifest([string]$url) {
    $bytes = Get-BytesViaCurl $url
    if (-not $bytes) { return $null }
    $sig = Get-BytesViaCurl ($url + '.sig')
    if (-not (Test-ManifestSignature $bytes $sig)) { return $null }
    $txt = ConvertFrom-Utf8Bytes $bytes
    if (-not (Test-ManifestText $txt)) { return $null }
    return $txt
}

function Get-FirstVerifiedManifest {
    $allUrls = Get-ManifestUrls

    $i = 0
    foreach ($u in $allUrls) {
        $i++
        Show-Bar ([int](100 * $i / $allUrls.Count)) ("探测 " + $i + "/" + $allUrls.Count + "  " + ([uri]$u).Host)
        $txt = Get-VerifiedManifest $u
        if ($txt) { Hide-Bar; return $txt }
    }
    Hide-Bar
    return $null
}

function Test-ManifestText([string]$txt) {
    if (-not $txt) { return $false }
    $t = $txt.Trim()
    if (-not $t.EndsWith("}") -or $t.Length -lt 40) { return $false }
    # 只做一个轻量结构检查：必须含项目自己的版本/哈希字段，挡住错误页与伪造 JSON。
    return ($t -match '"dictSha256"\s*:' -and $t -match '"modVersion"\s*:')
}

# 下载体的硬上限：词库当前约 795 KB，留足余量同时挡住超大文件 DoS。
$script:MaxDownloadBytes = 8 * 1024 * 1024

function Save-FileViaCurl([string]$url, [string]$outFile, [long]$expectedSize = 0) {
    # 和 Get-BytesViaCurl 一样要读系统代理：Watt Toolkit 系统代理模式下，
    # 直连 GitHub 会握手失败，只有走代理才能下载词库。
    $proxy = Get-SystemProxy
    if (-not (Invoke-Curl -url $url -outFile $outFile -connectTimeout 3 -maxTime 120 -proxy $proxy)) {
        return $false
    }
    if (-not (Test-Path $outFile)) { return $false }
    $len = (Get-Item $outFile).Length
    if ($len -le 0) { return $false }
    if ($len -gt $script:MaxDownloadBytes) {
        Write-Warn2 ("下载体超过大小上限（{0} > {1}），已丢弃" -f $len, $script:MaxDownloadBytes)
        Remove-Item $outFile -Force -ErrorAction SilentlyContinue
        return $false
    }
    if ($expectedSize -gt 0 -and $len -ne $expectedSize) {
        Write-Warn2 ("下载体大小与 manifest 不符（{0} != {1}），已丢弃" -f $len, $expectedSize)
        Remove-Item $outFile -Force -ErrorAction SilentlyContinue
        return $false
    }
    return $true
}

function Compare-SemVer([string]$a, [string]$b) {
    function Parse-Ver([string]$raw) {
        if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
        $s = $raw.Trim()
        if ($s.Length -gt 0 -and ($s[0] -eq 'v' -or $s[0] -eq 'V')) { $s = $s.Substring(1) }
        $plus = $s.IndexOf('+')
        if ($plus -ge 0) { $s = $s.Substring(0, $plus) }
        $pre = @()
        $dash = $s.IndexOf('-')
        if ($dash -ge 0) {
            $prePart = $s.Substring($dash + 1)
            if ([string]::IsNullOrEmpty($prePart)) { return $null }
            $pre = $prePart.Split('.')
            foreach ($p in $pre) { if ([string]::IsNullOrEmpty($p)) { return $null } }
            $s = $s.Substring(0, $dash)
        }
        $nums = @()
        foreach ($seg in $s.Split('.')) {
            if ($seg -notmatch '^\d+$') { return $null }
            $nums += [int]$seg
        }
        return @{ Nums = $nums; Pre = $pre }
    }
    $pa = Parse-Ver $a
    $pb = Parse-Ver $b
    if (-not $pa -or -not $pb) { return $null }
    $len = [Math]::Max($pa.Nums.Count, $pb.Nums.Count)
    for ($i = 0; $i -lt $len; $i++) {
        $va = if ($i -lt $pa.Nums.Count) { $pa.Nums[$i] } else { 0 }
        $vb = if ($i -lt $pb.Nums.Count) { $pb.Nums[$i] } else { 0 }
        if ($va -ne $vb) { return $va.CompareTo($vb) }
    }
    if ($pa.Pre.Count -eq 0 -and $pb.Pre.Count -eq 0) { return 0 }
    if ($pa.Pre.Count -eq 0) { return 1 }
    if ($pb.Pre.Count -eq 0) { return -1 }
    $minPre = [Math]::Min($pa.Pre.Count, $pb.Pre.Count)
    for ($i = 0; $i -lt $minPre; $i++) {
        if ($pa.Pre[$i] -ceq $pb.Pre[$i]) { continue }
        $na = $pa.Pre[$i] -match '^\d+$'
        $nb = $pb.Pre[$i] -match '^\d+$'
        if ($na -and $nb) { return ([int]$pa.Pre[$i]).CompareTo([int]$pb.Pre[$i]) }
        if ($na -ne $nb) { return $(if ($na) { -1 } else { 1 }) }
        return [string]::CompareOrdinal($pa.Pre[$i], $pb.Pre[$i])
    }
    return $pa.Pre.Count.CompareTo($pb.Pre.Count)
}

function Invoke-UpdateCheck {
    # 依次尝试全部源；全部失败时静默降级到安装包内版本，绝不阻塞安装
    Write-Host '  正在检查更新……' -ForegroundColor Gray
    $mf = $null

    if ($TestUpdate) {
        # 诊断模式：逐个串行尝试并打印每个源的结果，便于定位是哪一段网络不通
        $urls = Get-ManifestUrls
        $i = 0
        foreach ($u in $urls) {
            $i++
            $h = ([uri]$u).Host
            Write-Host ("  [{0}/{1}] {2} ……" -f $i, $urls.Count, $h) -ForegroundColor DarkGray -NoNewline
            $bytes = Get-BytesViaCurl $u
            if (-not $bytes) { Write-Host " 不通" -ForegroundColor DarkGray; continue }
            $sig = Get-BytesViaCurl ($u + '.sig')
            if (-not (Test-ManifestSignature $bytes $sig)) {
                Write-Host " 签名无效" -ForegroundColor Yellow
                continue
            }
            $txt = ConvertFrom-Utf8Bytes $bytes
            try {
                $mf = $txt | ConvertFrom-Json
                Write-Host (" 成功（签名有效）" ) -ForegroundColor Green
                break
            } catch {
                $msg = $_.Exception.Message
                Write-Host (" 解析失败: " + $msg.Substring(0, [Math]::Min(50, $msg.Length))) -ForegroundColor Yellow
                Write-Host ("      内容开头: " + $txt.Substring(0, [Math]::Min(40, $txt.Length))) -ForegroundColor DarkGray
            }
        }
    }
    else {
        $json = Get-FirstVerifiedManifest
        if ($json) {
            try { $mf = $json | ConvertFrom-Json } catch { $mf = $null }
        }
    }
    if (-not $mf) {
        Write-Host ''
        Write-Warn2 '连不上更新源，或清单签名无效，已跳过在线更新。'
        Write-Host '  本次使用安装包自带的词库，汉化照常可用。' -ForegroundColor Gray

        # hosts 劫持残留：加速器退出后没清理 hosts，所有 GitHub 域名仍然指向
        # 127.0.0.1，此时连本机一个已关闭的服务，比不加速还糟。
        $hijacked = $false
        try {
            $hostsPath = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
            if (Test-Path $hostsPath) {
                $hit = Select-String -Path $hostsPath -Pattern '^\s*127\.0\.0\.1\s+.*(githubusercontent|github\.com|jsdelivr)' -ErrorAction SilentlyContinue
                $hijacked = ($null -ne $hit)
            }
        } catch {}
        if ($hijacked) {
            Write-Host '  检测到 hosts 里仍有 GitHub 域名被指向 127.0.0.1。' -ForegroundColor Yellow
            Write-Host '  这是加速器（Watt Toolkit / Steam++）退出后没清理干净：' -ForegroundColor DarkGray
            Write-Host '  重新打开加速器，或在它的设置里执行“恢复 hosts”。' -ForegroundColor DarkGray
        }
        else {
            Write-Host '  想要最新词库：开着 Watt Toolkit / Steam++ 的 GitHub 加速再选一次 [1]。' -ForegroundColor DarkGray
        }
        return $null
    }
    Write-Host ''

    # 插件本体更新：只提示，不自动替换 DLL
    $verFile = Join-Path $Payload 'VERSION.txt'
    $localVer = if (Test-Path $verFile) { (Get-Content $verFile -Raw).Trim() } else { '' }
    # 只有远程版本确实更高才提示升级；仅仅"版本不同"（例如线上还是旧版）
    # 不代表有新东西，误报会让用户以为自己的包过期了。
    $newer = $false
    if ($mf.modVersion -and $mf.modVersion -ne $localVer) {
        $cmp = Compare-SemVer ([string]$mf.modVersion) $localVer
        $newer = ($null -ne $cmp -and $cmp -gt 0)
    }
    if ($newer) {
        Write-Warn2 ("  GitHub 上有插件新版本 v{0}（安装包内 v{1}）。" -f $mf.modVersion, $localVer)
        Write-Host ("  建议先到 {0} 下载完整包；本次继续安装包内版本。" -f $mf.update.release) -ForegroundColor DarkGray
    }

    if ($TestUpdate -or $newer) { return $null }
    $remoteBuild = [long]$mf.dictBuild
    $expectedSha = [string]$mf.dictSha256
    if ($remoteBuild -le (Get-PayloadBuild)) { return $null }
    if ($expectedSha -notmatch '^[0-9a-f]{64}$') { throw '线上清单缺少有效的词库哈希' }
    $expectedSize = [long]$mf.files.'BepInEx/plugins/SP2Chinese/dictionary_zh_cn.tsv'.size
    $dictUrls = @()
    $seenUrls = @{}
    $candidates = @()
    if ($mf.update -and $mf.update.dictionaryGitee) { $candidates += [string]$mf.update.dictionaryGitee }
    if ($mf.update -and $mf.update.dictionary) { $candidates += [string]$mf.update.dictionary }
    $candidates += Get-DictionaryUrls
    foreach ($cand in $candidates) {
        if ($cand -and (Test-AllowedDictUrl $cand) -and -not $seenUrls.ContainsKey($cand.ToLowerInvariant())) {
            $seenUrls[$cand.ToLowerInvariant()] = $true
            $dictUrls += $cand
        }
    }

    $download = [IO.Path]::GetTempFileName()
    try {
        foreach ($url in $dictUrls) {
            if (-not (Save-FileViaCurl $url $download $expectedSize)) { continue }
            if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ne $expectedSha) { continue }
            return [pscustomobject]@{
                Bytes = [IO.File]::ReadAllBytes($download)
                Sha256 = $expectedSha
                Build = $remoteBuild
            }
        }
        Write-Warn2 '词库下载或校验失败，将使用已验证的本地版本。'
    }
    finally { [IO.File]::Delete($download) }
}

function New-BackupPath([string]$root, [string]$prefix) {
    $name = $prefix + (Get-Date -Format 'yyyyMMdd-HHmmss')
    $path = Join-Path $root $name
    for ($n = 2; Test-Path -LiteralPath $path; $n++) { $path = Join-Path $root "$name-$n" }
    return $path
}

function Get-PluginHistory([string]$dir) {
    $root = Join-Path $dir 'BepInEx\_mod_backups'
    if (-not (Test-Path $root)) { return @() }
    return @(Get-ChildItem -LiteralPath $root -Directory -Filter 'SP2Chinese-*' |
        Sort-Object LastWriteTime -Descending)
}

function Prune-History([string]$dir) {
    $limits = @{ install = 3; uninstall = 3; rollback = 2 }
    try {
        foreach ($item in Get-PluginHistory $dir) {
            if ($item.Name -notmatch '^SP2Chinese-(uninstalled-|pre-rollback-)?\d{8}-\d{6}(-\d+)?$') { continue }
            $kind = if ($item.Name -like '*-uninstalled-*') { 'uninstall' }
                    elseif ($item.Name -like '*-pre-rollback-*') { 'rollback' }
                    else { 'install' }
            $limits[$kind]--
            if ($limits[$kind] -lt 0) {
                if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                    [IO.Directory]::Delete($item.FullName, $false)
                }
                else {
                    Remove-Item -LiteralPath $item.FullName -Recurse -Force
                }
            }
        }
    }
    catch { Write-Warn2 ('清理历史备份失败：' + $_.Exception.Message) }
}

function Show-Rollback([string]$dir) {
    $hist = @(Get-PluginHistory $dir | Where-Object {
        [IO.File]::Exists((Join-Path $_.FullName 'SP2Chinese.dll')) -and
        [IO.File]::Exists((Join-Path $_.FullName 'dictionary_zh_cn.tsv'))
    })
    if (-not $hist -or $hist.Count -eq 0) {
        Write-Warn2 '没有可回滚的历史版本（每次安装都会自动记录一个）。'
        return
    }
    Write-Host ''
    $cur = Get-InstalledInfo $dir
    if ($cur.HasPlugin) {
        $curVer = if ($cur.InstalledVer) { 'v' + $cur.InstalledVer } else { '已安装' }
        $curBuild = if ($cur.InstalledBuild -gt 0) { [string]$cur.InstalledBuild } else { '未知' }
        Write-Host ("  当前：{0}  词库 build {1}" -f $curVer, $curBuild) -ForegroundColor White
    }
    else {
        Write-Host '  当前：未安装' -ForegroundColor White
    }
    Write-Host '  可回滚的历史版本：' -ForegroundColor White
    for ($i = 0; $i -lt $hist.Count; $i++) {
        $folder = $hist[$i].FullName
        $v = Read-LoadedVersion $folder
        $b = Read-BuildFile $folder
        $verText = if ($v) { 'v' + $v } else { 'v?' }
        $buildText = if ($b -gt 0) { [string]$b } else { '未知' }
        $tag = if ($hist[$i].Name -like '*uninstalled*') { '  [卸载备份]' } else { '' }
        Write-Host ("    [{0}] {1}  {2}  词库 build {3}{4}" -f `
            ($i + 1), $hist[$i].LastWriteTime.ToString('yyyy-MM-dd HH:mm'), $verText, $buildText, $tag)
    }
    Write-Host '    [0] 返回主菜单'
    $n = 0
    if ($script:GuiMode -and (Get-Command Gui-SelectRollback -ErrorAction SilentlyContinue)) {
        # GUI 模式：用下拉窗体选择，避免 Read-Host 阻塞 UI 线程。
        $labels = @()
        for ($i = 0; $i -lt $hist.Count; $i++) {
            $folder = $hist[$i].FullName
            $v = Read-LoadedVersion $folder
            $b = Read-BuildFile $folder
            $verText = if ($v) { 'v' + $v } else { 'v?' }
            $buildText = if ($b -gt 0) { [string]$b } else { '未知' }
            $tag = if ($hist[$i].Name -like '*uninstalled*') { '  [卸载备份]' } else { '' }
            $labels += ("{0}  {1}  词库 build {2}{3}" -f `
                $hist[$i].LastWriteTime.ToString('yyyy-MM-dd HH:mm'), $verText, $buildText, $tag)
        }
        $n = Gui-SelectRollback $labels
    }
    else {
        $c = Read-Host '  回滚到哪一个'
        if (-not [int]::TryParse($c, [ref]$n)) { $n = 0 }
    }
    if ($n -lt 1 -or $n -gt $hist.Count) {
        Write-Host '  已返回。' -ForegroundColor DarkGray
        return
    }
    $chosen = $hist[$n - 1]
    $chosenVer = Read-LoadedVersion $chosen.FullName
    [void](Install-Payload -dir $dir -restore $chosen.FullName)
    $chosenText = if ($chosenVer) { 'v' + $chosenVer } else { '所选版本' }
    Write-Ok ("已回滚到 {0}（{1}）。重启游戏生效。" -f $chosen.Name, $chosenText)
}

function Assert-FileDigest([string]$path, [string]$expected) {
    if ($expected -notmatch '^[0-9a-f]{64}$' -or
        (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $expected) {
        throw "文件校验失败：$path"
    }
}

function Get-PackageFiles {
    $manifest = Get-Content -LiteralPath (Join-Path $PackRoot 'manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $files = @{}
    foreach ($entry in $manifest.files.PSObject.Properties) {
        $rel = $entry.Name
        if ($rel -notmatch '^(winhttp\.dll|doorstop_config\.ini|\.doorstop_version|BepInEx/(core|plugins/SP2Chinese)/[\w.-]+)$' -or
            [IO.Path]::GetFileName($rel) -in @('.', '..')) { throw "无效的文件路径：$rel" }
        $files[$rel] = $entry.Value.sha256
        Assert-FileDigest (Join-Path $Payload $rel) $files[$rel]
    }
    foreach ($name in 'SP2Chinese.dll','dictionary_zh_cn.tsv','dict.build','THIRD-PARTY-NOTICES.md','LICENSE-LGPL-2.1.txt') {
        if (-not $files.ContainsKey("BepInEx/plugins/SP2Chinese/$name")) { throw "清单缺少 $name" }
    }
    return $files
}

function Install-Payload([string]$dir, $update, [string]$restore) {
    $info = Get-InstalledInfo $dir
    $plugin = $info.PluginDir
    $history = Join-Path $dir 'BepInEx\_mod_backups'
    $stage = Join-Path $history ('.install-' + [Guid]::NewGuid().ToString('N'))
    $prepared = Join-Path $stage 'SP2Chinese'
    $added = New-Object 'System.Collections.Generic.List[string]'
    $runtime = @{}
    $backup = $null
    $published = $false
    $keep = $false
    try {
        [void][IO.Directory]::CreateDirectory($stage)
        if ($restore) {
            $prefix = 'SP2Chinese-pre-rollback-'
            Copy-Item -LiteralPath $restore -Destination $prepared -Recurse
        }
        else {
            $prefix = 'SP2Chinese-'
            $files = Get-PackageFiles
            $packageBuild = Get-PayloadBuild
            $build = $packageBuild
            if ($update -and $update.Build -gt $build) { $build = $update.Build }
            else { $update = $null }
            $keep = $info.HasDict -and $info.InstalledBuild -gt $packageBuild -and $info.InstalledBuild -ge $build
            [void][IO.Directory]::CreateDirectory($prepared)
            foreach ($rel in $files.Keys) {
                $source = Join-Path $Payload $rel
                $hash = $files[$rel]
                if ($rel -like 'BepInEx/plugins/SP2Chinese/*') {
                    $name = [IO.Path]::GetFileName($rel)
                    $target = Join-Path $prepared $name
                    if ($name -in @('dictionary_zh_cn.tsv','dict.build')) {
                        if ($keep) {
                            $source = Join-Path $plugin $name
                            $hash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
                        }
                        elseif ($update) {
                            if ($name -eq 'dict.build') {
                                [IO.File]::WriteAllText($target, ([string]$build + [char]10))
                                if ((Read-BuildFile $prepared) -ne $build) { throw '构建号写入失败' }
                            }
                            else {
                                [IO.File]::WriteAllBytes($target, $update.Bytes)
                                Assert-FileDigest $target $update.Sha256
                            }
                            continue
                        }
                    }
                }
                else {
                    if ($info.HasBepInEx -and $rel -like 'BepInEx/core/*') { continue }
                    $destination = Join-Path $dir $rel
                    if ([IO.File]::Exists($destination)) {
                        if (-not $info.HasBepInEx) { Assert-FileDigest $destination $hash }
                        continue
                    }
                    $target = Join-Path $stage ([string]$runtime.Count)
                    $runtime[$target] = $destination
                }
                [IO.File]::Copy($source, $target)
                Assert-FileDigest $target $hash
            }
        }

        foreach ($file in $runtime.GetEnumerator()) {
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file.Value))
            [IO.File]::Move($file.Key, $file.Value)
            $added.Add($file.Value)
        }
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($plugin))
        if ([IO.Directory]::Exists($plugin)) {
            $path = New-BackupPath $history $prefix
            [IO.Directory]::Move($plugin, $path)
            $backup = $path
            [IO.Directory]::SetLastWriteTimeUtc($backup, [DateTime]::UtcNow)
        }
        [IO.Directory]::Move($prepared, $plugin)
        $published = $true
        foreach ($name in 'SP2Chinese.dll','dictionary_zh_cn.tsv') {
            if (-not [IO.File]::Exists((Join-Path $plugin $name))) { throw "插件缺少 $name" }
        }
    }
    catch {
        $reason = $_.Exception.Message
        $errors = @()
        try {
            if ($published) { [IO.Directory]::Move($plugin, $prepared) }
            if ($backup) { [IO.Directory]::Move($backup, $plugin) }
        } catch { $errors += $_.Exception.Message }
        foreach ($path in $added) {
            try { [IO.File]::Delete($path) } catch { $errors += $_.Exception.Message }
        }
        if ($errors.Count) { throw ($reason + "。恢复未完成，请检查 $history " + ($errors -join '；')) }
        throw $reason
    }
    finally {
        if ([IO.Directory]::Exists($stage)) {
            try { [IO.Directory]::Delete($stage, $true) }
            catch { Write-Warn2 ("暂存目录清理失败：" + $_.Exception.Message) }
        }
    }

    Prune-History $dir
    return [pscustomobject]@{
        PluginDir = $plugin
        KeptDict = $keep
        BackupName = [IO.Path]::GetFileName($backup)
    }
}

function Uninstall-Plugin([string]$dir) {
    $pluginDir = Join-Path $dir 'BepInEx\plugins\SP2Chinese'
    if (-not (Test-Path $pluginDir)) {
        Write-Warn2 '没有找到已安装的汉化插件，无需卸载。'
        return
    }
    $backupRoot = Join-Path $dir 'BepInEx\_mod_backups'
    New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
    $moved = New-BackupPath $backupRoot 'SP2Chinese-uninstalled-'
    [IO.Directory]::Move($pluginDir, $moved)
    [IO.Directory]::SetLastWriteTimeUtc($moved, [DateTime]::UtcNow)
    Prune-History $dir
    Write-Ok ("汉化已卸载（已移到 BepInEx\_mod_backups\{0}，没有删除）" -f (Split-Path $moved -Leaf))
    Write-Host '  BepInEx 本体保留，其他模组不受影响。' -ForegroundColor DarkGray
}


# 控制台头部横幅与项目信息只在纯控制台模式打印。GUI 模式下窗体标题栏与副标题
# 已经显示版本 / 作者 / QQ 群，若在这里先打到 cmd 会留下一个「黑窗口 + GUI」双窗口，
# 且这些输出发生在 Gui.ps1 加载之前，无法被日志重定向捕获。
if (-not $UseGui) {
    Write-Head 'SimplePlanes 2 简体中文汉化'
}

# 项目信息：优先读包内 manifest，读不到用默认
$mfAuthor = '白杨木'
$mfGroup  = '1128992783'
$mfRepo   = 'github.com/baiyangmuzz/SP2Chinese'
$mfPath0  = Join-Path $PackRoot 'manifest.json'
if (Test-Path $mfPath0) {
    try {
        $mf0 = Get-Content $mfPath0 -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($mf0.author)     { $mfAuthor = $mf0.author }
        if ($mf0.qqGroup)    { $mfGroup  = $mf0.qqGroup }
        if ($mf0.repository) { $mfRepo   = ($mf0.repository -replace '^https://', '') }
    } catch {}
}
if (-not $UseGui) {
    Write-Host ''
    Write-Host ('    >  作者      {0}' -f $mfAuthor) -ForegroundColor Gray
    Write-Host ('    >  QQ 群     {0}' -f $mfGroup) -ForegroundColor Gray
    Write-Host ('    >  项目      {0}' -f $mfRepo) -ForegroundColor Gray
}

if (-not (Test-Path $Payload)) {
    Write-Err '安装包不完整：缺少 payload 目录。请重新解压整个压缩包。'
    Wait-Key
    exit 1
}

$script:PackageVersion = ''
$verFile = Join-Path $Payload 'VERSION.txt'
if (Test-Path $verFile) { $script:PackageVersion = (Get-Content $verFile -Raw).Trim() }
$script:PackageBuild = Get-PayloadBuild

# 非交互模式只打印一次状态；交互模式在每次菜单刷新时打印，装完/卸载后能看到最新状态。
if ($Silent -or $Yes -or $Uninstall -or $TestUpdate) { Show-Status }

# -TestUpdate：只跑更新检查（网络诊断），不安装任何文件
if ($TestUpdate) {
    try { [void](Invoke-UpdateCheck) }
    catch { Write-Err ('更新检查失败：' + $_.Exception.Message) }
    $d = Join-Path $Payload 'BepInEx\plugins\SP2Chinese\dictionary_zh_cn.tsv'
    Write-Host ''
    Write-Host ("  字典行数  {0}" -f (Get-Content $d -Encoding UTF8 | Measure-Object -Line).Lines)
    Write-Host ("  字典型号  {0}" -f (Get-FileHash $d -Algorithm SHA256).Hash.ToLower().Substring(0, 12))
    exit 0
}

function Ensure-GameDir {
    # 定位游戏目录，整个会话只定位一次
    if ($script:GameDir -and (Test-GameDir $script:GameDir)) { return $script:GameDir }
    $d = Get-DetectedGameDir
    if (-not (Test-GameDir $d)) { $d = Ask-GameDir }
    if (-not $d) {
        Write-Err '无法确定游戏目录。'
        Wait-Key
        exit 1
    }
    $script:GameDir = $d
    $script:DetectedGameDir = $d
    Write-Host ''
    Write-Host ("  游戏目录  {0}" -f $d) -ForegroundColor White
    return $d
}

function Stop-RunningGame([string]$dir) {
    $proc = Get-GameProcess $dir
    if ($proc.Count -eq 0) { return $true }
    if ($Silent -or $Yes) {
        Write-Err '游戏正在运行，请先完全退出游戏再重试。'
        return $false
    }
    Write-Host ''
    Write-Warn2 '游戏正在运行，插件文件会被占用。'
    Write-Host '  请先在游戏里保存进度，然后正常退出游戏。' -ForegroundColor Gray
    Write-Host '  退出后会自动继续，最多等 30 秒。' -ForegroundColor DarkGray

    for ($waited = 1; $waited -le 30; $waited++) {
        if ($script:PumpUi) {
            for ($k = 0; $k -lt 10; $k++) { & $script:PumpUi; Start-Sleep -Milliseconds 100 }
        }
        else { Start-Sleep -Seconds 1 }
        $proc = Get-GameProcess $dir
        if ($proc.Count -eq 0) {
            Write-Ok '游戏已退出，继续安装。'
            return $true
        }
        if ($waited % 5 -eq 0) {
            Write-Host ("  等待游戏退出…… {0}/30 秒" -f $waited) -ForegroundColor DarkGray
        }
    }

    Write-Host ''
    Write-Warn2 '游戏还在运行。强制关闭会丢失未保存的进度。'
    $answer = Read-Host '  强制关闭并继续？(y/N)'
    if ($answer -match '^[Yy]') {
        Write-Host '  正在强制关闭游戏……' -ForegroundColor Gray
        $proc | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 3
        return $true
    }
    return $false
}

function Show-InstallSummary([string]$dir, $result) {
    $dict = Join-Path $result.PluginDir 'dictionary_zh_cn.tsv'
    $rows = 0
    if (Test-Path $dict) { $rows = (Get-Content $dict -Encoding UTF8 | Measure-Object -Line).Lines }
    $build = Read-BuildFile $result.PluginDir
    $verText = if ($script:PackageVersion) { 'v' + $script:PackageVersion } else { '未知' }
    $buildText = if ($build -gt 0) { [string]$build } else { '未知' }
    $dictNote = if ($result.KeptDict) { '（保留机器上较新的版本）' } else { '' }
    Write-Host ''
    Write-Host ('    安装包    {0}' -f $verText) -ForegroundColor Gray
    Write-Host ('    词库      {0} 条{1}' -f $rows, $dictNote) -ForegroundColor Gray
    Write-Host ('    词库构建  {0}' -f $buildText) -ForegroundColor Gray
    Write-Host ('    游戏目录  {0}' -f $dir) -ForegroundColor Gray
    if ($result.BackupName) { Write-Host ('    旧版备份  {0}' -f $result.BackupName) -ForegroundColor Gray }
    Write-Host '    校验      通过' -ForegroundColor Gray
}

function Invoke-InstallFlow([string]$dir) {
    $update = $null
    try { $update = Invoke-UpdateCheck }
    catch { Write-Warn2 ('跳过在线更新：' + $_.Exception.Message) }

    if (Get-GameProcess $dir) {
        Write-Err '游戏已启动，已取消安装。'
        return $false
    }
    try { $result = Install-Payload -dir $dir -update $update }
    catch {
        Write-Err $_.Exception.Message
        return $false
    }
    Write-Head '安装完成'
    Show-InstallSummary $dir $result
    Write-Host '  启动游戏即可，首次进入可能需要等待字体加载。' -ForegroundColor Green
    return $true
}

if ($UseGui) {
    # ---------------- 图形界面（默认）----------------
    . (Join-Path $ScriptDir 'Gui.ps1')
    Show-GuiInstaller
    exit 0
}
elseif (-not $Silent -and -not $Yes -and -not $Uninstall) {
    # ---------------- 回退：数字 + 回车菜单（-NoGui）----------------
    while ($true) {
        $tri = '>'
        $sep = '  ' + ([string][char]0x2500) * 54
        Write-Host ''
        Show-Status
        Write-Host $sep -ForegroundColor DarkGray
        Write-Host ''
        Write-Host ('    [1] ' + $tri + '  检查更新并安装') -ForegroundColor White
        Write-Host ('    [2] ' + $tri + '  卸载汉化') -ForegroundColor White
        Write-Host ('    [3] ' + $tri + '  回滚到历史版本') -ForegroundColor White
        Write-Host ('    [0] ' + $tri + '  退出') -ForegroundColor DarkGray
        Write-Host ''
        Write-Host $sep -ForegroundColor DarkGray
        $c = Read-Host ('    ' + $tri + ' 请选择 (0-3)')

        if ($null -eq $c -or $c -eq '' -or $c -eq '0') { break }  # 0 或输入耗尽(EOF)退出

        if ($c -eq '1') {
            $d = Ensure-GameDir
            if (-not (Stop-RunningGame $d)) { continue }
            [void](Invoke-InstallFlow $d)
            Wait-Key "`n  按回车返回菜单"
        }
        elseif ($c -eq '2') {
            $d = Ensure-GameDir
            if (-not (Stop-RunningGame $d)) { continue }
            Uninstall-Plugin $d
            Wait-Key "`n  按回车返回菜单"
        }
        elseif ($c -eq '3') {
            $d = Ensure-GameDir
            if (-not (Stop-RunningGame $d)) { continue }
            Show-Rollback $d
            Wait-Key "`n  按回车返回菜单"
        }
    }
    exit 0
}

# ---------------- 单次执行（-Silent / -Uninstall / -Yes）----------------

$GameDir = Ensure-GameDir
if (-not (Stop-RunningGame $GameDir)) { exit 1 }

try {
    if ($Uninstall) {
        Uninstall-Plugin $GameDir
    }
    else {
        if (-not (Invoke-InstallFlow $GameDir)) { Wait-Key; exit 1 }
    }
}
catch {
    Write-Err $_.Exception.Message
    Wait-Key
    exit 1
}

if (-not $Silent) { Wait-Key '按回车关闭窗口' }
