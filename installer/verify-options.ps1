param([string]$MsiPath)
$ErrorActionPreference='Stop'
Set-Location (Split-Path $PSScriptRoot)
if(!$MsiPath){
    $version=([xml](Get-Content -Raw Huchuan.csproj)).Project.PropertyGroup.Version
    $MsiPath="$PWD\dist\$version\Huchuan-$version-win-x64-Setup.msi"
}
$MsiPath=(Resolve-Path -LiteralPath $MsiPath).Path
# No installation, registry writes, UI or application actions. Only query the
# tables, run AppSearch on test data and ask MSI for feature/component costs.
$wi=New-Object -ComObject WindowsInstaller.Installer
$wi.UILevel=2
$db=$wi.OpenDatabase($MsiPath,0)
function Assert-InstallerOption($condition,[string]$name){
    if(!$condition){throw "Failed: $name"}
    Write-Output "PASS $name"
}
function Get-ActionExpression([string]$action){
    $view=$db.OpenView("SELECT Condition FROM InstallExecuteSequence WHERE Action='$action'")
    $view.Execute()
    $record=$view.Fetch()
    return $record.StringData(1)
}
function Test-OptionSelection([bool]$existing){
    $stage=New-Item -ItemType Directory -Path (Join-Path "$PWD\.build" ("msi-check-"+[guid]::NewGuid().ToString('N')))
    if($existing){
        $mock=New-Item -ItemType Directory -Path (Join-Path $stage.FullName 'Huchuan')
        Set-Content -LiteralPath (Join-Path $mock.FullName 'peers.json') -Value '[]'
    }
    $s=$wi.OpenPackage($MsiPath,1)
    $s.Property('LocalAppDataFolder')=$stage.FullName+'\'
    foreach($action in 'AppSearch','CostInitialize','FileCost','CostFinalize'){
        if($s.DoAction($action) -ne 1){throw "MSI dry-run failed: $action"}
    }
    Assert-InstallerOption (($s.Property('HC_FOUND_PEERS') -ne '') -eq $existing) "Detect existing data = $existing"
    Assert-InstallerOption ($s.Property("HC_PROFILE") -eq "keep" -and $s.Property('WIXUI_EXITDIALOGOPTIONALCHECKBOX') -eq '1' -and !$s.Property('HC_EXPLORER')) 'Keep existing data, launch on finish, Explorer integration off'
    Assert-InstallerOption ($s.ComponentRequestState('DesktopShortcut') -eq 3 -and $s.ComponentRequestState('StartShortcut') -eq 3 -and $s.ComponentRequestState('Startup') -ne 3) 'Initial shortcuts and logon defaults'
    $v=$db.OpenView("SELECT Event, Argument, Condition FROM ControlEvent WHERE Dialog_='HuchuanOptionsDlg' AND Control_='Next'")
    $v.Execute()
    $events=@()
    while($r=$v.Fetch()){
        if($r.StringData(1) -in 'AddLocal','Remove'){
            $events+=@{event=$r.StringData(1);feature=$r.StringData(2);expression=$r.StringData(3)}
        }
    }
    if($events.Count -ne 6){throw 'Option bindings missing'}
    foreach($bits in 0..7){
        $s.Property("DesktopChoice")=if($bits -band 1){'1'}else{''}
        $s.Property("StartMenuChoice")=if($bits -band 2){'1'}else{''}
        $s.Property("HC_STARTUP")=if($bits -band 4){'1'}else{''}
        foreach($item in $events){
            if($s.EvaluateCondition($item.expression) -eq 1){
                $s.FeatureRequestState($item.feature)=if($item.event -eq 'AddLocal'){3}else{2}
            }
        }
        $actual=0
        if($s.ComponentRequestState('DesktopShortcut') -eq 3){$actual+=1}
        if($s.ComponentRequestState('StartShortcut') -eq 3){$actual+=2}
        if($s.ComponentRequestState('Startup') -eq 3){$actual+=4}
        if($actual -ne $bits -or $s.ComponentRequestState('Application') -ne 3){throw "Feature mismatch $bits -> $actual"}
    }
    Assert-InstallerOption $true 'All eight combinations of desktop, start menu and logon'
    [string]$reset=Get-ActionExpression 'ConfirmProfileReset'
    [string]$ask=Get-ActionExpression 'AskUninstallData'
    $s.Property("HC_OPTIONS")='1'
    Assert-InstallerOption ($s.EvaluateCondition("$reset") -eq 0 -and $s.EvaluateCondition("$ask") -eq 0) 'No profile actions by default'
    $fullReset=$reset.Replace('UILevel','5')
    $regularAsk=$ask.Replace('UILevel','3')
    Assert-InstallerOption ($s.EvaluateCondition("$fullReset") -eq 0) 'Keep selected in interactive mode'
    $s.Property('HC_PROFILE')='reset'
    Assert-InstallerOption ($s.EvaluateCondition("$reset") -eq 0) 'Silent install cannot clear data'
    Assert-InstallerOption ($s.EvaluateCondition("$fullReset") -eq 1) 'Explicit fresh install requests confirmation'
    $s.Property("Installed")='1'
    $s.Property("REMOVE")='ALL'
    Assert-InstallerOption ($s.EvaluateCondition("$regularAsk") -eq 1 -and $s.EvaluateCondition("$ask") -eq 0) 'Interactive uninstall prompts, silent uninstall preserves data'
    $s.Property("UPGRADINGPRODUCTCODE")='1'
    Assert-InstallerOption ($s.EvaluateCondition("$regularAsk") -eq 0) 'No removal dialog during upgrade'
}
Test-OptionSelection $false
[GC]::Collect()
[GC]::WaitForPendingFinalizers()
Test-OptionSelection $true
