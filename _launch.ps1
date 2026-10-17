$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = "E:\dsh文件\CTS-Studio\CtsStudio\bin\Release\CtsStudio.exe"
$psi.WorkingDirectory = "E:\dsh文件\CTS-Studio\CtsStudio\bin\Release"
$psi.UseShellExecute = $false
$p = [System.Diagnostics.Process]::Start($psi)
Write-Host ("started pid=" + $p.Id)