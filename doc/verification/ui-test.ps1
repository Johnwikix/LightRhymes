param(
    [string]$SettingsPath = '',
    [string]$SettingsTitle = ''
)
. "$PSScriptRoot/desktop.ps1"
$ErrorActionPreference = 'Stop'
$scope = [System.Windows.Automation.TreeScope]::Descendants
$element = [System.Windows.Automation.AutomationElement]
$processes = @(Get-Process Spectrum)
if ($processes.Count -ne 1) { throw 'Exactly one Spectrum process must be running.' }
$processFilter = [System.Windows.Automation.PropertyCondition]::new($element::ProcessIdProperty, $processes[0].Id)

function Get-SpectrumWindows {
    $element::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $processFilter)
}

function Find-ControlById($Root, [string]$Id) {
    $condition = [System.Windows.Automation.PropertyCondition]::new($element::AutomationIdProperty, $Id)
    $Root.FindFirst($scope, $condition)
}

function Wait-ForControl([scriptblock]$Lookup, [string]$Description) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        try {
            $result = & $Lookup
            if ($result) { return $result }
        } catch [System.Windows.Automation.ElementNotAvailableException] {}
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt 5)
    throw "Timed out waiting for $Description"
}

function Get-SettingsEditor {
    foreach ($window in Get-SpectrumWindows) {
        if ($SettingsTitle -and $window.Current.Name -ne $SettingsTitle) { continue }
        if (Find-ControlById $window 'SectionGeneral') { return $window }
    }
}

function Get-ProfileHeading($Window) {
    $condition = [System.Windows.Automation.PropertyCondition]::new($element::IsControlElementProperty, $true)
    $headings = @($Window.FindAll($scope, $condition) | Where-Object {
        $_.Current.AutomationId -match '^WindowProfile-[0-9a-f]{32}$'
    })
    if ($headings.Count -ne 1) { throw 'Select a single visualizer profile in Settings.' }
    return $headings[0]
}

function Select-Control($Control) {
    $selection = $Control.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
    if (!$selection.Current.IsSelected) { $selection.Select() }
}

function Select-Section($Window, [string]$Section) {
    Select-Control (Find-ControlById $Window "Section$Section")
}

function Set-Effect($Window, [string]$Effect) {
    Select-Section $Window 'General'
    $combo = Wait-ForControl { Find-ControlById $Window 'VisualEffect' } 'effect selector'
    $popup = $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $popup.Expand()
    try {
        $item = Wait-ForControl { Find-ControlById $combo "Effect-$Effect" } $Effect
        if (!$item.Current.IsEnabled) { throw "Effect $Effect unavailable." }
        Select-Control $item
    } finally {
        if ($popup.Current.ExpandCollapseState -eq 'Expanded') { $popup.Collapse() }
    }
}

function Get-CoverToggle($Window) {
    Select-Section $Window 'Aurora'
    $control = Wait-ForControl { Find-ControlById $Window 'CoverPulseEnabled' } 'cover pulse toggle'
    $control.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
}

function Wait-ForSetting([string]$Property, $Expected) {
    $null = Wait-ForControl {
        $config = Get-Content -LiteralPath $settingsFile -Raw | ConvertFrom-Json
        $null -ne $config.$Property -and $config.$Property -eq $Expected
    } "$Property = $Expected in the selected window profile"
}

$editor = Wait-ForControl { Get-SettingsEditor } 'an open visualizer settings page'
$heading = Get-ProfileHeading $editor
$profileId = $heading.Current.AutomationId
$fileName = $profileId.Substring('WindowProfile-'.Length) + '.json'
if ($SettingsPath) {
    $settingsFile = (Get-Item -LiteralPath $SettingsPath).FullName
    if ([IO.Path]::GetFileName($settingsFile) -ne $fileName) { throw 'SettingsPath does not match the selected window.' }
} else {
    $files = @(Get-ChildItem -LiteralPath (Join-Path $env:LOCALAPPDATA 'Packages') -Filter 'SennpaiStudio.548925A91D69A_*' -Directory |
        ForEach-Object { Join-Path $_.FullName "LocalState\Windows\$fileName" } |
        Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
    if ($files.Count -ne 1) { throw 'Cannot uniquely identify the profile. Pass -SettingsPath.' }
    $settingsFile = $files[0]
}

# Capture the live selection first. Profile writes are debounced and can lag the UI.
Select-Section $editor 'General'
$selector = Wait-ForControl { Find-ControlById $editor 'VisualEffect' } 'initial effect selector'
$selection = $selector.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern)
$selected = @($selection.GetCurrentSelection())
if ($selected.Count -ne 1 -or $selected[0].Current.AutomationId -notmatch '^Effect-(aurora-ring|sonic-topography|folia|rayscape)$') {
    throw 'Cannot safely identify the initial effect.'
}
$originalEffect = $selected[0].Current.AutomationId.Substring('Effect-'.Length)
Wait-ForSetting 'VisualEffect' $originalEffect
$main = @(Get-SpectrumWindows | Where-Object {
    $_.Current.Name -eq $heading.Current.Name -and (Find-ControlById $_ 'OpenSettings')
})
if ($main.Count -ne 1) { throw 'The selected visualizer must have a unique title and a visible settings button.' }
$open = (Find-ControlById $main[0] 'OpenSettings').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)

function Open-ProfileEditor {
    if (!(Get-SettingsEditor)) { $open.Invoke() }
    Wait-ForControl {
        $window = Get-SettingsEditor
        if ($window -and (Find-ControlById $window $profileId)) { return $window }
    } 'the original settings profile'
}

$originalPulse = $null
try {
    Set-Effect $editor 'aurora-ring'
    Wait-ForSetting 'VisualEffect' 'aurora-ring'
    $toggle = Get-CoverToggle $editor
    $originalPulse = $toggle.Current.ToggleState
    if ($originalPulse -eq 'On') { $toggle.Toggle() }
    $editor.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    $null = Wait-ForControl { !(Get-SettingsEditor) } 'settings window to close'
    Wait-ForSetting 'CoverPulseEnabled' $false
    $editor = Open-ProfileEditor
    $toggle = Get-CoverToggle $editor
    if ($toggle.Current.ToggleState -ne 'Off') { throw 'Cover pulse did not retain its state.' }
    'PASS: Aurora Ring and cover pulse settings persisted across reopening.'
} finally {
    $editor = Open-ProfileEditor
    try {
        if ($null -ne $originalPulse) {
            $toggle = Get-CoverToggle $editor
            if ($toggle.Current.ToggleState -ne $originalPulse) { $toggle.Toggle() }
            Wait-ForSetting 'CoverPulseEnabled' ($originalPulse -eq 'On')
        }
    } finally {
        Set-Effect $editor $originalEffect
        Wait-ForSetting 'VisualEffect' $originalEffect
    }
}
