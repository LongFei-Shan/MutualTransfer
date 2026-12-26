param([switch]$Offline)
$ErrorActionPreference='Stop'
Set-Location $PSScriptRoot
$env:DOTNET_CLI_HOME="$PWD\.build"
$env:NUGET_PACKAGES="$PWD\.build\packages"
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER='0'
$env:DOTNET_ROLL_FORWARD='Major'
$version=([xml](Get-Content -Raw Huchuan.csproj)).Project.PropertyGroup.Version
$wix="$PWD\.build\wix\wix.exe"
function Assert-ReleaseStep([string]$step){
    if($LASTEXITCODE -ne 0){throw "$step 失败 ($LASTEXITCODE)"}
}
if(!$Offline){
    if(!(Test-Path $wix)){
        dotnet tool install wix --version 5.0.2 --tool-path .build/wix --allow-roll-forward
        Assert-ReleaseStep 'WiX'
    }
    if(!(Test-Path '.wix/extensions/WixToolset.UI.wixext/5.0.2/wixext5/WixToolset.UI.wixext.dll')){
        & $wix extension add WixToolset.UI.wixext/5.0.2
        Assert-ReleaseStep 'WiX UI'
    }
    dotnet restore Huchuan.csproj
    Assert-ReleaseStep 'restore'
}
& "$PWD\installer\art.ps1"
$dest=New-Item -ItemType Directory -Force -Path "dist\$version"
$checksums=@()
foreach($arch in 'x64','arm64'){
    $prefix="Huchuan-$version-win-$arch"
    $stage="$PWD\.build\stage\$arch"
    $portable="$dest\$prefix-Portable.exe"
    $setup="$dest\$prefix-Setup.msi"
    dotnet publish Huchuan.csproj -c Release --no-restore -r "win-$arch" -p:PortableMode=true -o "$stage-portable"
    Assert-ReleaseStep "portable $arch"
    Copy-Item -LiteralPath "$stage-portable\Huchuan.exe" -Destination $portable -Force
    dotnet publish Huchuan.csproj -c Release --no-restore -r "win-$arch" -p:PortableMode=false -o $stage
    Assert-ReleaseStep "standard $arch"
    if((Get-FileHash "$stage\Huchuan.exe").Hash -eq (Get-FileHash $portable).Hash){throw "相同的程序模式"}
    & $wix build installer/Huchuan.wxs -arch $arch -ext WixToolset.UI.wixext -culture zh-CN -d "Version=$version" -d "Arch=$arch" -d "Stage=$stage" -pdbtype none -o $setup
    Assert-ReleaseStep "MSI $arch"
    foreach($file in $portable,$setup){
        $checksums+=((Get-FileHash $file).Hash.ToLowerInvariant()+'  '+[IO.Path]::GetFileName($file))
    }
}
Set-Content -Encoding ascii -Path "$dest\SHA256SUMS.txt" -Value $checksums
Get-ChildItem -LiteralPath $dest | Select-Object Name,Length
