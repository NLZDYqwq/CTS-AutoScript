param([string]$Cmd = "status", [string]$Value = "")
$pipe = New-Object System.IO.Pipes.NamedPipeClientStream(".", "CtsStudio.Agent", [System.IO.Pipes.PipeDirection]::InOut)
$pipe.Connect(5000)
$sw = New-Object System.IO.StreamWriter($pipe)
$sw.AutoFlush = $true
$sr = New-Object System.IO.StreamReader($pipe)

if ($Value) {
    $json = '{"cmd":"' + $Cmd + '","value":"' + $Value + '"}'
} else {
    $json = '{"cmd":"' + $Cmd + '"}'
}
$sw.WriteLine($json)
$resp = $sr.ReadLine()
Write-Host $resp
$pipe.Dispose()