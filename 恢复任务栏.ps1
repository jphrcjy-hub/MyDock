Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public class TBR {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L,T,R,B; }
  [StructLayout(LayoutKind.Sequential)] public struct APPBARDATA { public int cbSize; public IntPtr hWnd; public uint uCallbackMessage; public uint uEdge; public RECT rc; public IntPtr lParam; }
  [DllImport("shell32.dll")] public static extern uint SHAppBarMessage(uint m, ref APPBARDATA d);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindow(string c, string n);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
}
"@
$h = [TBR]::FindWindow('Shell_TrayWnd', $null)
if ($h -eq [IntPtr]::Zero) { Write-Host "找不到任务栏窗口，可能需要重启 explorer"; Read-Host; exit }
# 1) 让 AppBar 退出「自动隐藏」，工作区回到正常
$abd = New-Object 'TBR+APPBARDATA'
$abd.cbSize = [System.Runtime.InteropServices.Marshal]::SizeOf([type]'TBR+APPBARDATA')
$abd.hWnd = $h
$abd.lParam = [IntPtr]0
[void][TBR]::SHAppBarMessage(0x000A, [ref]$abd)
# 2) 把窗口显示出来
[void][TBR]::ShowWindow($h, 5)
Start-Sleep -Milliseconds 400
if ([TBR]::IsWindowVisible($h)) { Write-Host "任务栏已恢复" } else { Write-Host "恢复失败，请重启 explorer.exe" }
