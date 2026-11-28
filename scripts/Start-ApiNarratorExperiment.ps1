#requires -Version 7.4
[CmdletBinding()]
param(
    [string]$ApprovedRoot,
    [string]$DataDirectory,
    [string]$ModelsDirectory,
    [string]$BackendPath,
    [string]$AppPath,
    [string]$ReplyEngine,
    [bool]$ExperimentalNarrator,
    [string]$ModelProfileId,
    [int]$MaxApiCalls,
    [int]$NarrativeProposalVersion = 1,
    [switch]$BackendOnly,
    [string]$ListenUrl = 'http://127.0.0.1:0',
    [switch]$ValidateOnly,
    [switch]$SyntheticValidation
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Refuse([string]$Code) {
    throw [InvalidOperationException]::new("PRY-LAUNCH-$Code")
}

function Canonical-LocalPath([string]$Value, [string]$Label) {
    if ([string]::IsNullOrWhiteSpace($Value) -or $Value -notmatch '^[A-Za-z]:[\\/]' -or
        -not [IO.Path]::IsPathFullyQualified($Value) -or $Value.Substring(2).Contains(':') -or
        $Value.IndexOfAny([char[]]'<>|?*"') -ge 0) { Refuse "absolute-local-path-required-$Label" }
    $path = [IO.Path]::GetFullPath($Value).TrimEnd([char[]]'\/')
    if ($path.Length -le 3) { Refuse "volume-root-not-allowed-$Label" }
    foreach ($part in $path.Substring(3).Split([char[]]'\/')) {
        if ($part.EndsWith(' ') -or $part.EndsWith('.') -or
            $part -match '^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\..*)?$') {
            Refuse "ambiguous-path-component-$Label"
        }
    }
    return $path
}

function Is-StrictChild([string]$Parent, [string]$Child) {
    return $Child.StartsWith($Parent.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)
}

function Existing-Attributes([string]$Path) {
    try { return [IO.File]::GetAttributes($Path) }
    catch [IO.FileNotFoundException] { return $null }
    catch [IO.DirectoryNotFoundException] { return $null }
}

function Check-Path([string]$Path, [string]$Kind, [bool]$Required, [string]$Label) {
    $cursor = $Path
    $first = $true
    while (-not [string]::IsNullOrEmpty($cursor)) {
        $attributes = Existing-Attributes $cursor
        if ($null -ne $attributes) {
            if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { Refuse "link-rejected-$Label" }
            $directory = ($attributes -band [IO.FileAttributes]::Directory) -ne 0
            if (-not $first -and -not $directory) { Refuse "non-directory-ancestor-$Label" }
            if ($first -and (($Kind -eq 'Directory' -and -not $directory) -or ($Kind -eq 'File' -and $directory))) {
                Refuse "wrong-path-kind-$Label"
            }
        } elseif ($first -and $Required) { Refuse "missing-path-$Label" }
        $first = $false
        $parent = [IO.Path]::GetDirectoryName($cursor)
        if ($parent -eq $cursor) { break }
        $cursor = $parent
    }
}

function Clear-ChildEnvironment([Diagnostics.ProcessStartInfo]$Info) {
    # Retain only OS/runtime names; unknown credential aliases are not inherited either.
    # Values are neither inspected nor printed. Required Pry settings are added explicitly later.
    $allowed = @(
        'SystemRoot','WINDIR','SystemDrive','COMSPEC','PATH','PATHEXT','TEMP','TMP',
        'USERPROFILE','HOMEDRIVE','HOMEPATH','APPDATA','LOCALAPPDATA','PROGRAMDATA',
        'PROGRAMFILES','PROGRAMFILES(X86)','PROGRAMW6432','COMMONPROGRAMFILES',
        'COMMONPROGRAMFILES(X86)','COMMONPROGRAMW6432','USERNAME','USERDOMAIN',
        'COMPUTERNAME','OS','PROCESSOR_ARCHITECTURE','NUMBER_OF_PROCESSORS',
        'DOTNET_ROOT','DOTNET_ROOT_X64','DOTNET_ROOT_X86','DOTNET_CLI_HOME'
    )
    foreach ($name in @($Info.Environment.Keys)) {
        if ($name -notin $allowed) { [void]$Info.Environment.Remove($name) }
    }
}

function New-ChildInfo([string]$Executable, [string]$Directory, [hashtable]$Configuration) {
    $info = [Diagnostics.ProcessStartInfo]::new($Executable)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WorkingDirectory = $Directory
    Clear-ChildEnvironment $info
    foreach ($name in $Configuration.Keys) { $info.Environment[$name] = [string]$Configuration[$name] }
    return $info
}

$phase = 'validation'
$backend = $null; $app = $null; $backendInfo = $null
$secureKey = $null; $key = $null; $keyPointer = [IntPtr]::Zero
$keyEnvironmentName = 'PRY_API_KEY_DEEPSEEK_REL01'
try {
    # Explicit presence checks prevent interactive Mandatory-parameter prompts and every default fallback.
    foreach ($name in @('ApprovedRoot','DataDirectory','ModelsDirectory','BackendPath','AppPath',
        'ReplyEngine','ExperimentalNarrator','ModelProfileId','MaxApiCalls')) {
        if (-not $PSBoundParameters.ContainsKey($name)) { Refuse "missing-parameter-$name" }
    }
    if (-not [OperatingSystem]::IsWindows()) { Refuse 'windows-required' }
    if ($ReplyEngine -cne 'narrator' -or -not $ExperimentalNarrator) { Refuse 'explicit-narrator-mode-required' }
    if ($ModelProfileId -cne 'deepseek-rel01') { Refuse 'unexpected-model-profile' }
    if ($NarrativeProposalVersion -notin @(1,2)) { Refuse 'unsupported-proposal-version' }
    if ($NarrativeProposalVersion -eq 1 -and ($MaxApiCalls -lt 1 -or $MaxApiCalls -gt 32)) { Refuse 'call-limit-must-be-1-through-32' }
    if ($NarrativeProposalVersion -eq 2 -and ($MaxApiCalls -lt 1 -or $MaxApiCalls -gt 100)) { Refuse 'stage-two-call-limit-must-be-1-through-100' }
    $listenUri = $null
    if ($ListenUrl -notmatch '\Ahttp://127\.0\.0\.1:(0|[1-9][0-9]{0,4})\z' -or
        -not [Uri]::TryCreate($ListenUrl, [UriKind]::Absolute, [ref]$listenUri) -or
        $listenUri.Port -gt 65535) { Refuse 'explicit-ipv4-loopback-url-required' }
    $requestedPort = $listenUri.Port
    if ($BackendOnly -and (-not $PSBoundParameters.ContainsKey('ListenUrl') -or $requestedPort -eq 0)) {
        Refuse 'backend-only-requires-explicit-fixed-port'
    }
    if ($SyntheticValidation -and -not $ValidateOnly) { Refuse 'synthetic-mode-cannot-start-processes' }
    $approved = Canonical-LocalPath $ApprovedRoot 'ApprovedRoot'
    $data = Canonical-LocalPath $DataDirectory 'DataDirectory'
    $models = Canonical-LocalPath $ModelsDirectory 'ModelsDirectory'
    $backendDll = Canonical-LocalPath $BackendPath 'BackendPath'
    $appExe = Canonical-LocalPath $AppPath 'AppPath'
    $expectedRoot = Canonical-LocalPath 'C:/Users/24782/Documents/Codex/work/rel011117/data' 'ExpectedRoot'
    if ($NarrativeProposalVersion -eq 2) {
        $expectedRoot = Canonical-LocalPath 'C:/Users/24782/Documents/Codex/work/rel021117/data' 'ExpectedRoot'
    }
    if ($SyntheticValidation) {
        $fixtureRoot = Canonical-LocalPath 'C:/Users/24782/Documents/Codex/outputs/PRY-REL-01-2026-11-17/provider/tooling/fixtures' 'FixtureRoot'
        if (-not (Is-StrictChild $fixtureRoot $approved)) { Refuse 'synthetic-root-outside-fixtures' }
    } elseif (-not $approved.Equals($expectedRoot, [StringComparison]::OrdinalIgnoreCase)) {
        Refuse 'unapproved-root'
    }
    if (-not (Is-StrictChild $approved $data) -or -not (Is-StrictChild $approved $models)) {
        Refuse 'data-and-models-must-be-strict-children'
    }
    if ($data.Equals($models, [StringComparison]::OrdinalIgnoreCase) -or
        (Is-StrictChild $data $models) -or (Is-StrictChild $models $data)) { Refuse 'overlapping-data-and-models' }
    if ([IO.Path]::GetExtension($backendDll) -ine '.dll' -or [IO.Path]::GetExtension($appExe) -ine '.exe') {
        Refuse 'backend-dll-and-app-exe-required'
    }
    Check-Path $approved 'Directory' $false 'ApprovedRoot'
    Check-Path $data 'Directory' $false 'DataDirectory'
    Check-Path $models 'Directory' $false 'ModelsDirectory'
    Check-Path $backendDll 'File' $true 'BackendPath'
    Check-Path $appExe 'File' $true 'AppPath'
    $marker = [IO.Path]::Combine($data, 'reply-engine.txt')
    Check-Path $marker 'File' $false 'EngineMarker'
    if ($null -ne (Existing-Attributes $marker)) {
        if ([IO.FileInfo]::new($marker).Length -gt 1024 -or [IO.File]::ReadAllText($marker).Trim() -cne 'narrator') {
            Refuse 'engine-marker-mismatch'
        }
    } elseif ($null -ne (Existing-Attributes $data)) {
        $entries = [IO.Directory]::EnumerateFileSystemEntries($data).GetEnumerator()
        try { if ($entries.MoveNext()) { Refuse 'nonempty-data-without-narrator-marker' } }
        finally { if ($entries -is [IDisposable]) { $entries.Dispose() } }
    }
    $dotnetCommand = Get-Command dotnet.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1
    $dotnet = Canonical-LocalPath $dotnetCommand.Source 'DotnetHost'
    Check-Path $dotnet 'File' $true 'DotnetHost'
    $shared = @{
        Pry__DataDirectory = $data; Pry__ModelsDirectory = $models
        Pry__ReplyEngine = 'narrator'; Pry__ExperimentalNarrator = 'true'
        Pry__NarrativeProposalVersion = $NarrativeProposalVersion.ToString([Globalization.CultureInfo]::InvariantCulture)
    }
    $backendSettings = $shared.Clone()
    $backendSettings['Pry__Url'] = $ListenUrl
    $backendSettings['Pry__AcceptanceApiCallLimit'] = $MaxApiCalls.ToString([Globalization.CultureInfo]::InvariantCulture)
    $backendSettings['PRY_REL_MODEL_PROFILE_ID'] = $ModelProfileId
    $backendSettings['PRY_REL_MAX_API_CALLS'] = $backendSettings['Pry__AcceptanceApiCallLimit']
    $backendInfo = New-ChildInfo $dotnet ([IO.Path]::GetDirectoryName($backendDll)) $backendSettings
    $backendInfo.ArgumentList.Add($backendDll)
    $appInfo = New-ChildInfo $appExe ([IO.Path]::GetDirectoryName($appExe)) $shared
    if ($ValidateOnly) {
        return [pscustomobject][ordered]@{
            Validated = $true; ValidateOnly = $true; StartedProcessCount = 0; WritesPerformed = 0
            ApprovedRoot = $approved; DataDirectory = $data; ModelsDirectory = $models
            BackendPath = $backendDll; AppPath = $appExe; ReplyEngine = 'narrator'
            ExperimentalNarrator = $true; ModelProfileId = $ModelProfileId; MaxApiCalls = $MaxApiCalls
            NarrativeProposalVersion = $NarrativeProposalVersion
            CredentialCheck = 'DeferredToActualLaunch'; AppReceivesApiKey = $false
            BackendAcceptanceApiCallLimit = $backendSettings['Pry__AcceptanceApiCallLimit']
        }
    }

    $phase = 'credential'
    $credentialFile = [IO.Path]::Combine([Environment]::GetFolderPath('LocalApplicationData'),
        'PryCompanionCredentials', 'deepseek-testing-v1.dpapi')
    $credentialFile = Canonical-LocalPath $credentialFile 'CredentialFile'
    Check-Path $credentialFile 'File' $true 'CredentialFile'
    if ([IO.FileInfo]::new($credentialFile).Length -gt 65536) { Refuse 'credential-file-too-large' }
    $secureKey = ConvertTo-SecureString ([IO.File]::ReadAllText($credentialFile))
    $keyPointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secureKey)
    $key = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($keyPointer)
    [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($keyPointer); $keyPointer = [IntPtr]::Zero
    if ([string]::IsNullOrWhiteSpace($key)) { Refuse 'empty-credential' }
    $backendInfo.Environment[$keyEnvironmentName] = $key
    [void][IO.Directory]::CreateDirectory($data)
    [void][IO.Directory]::CreateDirectory($models)
    $phase = 'backend-start'
    $backend = [Diagnostics.Process]::Start($backendInfo)
    if ($null -eq $backend) { Refuse 'backend-start-returned-no-process' }
    [void]$backendInfo.Environment.Remove($keyEnvironmentName); $key = $null

    # The App otherwise falls back to an embedded backend if discovery has not appeared yet.
    $phase = 'backend-readiness'
    $descriptorPath = [IO.Path]::Combine($data, 'runtime.json')
    $wait = [Diagnostics.Stopwatch]::StartNew(); $ready = $false
    while ($wait.Elapsed.TotalSeconds -lt 60) {
        if ($backend.HasExited) { Refuse 'backend-exited-before-readiness' }
        Check-Path $descriptorPath 'File' $false 'RuntimeDescriptor'
        if ($null -ne (Existing-Attributes $descriptorPath)) {
            if ([IO.FileInfo]::new($descriptorPath).Length -gt 65536) { Refuse 'runtime-descriptor-too-large' }
            try {
                $descriptor = ConvertFrom-Json ([IO.File]::ReadAllText($descriptorPath))
                $ready = $descriptor.pid -eq $backend.Id -and $descriptor.port -ge 1 -and $descriptor.port -le 65535 -and
                    ($requestedPort -eq 0 -or $descriptor.port -eq $requestedPort)
            } catch { $ready = $false }
            $descriptor = $null
            if ($ready) { break }
        }
        Start-Sleep -Milliseconds 200
    }
    if (-not $ready) { Refuse 'backend-readiness-timeout' }
    $actualAppPid = $null
    if (-not $BackendOnly) {
        $phase = 'app-start'
        $app = [Diagnostics.Process]::Start($appInfo)
        if ($null -eq $app) { Refuse 'app-start-returned-no-process' }
        $actualAppPid = $app.Id
    }
    $startedCount = if ($BackendOnly) { 1 } else { 2 }
    return [pscustomobject][ordered]@{
        Validated = $true; ValidateOnly = $false; StartedProcessCount = $startedCount
        BackendPid = $backend.Id; AppPid = $actualAppPid; DataDirectory = $data
        ModelProfileId = $ModelProfileId; MaxApiCalls = $MaxApiCalls; AppReceivesApiKey = $false
        NarrativeProposalVersion = $NarrativeProposalVersion; BackendOnly = [bool]$BackendOnly
    }
} catch {
    $failure = $_
    # A failed partial launch must not leave the owned API host running without its App.
    $cleanupUnconfirmed = $false
    if ($null -eq $app -and $null -ne $backend) {
        try {
            if (-not $backend.HasExited) { $backend.Kill($true); $cleanupUnconfirmed = -not $backend.WaitForExit(5000) }
        } catch { $cleanupUnconfirmed = $true }
    }
    $message = if ($failure.Exception.Message.StartsWith('PRY-LAUNCH-', [StringComparison]::Ordinal)) {
        $failure.Exception.Message
    } else { "PRY-LAUNCH-$phase-failed" }
    if ($cleanupUnconfirmed) { $message += "; owned-backend-stop-unconfirmed-pid=$($backend.Id)" }
    throw [InvalidOperationException]::new($message)
} finally {
    if ($null -ne $backendInfo) { [void]$backendInfo.Environment.Remove($keyEnvironmentName) }
    if ($keyPointer -ne [IntPtr]::Zero) { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($keyPointer) }
    if ($null -ne $secureKey) { $secureKey.Dispose() }
    $key = $null; $secureKey = $null
    if ($null -ne $backend) { $backend.Dispose() }
    if ($null -ne $app) { $app.Dispose() }
}
