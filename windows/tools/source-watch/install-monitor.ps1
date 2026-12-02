$ErrorActionPreference='Stop'
$source = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'source_watch.py'))
$python = Join-Path $env:LOCALAPPDATA 'Programs\Python\Python312\pythonw.exe'
if (-not (Test-Path -LiteralPath $python)) { throw 'Python windowless executable missing' }
if (-not (Test-Path -LiteralPath $source)) { throw 'Monitor source missing' }
$startup = [Environment]::GetFolderPath('Startup')
$link = Join-Path $startup 'AltyaziPlus-SourceWatch.lnk'
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($link)
if ((Test-Path -LiteralPath $link) -and $shortcut.Arguments -notlike '*source_watch.py*') { throw 'An unrelated startup entry already uses this name' }
$shortcut.TargetPath=$python
$shortcut.Arguments='"'+$source+'"'
$shortcut.WorkingDirectory=$PSScriptRoot
$shortcut.WindowStyle=7
$shortcut.Description='Altyazi+ source revision checks and screened subtitle additions. No chapter notifications.'
$shortcut.Save()
$running = @(Get-CimInstance Win32_Process | Where-Object { $_.Name -in @('python.exe','pythonw.exe') -and $_.CommandLine -like '*source_watch.py*' })
if ($running.Count -eq 0) {
    $process = Start-Process -FilePath $python -ArgumentList ('"'+$source+'"') -WorkingDirectory $PSScriptRoot -WindowStyle Hidden -PassThru
    [pscustomobject]@{Startup=$link;ProcessId=$process.Id;Created=$true} | ConvertTo-Json
} else {
    [pscustomobject]@{Startup=$link;ProcessIds=@($running.ProcessId);Created=$false} | ConvertTo-Json
}
