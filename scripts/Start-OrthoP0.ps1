# Windows P0 evaluation build. Run as a separate process via run-tatry-p0.cmd.
param(
    [ValidateSet('mo','mnich','dolinka','panorama','rysy')]
    [string]$Camera = 'mo',
    [switch]$PackedBase,
    [switch]$Previous,
    [switch]$CheckOnly
)
$ErrorActionPreference='Stop'
$lockPath='C:\Repos\APP-LOCK.md'
function Set-MapaTurSessionState([bool]$acquire,[string]$reason){
 $file=[IO.File]::Open($lockPath,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
 try{
 $reader=[IO.StreamReader]::new($file,[Text.Encoding]::UTF8,$true,4096,$true)
 $s=$reader.ReadToEnd()
 $encoding=$reader.CurrentEncoding
 $reader.Dispose()
 $time=Get-Date -Format 'yyyy-MM-dd HH:mm'
 $label="MapaTur P0 PID $PID"
 if($acquire){
 if(!$s.Contains('## STATUS: **WOLNE**') -or (Get-Process -Name 'MapaTur.App','MapaTur.OrthoBake','MapaTur.RockBake','PanzerTatry*','ComfyUI*' -ErrorAction SilentlyContinue)){throw 'LOCK BUSY'}
 $state='ZAJĘTE'
 } else {
 if(!$s.Contains("kto:    $label") -or !$s.Contains('## STATUS: **ZAJĘTE**')){throw 'lock owner changed'}
 $state='WOLNE'
 }
 $pattern='(?m)^## STATUS: [^\r\n]+\r?\n\r?\n```\r?\nkto:[^\r\n]*\r?\nod:[^\r\n]*\r?\ncel:[^\r\n]*'
 $replace="## STATUS: **$state**" + [Environment]::NewLine+[Environment]::NewLine+'```'+[Environment]::NewLine+"kto:    $label"+[Environment]::NewLine+"od:     $time"+[Environment]::NewLine+"cel:    $reason"
 if([regex]::Matches($s,$pattern).Count -ne 1){throw 'unexpected lock header'}
 $new=[regex]::Replace($s,$pattern,$replace)+[Environment]::NewLine+"| $time | $label | $state | $reason |"+[Environment]::NewLine
 $buf=[Text.Encoding]::UTF8.GetBytes($new)
 $file.Position=0
 $file.Write($buf,0,$buf.Length)
 $file.SetLength($buf.Length)
 $file.Flush($true)
 Write-Output "$time $state $reason"
 }finally{$file.Dispose()}
}

$exe = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\MapaTur.App\bin\P0-Review\MapaTur.App.exe'
if (!(Test-Path -LiteralPath $exe)) { throw "No P0 build at $exe" }
Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
public static class MapaTurMonitor {
 [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
 public struct Display {
  public int Size;
  [MarshalAs(UnmanagedType.ByValTStr, SizeConst=32)] public string Name;
  [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string Description;
  public int Flags;
  [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string Id;
  [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string Key;
 }
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern bool EnumDisplayDevices(string name,uint index,ref Display info,uint flags);
 public static string Model(string name) {
  Display display=new Display(); display.Size=Marshal.SizeOf(display);
  return EnumDisplayDevices(name,0,ref display,0)?display.Id:"";
 }
}
'@
Add-Type -AssemblyName System.Windows.Forms
$target=@([System.Windows.Forms.Screen]::AllScreens | Where-Object { [MapaTurMonitor]::Model($_.DeviceName) -like 'MONITOR\DEL4240\*' })
if($target.Count -ne 1 -or $target[0].Primary){throw 'No separate DELL P2722H monitor.'}
$rect=$target[0].Bounds
$env:MAPATUR_TEST_DISPLAY="$($rect.X),$($rect.Y),$($rect.Width),$($rect.Height)"
$env:MAPATUR_MAXIMIZE='1'
Write-Output "DELL P2722H $env:MAPATUR_TEST_DISPLAY"

$env:MAPATUR_REGION_CHOSEN = '1'
$env:MAPATUR_REGION = $null
$env:MAPATUR_CAM_PRESET = $Camera
$env:MAPATUR_ORTHO_PAGES = if ($Previous) { '0' } else { '1' }
$env:MAPATUR_ORTHO_BASE_BC1 = if ($PackedBase) { '1' } else { '0' }
if ($CheckOnly) { return }
Get-Content 'C:\Repos\MAPATUR-AGENT-COMMS.md' -Tail 1 -Encoding utf8 | Out-Null
Set-MapaTurSessionState $true "P0 test $Camera on DELL P2722H"
try {
    Start-Process -FilePath $exe -WorkingDirectory (Split-Path -Parent $exe) -Wait
} finally {
    if (!(Get-Process -Name 'MapaTur.App' -ErrorAction SilentlyContinue)) {
        Set-MapaTurSessionState $false 'P0 test finished'
    }
}
