Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type 'using System; using System.Runtime.InteropServices; public class DesktopTest { [DllImport("user32.dll")] public static extern bool SetProcessDPIAware(); [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a,int x,int y,int w,int t,uint f); [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h); [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h,out RECT r); public struct RECT {public int L,T,R,B;} }'
[DesktopTest]::SetProcessDPIAware() | Out-Null
function Capture-Spectrum([string]$Name, [string]$OutputDir = $PSScriptRoot, [string]$WindowTitle = '') {
 $r=New-Object DesktopTest+RECT
 [DesktopTest]::GetWindowRect((Get-MainHandle $WindowTitle),[ref]$r) | Out-Null
 New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
 $img=$null
 $g=$null
 try {
  $img=New-Object System.Drawing.Bitmap ($r.R-$r.L),($r.B-$r.T)
  $g=[System.Drawing.Graphics]::FromImage($img)
  $g.CopyFromScreen($r.L,$r.T,0,0,$img.Size)
  $img.Save((Join-Path $OutputDir "$Name.png"))
 } finally {
  if($g){$g.Dispose()}
  if($img){$img.Dispose()}
 }
}
function Get-SpectrumUI([string]$WindowTitle = '') {
 [System.Windows.Automation.AutomationElement]::FromHandle((Get-MainHandle $WindowTitle))
}

function Get-MainHandle([string]$WindowTitle = '') {
 $p=Get-Process Spectrum -ErrorAction SilentlyContinue | Select-Object -First 1
 if($WindowTitle){
  $w=[System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children,(New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty,$WindowTitle)))
  if($w){return [IntPtr]$w.Current.NativeWindowHandle}
 }
 if(!$p){throw 'Spectrum process is not running.'}
 if($p.MainWindowHandle -ne [IntPtr]::Zero){return $p.MainWindowHandle}
 $cond=New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty,$p.Id)
 $w=[System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children,$cond)
 if(!$w){throw 'Spectrum main window not found.'}
 [IntPtr]$w.Current.NativeWindowHandle
}
