try {
    $c = New-Object System.IO.Pipes.NamedPipeClientStream(".", "CtsStudio.Agent", [System.IO.Pipes.PipeDirection]::InOut)
    $c.Connect(2000)
    Write-Host "CONNECT OK"
    $c.Dispose()
} catch {
    Write-Host ("FAIL: " + $_.Exception.GetType().Name + " | " + $_.Exception.Message)
}