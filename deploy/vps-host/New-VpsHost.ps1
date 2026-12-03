#Requires -Version 5.0
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [ValidateRange(1, 64)][int]$Cpu = 4,
    [ValidateRange(1, 128)][int]$StartupMemoryGB = 4,
    [ValidateRange(1, 65536)][int]$DiskGB = 80,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$ImageVhd,
    [ValidateNotNullOrEmpty()][string]$SwitchName = 'Default Switch',
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$SshPublicKey
)

$ErrorActionPreference = 'Stop'
$Name = 'aihub-vps-host'
$UserData = Join-Path $PSScriptRoot 'cloud-init\user-data.yaml'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Windows PowerShell-i administrator kimi aç.'
}
if (-not (Get-Module -ListAvailable -Name Hyper-V)) {
    throw 'Hyper-V PowerShell modulu tapılmadı. Hyper-V Management Tools komponentini aktiv et.'
}
Import-Module Hyper-V

if (Get-VM | Where-Object Name -eq $Name) {
    throw "'$Name' adlı VM artıq mövcuddur. Mövcud VM saxlanıldı."
}
if (-not (Get-VMSwitch | Where-Object Name -eq $SwitchName)) {
    throw "'$SwitchName' adlı Hyper-V switch tapılmadı."
}
$imagePath = (Get-Item -LiteralPath $ImageVhd).FullName
$source = Get-VHD -Path $imagePath
$diskSize = $DiskGB * 1GB
if ($source.VhdFormat -ne 'VHDX' -or $source.VhdType -eq 'Differencing' -or $source.Attached) {
    throw 'Ayrıca və qoşulmamış VHDX obrazı ver.'
}
if ($diskSize -lt $source.Size) {
    throw 'DiskGB mənbə obrazının virtual ölçüsündən kiçikdir.'
}

# YAML-a yalnız açarın növü və kodlanmış hissəsi düşür.
$keyLine = $SshPublicKey.Trim()
if ($keyLine -notmatch '\A((?:ssh-(?:ed25519|rsa)|ecdsa-sha2-nistp(?:256|384|521)))[ \t]+([A-Za-z0-9+/]+={0,2})(?:[ \t]+[^\r\n]*)?\z') {
    throw 'Bir sətirlik OpenSSH açıq açarı ver.'
}
$key = "$($Matches[1]) $($Matches[2])"
$cloudConfig = Get-Content -LiteralPath $UserData -Raw -Encoding UTF8
if (-not $cloudConfig -or -not $cloudConfig.Contains('__SSH_PUBLIC_KEY__')) {
    throw 'user-data faylında __SSH_PUBLIC_KEY__ şablonu tapılmadı.'
}
$cloudConfig = $cloudConfig.Replace('__SSH_PUBLIC_KEY__', $key)

# Ayrı qovluq təmizləmə zamanı digər VM-lərin disklərini qoruyur.
$vmDir = Join-Path (Get-VMHost).VirtualMachinePath $Name
if (Test-Path -LiteralPath $vmDir) {
    throw "Qovluq artıq mövcuddur: $vmDir."
}
New-Item -ItemType Directory -Path $vmDir | Out-Null
Write-Host "VM qovluğu: $vmDir"
$osPath = Join-Path $vmDir 'ubuntu.vhdx'
$seedPath = Join-Path $vmDir 'seed.vhdx'
Copy-Item -LiteralPath $imagePath -Destination $osPath
if ($diskSize -gt $source.Size) {
    Resize-VHD -Path $osPath -SizeBytes $diskSize
}

# NoCloud yerli FAT32 bölməsini cidata adı ilə tapır.
New-VHD -Path $seedPath -SizeBytes 128MB -Dynamic | Out-Null
$seed = Mount-VHD -Path $seedPath -Passthru
try {
    $disk = Initialize-Disk -Number $seed.DiskNumber -PartitionStyle MBR -Passthru
    $part = $disk | New-Partition -UseMaximumSize -AssignDriveLetter
    $volume = Format-Volume -Partition $part -FileSystem FAT32 -NewFileSystemLabel 'cidata' -Confirm:$false
    if (-not $volume.DriveLetter) { throw 'Seed bölməsinə sürücü hərfi ayrılmadı.' }
    $root = "$($volume.DriveLetter):\"
    $utf8 = [Text.UTF8Encoding]::new($false)
    $meta = "instance-id: iid-$([guid]::NewGuid())`nlocal-hostname: $Name`n"
    [IO.File]::WriteAllText((Join-Path $root 'user-data'), $cloudConfig, $utf8)
    [IO.File]::WriteAllText((Join-Path $root 'meta-data'), $meta, $utf8)
} finally {
    Dismount-VHD -Path $seedPath
}

$vm = New-VM -Name $Name -Generation 2 -Path $vmDir -VHDPath $osPath `
    -MemoryStartupBytes ($StartupMemoryGB * 1GB) -SwitchName $SwitchName
if ([version]$vm.Version -lt [version]'9.3') {
    throw 'Ryzen üçün Hyper-V VM konfiqurasiya versiyası ən azı 9.3 olmalıdır.'
}
Set-VMMemory -VM $vm -DynamicMemoryEnabled $false
Set-VMProcessor -VM $vm -Count $Cpu -ExposeVirtualizationExtensions $true
Get-VMNetworkAdapter -VM $vm | Set-VMNetworkAdapter -MacAddressSpoofing On
$bootDisk = Get-VMHardDiskDrive -VM $vm
Set-VMFirmware -VM $vm -EnableSecureBoot On -SecureBootTemplate MicrosoftUEFICertificateAuthority `
    -FirstBootDevice $bootDisk
Add-VMHardDiskDrive -VM $vm -ControllerType SCSI -Path $seedPath
Start-VM -VM $vm

# Hyper-V inteqrasiya xidməti IP-ni ilk açılışda gec bildirə bilər.
for ($attempt = 0; $attempt -lt 60; $attempt++) {
    $ipv4 = (Get-VMNetworkAdapter -VM $vm).IPAddresses | Where-Object {
        $_ -match '^\d{1,3}(\.\d{1,3}){3}$' -and $_ -notmatch '^(169\.254\.|127\.|10\.83\.0\.)'
    }
    if ($ipv4) {
        Write-Host "VM IPv4: $($ipv4 -join ', ')"
        return
    }
    Start-Sleep -Seconds 5
}
Write-Warning "VM işə düşdü. IP hələ görünmür. Yoxla: (Get-VMNetworkAdapter -VMName '$Name').IPAddresses"
