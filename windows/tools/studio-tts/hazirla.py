# SPDX-License-Identifier: AGPL-3.0-only
r"""
Hazır dublaj, adım 2: etiketlenmiş satırları (etiketle.py) karakterin kendi sesinden yapılmış örnekle, OmniVoice'un
en iyi ayarında seslendirir. Oyunda satır görününce uygulama bu hazır sesi beklemeden çalar.

  python hazirla.py --pack <sesler\oyun\hazir> --prompts <sesler\oyun\ornekler> [--steps 32] [--limit N]

hazir\roller.json hangi rolün hangi karakter sesiyle okunacağını söyler, ör.
  {"jason": 2, "lucia": 102, "erkek": [54, 122, 18], "kadin": [3, 35, 141]}
Çıktı: hazir\ses\<ad>.wav ve hazir\index.json {anahtar: {"file", "who", "mood"}} (anahtar: bkz. key()).
Oyun açıksa (Uzaktan Oynama günlüğü son 90 sn'de yazıldıysa) bekler; yarıda kalırsa kaldığı yerden devam eder.
"""
import argparse
import hashlib
import json
import os
import re
import shutil
import sys
import time
import wave

import numpy as np
import torch

MOODS = ("sakin", "normal", "gergin")


def key(text):
    """Uygulamadaki DubbingPack.Key ile aynı: küçük harf, harf/rakam dışı her şey boşluk, tek boşluk ("İ" önce "i")."""
    return re.sub(r"\s+", " ", "".join(c if c.isalnum() else " " for c in text.replace("İ", "i").lower())).strip()


def save_wav(path, samples, rate=24000):
    samples = np.clip(np.asarray(samples, dtype=np.float32).reshape(-1), -1, 1)
    with wave.open(path + ".tmp", "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(rate)
        w.writeframes((samples * 32767).astype("<i2").tobytes())
    os.replace(path + ".tmp", path)


def game_running(log):
    try:
        return time.time() - os.path.getmtime(log) < 90
    except OSError:
        return False


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--pack", required=True)
    parser.add_argument("--prompts", required=True)
    parser.add_argument("--steps", type=int, default=32)
    parser.add_argument("--batch", type=int, default=8)
    parser.add_argument("--limit", type=int, default=0)
    parser.add_argument("--game-log", default=os.path.join(os.environ.get("LOCALAPPDATA", ""), "CouchSubs", "remoteplay.log"))
    args = parser.parse_args()

    with open(os.path.join(args.pack, "etiketler.json"), encoding="utf-8") as f:
        labels = json.load(f)
    with open(os.path.join(args.pack, "roller.json"), encoding="utf-8") as f:
        roles = json.load(f)
    index_path = os.path.join(args.pack, "index.json")
    index = {}
    if os.path.exists(index_path):
        with open(index_path, encoding="utf-8") as f:
            index = json.load(f)
    out_dir = os.path.join(args.pack, "ses")
    os.makedirs(out_dir, exist_ok=True)

    # Örnekler bir kez kopyalanır: uygulama yeni kesit toplayınca sürüm numarası değişip eski dosyayı siliyor.
    voices_dir = os.path.join(args.pack, "ses-ornekleri")
    os.makedirs(voices_dir, exist_ok=True)

    def prompt_for(character, mood):
        for wanted in (mood, "normal", "sakin", "gergin"):
            local = os.path.join(voices_dir, f"c{character}-{wanted}.wav")
            if os.path.exists(local):
                return local
            found = sorted(f for f in os.listdir(args.prompts) if f.startswith(f"c{character}-{wanted}-v"))
            if found:
                shutil.copyfile(os.path.join(args.prompts, found[-1]), local)
                return local
        return None

    def voice_of(label):
        who = label["who"]
        choice = roles.get(who)
        if choice is None:
            return None
        if isinstance(choice, list):  # adı bilinmeyen erkek/kadın: satıra göre sabit biri
            choice = choice[int(hashlib.sha1(label["tr"].encode()).hexdigest(), 16) % len(choice)]
        return choice

    work = {}
    for label in labels.values():
        k = key(label["tr"])
        if not k or k in index:
            continue
        character = voice_of(label)
        mood = label["mood"] if label["mood"] in MOODS else "normal"
        prompt = prompt_for(character, mood) if character is not None else None
        if prompt is None:
            continue
        work.setdefault(prompt, []).append((k, label, character, mood))
    todo = sum(len(v) for v in work.values())
    if args.limit:
        todo = min(todo, args.limit)
    print(f"seslendirilecek {todo} satır, {len(work)} ses örneği, hazır {len(index)}", flush=True)
    if todo == 0:
        return 0

    # Oyun açıkken ekran kartı oyunun: model hiç yüklenmez; oyun başlarsa çıkılır (çıkış kodu 3), sarmalayıcı
    # betik oyun kapandıktan sonra yeniden başlatır.
    if game_running(args.game_log):
        print("oyun açık, çıkılıyor", flush=True)
        return 3
    from omnivoice import OmniVoice
    model = OmniVoice.from_pretrained("k2-fsa/OmniVoice", device_map="cuda:0", dtype=torch.float16)
    done = 0
    started = time.time()
    for prompt_path, items in work.items():
        clone = model.create_voice_clone_prompt(ref_audio=prompt_path)
        for start in range(0, len(items), args.batch):
            if args.limit and done >= args.limit:
                break
            if game_running(args.game_log):
                print("oyun başladı, ekran kartı bırakılıyor", flush=True)
                return 3
            batch = items[start:start + args.batch]
            texts = [label["tr"] for _, label, _, _ in batch]
            with torch.inference_mode():
                audios = model.generate(text=texts, voice_clone_prompt=[clone] * len(texts), num_step=args.steps)
            for (k, label, character, mood), audio in zip(batch, audios):
                name = hashlib.sha1(k.encode()).hexdigest()[:16] + ".wav"
                save_wav(os.path.join(out_dir, name), audio)
                index[k] = {"file": name, "who": label["who"], "character": character, "mood": mood}
            done += len(batch)
            with open(index_path + ".tmp", "w", encoding="utf-8") as f:
                json.dump(index, f, ensure_ascii=False)
            os.replace(index_path + ".tmp", index_path)
            rate = done / max(1e-6, time.time() - started)
            print(f"{done}/{todo} satır, {rate * 60:.0f} satır/dk, kalan ~{(todo - done) / max(rate, 1e-6) / 3600:.1f} saat", flush=True)
        if args.limit and done >= args.limit:
            break
    print("bitti", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
