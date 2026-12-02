# SPDX-License-Identifier: AGPL-3.0-only
# ElevenLabs API anahtarını küçük bir pencereden alır ve Windows DPAPI ile (yalnızca bu kullanıcı açabilir) şifreli saklar:
# %LOCALAPPDATA%\CouchSubs\studio-tts\elevenlabs.key
Add-Type -AssemblyName Microsoft.VisualBasic
Add-Type -AssemblyName System.Security
$key = [Microsoft.VisualBasic.Interaction]::InputBox("ElevenLabs API anahtarını buraya yapıştırın (Ctrl+V) ve Tamam'a basın.", "Altyazı+ — ElevenLabs anahtarı", "")
$key = $key.Trim()
if (-not $key) { Write-Host "iptal"; exit 1 }
$bytes = [Text.Encoding]::UTF8.GetBytes($key)
$enc = [Security.Cryptography.ProtectedData]::Protect($bytes, [Text.Encoding]::UTF8.GetBytes("altyazi-elevenlabs"), "CurrentUser")
$dir = Join-Path $env:LOCALAPPDATA "CouchSubs\studio-tts"
New-Item -ItemType Directory -Force $dir | Out-Null
[IO.File]::WriteAllBytes((Join-Path $dir "elevenlabs.key"), $enc)
Write-Host "kaydedildi ($($key.Length) karakter)"
