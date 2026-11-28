param([string]$CertificateThumbprint, [string]$TimestampServer)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$exe = Get-Item -LiteralPath '.\XbdmEV.exe'
$build = [IO.Directory]::CreateDirectory((Join-Path $PSScriptRoot '.build\package')).FullName
$version = '1.0.0'
$out = Join-Path $PSScriptRoot 'XbdmEV.msi'

if ($CertificateThumbprint) {
    if ($CertificateThumbprint -notmatch '^[0-9a-fA-F]{40}$') { throw 'Invalid certificate thumbprint.' }
    $cert = Get-Item -LiteralPath ("Cert:\CurrentUser\My\" + $CertificateThumbprint)
    if (!$cert.HasPrivateKey) { throw 'The selected certificate has no signing key.' }
    function Sign-ReleaseFile($path) {
        $options = @{ FilePath=$path; Certificate=$cert; HashAlgorithm='SHA256' }
        if ($TimestampServer) { $options.TimestampServer = $TimestampServer }
        $result = Set-AuthenticodeSignature @options
        if ($result.Status -ne 'Valid') { throw "Signature verification failed for $path ($($result.Status))." }
    }
    Sign-ReleaseFile $exe.FullName
}

# Build a per-user Windows Installer database with an embedded cabinet.
$installer = New-Object -ComObject WindowsInstaller.Installer
$tempMsi = Join-Path $build ([Guid]::NewGuid().ToString('N') + '.msi')
$db = $installer.OpenDatabase($tempMsi,3)
function Table([string]$name,[string]$columns,[string]$types,[string]$keys,[string[]]$rows) {
    $values = @($columns,$types,($name+'|'+$keys)) + $rows
    $lines = @($values | ForEach-Object { $_.Replace('|', [char]9) })
    [IO.File]::WriteAllLines((Join-Path $build ($name+'.idt')), [string[]]$lines, [Text.Encoding]::ASCII)
    $db.Import($build,($name+'.idt'))
}

$product = '{B86D3382-474C-4D8F-B59A-32121055EF5A}'
Table Property 'Property|Value' 's72|l0' 'Property' @(
    "ProductCode|$product",'ProductName|XbdmEV',"ProductVersion|$version",'Manufacturer|XbdmEV',
    'ProductLanguage|1033','INSTALLLEVEL|1','InstallMode|Typical','ARPNOMODIFY|1',
    'UpgradeCode|{A04869E8-0DA7-435C-B384-0A810A89BAFE}')
Table Directory 'Directory|Directory_Parent|DefaultDir' 's72|S72|l255' 'Directory' @(
    'TARGETDIR||SourceDir','LocalAppDataFolder|TARGETDIR|.','ProgramsDir|LocalAppDataFolder|Programs',
    'INSTALLDIR|ProgramsDir|XbdmEV','ProgramMenuFolder|TARGETDIR|.')
Table Component 'Component|ComponentId|Directory_|Attributes|Condition|KeyPath' 's72|S38|s72|i2|S255|S72' 'Component' @(
    'Main|{A854D224-FF8E-4371-AD5C-F9655C712CC7}|INSTALLDIR|4||InstallMarker')
Table Registry 'Registry|Root|Key|Name|Value|Component_' 's72|i2|l255|L255|L0|s72' 'Registry' @(
    'InstallMarker|1|Software\XbdmEV|Installed|[INSTALLDIR]|Main')
Table Feature 'Feature|Feature_Parent|Title|Description|Display|Level|Directory_|Attributes' 's38|S38|L64|L255|I2|i2|S72|i2' 'Feature' @(
    'Desktop||XbdmEV||1|1|INSTALLDIR|0')
Table FeatureComponents 'Feature_|Component_' 's38|s72' 'Feature_|Component_' @('Desktop|Main')
Table File 'File|Component_|FileName|FileSize|Version|Language|Attributes|Sequence' 's72|s72|l255|i4|S72|S20|I2|i4' 'File' @(
    ('AppExe|Main|XbdmEV.exe|'+$exe.Length+'|||512|1'))
Table Media 'DiskId|LastSequence|DiskPrompt|Cabinet|VolumeLabel|Source' 'i2|i4|L64|S255|S32|S72' 'DiskId' @('1|1||#payload.cab||')
Table Shortcut 'Shortcut|Directory_|Name|Component_|Target|Arguments|Description|Hotkey|Icon_|IconIndex|ShowCmd|WkDir' 's72|s72|l128|s72|s72|S255|L255|I2|S72|I2|I2|S72' 'Shortcut' @(
    'MainLink|ProgramMenuFolder|XbdmEV|Main|[#AppExe]||Xbox 360 console manager||||1|INSTALLDIR')
Table InstallExecuteSequence 'Action|Condition|Sequence' 's72|S255|I2' 'Action' @(
    'CostInitialize||800','FileCost||900','CostFinalize||1000','InstallValidate||1400','InstallInitialize||1500',
    'ProcessComponents||1600','UnpublishFeatures||1800','RemoveRegistryValues||2600','RemoveShortcuts||3200',
    'RemoveFiles||3500','InstallFiles||4000','CreateShortcuts||4500','WriteRegistryValues||5000',
    'RegisterUser||6000','RegisterProduct||6100','PublishFeatures||6300','PublishProduct||6400','InstallFinalize||6600')

$cab = Join-Path $build 'payload.cab'
$directive = Join-Path $build 'package.ddf'
[IO.File]::WriteAllLines($directive,@('.OPTION EXPLICIT','.Set Cabinet=on','.Set Compress=on','.Set CompressionType=MSZIP',
    '.Set CabinetNameTemplate=payload.cab',('.Set DiskDirectoryTemplate="'+$build+'"'),
    ('.Set RptFileName="'+(Join-Path $build 'cab.rpt')+'"'),('.Set InfFileName="'+(Join-Path $build 'cab.inf')+'"'),
    ('"'+$exe.FullName+'" AppExe')), [Text.Encoding]::Default)
& "$env:SystemRoot\System32\makecab.exe" /F $directive | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Cabinet creation failed.' }
$view = $db.OpenView('INSERT INTO ' + [char]96 + '_Streams' + [char]96 + ' (Name, Data) VALUES (?, ?)')
$record = $installer.CreateRecord(2)
$record.StringData(1) = 'payload.cab'
$record.SetStream(2,$cab)
$view.Execute($record)
$view.Close()
$summary=$db.SummaryInformation(10)
$summary.Property(2)='Installation Database'
$summary.Property(3)='XbdmEV'
$summary.Property(4)='XbdmEV'
$summary.Property(7)='Intel;1033'
$summary.Property(9)=([Guid]::NewGuid().ToString('B').ToUpperInvariant())
$summary.Property(14)=200
$summary.Property(15)=10
$summary.Persist()
$db.Commit()
foreach ($obj in @($summary,$record,$view,$db,$installer)) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($obj) }
if ($CertificateThumbprint) { Sign-ReleaseFile $tempMsi }
[IO.File]::Copy($tempMsi,$out,$true)
[IO.File]::Delete($tempMsi)
foreach ($path in $exe.FullName,$out) {
    $digest=(Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText($path+'.sha256',$digest+'  '+[IO.Path]::GetFileName($path)+[Environment]::NewLine,[Text.Encoding]::ASCII)
}
Write-Output $out
