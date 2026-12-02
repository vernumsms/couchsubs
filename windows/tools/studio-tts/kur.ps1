# SPDX-License-Identifier: AGPL-3.0-only
# Stüdyo ses motorunu kurar: %LOCALAPPDATA%\CouchSubs\studio-tts\venv-<motor>
# Kullanım: powershell -File kur.ps1 -Engine omnivoice|xtts|chatterbox
param([ValidateSet("omnivoice", "xtts", "chatterbox")][string]$Engine = "omnivoice")
$ErrorActionPreference = "Stop"
$root = Join-Path $env:LOCALAPPDATA "CouchSubs\studio-tts"
New-Item -ItemType Directory -Force $root | Out-Null
foreach ($f in "server.py", "hazirla.py", "temizle.py", "etiketle.py", "gece.ps1") { Copy-Item (Join-Path $PSScriptRoot $f) $root -Force }
$venv = Join-Path $root "venv-$Engine"
$py = Join-Path $venv "Scripts\python.exe"
$env:UV_LINK_MODE = "copy"
# Chatterbox numpy<1.26 istiyor: Python 3.11. Diğerleri de 3.11'de sorunsuz.
if (-not (Test-Path $py)) { uv venv --python 3.11 $venv; if (-not $?) { throw "venv kurulamadı" } }
# Ekran kartı için PyTorch; her motor kendi sürümünü ister.
if ($Engine -eq "omnivoice") { uv pip install --python $py torch==2.8.0 torchaudio==2.8.0 --index-url https://download.pytorch.org/whl/cu128 }
else { uv pip install --python $py torch==2.6.0 torchaudio==2.6.0 --index-url https://download.pytorch.org/whl/cu124 }
if (-not $?) { throw "torch kurulamadı" }
switch ($Engine) {
    "omnivoice" { uv pip install --python $py omnivoice soundfile onnxruntime; uv pip install --python $py --no-deps demucs dora-search julius lameenc openunmix; uv pip install --python $py einops omegaconf submitit retrying treetable }
    # perth (filigran) pkg_resources istiyor: setuptools 81 ve sonrası onu kaldırdı.
    "chatterbox" { uv pip install --python $py chatterbox-tts "setuptools<81" }
    # coqui-tts 0.28, transformers 5 ile bozuk (get_seq_length hatası).
    "xtts" { uv pip install --python $py "coqui-tts[codec]" six "transformers>=4.57,<4.58" }
}
if (-not $?) { throw "$Engine kurulamadı" }
& $py -c "import torch; print('CUDA', torch.cuda.is_available(), torch.version.cuda)"
Write-Host "kuruldu: $Engine"
