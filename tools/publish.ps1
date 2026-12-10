# 发布飞鸽多店工作台：加密核心资产 → 编译（无符号自包含 win-x64）→ Obfuscar 混淆加固 → 打安装包 → 生成 version.json →（加 -Upload 时）上传 COS
# 用法：powershell -File tools\publish.ps1 -Version 1.0.6 -Notes "修复…" [-Required] [-Upload]
# 上传需要环境变量 FEIGE_COS_SECRET_ID / FEIGE_COS_SECRET_KEY；桶与域名在 tools\publish.config.json
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Notes = "",
    [switch]$Required,
    [switch]$Upload
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$cfg = Get-Content (Join-Path $PSScriptRoot "publish.config.json") -Raw -Encoding UTF8 | ConvertFrom-Json
$appDir = Join-Path $root "发布\飞鸽多店工作台"
$outDir = Join-Path $root "发布\installer"
$symDir = Join-Path $root "发布\symbols"
$obfOut = Join-Path $root "发布\_obf_tmp"
$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw "没找到 Inno Setup 6（ISCC.exe）" }

Write-Host "1/5 刷新加密保险箱并编译 $Version（剥离 .pdb 与冗余语言包）…"
Push-Location $root
try {
    dotnet run (Join-Path $PSScriptRoot "pack_secrets.cs") | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "pack_secrets 失败" }
    dotnet tool restore | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet tool restore 失败" }
} finally {
    Pop-Location
}

if (Test-Path $appDir) {
    try { Remove-Item $appDir -Recurse -Force -ErrorAction Stop }
    catch {
        $appDir = Join-Path $root "发布\build-$Version"
        if (Test-Path $appDir) { Remove-Item $appDir -Recurse -Force }
    }
}
dotnet publish (Join-Path $root "FeigeWorkbench\FeigeWorkbench.csproj") -c Release -r win-x64 --self-contained true `
    -p:PublishReadyToRun=false -p:DebugType=none -p:DebugSymbols=false -p:SatelliteResourceLanguages=zh-Hans `
    -p:Version=$Version -o $appDir | Out-Host
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败" }
Get-ChildItem -Path $appDir -Include *.pdb,*.xml -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force

Write-Host "2/5 执行代码混淆与字符串隐藏（Obfuscar）…"
if (Test-Path $obfOut) { Remove-Item $obfOut -Recurse -Force }
New-Item -ItemType Directory -Force $obfOut | Out-Null
New-Item -ItemType Directory -Force $symDir | Out-Null
$obfCfgPath = Join-Path $obfOut "obfuscar.xml"
$obfXml = (Get-Content (Join-Path $PSScriptRoot "obfuscar.template.xml") -Raw -Encoding UTF8).
    Replace("{IN_PATH}", $appDir).
    Replace("{OUT_PATH}", $obfOut)
[IO.File]::WriteAllText($obfCfgPath, $obfXml, (New-Object Text.UTF8Encoding $false))

Push-Location $root
try {
    dotnet tool run obfuscar.console $obfCfgPath | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Obfuscar 混淆失败" }
} finally {
    Pop-Location
}

Copy-Item (Join-Path $obfOut "FeigeCore.dll") (Join-Path $appDir "FeigeCore.dll") -Force
Copy-Item (Join-Path $obfOut "飞鸽多店工作台.dll") (Join-Path $appDir "飞鸽多店工作台.dll") -Force
if (Test-Path (Join-Path $obfOut "Mapping.txt")) {
    Copy-Item (Join-Path $obfOut "Mapping.txt") (Join-Path $symDir "Mapping-$Version.txt") -Force
}
Remove-Item $obfOut -Recurse -Force

Write-Host "3/5 打安装包 …"
New-Item -ItemType Directory -Force $outDir | Out-Null
& $iscc "/DAppVersion=$Version" "/DSourceDir=$appDir" "/DOutputDir=$outDir" (Join-Path $root "installer\飞鸽多店工作台.iss") | Out-Host
if ($LASTEXITCODE -ne 0) { throw "ISCC 失败" }
$fileName = "飞鸽多店工作台-安装-$Version.exe"
$setup = Join-Path $outDir $fileName

Write-Host "4/5 生成 version.json …"
$asciiName = "feige-workbench-setup-$Version.exe"
$manifest = [ordered]@{
    version      = $Version
    fileName     = $fileName
    downloadUrl  = "$($cfg.publicBase)/$($cfg.prefix)/$asciiName"
    sha256       = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLower()
    length       = (Get-Item $setup).Length
    releaseNotes = $Notes
    required     = [bool]$Required
    publishedAt  = (Get-Date).ToString("yyyy-MM-ddTHH:mm:sszzz")
}
$manifestPath = Join-Path $outDir "version.json"
[IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json), (New-Object Text.UTF8Encoding $false))
Write-Host ($manifest | ConvertTo-Json)

if ($Upload) {
    Write-Host "5/5 上传 COS（先传安装包，最后传 version.json）…"
    python -I (Join-Path $PSScriptRoot "cos_upload.py") (Join-Path $PSScriptRoot "publish.config.json") $setup "$($cfg.prefix)/$asciiName" "application/octet-stream"
    if ($LASTEXITCODE -ne 0) { throw "上传安装包失败" }
    python -I (Join-Path $PSScriptRoot "cos_upload.py") (Join-Path $PSScriptRoot "publish.config.json") $manifestPath "$($cfg.prefix)/version.json" "application/json"
    if ($LASTEXITCODE -ne 0) { throw "上传 version.json 失败" }
    Write-Host "已发布：$($cfg.publicBase)/$($cfg.prefix)/version.json"
} else {
    Write-Host "5/5 未上传（加 -Upload 才会上传）。安装包：$setup"
}