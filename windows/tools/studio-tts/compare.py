# SPDX-License-Identifier: AGPL-3.0-only
"""Aynı Türkçe satırları bir ses sunucusuna (pocket-tts / stüdyo) okutur, süreleri yazar: kulakla karşılaştırma için."""
import argparse
import os
import time
import urllib.parse
import urllib.request

LINES = [
    ("normal", "Polis değil, tamam mı? Sadece temkinli."),
    ("sakin", "Tommy için para biriktirmeye başlamamız lazım."),
    ("gergin", "Hemen arabaya bin! Gidiyoruz, hadi!"),
    ("sakin", "Bilmiyorum... belki de haklısın."),
]
CHARACTERS = ["c2", "c54", "c99", "c102", "c3"]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--tts", required=True, help="http://127.0.0.1:PORT")
    parser.add_argument("--voices", required=True, help="örneklerin yayınlandığı adres, ör. http://127.0.0.1:8799")
    parser.add_argument("--prompts", required=True, help="ornekler klasörü (sürümlü dosya adlarını bulmak için)")
    parser.add_argument("--out", required=True)
    parser.add_argument("--name", required=True)
    args = parser.parse_args()
    os.makedirs(args.out, exist_ok=True)
    files = os.listdir(args.prompts)
    # Isınma: ilk istek modeli/önbelleği hazırlar, süreye katılmasın.
    first = next(f for f in files if f.startswith("c2-normal-"))
    post(args.tts, "Merhaba.", f"{args.voices}/{first}")
    for character in CHARACTERS:
        for i, (mood, text) in enumerate(LINES, 1):
            prompt = next((f for f in files if f.startswith(f"{character}-{mood}-")), None)
            if prompt is None:
                continue
            started = time.perf_counter()
            wav = post(args.tts, text, f"{args.voices}/{prompt}")
            ms = (time.perf_counter() - started) * 1000
            path = os.path.join(args.out, f"{character}-satir{i}-{mood}-{args.name}.wav")
            with open(path, "wb") as f:
                f.write(wav)
            seconds = (len(wav) - 44) / 2 / int.from_bytes(wav[24:28], "little")
            print(f"{args.name}\t{character}\t{i}\t{ms:.0f} ms\t{seconds:.1f} sn", flush=True)


def post(tts, text, voice):
    data = urllib.parse.urlencode({"text": text, "voice_url": voice}).encode()
    with urllib.request.urlopen(f"{tts}/tts", data=data, timeout=120) as response:
        return response.read()


if __name__ == "__main__":
    main()
