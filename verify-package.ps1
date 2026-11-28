$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$checkDir = [IO.Directory]::CreateDirectory((Join-Path $PSScriptRoot ('.build\package-check-' + [Guid]::NewGuid().ToString('N')))).FullName
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
try {
    $env:TEMP = $checkDir
    $env:TMP = $checkDir
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class PackageReader {
    [DllImport("msi.dll", CharSet=CharSet.Unicode)] public static extern uint MsiOpenDatabase(string path, IntPtr persist, out uint handle);
    [DllImport("msi.dll", CharSet=CharSet.Unicode)] public static extern uint MsiDatabaseOpenView(uint db, string query, out uint view);
    [DllImport("msi.dll")] public static extern uint MsiViewExecute(uint view, uint record);
    [DllImport("msi.dll")] public static extern uint MsiViewFetch(uint view, out uint record);
    [DllImport("msi.dll")] public static extern uint MsiRecordReadStream(uint record, uint field, byte[] buffer, ref uint size);
    [DllImport("msi.dll")] public static extern uint MsiCloseHandle(uint handle);
}
'@
} finally { $env:TEMP = $oldTemp; $env:TMP = $oldTmp }
function Check-Result([uint32]$code) { if ($code -ne 0) { throw "MSI API failed: $code" } }
[uint32]$database = 0
[uint32]$view = 0
[uint32]$record = 0
$cabinet = Join-Path $checkDir 'embedded.cab'
try {
    Check-Result ([PackageReader]::MsiOpenDatabase((Join-Path $PSScriptRoot 'XbdmEV.msi'), [IntPtr]::Zero, [ref]$database))
    Check-Result ([PackageReader]::MsiDatabaseOpenView($database, 'SELECT `Data` FROM `_Streams` WHERE `Name` = ''payload.cab''', [ref]$view))
    Check-Result ([PackageReader]::MsiViewExecute($view, 0))
    Check-Result ([PackageReader]::MsiViewFetch($view, [ref]$record))
    $output = [IO.File]::Create($cabinet)
    try {
        $buffer = New-Object byte[] 65536
        do {
            [uint32]$count = $buffer.Length
            Check-Result ([PackageReader]::MsiRecordReadStream($record, 1, $buffer, [ref]$count))
            $output.Write($buffer, 0, $count)
        } while ($count -gt 0)
    } finally { $output.Dispose() }
} finally {
    foreach ($handle in @($record, $view, $database)) { if ($handle -ne 0) { [void][PackageReader]::MsiCloseHandle($handle) } }
}
$payload = Join-Path $checkDir 'payload.exe'
& "$env:SystemRoot\System32\expand.exe" $cabinet $payload | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Could not extract embedded cabinet.' }
$exeHash = (Get-FileHash -LiteralPath '.\XbdmEV.exe' -Algorithm SHA256).Hash
if ((Get-FileHash -LiteralPath $payload -Algorithm SHA256).Hash -ne $exeHash) { throw 'MSI payload differs from the executable.' }
foreach ($name in @('XbdmEV.exe','XbdmEV.msi')) {
    $actual = (Get-FileHash -LiteralPath $name -Algorithm SHA256).Hash.ToLowerInvariant()
    $expected = (Get-Content -LiteralPath ($name + '.sha256') -Raw).Trim()
    if ($expected -ne ($actual + '  ' + $name)) { throw "Checksum mismatch: $name" }
    Write-Output "$name SHA-256 verified: $actual"
}
Write-Output 'Embedded MSI executable matches the standalone executable.'
