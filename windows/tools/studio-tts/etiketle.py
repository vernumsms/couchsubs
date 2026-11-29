# SPDX-License-Identifier: AGPL-3.0-only
r"""
Hazır dublaj, adım 1: çeviri hafızasındaki diyalog satırlarına "kim söylüyor, nasıl söylüyor" etiketi koyar.
Hafıza oyundaki sırayla kayıtlı olduğundan satırlar 60'arlı parçalar halinde (konuşma bağlamıyla) Claude'a verilir.

  python etiketle.py --memory <hafiza\oyun.json> --out <etiketler.json> --game "Grand Theft Auto VI" --cast "jason=Jason Duval (erkek), lucia=Lucia Caminos (kadın)"

Anahtar ANTHROPIC_API_KEY ortam değişkeninden okunur. Yarıda kalırsa kaldığı yerden devam eder.
"""
import argparse
import json
import os
import sys
import time
import urllib.request

MODEL = "claude-haiku-5-5"
CHUNK = 60


def dialogue_lines(memory):
    seen = set()
    for line in memory["Lines"]:
        spoken = (line.get("Spoken") or line.get("Subtitle") or "").strip()
        if line.get("Interface") or not spoken or spoken in seen:
            continue
        seen.add(spoken)
        yield {"key": line["Key"], "en": line.get("English") or "", "tr": spoken, "speaker": line.get("Speaker")}


def ask(prompt, system):
    body = json.dumps({
        "model": MODEL, "max_tokens": 4000, "system": system,
        "messages": [{"role": "user", "content": prompt}],
    }).encode()
    request = urllib.request.Request("https://api.anthropic.com/v1/messages", data=body, headers={
        "x-api-key": os.environ["ANTHROPIC_API_KEY"], "anthropic-version": "2023-06-01", "content-type": "application/json"})
    for attempt in range(4):
        try:
            with urllib.request.urlopen(request, timeout=120) as response:
                data = json.load(response)
            return "".join(part.get("text", "") for part in data["content"]), data.get("usage", {})
        except Exception as error:  # ağ ya da aşırı yük: biraz bekleyip yeniden dene
            print("yeniden deneniyor:", error, file=sys.stderr, flush=True)
            time.sleep(5 * (attempt + 1))
    raise RuntimeError("Claude cevap vermedi")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--memory", required=True)
    parser.add_argument("--out", required=True)
    parser.add_argument("--game", required=True)
    parser.add_argument("--cast", required=True, help="kısa=ad (açıklama), virgülle")
    parser.add_argument("--limit", type=int, default=0, help="yalnız ilk N satır (deneme)")
    args = parser.parse_args()

    with open(args.memory, encoding="utf-8-sig") as f:
        lines = list(dialogue_lines(json.load(f)))
    if args.limit:
        lines = lines[:args.limit]
    labels = {}
    if os.path.exists(args.out):
        with open(args.out, encoding="utf-8") as f:
            labels = json.load(f)
    cast = [part.split("=", 1)[0].strip() for part in args.cast.split(",")]
    who = "|".join(cast + ["erkek", "kadin", "?"])
    system = (
        f"You label dialogue lines from the video game {args.game} for Turkish dubbing. Main characters: {args.cast}. "
        "Lines are in the order they appeared in play (consecutive lines are usually one conversation; subtitles may be "
        "garbled OCR). For each numbered line decide who most likely says it and how it is delivered. "
        f"who: one of {who} (erkek = another male, kadin = another female, ? = cannot tell). "
        "mood: sakin (calm, quiet, sad, tender), normal, gergin (angry, shouting, scared, urgent, excited). "
        "Reply ONLY with one line per input line: number|who|mood  (e.g. 12|lucia|gergin). No other text."
    )
    total_in = total_out = 0
    for start in range(0, len(lines), CHUNK):
        chunk = lines[start:start + CHUNK]
        if all(line["key"] in labels for line in chunk):
            continue
        numbered = "\n".join(
            f"{i}. {('[' + line['speaker'] + '] ') if line['speaker'] else ''}{line['en']}  =>  {line['tr']}"
            for i, line in enumerate(chunk))
        text, usage = ask(numbered, system)
        total_in += usage.get("input_tokens", 0)
        total_out += usage.get("output_tokens", 0)
        for row in text.splitlines():
            parts = [p.strip().lower() for p in row.split("|")]
            if len(parts) != 3 or not parts[0].rstrip(".").isdigit():
                continue
            i = int(parts[0].rstrip("."))
            if 0 <= i < len(chunk):
                labels[chunk[i]["key"]] = {"tr": chunk[i]["tr"], "who": parts[1], "mood": parts[2]}
        with open(args.out + ".tmp", "w", encoding="utf-8") as f:
            json.dump(labels, f, ensure_ascii=False)
        os.replace(args.out + ".tmp", args.out)
        print(f"{min(start + CHUNK, len(lines))}/{len(lines)} satır, giriş {total_in} çıkış {total_out} token", flush=True)
    counts = {}
    for label in labels.values():
        counts[label["who"]] = counts.get(label["who"], 0) + 1
    print("bitti:", counts, flush=True)


if __name__ == "__main__":
    main()
