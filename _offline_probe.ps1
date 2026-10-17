# 用运行时反射确认离线奖励面板的真实按钮与方法绑定
param([string]$Cmd = "probe2")
$pipe = New-Object System.IO.Pipes.NamedPipeClientStream(".", "CtsStudio.Agent", [System.IO.Pipes.PipeDirection]::InOut)
$pipe.Connect(5000)
$sw = New-Object System.IO.StreamWriter($pipe)
$sw.AutoFlush = $true
$sr = New-Object System.IO.StreamReader($pipe)
$sw.WriteLine('{"cmd":"' + $Cmd + '"}')
$resp = $sr.ReadLine()
Write-Host ($resp.Substring(0, [Math]::Min(200, $resp.Length)))
$pipe.Dispose()