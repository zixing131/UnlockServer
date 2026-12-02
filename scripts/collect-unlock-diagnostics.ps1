param(
    [string]$AppDirectory = '',
    [string]$OutputDirectory = '',
    [int]$RecentMinutes = 30
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if (!$AppDirectory) {
    if (Test-Path (Join-Path $PSScriptRoot 'UnlockServer.exe')) {
        $AppDirectory = $PSScriptRoot
    } else {
        $AppDirectory = Join-Path (Split-Path $PSScriptRoot -Parent) 'UnlockServer.Wpf\bin\Release'
    }
}
if (!$OutputDirectory) { $OutputDirectory = [Environment]::GetFolderPath('Desktop') }
if (!$OutputDirectory) { $OutputDirectory = [IO.Path]::GetTempPath() }
$AppDirectory = [IO.Path]::GetFullPath($AppDirectory)
New-Item -ItemType Directory -Force $OutputDirectory | Out-Null
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$work = Join-Path ([IO.Path]::GetTempPath()) ('UnlockServer-diagnostics-' + [guid]::NewGuid())
New-Item -ItemType Directory $work | Out-Null
$errors = New-Object 'System.Collections.Generic.List[string]'
function Record-Error([string]$step, $failure) { $errors.Add($step + ': ' + $failure.Exception.Message) }
function Save-Json([string]$name, $value) {
    ConvertTo-Json -InputObject $value -Depth 6 | Set-Content -LiteralPath (Join-Path $work $name) -Encoding UTF8
}
function File-Info([string]$path) {
    if (!$path -or !(Test-Path -LiteralPath $path -PathType Leaf)) { return @{ Path = $path; Exists = $false } }
    $item = Get-Item -LiteralPath $path
    $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
    return @{ Path = $item.FullName; Exists = $true; Bytes = $item.Length; ModifiedUtc = $item.LastWriteTimeUtc;
        Version = $item.VersionInfo.FileVersion; SHA256 = $hash }
}
try {
    Save-Json 'environment.json' @{
        CollectedAt = (Get-Date).ToString('o'); OS = [Environment]::OSVersion.VersionString;
        OS64Bit = [Environment]::Is64BitOperatingSystem; Process64Bit = [Environment]::Is64BitProcess;
        CollectorSession = [Diagnostics.Process]::GetCurrentProcess().SessionId;
        AppDirectory = $AppDirectory; RecentMinutes = $RecentMinutes
    }
    try {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class UnlockDiagnosticSession {
    [DllImport("kernel32.dll")] public static extern uint WTSGetActiveConsoleSessionId();
}
'@
        Save-Json 'console-session.json' @{ SessionId = [UnlockDiagnosticSession]::WTSGetActiveConsoleSessionId() }
    } catch { Record-Error 'console-session' $_ }

    $guid = '{A31E8C27-9B14-4F6D-8E52-1C7A9D04E6B3}'
    $registeredDll = $null
    try {
        $lm = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
        $classes = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::ClassesRoot, [Microsoft.Win32.RegistryView]::Registry64)
        $provider = $lm.OpenSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\' + $guid)
        $inproc = $classes.OpenSubKey('CLSID\' + $guid + '\InprocServer32')
        if ($inproc) { $registeredDll = [string]$inproc.GetValue('') }
        Save-Json 'provider-registration.json' @{ Registered = ($null -ne $provider); DllPath = $registeredDll;
            ThreadingModel = $(if ($inproc) { $inproc.GetValue('ThreadingModel') } else { $null }) }
    } catch { Record-Error 'provider-registration' $_ }
    finally {
        foreach ($key in @($provider, $inproc, $classes, $lm)) { if ($key) { $key.Dispose() } }
    }
    try {
        Save-Json 'binaries.json' @(
            (File-Info (Join-Path $AppDirectory 'UnlockServer.exe')),
            (File-Info (Join-Path $AppDirectory 'UnlockServer.Provider.dll')),
            (File-Info $registeredDll)
        )
    } catch { Record-Error 'binaries' $_ }
    try {
        $processes = @(Get-CimInstance Win32_Process -Filter "Name = 'UnlockServer.exe' OR Name = 'LogonUI.exe' OR Name = 'winlogon.exe'" |
            Select-Object Name, ProcessId, SessionId, ExecutablePath, CreationDate)
        Save-Json 'processes.json' $processes
        $modules = @()
        foreach ($proc in $processes | Where-Object Name -eq 'LogonUI.exe') {
            try {
                $loaded = (Get-Process -Id $proc.ProcessId -ErrorAction Stop).Modules |
                    Where-Object ModuleName -eq 'UnlockServer.Provider.dll'
                $modules += @{ ProcessId = $proc.ProcessId; SessionId = $proc.SessionId;
                    ProviderPaths = @($loaded | ForEach-Object FileName) }
            } catch { Record-Error ('loaded-module-' + $proc.ProcessId) $_ }
        }
        Save-Json 'loaded-provider-modules.json' $modules
    } catch { Record-Error 'processes' $_ }

    $dataDir = Join-Path $env:ProgramData 'UnlockServer'
    try {
        # 仅列元数据；不读取 local.cred、INI、JSON 配置或任何保存的密码。
        $items = @(Get-ChildItem -LiteralPath $dataDir -File -ErrorAction Stop |
            Select-Object Name, Length, LastWriteTimeUtc)
        Save-Json 'ipc-file-metadata.json' $items
        (Get-Acl -LiteralPath $dataDir).Sddl | Set-Content (Join-Path $work 'data-directory-acl.txt') -Encoding UTF8
    } catch { Record-Error 'ipc-metadata' $_ }
    try {
        # result/hint 是协议状态白名单，其余文件内容一律不收集。
        $states = @()
        foreach ($file in Get-ChildItem -LiteralPath $dataDir -File -ErrorAction Stop) {
            if ($file.Name -notmatch '^unlock\.[0-9]+\.(result|hint)$') { continue }
            if ($file.Length -gt 256) { continue }
            $value = (Get-Content -LiteralPath $file.FullName -Raw -ErrorAction Stop).Trim()
            if ($value -match '^([0-9]+\|(ok|fail|submitted)|away|fail|waiting(\|[0-9]+(\|\{[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\})?)?|timeout)$') {
                $states += @{ File = $file.Name; State = $value; ModifiedUtc = $file.LastWriteTimeUtc }
            }
        }
        Save-Json 'ipc-states.json' $states
    } catch { Record-Error 'ipc-states' $_ }
    try {
        $providerLog = Join-Path $dataDir 'provider.log'
        if (Test-Path -LiteralPath $providerLog) {
            Get-Content -LiteralPath $providerLog -Tail 1000 | Set-Content (Join-Path $work 'provider-tail.log') -Encoding UTF8
        }
        $logDir = Join-Path $AppDirectory 'Logs'
        if (Test-Path -LiteralPath $logDir) {
            $logs = Get-ChildItem -LiteralPath $logDir -File | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 2
            foreach ($log in $logs) {
                Get-Content -LiteralPath $log.FullName -Tail 1500 | Set-Content (Join-Path $work ('app-' + $log.Name)) -Encoding UTF8
            }
        }
    } catch { Record-Error 'logs' $_ }
    try {
        Save-Json 'bluetooth-drivers.json' @(Get-CimInstance Win32_PnPSignedDriver -Filter "DeviceClass = 'BLUETOOTH'" |
            Select-Object DeviceName, Manufacturer, DriverVersion, DriverDate)
    } catch { Record-Error 'bluetooth-drivers' $_ }
    try {
        # 仅收集失败认证的时间和错误码，不导出完整安全日志或账号信息。
        $events = @(Get-WinEvent -FilterHashtable @{ LogName = 'Security'; Id = 4625; StartTime = (Get-Date).AddMinutes(-$RecentMinutes) } -MaxEvents 20 -ErrorAction Stop)
        $failures = @($events | ForEach-Object {
            [xml]$eventXml = $_.ToXml()
            $values = @{}
            foreach ($entry in $eventXml.Event.EventData.Data) { $values[$entry.Name] = $entry.'#text' }
            @{ Time = $_.TimeCreated; Status = $values.Status; SubStatus = $values.SubStatus;
                LogonType = $values.LogonType; AuthenticationPackage = $values.AuthenticationPackageName;
                ProcessName = $values.ProcessName }
        })
        Save-Json 'authentication-failures.json' $failures
    } catch { Record-Error 'authentication-events (no events or access denied)' $_ }

    $errors | Set-Content -LiteralPath (Join-Path $work 'collection-notes.txt') -Encoding UTF8
    $zip = Join-Path $OutputDirectory ('UnlockServer-diagnostics-' + $stamp + '.zip')
    Compress-Archive -Path (Join-Path $work '*') -DestinationPath $zip -Force
    Write-Output "Diagnostics saved: $zip"
    Write-Output 'Please include the exact failure time and lock-screen message when sharing this ZIP.'
} finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
