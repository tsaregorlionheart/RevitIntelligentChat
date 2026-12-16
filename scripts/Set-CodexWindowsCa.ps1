# Configure Windows certificate trust for the Codex engine only.
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$SettingsPath = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'RevitIntelligentChat\settings.json')
)

$ErrorActionPreference = 'Stop'
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Windows is required.' }
if (Get-Process -Name Revit -ErrorAction SilentlyContinue) {
    throw 'Revit is running and can overwrite these settings. Add NODE_OPTIONS=--use-system-ca in the Codex engine settings instead.'
}

$path = (Resolve-Path -LiteralPath $SettingsPath).ProviderPath
$original = [IO.File]::ReadAllText($path)
$settings = ConvertFrom-Json -InputObject $original
if ($settings.EngineId -ne 'codex') { throw 'Select Codex in RevitIntelligentChat before running this script.' }
if ($settings.ExecutablePath -or $settings.EngineSettings.codex.ExecutablePath) {
    throw 'Codex has a custom executable. Check its Node.js and add the environment option manually.'
}

$localNode = Join-Path (Split-Path -Parent $path) 'engines\npm\node.exe'
$node = if (Test-Path -LiteralPath $localNode -PathType Leaf) { $localNode }
        else { (Get-Command node.exe -CommandType Application | Select-Object -First 1).Source }

# Probe the actual flag: Node.js 22.18 supports it but ignores NODE_USE_SYSTEM_CA.
$probe = 'console.log(process.allowedNodeEnvironmentFlags.has("--use-system-ca"))' | & $node --use-system-ca -
if ($LASTEXITCODE -ne 0 -or $probe -ne 'true') {
    throw 'This Node.js cannot use --use-system-ca via NODE_OPTIONS. Update Node.js instead.'
}

function Add-SystemCa($target, [string]$inheritedOptions) {
    $items = @($target.Environment | Where-Object { $_ -ne $null })
    $explicitTrust = @($items | Where-Object { $_.Name -ieq 'NODE_USE_SYSTEM_CA' })
    if ($explicitTrust.Count -and ($explicitTrust.Count -ne 1 -or $explicitTrust[0].Secret -or $explicitTrust[0].Value -ne '1')) {
        throw 'An explicit NODE_USE_SYSTEM_CA override exists; leaving it unchanged.'
    }
    $options = @($items | Where-Object { $_.Name -ieq 'NODE_OPTIONS' })
    if ($options.Count -gt 1 -or ($options.Count -eq 1 -and $options[0].Secret)) {
        throw 'NODE_OPTIONS is duplicated or protected; leaving it unchanged.'
    }

    $value = if ($options.Count) { [string]$options[0].Value } else { $inheritedOptions }
    if ($value -match '(?i)(?:^|[\s"])(?:--no-use[-_]system[-_]ca|--use[-_]openssl[-_]ca)(?=$|[\s"])') {
        throw 'NODE_OPTIONS contains an explicit conflicting CA choice; leaving it unchanged.'
    }
    if ($value -match '(?i)(?:^|[\s"])--use[-_]system[-_]ca(?=$|[\s"])') { return $false }
    $value = ("$value --use-system-ca").Trim()
    if ($options.Count) { $options[0].Value = $value }
    else { $items += [pscustomobject]@{ Name = 'NODE_OPTIONS'; Value = $value; Secret = $false } }
    $target | Add-Member -NotePropertyName Environment -NotePropertyValue $items -Force
    return $true
}

if ($env:NODE_USE_SYSTEM_CA -and $env:NODE_USE_SYSTEM_CA -ne '1') {
    throw 'Windows certificate trust was explicitly overridden via NODE_USE_SYSTEM_CA; leaving it unchanged.'
}
$changed = Add-SystemCa $settings $env:NODE_OPTIONS
# The active values are also saved per engine so switching away and back keeps the setting.
if ($settings.EngineSettings.codex) {
    $changed = (Add-SystemCa $settings.EngineSettings.codex $env:NODE_OPTIONS) -or $changed
}

if (-not $changed) {
    Write-Output 'Codex is already configured to use the Windows certificate store.'
    return
}

if ($PSCmdlet.ShouldProcess($path, 'Enable Windows certificate trust for the Codex engine')) {
    if (Get-Process -Name Revit -ErrorAction SilentlyContinue) { throw 'Revit started; settings were not changed.' }
    if ([IO.File]::ReadAllText($path) -cne $original) { throw 'Settings changed during the check; run again.' }
    $id = [Guid]::NewGuid().ToString('N')
    $temp = "$path.$id.tmp"
    $backup = "$path.$id.bak"
    try {
        $json = ConvertTo-Json -InputObject $settings -Depth 100
        [IO.File]::WriteAllText($temp, $json, [Text.UTF8Encoding]::new($false))
        [IO.File]::Replace($temp, $path, $backup)
        Write-Output "Windows certificate trust enabled for Codex. Original settings backup: $backup"
    }
    finally {
        if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
    }
}
