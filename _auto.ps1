param([string]$Cmd, [string]$Value = "")
$pipe = New-Object System.IO.Pipes.NamedPipeClientStream(".", "CtsStudio.Agent", [System.IO.Pipes.PipeDirection]::InOut)
$pipe.Connect(5000)
$sw = New-Object System.IO.StreamWriter($pipe)
$sw.AutoFlush = $true
$sr = New-Object System.IO.StreamReader($pipe)
if ($Value) { $json = '{"cmd":"' + $Cmd + '","value":"' + $Value + '"}' }
else { $json = '{"cmd":"' + $Cmd + '"}' }
$sw.WriteLine($json)
Write-Host $sr.ReadLine()
$pipe.Dispose()