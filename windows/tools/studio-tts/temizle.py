# SPDX-License-Identifier: AGPL-3.0-only
r"""
Hazır dublaj, ses örneklerini temizler: oyundan toplanan kesitlerdeki müzik/efekti Demucs ile ayırır, her karakter
için ona en çok benzeyen (aynı kişi olduğu kesin) temiz kesitleri seçip perdeye göre sakin/normal/gergin örnekleri
yeniden kurar.

  python temizle.py --game <sesler\oyun> --out <hazir\ses-ornekleri> --chars 2 3 [--seconds 10]
"""
import argparse
import json
import os
import sys

import numpy as np
import onnxruntime as ort
import soundfile as sf
import torch
import torchaudio

SR = 16000


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--game", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--chars", type=int, nargs="+", required=True)
    ap.add_argument("--seconds", type=float, default=10.0)
    ap.add_argument("--min-sim", type=float, default=0.6)
    ap.add_argument("--speaker-model", default=os.path.join(os.environ["LOCALAPPDATA"], "CouchSubs", "models", "speaker", "voxceleb_resnet34_LM.onnx"))
    a = ap.parse_args()

    clips_dir = os.path.join(a.game, "kesitler")
    clean_dir = os.path.join(a.game, "kesitler-temiz")
    os.makedirs(clean_dir, exist_ok=True)
    os.makedirs(a.out, exist_ok=True)

    # 1) Müzik/efekt ayırma (bir kez; sonra önbellekten).
    from demucs.pretrained import get_model
    from demucs.apply import apply_model
    files = sorted(f for f in os.listdir(clips_dir) if f.endswith(".wav"))
    todo = [f for f in files if not os.path.exists(os.path.join(clean_dir, f))]
    if todo:
        model = get_model("htdemucs").cuda().eval()
        vocals = model.sources.index("vocals")
        for i, f in enumerate(todo):
            w, sr = torchaudio.load(os.path.join(clips_dir, f))
            w = torchaudio.functional.resample(w, sr, model.samplerate)
            w = w.expand(2, -1) if w.shape[0] == 1 else w[:2]
            ref = w.mean(0)
            mean, std = ref.mean(), ref.std() + 1e-8
            with torch.inference_mode():
                out = apply_model(model, ((w - mean) / std)[None].cuda(), shifts=1, overlap=0.25, progress=False)[0]
            v = (out[vocals] * std + mean).mean(0).cpu()
            v = torchaudio.functional.resample(v, model.samplerate, 24000)
            sf.write(os.path.join(clean_dir, f), v.numpy(), 24000)
            if (i + 1) % 50 == 0:
                print(f"ayrıldı {i + 1}/{len(todo)}", flush=True)
        del model
        torch.cuda.empty_cache()

    # 2) Her temiz kesitin konuşmacı izi + ne kadar temiz (ayrılan sesin, asıl kesitin enerjisine oranı).
    sess = ort.InferenceSession(a.speaker_model, providers=["CPUExecutionProvider"])
    inp = sess.get_inputs()[0].name

    def load16(path):
        w, sr = torchaudio.load(path)
        return torchaudio.functional.resample(w.mean(0, keepdim=True), sr, SR)

    def embed(w):
        f = torchaudio.compliance.kaldi.fbank(w * 32768, num_mel_bins=80, frame_length=25, frame_shift=10, dither=0.0, sample_frequency=SR)
        e = sess.run(None, {inp: (f - f.mean(0, keepdim=True)).unsqueeze(0).numpy()})[0][0]
        return e / np.linalg.norm(e)

    info = {}
    for f in files:
        c = load16(os.path.join(clean_dir, f))
        o = load16(os.path.join(clips_dir, f))
        if c.shape[1] < SR:
            continue
        n = min(c.shape[1], o.shape[1])
        purity = float((c[:, :n] ** 2).sum() / ((o[:, :n] ** 2).sum() + 1e-9))
        pitch = torchaudio.functional.detect_pitch_frequency(c, SR).median().item()
        info[f] = {"emb": embed(c), "purity": min(purity, 1.0), "pitch": pitch, "sec": c.shape[1] / SR}

    chars = {c["Id"]: c for c in json.load(open(os.path.join(a.game, "karakterler.json"), encoding="utf-8"))}
    report = {}
    for cid in a.chars:
        # Merkez: grubun kendi kesitlerinden başla, en benzeyenlerle iki kez daralt (karışık kesitler merkezi bozmasın).
        own = [k["File"] for k in chars[cid]["Clips"] if k["File"] in info]
        center = np.mean([info[f]["emb"] for f in own], 0)
        for _ in range(3):
            center /= np.linalg.norm(center)
            sims = {f: float(v["emb"] @ center) for f, v in info.items()}
            best = sorted(sims, key=sims.get, reverse=True)[: max(8, len(own) // 2)]
            center = np.mean([info[f]["emb"] for f in best], 0)
        center /= np.linalg.norm(center)
        sims = {f: float(v["emb"] @ center) for f, v in info.items()}
        good = [f for f in info if sims[f] >= a.min_sim and info[f]["purity"] >= 0.35]
        if len(good) < 3:
            print(f"#{cid}: yeterli temiz kesit yok ({len(good)})", flush=True)
            continue
        pitches = np.array([info[f]["pitch"] for f in good])
        med = np.median(pitches)
        good = [f for f in good if 0.7 * med <= info[f]["pitch"] <= 1.45 * med]  # oktav hatası / başkası
        good.sort(key=lambda f: info[f]["pitch"])
        third = max(1, len(good) // 3)
        groups = {"sakin": good[:third], "normal": good[third:len(good) - third] or good, "gergin": good[-third:]}
        report[cid] = {"kesit": len(good), "perde": round(float(med))}
        for mood, fs in groups.items():
            # Önce en benzeyen + en temiz; tek parça uzun kesit tercih (geçiş az = daha doğal).
            fs = sorted(fs, key=lambda f: sims[f] * 0.7 + info[f]["purity"] * 0.3 + min(info[f]["sec"], 6) * 0.02, reverse=True)
            parts, total = [], 0.0
            gap = np.zeros(int(0.3 * 24000), dtype=np.float32)
            for f in fs:
                w, sr = sf.read(os.path.join(clean_dir, f), dtype="float32")
                # Baş/son sessizliği kırp.
                env = np.abs(w)
                idx = np.where(env > env.max() * 0.05)[0]
                if len(idx):
                    w = w[max(0, idx[0] - 2400): idx[-1] + 2400]
                w = w / (np.sqrt(np.mean(w ** 2)) + 1e-9) * 0.08  # ~ -22 dBFS
                parts += [w, gap]
                total += len(w) / 24000
                if total >= a.seconds:
                    break
            out = np.clip(np.concatenate(parts[:-1]), -0.99, 0.99)
            sf.write(os.path.join(a.out, f"c{cid}-{mood}.wav"), out, 24000)
            report[cid][mood] = f"{len(parts) // 2} kesit {total:.1f} sn, benzerlik {np.mean([sims[f] for f in fs[:len(parts) // 2]]):.2f}"
    print(json.dumps(report, ensure_ascii=False, indent=1), flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
