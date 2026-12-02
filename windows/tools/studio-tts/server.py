# SPDX-License-Identifier: AGPL-3.0-only
"""
Altyazı+ "stüdyo" ses motoru: ekran kartında (CUDA) çalışan, örnek sesten Türkçe konuşan TTS sunucusu.

pocket-tts ile aynı arayüz (uygulama ikisini de aynı şekilde kullanır):
  GET  /health                         -> 200 "ok"
  POST /tts  text=..&voice_url=..      -> audio/wav
       (isteğe bağlı) exaggeration=0.25..1.5  söyleyişin coşkusu

Motorlar:
  chatterbox  Resemble AI Chatterbox Multilingual (MIT), language_id="tr"
  xtts        Coqui XTTS-v2 (CPML, kişisel kullanım)

Yalnız 127.0.0.1'den erişilir. Her şey bu bilgisayarda kalır.
"""
import argparse
import hashlib
import io
import os
import sys
import tempfile
import threading
import time
import urllib.parse
import urllib.request
import wave
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import numpy as np
import torch

CACHE = os.path.join(tempfile.gettempdir(), "altyazi-studio-voices")
os.makedirs(CACHE, exist_ok=True)


def log(message):
    print(time.strftime("%H:%M:%S"), message, file=sys.stderr, flush=True)


def fetch_voice(url):
    """Örnek sesi bir kez indirip saklar (adres sürüm içerdiği için aynı adres = aynı ses)."""
    path = os.path.join(CACHE, hashlib.sha1(url.encode()).hexdigest() + ".wav")
    if not os.path.exists(path):
        if url.startswith("file:"):
            src = urllib.request.url2pathname(urllib.parse.urlparse(url).path)
            with open(src, "rb") as f:
                data = f.read()
        else:
            with urllib.request.urlopen(url, timeout=10) as response:
                data = response.read()
        with open(path + ".tmp", "wb") as f:
            f.write(data)
        os.replace(path + ".tmp", path)
    return path


def to_wav(samples, rate):
    samples = np.clip(np.asarray(samples, dtype=np.float32).reshape(-1), -1, 1)
    buffer = io.BytesIO()
    with wave.open(buffer, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(rate)
        w.writeframes((samples * 32767).astype("<i2").tobytes())
    return buffer.getvalue()


class Chatterbox:
    def __init__(self, device):
        from chatterbox.mtl_tts import ChatterboxMultilingualTTS
        self.model = ChatterboxMultilingualTTS.from_pretrained(device=device)
        self.rate = self.model.sr
        self.conds = {}
        # chatterbox-tts 0.1.7: çok dilli üretim yalnız başlangıç/bitiş işaretlerini atıyor; arada kalan özel işaretler
        # (>= 6561) ses çözücüde "index out of range" / CUDA assert veriyordu. Geçerli konuşma işaretleri bırakılır.
        inference = self.model.s3gen.inference
        vocab = self.model.s3gen.flow.vocab_size

        def valid_only(speech_tokens, ref_dict, **kwargs):
            speech_tokens = speech_tokens[(speech_tokens >= 0) & (speech_tokens < vocab)]
            return inference(speech_tokens=speech_tokens, ref_dict=ref_dict, **kwargs)

        self.model.s3gen.inference = valid_only

    def speak(self, text, voice, exaggeration):
        key = (voice, round(exaggeration, 2))
        if key not in self.conds:
            self.model.prepare_conditionals(voice, exaggeration=exaggeration)
            self.conds[key] = self.model.conds
            if len(self.conds) > 64:
                self.conds.pop(next(iter(self.conds)))
        self.model.conds = self.conds[key]
        wav = self.model.generate(text, language_id="tr", exaggeration=exaggeration, cfg_weight=0.5, temperature=0.8)
        return wav.squeeze(0).cpu().numpy()


class Xtts:
    def __init__(self, device):
        from TTS.api import TTS
        self.tts = TTS("tts_models/multilingual/multi-dataset/xtts_v2").to(device)
        self.model = self.tts.synthesizer.tts_model
        self.rate = 24000
        self.latents = {}

    def speak(self, text, voice, exaggeration):
        if voice not in self.latents:
            self.latents[voice] = self.model.get_conditioning_latents(audio_path=[voice])
        gpt, speaker = self.latents[voice]
        out = self.model.inference(text, "tr", gpt, speaker, temperature=0.7, enable_text_splitting=True)
        return np.asarray(out["wav"])


class OmniVoiceEngine:
    """k2-fsa OmniVoice (0.6B, difüzyon; model CC-BY-NC = kişisel kullanım). Adım sayısı az = hızlı."""

    def __init__(self, device, steps):
        from omnivoice import OmniVoice
        self.model = OmniVoice.from_pretrained("k2-fsa/OmniVoice", device_map=f"{device}:0" if device == "cuda" else device,
                                               dtype=torch.float16 if device == "cuda" else torch.float32)
        self.rate = 24000
        self.steps = steps
        self.prompts = {}

    def speak(self, text, voice, exaggeration):
        if voice not in self.prompts:
            # Örneğin metni verilmezse model kendi Whisper'ıyla bir kez yazıya döker.
            self.prompts[voice] = self.model.create_voice_clone_prompt(ref_audio=voice)
            # Whisper ekran kartında kalırsa bellek taşar ve üretim ~20 kat yavaşlar; gerekince yeniden yüklenir.
            self.model._asr_pipe = None
            torch.cuda.empty_cache()
        audio = self.model.generate(text=text, voice_clone_prompt=self.prompts[voice], num_step=self.steps)
        return np.asarray(audio[0])


ENGINE = None
GPU = threading.Lock()


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def reply(self, code, body, kind="text/plain; charset=utf-8"):
        self.send_response(code)
        self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        if self.path.startswith("/health"):
            self.reply(200, b"ok")
        else:
            self.reply(404, b"not found")

    def do_POST(self):
        if not self.path.startswith("/tts"):
            return self.reply(404, b"not found")
        try:
            length = int(self.headers.get("Content-Length", 0))
            form = urllib.parse.parse_qs(self.rfile.read(length).decode("utf-8"))
            text = form.get("text", [""])[0].strip()
            url = form.get("voice_url", [""])[0]
            exaggeration = min(1.5, max(0.25, float(form.get("exaggeration", ["0.5"])[0])))
            if not text or not url:
                return self.reply(400, "text ve voice_url gerekli".encode())
            voice = fetch_voice(url)
            started = time.perf_counter()
            with GPU, torch.inference_mode():
                samples = ENGINE.speak(text, voice, exaggeration)
            seconds = len(samples) / ENGINE.rate
            log(f"{(time.perf_counter() - started) * 1000:.0f} ms, {seconds:.1f} sn ses | {text}")
            self.reply(200, to_wav(samples, ENGINE.rate), "audio/wav")
        except Exception as error:  # bir cümlenin hatası sunucuyu durdurmaz
            log(f"hata: {error!r}")
            self.reply(500, str(error).encode("utf-8", "replace")[:300])


def main():
    global ENGINE
    parser = argparse.ArgumentParser()
    parser.add_argument("--engine", default="chatterbox", choices=["chatterbox", "xtts", "omnivoice"])
    parser.add_argument("--steps", type=int, default=16, help="OmniVoice difüzyon adımı (32 en iyi, 16 hızlı)")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=8790)
    args = parser.parse_args()
    device = "cuda" if torch.cuda.is_available() else "cpu"
    log(f"{args.engine} yükleniyor ({device})")
    if args.engine == "chatterbox":
        ENGINE = Chatterbox(device)
    elif args.engine == "xtts":
        ENGINE = Xtts(device)
    else:
        ENGINE = OmniVoiceEngine(device, args.steps)
    log("hazır")
    ThreadingHTTPServer((args.host, args.port), Handler).serve_forever()


if __name__ == "__main__":
    main()
