# SPDX-License-Identifier: AGPL-3.0-only
r"""
Hazır dublaj, ElevenLabs ile: etiketlenmiş satırları (etiketle.py) her role atanmış ElevenLabs sesiyle seslendirir.
Çıktı hazirla.py ile aynı: hazir\ses\<ad>.wav + hazir\index.json (uygulama ikisini de aynı okur).

  python eleven.py --pack <sesler\oyun\hazir> [--limit N] [--threads 4] [--model eleven_v3]

hazir\eleven-roller.json: {"jason": "<voice_id>", "lucia": "<voice_id>", "erkek": [...], "kadin": [...]}
Anahtar: %LOCALAPPDATA%\CouchSubs\studio-tts\elevenlabs.key (anahtar.ps1 ile DPAPI şifreli) ya da ELEVENLABS_API_KEY.
Yarıda kalırsa kaldığı yerden sürer; kredi bitince (quota) durur.
"""
import argparse
import base64
import concurrent.futures as cf
import ctypes
import ctypes.wintypes as wt
import hashlib
import json
import os
import re
import sys
import threading
import time
import urllib.error
import urllib.request
import wave

API = "https://api.elevenlabs.io"
# Duygu etiketi → ses komutu (v3/v4 köşeli parantezli "audio tag"leri okumaz, tonu değiştirir).
TAG = {"sakin": "[calm] ", "normal": "", "gergin": "[tense] "}


def key(text):
    """DubbingPack.Key / hazirla.key ile aynı."""
    return re.sub(r"\s+", " ", "".join(c if c.isalnum() else " " for c in text.replace("İ", "i").lower())).strip()


def api_key():
    if os.environ.get("ELEVENLABS_API_KEY"):
        return os.environ["ELEVENLABS_API_KEY"].strip()
    path = os.path.join(os.environ["LOCALAPPDATA"], "CouchSubs", "studio-tts", "elevenlabs.key")
    data = open(path, "rb").read()

    class BLOB(ctypes.Structure):
        _fields_ = [("cbData", wt.DWORD), ("pbData", ctypes.POINTER(ctypes.c_char))]

    def blob(b):
        buf = ctypes.create_string_buffer(b, len(b))
        return BLOB(len(b), ctypes.cast(buf, ctypes.POINTER(ctypes.c_char))), buf

    src, _a = blob(data)
    ent, _b = blob("altyazi-elevenlabs".encode())
    out = BLOB()
    if not ctypes.windll.crypt32.CryptUnprotectData(ctypes.byref(src), None, ctypes.byref(ent), None, None, 0, ctypes.byref(out)):
        raise SystemExit("anahtar çözülemedi")
    raw = ctypes.string_at(out.pbData, out.cbData)
    ctypes.windll.kernel32.LocalFree(out.pbData)
    return raw.decode().strip()


def request(path, key_, body=None, method=None, raw=False, timeout=60):
    req = urllib.request.Request(API + path, data=json.dumps(body).encode() if body is not None else None,
                                 method=method or ("POST" if body is not None else "GET"),
                                 headers={"xi-api-key": key_, "Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=timeout) as r:
        data = r.read()
    return data if raw else json.loads(data)


def save_wav(path, pcm, rate):
    with wave.open(path + ".tmp", "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(rate)
        w.writeframes(pcm)
    os.replace(path + ".tmp", path)


class Stop(Exception):
    pass


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pack", required=True)
    ap.add_argument("--model", default="eleven_v3")
    ap.add_argument("--threads", type=int, default=4)
    ap.add_argument("--limit", type=int, default=0)
    ap.add_argument("--rate", type=int, default=24000)
    a = ap.parse_args()
    k = api_key()

    labels = json.load(open(os.path.join(a.pack, "etiketler.json"), encoding="utf-8"))
    roles = json.load(open(os.path.join(a.pack, "eleven-roller.json"), encoding="utf-8"))
    # eleven-hiz.json {"lucia": 1.1}: rolün konuşma hızı (ElevenLabs voice_settings.speed, 0.7-1.2)
    speed_path = os.path.join(a.pack, "eleven-hiz.json")
    speeds = json.load(open(speed_path, encoding="utf-8")) if os.path.exists(speed_path) else {}
    speed_of = {v: float(speeds[r]) for r, v in roles.items() if isinstance(v, str) and r in speeds}
    index_path = os.path.join(a.pack, "index.json")
    index = json.load(open(index_path, encoding="utf-8")) if os.path.exists(index_path) else {}
    out_dir = os.path.join(a.pack, "ses")
    os.makedirs(out_dir, exist_ok=True)

    def voice_of(label):
        choice = roles.get(label["who"])
        if isinstance(choice, list):  # adı bilinmeyen erkek/kadın: satıra göre sabit biri
            choice = choice[int(hashlib.sha1(label["tr"].encode()).hexdigest(), 16) % len(choice)]
        return choice

    work, seen = [], set()
    for label in labels.values():
        kk = key(label["tr"])
        if not kk or kk in index or kk in seen:
            continue
        voice = voice_of(label)
        if not voice:
            continue
        seen.add(kk)
        work.append((kk, label, voice))
    if a.limit:
        work = work[: a.limit]
    chars = sum(len(l["tr"]) for _, l, _ in work)
    sub = request("/v1/user/subscription", k)
    left = sub.get("character_limit", 0) - sub.get("character_count", 0)
    print(f"seslendirilecek {len(work)} satır (~{chars} harf), hesapta kalan {left} kredi, hazır {len(index)}", flush=True)

    lock = threading.Lock()
    stop = threading.Event()
    done = [0, 0]
    started = time.time()

    def one(item):
        kk, label, voice = item
        if stop.is_set():
            return
        mood = label["mood"] if label["mood"] in TAG else "normal"
        body = {"text": TAG[mood] + label["tr"], "model_id": a.model, "language_code": "tr"}
        if voice in speed_of:
            body["voice_settings"] = {"speed": speed_of[voice]}
        for attempt in range(5):
            try:
                pcm = request(f"/v1/text-to-speech/{voice}?output_format=pcm_{a.rate}", k, body, raw=True, timeout=120)
                break
            except urllib.error.HTTPError as e:
                msg = e.read().decode("utf-8", "replace")[:300]
                if e.code == 429 and "quota" not in msg:  # aynı anda çok istek: bekle
                    time.sleep(2 + attempt * 3)
                    continue
                if e.code in (401, 402) or "quota" in msg:
                    print(f"durdu: {e.code} {msg}", flush=True)
                    stop.set()
                    return
                if e.code >= 500:
                    time.sleep(3 + attempt * 5)
                    continue
                print(f"atlandı ({e.code} {msg}): {label['tr']}", flush=True)
                return
            except (urllib.error.URLError, TimeoutError, ConnectionError) as e:
                time.sleep(5 + attempt * 5)
        else:
            print(f"atlandı (bağlantı): {label['tr']}", flush=True)
            return
        name = hashlib.sha1(kk.encode()).hexdigest()[:16] + ".wav"
        save_wav(os.path.join(out_dir, name), pcm, a.rate)
        with lock:
            index[kk] = {"file": name, "who": label["who"], "character": voice, "mood": mood, "engine": "elevenlabs"}
            done[0] += 1
            done[1] += len(label["tr"])
            if done[0] % 25 == 0 or done[0] == len(work):
                with open(index_path + ".tmp", "w", encoding="utf-8") as f:
                    json.dump(index, f, ensure_ascii=False)
                os.replace(index_path + ".tmp", index_path)
                rate = done[0] / max(1e-6, time.time() - started)
                print(f"{done[0]}/{len(work)} satır, {done[1]} harf, {rate * 60:.0f} satır/dk, kalan ~{(len(work) - done[0]) / max(rate, 1e-6) / 60:.0f} dk", flush=True)

    with cf.ThreadPoolExecutor(a.threads) as ex:
        list(ex.map(one, work))
    with open(index_path + ".tmp", "w", encoding="utf-8") as f:
        json.dump(index, f, ensure_ascii=False)
    os.replace(index_path + ".tmp", index_path)
    print("durdu" if stop.is_set() else "bitti", flush=True)
    return 2 if stop.is_set() else 0


if __name__ == "__main__":
    sys.exit(main())
