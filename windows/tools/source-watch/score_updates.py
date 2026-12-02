"""Score only new, structurally eligible subtitle additions with the already installed local model."""
from pathlib import Path
import inspect,json,math,msvcrt,os,sqlite3,subprocess,sys,time
from source_watch import ROOT,ANALYSIS,risks,atomic,now

ROOT.mkdir(parents=True,exist_ok=True)
worker_lock=(ROOT/'quality-worker.lock').open('a+b');worker_lock.seek(0);worker_lock.write(b'0');worker_lock.flush();worker_lock.seek(0)
try:msvcrt.locking(worker_lock.fileno(),msvcrt.LK_NBLCK,1)
except OSError:sys.exit(0)
def failed(kind,value,tb):
    atomic(ROOT/'score-status.json',{'state':'retrying','updatedAt':now(),'error':kind.__name__,'retryAfterEpoch':time.time()+300})
    sys.__excepthook__(kind,value,tb)
sys.excepthook=failed
db=sqlite3.connect(ROOT/'sources.sqlite',timeout=30)
rows=db.execute("select id,english,turkish from candidates where state='pending-score' limit 500").fetchall()
if not rows:sys.exit(0)
try:
    gpu=subprocess.run(['nvidia-smi','--query-gpu=memory.free','--format=csv,noheader,nounits'],capture_output=True,text=True,timeout=10,creationflags=0x08000000)
    if gpu.returncode or int(gpu.stdout.splitlines()[0])<5000:
        atomic(ROOT/'score-status.json',{'state':'waiting-for-gpu','updatedAt':now(),'retryAfterEpoch':time.time()+300});sys.exit(0)
except (OSError,ValueError,IndexError,subprocess.TimeoutExpired):
    atomic(ROOT/'score-status.json',{'state':'gpu-unavailable','updatedAt':now(),'retryAfterEpoch':time.time()+1800});sys.exit(0)
models=ANALYSIS/'full-quality-merge-2026-12-01'
sys.path.insert(0,str(models/'python-deps'))
os.environ['HF_HUB_OFFLINE']='1';os.environ['HF_HUB_DISABLE_TELEMETRY']='1';os.environ['USE_TF']='0'
atomic(ROOT/'score-status.json',{'state':'loading-local-model','updatedAt':now(),'candidates':len(rows)})
import torch
torch.set_num_threads(2)
from comet.models.regression.referenceless import ReferencelessRegression
checkpoint=torch.load(models/'models/comet-qe/checkpoints/model.ckpt',map_location='cpu',weights_only=True,mmap=True)
hp=dict(checkpoint['hyper_parameters']);hp.update(pretrained_model=str(models/'models/xlm-roberta-large'),load_pretrained_weights=False,local_files_only=True)
hp={k:v for k,v in hp.items() if k in inspect.signature(ReferencelessRegression.__init__).parameters}
model=ReferencelessRegression(**hp);result=model.load_state_dict(checkpoint['state_dict'],strict=False)
assert not result.missing_keys and all('position_ids' in k for k in result.unexpected_keys)
del checkpoint
model.eval().requires_grad_(False).cuda().half();approved=0
with torch.inference_mode():
    for offset in range(0,len(rows),8):
        chunk=rows[offset:offset+8]
        inputs=model.prepare_sample([{'src':en,'mt':tr} for _,en,tr in chunk],stage='predict')
        scores=model(**{k:v.cuda() for k,v in inputs.items()}).score.float().cpu().tolist()
        for (ident,en,tr),score in zip(chunk,scores):
            length=max(len(model.encoder.tokenizer.encode(en,truncation=False)),len(model.encoder.tokenizer.encode(tr,truncation=False)))
            truncated=length>model.encoder.max_positions
            issues=risks(en,tr)
            if truncated:issues.append('model-input-truncated')
            if not math.isfinite(score) or score<0.7:issues.append('quality-score-below-threshold')
            state='hold-review' if issues else 'screened-addition'
            changed=db.execute("update candidates set state=?,score=?,truncated=?,reason=? where id=? and state='pending-score'",(state,float(score),int(truncated),json.dumps(issues),ident)).rowcount
            approved+=changed if state=='screened-addition' else 0
        db.commit()
        atomic(ROOT/'score-status.json',{'state':'scoring','updatedAt':now(),'processed':min(offset+8,len(rows)),'total':len(rows),'approved':approved})
atomic(ROOT/'score-status.json',{'state':'complete','updatedAt':now(),'processed':len(rows),'approved':approved,'model':'Unbabel/wmt20-comet-qe-da','scope':'Comparative model score and conservative gates; not human certification.'})
