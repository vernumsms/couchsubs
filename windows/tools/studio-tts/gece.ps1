# SPDX-License-Identifier: AGPL-3.0-only
# Hazır dublajı bilgisayar boştayken hazırlar: oyun (Uzaktan Oynama) 10 dakikadır kapalıysa hazirla.py çalışır,
# oyun açılınca hazirla.py ekran kartını bırakıp çıkar, bu betik bekleyip sonra kaldığı yerden sürdürür.
# Kullanım: powershell -File gece.ps1 [-Game grand-theft-auto-vi]
param([string]$Game = "grand-theft-auto-vi", [int]$Steps = 32)
$root = Join-Path $env:LOCALAPPDATA "CouchSubs"
$tts = Join-Path $root "studio-tts"
$py = Join-Path $tts "venv-omnivoice\Scripts\python.exe"
$pack = Join-Path $root "sesler\$Game\hazir"
$prompts = Join-Path $root "sesler\$Game\ornekler"
$log = Join-Path $root "remoteplay.log"
$env:HF_HOME = Join-Path $tts "hf"
$env:PYTHONIOENCODING = "utf-8"
while ($true) {
    # Oyun akarken günlükte "Heartbeat" satırları olur; yalnızca bağlanma denemesi varsa ekran kartı boştur.
    $playing = (Test-Path $log) -and ((Get-Date) - (Get-Item $log).LastWriteTime).TotalMinutes -lt 10 -and
        (Get-Content $log -Tail 400 | Select-String -SimpleMatch "Heartbeat" -Quiet)
    if ($playing) { Start-Sleep 60; continue }
    $p = Start-Process -FilePath $py -ArgumentList @("-I", (Join-Path $tts "hazirla.py"), "--pack", "`"$pack`"", "--prompts", "`"$prompts`"", "--steps", $Steps) `
        -NoNewWindow -PassThru -RedirectStandardOutput (Join-Path $pack "hazirla.log") -RedirectStandardError (Join-Path $pack "hazirla-hata.log")
    # Bilgisayarın geri kalanı (tarayıcı, uygulama) yavaşlamasın.
    try { $p.PriorityClass = 'BelowNormal' } catch { }
    $p.WaitForExit()
    if ($p.ExitCode -eq 0) { Write-Host "hazır dublaj tamamlandı"; break }
    Start-Sleep 60
}
