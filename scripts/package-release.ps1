[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version = '0.1.0',
    [ValidateSet('win-x64')]
    [string]$RuntimeIdentifier = 'win-x64',
    [switch]$IncludeModels,
    [switch]$SkipValidation
)

$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$releaseRoot = [IO.Path]::GetFullPath((Join-Path $projectRoot "artifacts/releases/v$Version"))
$stagingRoot = Join-Path $releaseRoot 'staging'
$selfContainedPublishRoot = Join-Path $stagingRoot 'publish-self-contained'
$frameworkPublishRoot = Join-Path $stagingRoot 'publish-framework-dependent'
$liteName = "Pry-v$Version-$RuntimeIdentifier-lite"
$minimalName = "Pry-v$Version-$RuntimeIdentifier-minimal"
$minimalStickersName = "Pry-v$Version-$RuntimeIdentifier-minimal-with-stickers"
$stickersPackName = "Pry-v$Version-stickers-pry"
$fullName = "Pry-v$Version-$RuntimeIdentifier-full"
$liteRoot = Join-Path $stagingRoot $liteName
$minimalRoot = Join-Path $stagingRoot $minimalName
$minimalStickersRoot = Join-Path $stagingRoot $minimalStickersName
$stickersPackRoot = Join-Path $stagingRoot $stickersPackName
$fullRoot = Join-Path $stagingRoot $fullName

function Assert-UnderArtifacts([string]$Path) {
    $artifactsRoot = [IO.Path]::GetFullPath((Join-Path $projectRoot 'artifacts'))
    $resolved = [IO.Path]::GetFullPath($Path)
    if (-not $resolved.StartsWith($artifactsRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to modify a path outside artifacts: $resolved"
    }
}

function Assert-CleanWorkingTree {
    # release-manifest 里那个 sourceCommit 只有在"包里的代码 == 那个 commit"时才是真话。
    # 旧脚本只跑 `git diff --check`（那只报空白），脏树照样出包：写着真 SHA、装的却是未提交代码，
    # "main／tag／包同一 SHA"就成了纸面承诺。这道门无条件执行（连 -SkipValidation 都不放过它），
    # 因为它守的是发行的可审计性，不是可选的验证步骤。
    $status = @(& git -C $projectRoot status --porcelain | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($LASTEXITCODE -ne 0) { throw "git status failed with exit code $LASTEXITCODE" }
    if ($status.Count -gt 0) {
        # 被 .gitignore 排除的 runtime/ 与 models/ 不会出现在这里，所以"运行库只作打包输入、不入版本控制"
        # 这条不受影响；但任何未跟踪或已改动的受跟踪文件都必须先处理掉才准出包。
        throw ("Refusing to package from a dirty working tree. Commit or remove these first:`n" + ($status -join "`n"))
    }
    $full = (& git -C $projectRoot rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $full -notmatch '^[0-9a-fA-F]{40}$') {
        throw 'Cannot resolve a full HEAD commit for the release manifest.'
    }
}

function Invoke-Checked([string]$FilePath, [string[]]$Arguments) {
    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$FilePath failed with exit code $LASTEXITCODE"
    }
}

function Copy-DirectoryContents([string]$Source, [string]$Destination) {
    if (-not (Test-Path -LiteralPath $Source -PathType Container)) {
        throw "Required directory is missing: $Source"
    }
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    Copy-Item -Path (Join-Path $Source '*') -Destination $Destination -Recurse -Force
}

function Copy-InferenceRuntime([string]$Destination) {
    $source = Join-Path $projectRoot 'runtime'
    if (-not (Test-Path -LiteralPath (Join-Path $source 'llama-server.exe') -PathType Leaf)) {
        throw "Required inference runtime is missing: $source"
    }
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    Copy-Item -LiteralPath (Join-Path $source 'llama-server.exe') -Destination $Destination -Force
    Get-ChildItem -LiteralPath $source -Filter '*.dll' -File |
        Copy-Item -Destination $Destination -Force
}

function Add-ModelFile([string]$RelativePath, [string]$ExpectedSha256) {
    $source = Join-Path $projectRoot $RelativePath
    if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
        throw "Required model is missing: $RelativePath"
    }
    $actual = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $ExpectedSha256) {
        throw "Model checksum mismatch: $RelativePath (got $actual)"
    }
    $destination = Join-Path $fullRoot $RelativePath
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination) | Out-Null
    try {
        New-Item -ItemType HardLink -Path $destination -Target $source | Out-Null
    }
    catch {
        Copy-Item -LiteralPath $source -Destination $destination -Force
    }
}

function Strip-BuiltInStickers([string]$PackageRoot) {
    $stickersDir = Join-Path $PackageRoot 'Resources/Stickers'
    if (Test-Path -LiteralPath $stickersDir) {
        Remove-Item -LiteralPath $stickersDir -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $stickersDir | Out-Null
    [IO.File]::WriteAllText((Join-Path $stickersDir 'manifest.json'), "[]`n", (New-Object Text.UTF8Encoding($false)))
    @"
本发行包为「极简干净框架包（minimal）」，默认不附带 EmoteLab 普莱表情图片与范例动图桌宠，外带视觉资源仅保留纯代码内置矢量桌宠。

如需启用内置表情，可使用以下任意一种方式：
1. 安装官方默认表情包：下载 Pry-v$Version-stickers-pry.zip，将其中 Resources/Stickers/ 内容解压覆盖到本目录，然后在软件「表情管理」中点击「重新扫描」（或重启软件）。
2. 软件内直接添加：打开「表情管理」，点击「+ 导入到内置」或「+ 导入我的表情」。
3. 手动放入自定义图片：直接将 .png / .gif / .webp / .jpg 图片复制到本目录，在「表情管理」点击「重新扫描」，文件名会自动识别为表情名称与默认情绪标签。
"@ | Set-Content -LiteralPath (Join-Path $stickersDir 'README.txt') -Encoding utf8

    # Minimal clean framework keeps ONLY pure-code vector desktop pets (strips bundled animated sample pet)
    $desktopPetsDir = Join-Path $PackageRoot 'Resources/DesktopPets'
    if (Test-Path -LiteralPath $desktopPetsDir) {
        Remove-Item -LiteralPath $desktopPetsDir -Recurse -Force
    }
}

function Copy-PackageDocuments([string]$PackageRoot) {
    Copy-Item -LiteralPath (Join-Path $projectRoot 'README.md') -Destination $PackageRoot
    Copy-Item -LiteralPath (Join-Path $projectRoot 'LICENSE') -Destination $PackageRoot
    Copy-Item -LiteralPath (Join-Path $projectRoot 'NOTICE') -Destination $PackageRoot
    Copy-Item -LiteralPath (Join-Path $projectRoot 'ASSETS_LICENSE.md') -Destination $PackageRoot
    Copy-Item -LiteralPath (Join-Path $projectRoot 'FAN_CONTENT_POLICY.md') -Destination $PackageRoot
    Copy-DirectoryContents (Join-Path $projectRoot 'licenses') (Join-Path $PackageRoot 'licenses')
    New-Item -ItemType Directory -Force -Path (Join-Path $PackageRoot 'scripts') | Out-Null
    Copy-Item -LiteralPath (Join-Path $projectRoot 'scripts/install-local-runtime.ps1') -Destination (Join-Path $PackageRoot 'scripts')
    Copy-Item -LiteralPath (Join-Path $projectRoot 'scripts/download-models.ps1') -Destination (Join-Path $PackageRoot 'scripts')
}

function Write-PackageMetadata([string]$PackageRoot, [string]$Variant, [bool]$SelfContained, [bool]$IncludesBuiltInStickers, [object[]]$Models) {
    $commit = (git -C $projectRoot rev-parse --short=12 HEAD).Trim()
    $manifest = [ordered]@{
        product = 'Pry'
        version = $Version
        runtimeIdentifier = $RuntimeIdentifier
        variant = $Variant
        sourceCommit = $commit
        selfContained = $SelfContained
        includesBuiltInStickers = $IncludesBuiltInStickers
        generatedAtUtc = [DateTime]::UtcNow.ToString('O')
        models = $Models
    }
    $manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $PackageRoot 'release-manifest.json') -Encoding utf8

    $variantText = if ($Variant -eq 'full') {
        '完整模型包：包含预设文字、视觉、语音模型、54 个默认普莱内置表情与 1 套 Q 版猫娘逐帧动图范例桌宠，可离线使用。Qwen2.5-VL-3B 仅许可非商业用途，请阅读 licenses 目录。'
    } elseif ($Variant -eq 'minimal') {
        '极简干净框架包：不包含 .NET、llama.cpp/CUDA 运行库、模型权重、默认内置表情或动图范例桌宠（外带资源仅保留纯代码矢量桌宠），彻底作为干净框架分发。请先安装 Windows x64 的 .NET 10 ASP.NET Core Runtime；如需默认普莱表情，可下载 Pry-v' + $Version + '-stickers-pry.zip 解压覆盖，或在「表情管理」中自行导入内置表情。'
    } elseif ($Variant -eq 'minimal-with-stickers') {
        '极简含表情与范例桌宠包：不包含 .NET、llama.cpp/CUDA 运行库或模型权重，内置 54 个默认普莱表情（使用 EmoteLab 及其内置资源制作）与 1 套 Q 版猫娘逐帧动图范例桌宠（Resources\DesktopPets\pry-chibi-sample）。请先安装 Windows x64 的 .NET 10 ASP.NET Core Runtime。'
    } else {
        '自包含运行库包：包含 Pry、.NET/ASP.NET Core、CUDA llama.cpp 本地推理运行库、54 个默认普莱内置表情（使用 EmoteLab 及其内置资源制作）与 1 套 Q 版猫娘逐帧动图范例桌宠，但不包含模型权重。无需安装 .NET；本地聊天、图片理解和语音识别仍需自行安装模型，或配置兼容服务。'
    }
    $stickerAttribution = if ($IncludesBuiltInStickers) {
        "`n表情：默认内置普莱表情使用 EmoteLab 及其内置资源制作（非原创美术，禁止提取再分发或用于生成式 AI 训练，详见 Resources\Stickers\STICKERS_NOTICE.md）。"
    } else {
        ''
    }
    @"
Pry v$Version ($RuntimeIdentifier)

$variantText

启动：双击 Pry.App.exe。
数据：默认保存在 %LOCALAPPDATA%\PryCompanion；如需便携绿色模式（随软件删除不留残留），可在「设置 → 数据备份与恢复」中一键迁移至软件目录 PryData。
许可：程序代码为 AGPL-3.0-only（见 LICENSE 与 NOTICE，完整对应源码为本仓库中 release-manifest.json 所记 commit 的检出）；原创素材和第三方运行库/模型/工具输出内容适用各自许可，不受该 copyleft 条款影响。分发或使用前请阅读 LICENSE、NOTICE、ASSETS_LICENSE.md、FAN_CONTENT_POLICY.md 和 licenses 目录。$stickerAttribution
"@ | Set-Content -LiteralPath (Join-Path $PackageRoot '发行包说明.txt') -Encoding utf8
}

function New-Zip([string]$DirectoryName) {
    $zipPath = Join-Path $releaseRoot "$DirectoryName.zip"
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    Push-Location $stagingRoot
    try {
        Invoke-Checked 'tar.exe' @('-a', '-cf', $zipPath, $DirectoryName)
    }
    finally { Pop-Location }
    & tar.exe -tf $zipPath | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Archive verification failed: $zipPath" }
    return Get-Item -LiteralPath $zipPath
}

Assert-CleanWorkingTree
Assert-UnderArtifacts $releaseRoot
if (Test-Path -LiteralPath $stagingRoot) { Remove-Item -LiteralPath $stagingRoot -Recurse -Force }
New-Item -ItemType Directory -Force -Path $releaseRoot, $stagingRoot | Out-Null

if (-not $SkipValidation) {
    Invoke-Checked 'dotnet' @('build', (Join-Path $projectRoot 'Pry.slnx'), '-c', 'Release')
    Invoke-Checked 'dotnet' @('test', (Join-Path $projectRoot 'Pry.slnx'), '-c', 'Release', '--no-build')
    Invoke-Checked 'git' @('-C', $projectRoot, 'diff', '--check')
}

Invoke-Checked 'dotnet' @(
    'publish', (Join-Path $projectRoot 'src/Pry.App/Pry.App.csproj'),
    '-c', 'Release', '-r', $RuntimeIdentifier, '--self-contained', 'true',
    '-p:DebugType=None', '-p:DebugSymbols=false', '-o', $selfContainedPublishRoot
)

Invoke-Checked 'dotnet' @(
    'publish', (Join-Path $projectRoot 'src/Pry.App/Pry.App.csproj'),
    '-c', 'Release', '-r', $RuntimeIdentifier, '--self-contained', 'false',
    '-p:DebugType=None', '-p:DebugSymbols=false', '-o', $frameworkPublishRoot
)

Copy-DirectoryContents $selfContainedPublishRoot $liteRoot
Copy-InferenceRuntime (Join-Path $liteRoot 'runtime')
Copy-PackageDocuments $liteRoot

Copy-DirectoryContents $frameworkPublishRoot $minimalStickersRoot
Copy-PackageDocuments $minimalStickersRoot

Copy-DirectoryContents $frameworkPublishRoot $minimalRoot
Strip-BuiltInStickers $minimalRoot
Copy-PackageDocuments $minimalRoot

# Standalone built-in Pry sticker add-on pack (extract over minimal or existing Pry directory)
Copy-DirectoryContents (Join-Path $projectRoot 'src/Pry.Resources/Stickers') (Join-Path $stickersPackRoot 'Resources/Stickers')
@"
Pry v$Version 默认普莱内置表情扩展包（54 个静态/动态表情）

安装方法：
1. 将本压缩包内的 Resources 文件夹直接解压合并到 Pry 软件根目录（与 Pry.App.exe 同级）。
2. 打开或切回 Pry，在「表情管理」中点击「重新扫描」（或重启软件）即可在「内置」栏位看到全部表情。

素材署名与许可提示：
本扩展包内的普莱表情使用 EmoteLab 及其内置资源制作（属于 EmoteLab 许可条款中的输出内容），并非作者独立原创美术。
禁止将其提取为独立素材包再分发，亦严禁用于生成式 AI 模型训练、微调或开发。详情见 Resources\Stickers\STICKERS_NOTICE.md。
"@ | Set-Content -LiteralPath (Join-Path $stickersPackRoot '安装说明.txt') -Encoding utf8

$modelSpecs = @(
    [ordered]@{ path = 'models/qwen3-1.7b-q4_k_m.gguf'; sha256 = 'd2387ca2dbfee2ffabce7120d3770dadca0b293052bc2f0e138fdc940d9bc7b5' },
    [ordered]@{ path = 'models/qwen3.5-9b-q4_k_m.gguf'; sha256 = 'd784ce9eda1a5a7b51e8f705a9e6310844bf4f173654d115823c775fdea56d43' },
    [ordered]@{ path = 'models/mmproj-qwen3.5-9b-f16.gguf'; sha256 = '97f420245a85ce129bb764e86a5e21e27d782fe6d6056c6839b9c5fdb8f38289' },
    [ordered]@{ path = 'models/qwen2.5-vl-3b-instruct-q4_k_m.gguf'; sha256 = 'd02fe9b69ad8cadbbd228e387667af66612c44bed29ffc8eb1e7caf9ac486c12' },
    [ordered]@{ path = 'models/mmproj-qwen2.5-vl-3b-q8_0.gguf'; sha256 = '980c9b2f78c04e6cff93d277ada09e768394f112d75db3b4e9dea8a69f9fb904' },
    [ordered]@{ path = 'models/sensevoice-small-int8/model.int8.onnx'; sha256 = '12ca1a2ae7ecf3e0019ef2822307ee0b5cadc9196569e379b4c4026f8205276d' },
    [ordered]@{ path = 'models/sensevoice-small-int8/tokens.txt'; sha256 = 'f449eb28dc567533d7fa59be34e2abca8784f771850c78a47fb731a31429a1dc' }
)

New-Item -ItemType Directory -Force -Path (Join-Path $liteRoot 'models') | Out-Null
'此版本不含模型。请按 Resources/appsettings.json 中的相对路径放置模型，或在应用设置中配置兼容服务。' |
    Set-Content -LiteralPath (Join-Path $liteRoot 'models/README.txt') -Encoding utf8

Write-PackageMetadata $liteRoot 'lite' $true $true @()
$liteZip = New-Zip $liteName

New-Item -ItemType Directory -Force -Path (Join-Path $minimalStickersRoot 'models') | Out-Null
'此版本不含模型。请运行 scripts/install-local-runtime.ps1，或在应用设置中配置兼容服务。' |
    Set-Content -LiteralPath (Join-Path $minimalStickersRoot 'models/README.txt') -Encoding utf8
Write-PackageMetadata $minimalStickersRoot 'minimal-with-stickers' $false $true @()
$minimalStickersZip = New-Zip $minimalStickersName

New-Item -ItemType Directory -Force -Path (Join-Path $minimalRoot 'models') | Out-Null
'此版本不含模型。请运行 scripts/install-local-runtime.ps1，或在应用设置中配置兼容服务。' |
    Set-Content -LiteralPath (Join-Path $minimalRoot 'models/README.txt') -Encoding utf8
Write-PackageMetadata $minimalRoot 'minimal' $false $false @()
$minimalZip = New-Zip $minimalName

$stickersPackZip = New-Zip $stickersPackName
$archives = @($liteZip, $minimalStickersZip, $minimalZip, $stickersPackZip)

if ($IncludeModels) {
    Copy-DirectoryContents $selfContainedPublishRoot $fullRoot
    Copy-InferenceRuntime (Join-Path $fullRoot 'runtime')
    Copy-PackageDocuments $fullRoot
    foreach ($model in $modelSpecs) { Add-ModelFile $model.path $model.sha256 }
    Write-PackageMetadata $fullRoot 'full' $true $true $modelSpecs
    $archives += New-Zip $fullName
}

$hashRows = foreach ($archive in $archives) {
    $hash = (Get-FileHash -LiteralPath $archive.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $($archive.Name)"
}
$hashRows | Set-Content -LiteralPath (Join-Path $releaseRoot 'SHA256SUMS.txt') -Encoding ascii

[pscustomobject]@{
    LiteZip = $liteZip.FullName
    LiteBytes = $liteZip.Length
    MinimalWithStickersZip = $minimalStickersZip.FullName
    MinimalWithStickersBytes = $minimalStickersZip.Length
    MinimalZip = $minimalZip.FullName
    MinimalBytes = $minimalZip.Length
    StickersPackZip = $stickersPackZip.FullName
    StickersPackBytes = $stickersPackZip.Length
    FullZip = if ($IncludeModels) { $archives[-1].FullName } else { $null }
    FullBytes = if ($IncludeModels) { $archives[-1].Length } else { $null }
    Checksums = (Join-Path $releaseRoot 'SHA256SUMS.txt')
} | Format-List
