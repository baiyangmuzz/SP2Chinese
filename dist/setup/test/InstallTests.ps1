$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$installer = (Resolve-Path (Join-Path $PSScriptRoot '..\..\install.ps1')).Path
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($installer, [ref]$null, [ref]$errors)
if ($errors.Count) { throw ($errors -join [Environment]::NewLine) }
foreach ($node in $ast.EndBlock.Statements) {
    if ($node -is [System.Management.Automation.Language.FunctionDefinitionAst]) {
        . ([scriptblock]::Create($node.Extent.Text))
    }
}

function Assert-Test([bool]$ok, [string]$name) {
    if (-not $ok) { throw $name }
    Write-Host "PASS $name"
}

$PackRoot = Join-Path ([IO.Path]::GetTempPath()) ('sp2-tests-' + [Guid]::NewGuid().ToString('N'))
$Payload = Join-Path $PackRoot 'payload'
$game = Join-Path $PackRoot 'game'
$manifest = Join-Path $PackRoot 'manifest.json'
$zip = Join-Path $PackRoot 'fixture.zip'
$newDict = Join-Path $PackRoot 'online.tsv'
$pluginRel = 'BepInEx/plugins/SP2Chinese'
$script:Silent = $true

try {
    $entries = @{
        'winhttp.dll' = 'loader'
        'doorstop_config.ini' = 'config'
        '.doorstop_version' = '1'
        'BepInEx/core/BepInEx.dll' = 'core'
        "$pluginRel/SP2Chinese.dll" = 'offline test plugin placeholder'
        "$pluginRel/dictionary_zh_cn.tsv" = "Gas`t油门`n"
        "$pluginRel/dict.build" = "202612210352`n"
        "$pluginRel/THIRD-PARTY-NOTICES.md" = 'notice'
        "$pluginRel/LICENSE-LGPL-2.1.txt" = 'license'
    }
    $files = @{}
    foreach ($rel in $entries.Keys) {
        $file = Join-Path $Payload $rel
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
        [IO.File]::WriteAllText($file, $entries[$rel])
        $files[$rel] = @{ sha256 = (Get-FileHash -LiteralPath $file).Hash.ToLower(); size = (Get-Item $file).Length }
    }
    $data = @{
        modVersion = '1.0.0'
        dictBuild = 202612210352
        dictRows = 1
        dictSha256 = $files["$pluginRel/dictionary_zh_cn.tsv"].sha256
        files = $files
    }
    [IO.File]::WriteAllText($manifest, ($data | ConvertTo-Json -Depth 5))
    [IO.File]::WriteAllText((Join-Path $Payload 'VERSION.txt'), '1.0.0')
    [IO.File]::WriteAllText($newDict, "Gas`t油门`nHelmet`t头盔`n")
    [IO.Compression.ZipFile]::CreateFromDirectory($Payload, $zip)
    foreach ($test in 'Cycle','RollbackTest','KeepDictTest') {
        $exe = Join-Path $PSScriptRoot "bin\Release\net48\$test.exe"
        & $exe $zip $manifest $newDict
        if ($LASTEXITCODE) { throw "$test failed" }
    }

    function Get-FirstVerifiedManifest {
        return (@{ modVersion = '1.0.0'; dictBuild = 202612221255; dictSha256 = (Get-FileHash $newDict).Hash } | ConvertTo-Json)
    }
    function Save-FileViaCurl([string]$url, [string]$outFile) {
        [IO.File]::Copy($newDict, $outFile, $true)
        return $true
    }

    $online = Invoke-UpdateCheck
    $result = Install-Payload $game $online
    $installed = Join-Path $result.PluginDir 'dictionary_zh_cn.tsv'
    Assert-Test ((Get-FileHash $installed).Hash -eq (Get-FileHash $newDict).Hash) 'PS online update'
    Assert-Test ((Get-PayloadBuild) -eq 202612210352) 'PS package unchanged'
    $result = Install-Payload $game $null
    Assert-Test ($result.KeptDict -and (Read-BuildFile $result.PluginDir) -eq 202612221255) 'PS offline reinstall'
    $manual = Join-Path $game 'BepInEx\_mod_backups\SP2Chinese-manual'
    [void][IO.Directory]::CreateDirectory($manual)
    foreach ($round in 1..4) { [void](Install-Payload $game $null) }
    Assert-Test ([IO.Directory]::Exists($manual) -and @(Get-PluginHistory $game).Count -eq 4) 'PS backup retention'
    $other = Join-Path $PackRoot 'other'
    [void][IO.Directory]::CreateDirectory($other)
    $foreign = Join-Path $other 'winhttp.dll'
    [IO.File]::WriteAllText($foreign, 'foreign')
    $rejected = $false
    try { [void](Install-Payload $other $null) } catch { $rejected = $true }
    Assert-Test ($rejected -and [IO.File]::ReadAllText($foreign) -eq 'foreign') 'PS conflicting loader preserved'
    $invalid = Join-Path $PackRoot 'invalid'
    [void][IO.Directory]::CreateDirectory($invalid)
    $rejected = $false
    try { [void](Install-Payload -dir $game -restore $invalid) } catch { $rejected = $true }
    Assert-Test ($rejected -and (Get-FileHash $installed).Hash -eq (Get-FileHash $newDict).Hash) 'PS rollback on error'
    $blocked = Join-Path $PackRoot 'blocked'
    [void][IO.Directory]::CreateDirectory((Join-Path $blocked 'BepInEx'))
    [IO.File]::WriteAllText((Join-Path $blocked 'BepInEx/plugins'), 'blocked')
    $rejected = $false
    try { [void](Install-Payload $blocked $null) } catch { $rejected = $true }
    Assert-Test ($rejected -and @(Get-ChildItem -LiteralPath $blocked -Recurse -File -Force).Count -eq 1) 'PS rollback on fresh install'
    Assert-Test ((ConvertTo-SafeProxyUrl '127.0.0.1:7890') -eq 'http://127.0.0.1:7890') 'PS proxy valid host:port'
    Assert-Test ($null -eq (ConvertTo-SafeProxyUrl '127.0.0.1:7890 -K evil')) 'PS proxy rejects flag injection'
    Assert-Test ($null -eq (ConvertTo-SafeProxyUrl '127.0.0.1:99999')) 'PS proxy rejects out-of-range port'
    Assert-Test ((Quote-CurlArg 'D:\Steam Library\SP2\') -eq '"D:\Steam Library\SP2\\"') 'PS Quote-CurlArg trailing backslash'
    Assert-Test (-not (Test-AllowedDictUrl 'https://gitee.com:8443/baiyangmuzz/sp2-chinese/raw/master/manifest.json')) 'PS URL rejects non-default port'
    Assert-Test ((Compare-SemVer '1.9.8' '1.9.8-beta.1') -gt 0) 'PS SemVer release beats prerelease'
    Assert-Test ((Compare-SemVer '1.9.8-beta.10' '1.9.8-beta.2') -gt 0) 'PS SemVer numeric prerelease order'
}
finally {
    if ([IO.Directory]::Exists($PackRoot)) { [IO.Directory]::Delete($PackRoot, $true) }
}
