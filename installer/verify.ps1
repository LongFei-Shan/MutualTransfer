param([switch]$ValidateMSI)
$ErrorActionPreference="Stop"
Set-Location (Split-Path $PSScriptRoot)
$env:DOTNET_ROLL_FORWARD="Major"
$env:DOTNET_CLI_HOME="$PWD\.build"
$env:NUGET_PACKAGES="$PWD\.build\packages"
$version=([xml](Get-Content -Raw Huchuan.csproj)).Project.PropertyGroup.Version
$wix="$PWD\.build\wix\wix.exe"
$win=New-Object -ComObject WindowsInstaller.Installer
function Get-MachineCode([string]$path){
    $reader=[IO.BinaryReader]::new([IO.File]::OpenRead($path))
    try{
        $reader.BaseStream.Position=60
        $reader.BaseStream.Position=$reader.ReadInt32()
        if($reader.ReadInt32() -ne 0x4550){throw "无效的 PE 文件"}
        return $reader.ReadUInt16()
    }finally{$reader.Dispose()}
}
foreach($arch in "x64","arm64"){
    $expected=if($arch -eq "x64"){0x8664}else{0xaa64}
    $prefix="$PWD\dist\$version\Huchuan-$version-win-$arch"
    $msi="$prefix-Setup.msi"
    $portable="$prefix-Portable.exe"
    $db=$win.OpenDatabase($msi,0)
    $platform=$db.SummaryInformation(0).Property(7)
    if($platform -ne "$arch;2052"){throw "安装包架构或语言不符 $platform"}
    $extract="$PWD\.build\verify-$arch-"+[Guid]::NewGuid().ToString("N")
    & $wix msi decompile $msi -x $extract -o "$extract.wxs"
    if($LASTEXITCODE -ne 0){throw "安装包读取失败"}
    $payload=(Get-ChildItem $extract -File -Filter MainExe -Recurse).FullName
    if((Get-FileHash $payload).Hash -ne (Get-FileHash "$PWD\.build\stage\$arch\Huchuan.exe").Hash){throw "安装文件校验失败"}
    if((Get-MachineCode $payload) -ne $expected -or (Get-MachineCode $portable) -ne $expected){throw "程序架构不符"}
    $ui=(Get-ChildItem $extract -File -Filter "WixUiCa_*" -Recurse).FullName
    if((Get-MachineCode $ui) -ne $expected){throw "安装向导架构不符"}
    Write-Output "PASS $platform - embedded program SHA256, MSI UI and both PE architectures"
    if($ValidateMSI){
        & $wix msi validate $msi
        if($LASTEXITCODE -ne 0){throw "Windows Installer 校验失败"}
    }
}
