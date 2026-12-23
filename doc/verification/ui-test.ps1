param(
 [string]$SettingsPath = '',
 [string]$SettingsTitle = ''
)
. "$PSScriptRoot/desktop.ps1"
$ErrorActionPreference='Stop'
function Resolve-SettingsFile {
 if($SettingsPath){return $SettingsPath}
 $candidates=@(
 Get-ChildItem -Path (Join-Path $env:LOCALAPPDATA 'Packages') -Filter 'SennpaiStudio.548925A91D69A_*' -Directory -ErrorAction SilentlyContinue | ForEach-Object {
  Get-ChildItem -Path (Join-Path $_.FullName 'LocalState\Windows') -Filter '*.json' -File -ErrorAction SilentlyContinue
 } | Sort-Object LastWriteTime -Descending
 )
 if($candidates.Count -gt 0){return $candidates[0].FullName}
 throw 'Settings JSON not found. Pass -SettingsPath pointing to the active window profile JSON.'
}
$settingsFile=Resolve-SettingsFile
$scope=[System.Windows.Automation.TreeScope]::Descendants
function Find-Name($root,$name,$type) {
 $all=$root.FindAll($scope,(New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty,$name)))
 $all | Where-Object {$_.Current.ControlType -eq $type} | Select-Object -First 1
}
function Invoke-Button($b){([System.Windows.Automation.InvokePattern]$b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()}
function Select-Item($b){([System.Windows.Automation.SelectionItemPattern]$b.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select()}
function Settings-Root {
 if($SettingsTitle){
  return [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children,(New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty,$SettingsTitle)))
 }
 $mainHandle=Get-MainHandle
 $pidValue=(Get-Process Spectrum | Select-Object -First 1).Id
 $children=[System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,(New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty,$pidValue)))
 $children | Where-Object { [IntPtr]$_.Current.NativeWindowHandle -ne $mainHandle } | Select-Object -First 1
}
$w=Settings-Root
if(!$w){throw 'Open the settings window before running ui-test.ps1.'}
$combo=$w.FindFirst($scope,(New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::ComboBox)))
$initialConfig=Get-Content -LiteralPath $settingsFile -Raw | ConvertFrom-Json
$toggle=$null
$pattern=$null
$initialToggleState=$null
try {
 ([System.Windows.Automation.ExpandCollapsePattern]$combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)).Expand()
 Select-Item (Find-Name $combo 'Aurora Ring' ([System.Windows.Automation.ControlType]::ListItem))
 Start-Sleep -Milliseconds 250
 $config=Get-Content -LiteralPath $settingsFile -Raw | ConvertFrom-Json
 if($config.VisualEffect -ne 'aurora-ring'){throw 'Settings effect selection did not reach the renderer/storage'}
 'PASS: settings selection activates and saves Aurora Ring'
 Select-Item (Find-Name $w 'Aurora Ring' ([System.Windows.Automation.ControlType]::ListItem))
 Start-Sleep -Milliseconds 250
 $toggle=Find-Name $w '封面随音频律动' ([System.Windows.Automation.ControlType]::Button)
 if(!$toggle){$toggle=$w.FindAll($scope,[System.Windows.Automation.Condition]::TrueCondition) | Where-Object {$_.GetSupportedPatterns().ProgrammaticName -contains 'TogglePatternIdentifiers.Pattern'} | Select-Object -First 1}
 $pattern=[System.Windows.Automation.TogglePattern]$toggle.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
 $initialToggleState=$pattern.Current.ToggleState
 if($initialToggleState -eq [System.Windows.Automation.ToggleState]::On){$pattern.Toggle()}
 ([System.Windows.Automation.WindowPattern]$w.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)).Close()
 Start-Sleep -Milliseconds 250
 $config=Get-Content -LiteralPath $settingsFile -Raw | ConvertFrom-Json
 if($config.CoverPulseEnabled){throw 'CoverPulseEnabled=false not persisted'}
 'PASS: cover pulse off saved'
 Invoke-Button (Find-Name (Get-SpectrumUI) '设置' ([System.Windows.Automation.ControlType]::Button))
 Start-Sleep -Milliseconds 300
 $w=Settings-Root
 Select-Item (Find-Name $w 'Aurora Ring' ([System.Windows.Automation.ControlType]::ListItem))
 Start-Sleep -Milliseconds 250
 $toggle=$w.FindAll($scope,[System.Windows.Automation.Condition]::TrueCondition) | Where-Object {$_.GetSupportedPatterns().ProgrammaticName -contains 'TogglePatternIdentifiers.Pattern'} | Select-Object -First 1
 $pattern=[System.Windows.Automation.TogglePattern]$toggle.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
 if($pattern.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off){throw 'Cover toggle did not retain state'}
 'PASS: reopening settings retains cover pulse off'
}
finally {
 try {
  if($pattern -and $null -ne $initialToggleState -and $pattern.Current.ToggleState -ne $initialToggleState){$pattern.Toggle()}
  $restoreName=if($initialConfig.VisualEffect -eq 'sonic-topography'){'Sonic Topography'}else{$null}
  if($restoreName -and $w){Select-Item (Find-Name $w $restoreName ([System.Windows.Automation.ControlType]::ListItem))}
 }
 catch { Write-Warning "Failed to restore settings state: $_" }
}
Start-Sleep -Milliseconds 250
if($w){$w.FindAll($scope,[System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name+' | '+$_.Current.ControlType.ProgrammaticName }}
