"""Read source revisions, retain provenance, screen new additions, and publish immutable local updates.
No paid API calls, credential rotation, account creation, app launches, or voice generation.
"""
from pathlib import Path
import argparse,base64,datetime,email.utils,gzip,hashlib,json,msvcrt,os,re,sqlite3,struct,subprocess,sys,time,unicodedata,urllib.error,urllib.parse,urllib.request,zipfile

PROJECT=Path(__file__).resolve().parents[3]
ANALYSIS=PROJECT.parent/'analiz'
ROOT=Path(os.environ['LOCALAPPDATA'])/'CouchSubs/source-watch'
CAPICHE=ANALYSIS/'capiche/2026-12-01'
APP=Path(os.environ['LOCALAPPDATA'])/'CouchSubsApp/current'
ADB=Path('C:/Android/platform-tools/adb.exe')
CONSOLE_HOST='console-translator-dictionaries.console-translator-relay.workers.dev'
ALLOWED={CONSOLE_HOST,'capiche.gg','altyazi-cloud.nurullahsvmz.workers.dev'}
POLICY='incremental-qe-additions-v1'
SCAN_INTERVAL_SECONDS=24*60*60
SOURCE_SCOPES={
    'console-translator':{'subtitles':'public-dictionary','dubbing':'no-readable-audio-catalog-configured'},
    'game-caption':{'subtitles':'installed-apk-dictionaries','dubbing':'app-revision-only; authorized-cloud-export-required'},
    'capiche':{'subtitles':'public-client-revision-only','dubbing':'public-client-revision-only; authorized-data-access-required'},
    'tercumen':{'subtitles':'awaiting-readable-export','dubbing':'awaiting-readable-export'},
}
SESSION_REVIEWED_PACK='gta-6-session-reviewed.json.gz'
SESSION_REVIEWED_SHA256='0ac3f2a06bca3d75b27b2eac1de5a929247d1f2313fad44cae6d9acdd9aa3dc6'

def canon(s):
    s=unicodedata.normalize('NFD',unicodedata.normalize('NFKC',re.sub(r'<[^<>]{0,40}>',' ',s)).lower())
    return ' '.join(''.join(c if unicodedata.category(c)[0] in 'LN' else '' if unicodedata.category(c)[0]=='M' else ' ' for c in s).split())
def digest(data):return hashlib.sha256(data).hexdigest()
def key(s):return digest(canon(s).encode())[:16]
def read(path):return json.loads(path.read_text(encoding='utf-8-sig'))
def atomic(path,data):
    path.parent.mkdir(parents=True,exist_ok=True);tmp=path.with_suffix(path.suffix+'.tmp')
    tmp.write_text(json.dumps(data,ensure_ascii=False,separators=(',',':')),encoding='utf-8');os.replace(tmp,path)
def now():return datetime.datetime.now().astimezone().isoformat()
def retry_delay(error):
    if not isinstance(error,urllib.error.HTTPError) or error.code not in (429,503):return SCAN_INTERVAL_SECONDS
    value=error.headers.get('Retry-After','')
    try:return max(SCAN_INTERVAL_SECONDS,float(value))
    except ValueError:
        try:return max(SCAN_INTERVAL_SECONDS,email.utils.parsedate_to_datetime(value).timestamp()-time.time())
        except (TypeError,ValueError,OverflowError):return SCAN_INTERVAL_SECONDS

def local_dubbing_status():
    """Fresh local progress is separate from the once-daily public source check."""
    try:
        download=read(CAPICHE/'download-progress.json');installed=read(CAPICHE/'install-progress.json')
        revoked=download.get('stage')=='stopped' and 'revoked' in str(download.get('error','')).lower()
        total=installed.get('totalAvailable');downloaded=download.get('clips',0)
        return {'state':'access-revoked' if revoked else download.get('stage','unknown'),
                'downloaded':downloaded,'totalAvailable':total,
                'remaining':max(0,total-downloaded) if isinstance(total,int) else None,
                'screenedActive':installed.get('active',0),'heldOrPending':installed.get('heldOrPending',0),
                'downloadUpdatedAt':download.get('updatedAt'),'installUpdatedAt':installed.get('updatedAt'),
                'remoteAudioCatalogVerified':False,'automaticAudioDownload':False,
                'recovery':'existing-access-restoration-required' if revoked else None}
    except (OSError,ValueError,KeyError,TypeError):
        return {'state':'local-progress-unavailable','remoteAudioCatalogVerified':False,'automaticAudioDownload':False}
def command(args,timeout=60):
    return subprocess.run([str(x) for x in args],capture_output=True,text=True,encoding='utf-8',errors='replace',timeout=timeout,creationflags=0x08000000)

def risks(en,tr):
    issues=[]
    if len(en)<15 or len(en.split())<4:issues.append('short-context-dependent')
    if len(en)>2000 or len(tr)>6000 or not tr.strip():issues.append('length')
    if re.search(r'[\x00-\x08\x0b\x0c\x0e-\x1f\x7f\ufffd]|∞∞|\[KULLAN\]',en+tr):issues.append('broken-text')
    if re.search(r'[{}\[\]<>~%]|\.\.\.$',en+tr):issues.append('markup-or-fragment')
    if re.search(r'\b(?:that|your|their|this|from|into|with|then|the|and|to|of|at|for)\s*$',en,re.I):issues.append('incomplete-source')
    if re.search(r'\b(?:fuck\w*|shit\w*|bitch\w*|ass(?:hole)?|damn\w*|cunt\w*|not|never|no|nothing|without|cannot|cant|dont|wont|isnt|wasnt|arent)\b|n[’\x27]t\b',en,re.I):issues.append('context-review')
    if re.findall(r'\d+',en)!=re.findall(r'\d+',tr):issues.append('numbers')
    if len(tr)<max(8,len(en)*.45) or len(tr)>len(en)*2.5:issues.append('alignment')
    if canon(en)==canon(tr):issues.append('untranslated')
    if re.search(r'as an ai|here is the translation|çeviri notu|işte çevirisi',tr,re.I):issues.append('model-commentary')
    for name in ('Jason','Lucia','Vice City','Leonida','Dre Quan','Omar','Karim','Dunk','Mendez','Kolt'):
        n=canon(name)
        if re.search(r'(?<!\w)'+re.escape(n)+r'(?!\w)',canon(en)) and n not in canon(tr):issues.append('name-review')
    common={'The','That','This','What','Where','When','Why','How','You','Your','They','There','But','And','Hey','Well','Okay','Yeah','Yes','Now','Can','Will','Would','Could','Should','Let','Look','Please','Just','Get','Give','Come','All','Are','Have','For','With','From','One','Two','Three','God','Jesus','Thanks','Thank','Sorry','Man','Mom','Dad'}
    if not en.isupper():
        for name in re.findall(r'\b[A-Z][a-z]{2,}\b',en)[1:]:
            if name not in common and canon(name) not in canon(tr):issues.append('name-review');break
    return sorted(set(issues))

class NoExternalRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self,req,fp,code,msg,headers,newurl):
        check_url(newurl)
        return super().redirect_request(req,fp,code,msg,headers,newurl)
def check_url(url):
    u=urllib.parse.urlsplit(url)
    if u.scheme!='https' or u.hostname not in ALLOWED or u.username or u.password:raise ValueError('Unapproved source URL')

class Monitor:
    def __init__(self):
        ROOT.mkdir(parents=True,exist_ok=True)
        self.db=sqlite3.connect(ROOT/'sources.sqlite',timeout=30)
        self.db.executescript('''pragma journal_mode=WAL;
        create table if not exists seen(source text,fp text,primary key(source,fp));
        create table if not exists english(key text primary key,english text,fullhash text);
        create table if not exists baseline(key text primary key,turkish text);
        create table if not exists candidates(id text primary key,key text,english text,turkish text,sources text,artifact text,state text,reason text,score real,truncated integer);
        create index if not exists candidates_key on candidates(key);
        create table if not exists sources(id text primary key,version text,status text,checked text,next real,detail text);
        create table if not exists http(url text primary key,etag text,modified text,path text);
        create table if not exists meta(key text primary key,value text);''')
        self.worker=None

    def source(self,name,version,status,detail=None,delay=SCAN_INTERVAL_SECONDS):
        self.db.execute('insert or replace into sources values(?,?,?,?,?,?)',(name,version,status,now(),time.time()+delay,json.dumps(detail or {},ensure_ascii=False)))
        self.db.commit()
    def version(self,name):
        row=self.db.execute('select version from sources where id=?',(name,)).fetchone();return row[0] if row else None

    def fetch(self,url,limit=200_000_000,expected=None,size=None):
        check_url(url)
        old=self.db.execute('select etag,modified,path from http where url=?',(url,)).fetchone()
        headers={'User-Agent':'AltyaziPlus-SourceMonitor/1.0','Accept-Encoding':'identity'}
        if old and Path(old[2]).exists():
            if old[0]:headers['If-None-Match']=old[0]
            if old[1]:headers['If-Modified-Since']=old[1]
        try:
            with urllib.request.build_opener(NoExternalRedirect()).open(urllib.request.Request(url,headers=headers),timeout=25) as response:
                if int(response.headers.get('Content-Length','0'))>limit:raise ValueError('Source exceeds size bound')
                data=response.read(limit+1)
                if len(data)>limit:raise ValueError('Source exceeds size bound')
                h=digest(data);path=ROOT/'snapshots'/h
                path.parent.mkdir(parents=True,exist_ok=True)
                if expected and h!=expected:raise ValueError('Source SHA-256 mismatch')
                if size is not None and len(data)!=size:raise ValueError('Source byte count mismatch')
                if not path.exists():path.write_bytes(data)
                self.db.execute('insert or replace into http values(?,?,?,?)',(url,response.headers.get('ETag'),response.headers.get('Last-Modified'),str(path)));self.db.commit()
        except urllib.error.HTTPError as error:
            if error.code!=304 or not old or not Path(old[2]).exists():raise
            path=Path(old[2]);data=path.read_bytes();h=digest(data)
        if expected and h!=expected:raise ValueError('Cached source SHA-256 mismatch')
        if size is not None and len(data)!=size:raise ValueError('Cached source byte count mismatch')
        return path,data,h

    def observe(self,source,artifact,rows,seed=False):
        added=0
        for number,(en,tr) in enumerate(rows):
            if not isinstance(en,str) or not isinstance(tr,str):raise ValueError('Invalid source record')
            normalized=canon(en);k=digest(normalized.encode())[:16];tr=re.sub(r'<[^<>]{0,40}>','',tr).strip()
            if not normalized:continue
            fp=digest((normalized+'\n'+tr).encode())
            self.db.execute('insert or ignore into english values(?,?,?)',(k,en,digest(normalized.encode())))
            inserted=self.db.execute('insert or ignore into seen values(?,?)',(source,fp)).rowcount
            if inserted and not seed:
                old=self.db.execute('select turkish from baseline where key=?',(k,)).fetchone()
                reason=risks(en,tr)
                if old and old[0]==tr:state='unchanged'
                elif old:state='hold-existing';reason+=['preserve-existing-reviewed-pack']
                elif reason:state='hold-review'
                else:state='pending-score'
                prior=self.db.execute('select sources from candidates where id=?',(fp,)).fetchone()
                if prior:
                    sources=sorted(set(json.loads(prior[0]))|{source});self.db.execute('update candidates set sources=? where id=?',(json.dumps(sources),fp))
                else:
                    self.db.execute('insert into candidates values(?,?,?,?,?,?,?,?,?,?)',(fp,k,en,tr,json.dumps([source]),str(artifact),state,json.dumps(reason),None,0));added+=state!='unchanged'
            if number%5000==0:self.db.commit()
        # Conflicting new variants never win merely by arrival order.
        self.db.execute("update candidates set state='hold-conflict',reason='multiple-source-variants' where state in ('pending-score','screened-addition') and key in (select key from candidates where state!='unchanged' group by key having count(distinct turkish)>1)")
        self.db.commit();return added

    def seed_session_reviewed(self):
        # An existing monitor DB must also learn later, explicitly reviewed packs.
        # Optional until that app update is installed; never inspect a staging directory.
        path=APP/'game-packs'/SESSION_REVIEWED_PACK
        if not path.exists():return
        raw=path.read_bytes()
        if digest(raw)!=SESSION_REVIEWED_SHA256:raise ValueError('Reviewed session pack hash mismatch')
        previous=self.db.execute("select value from meta where key='session-reviewed-sha256'").fetchone()
        if previous and previous[0]==SESSION_REVIEWED_SHA256:return
        pack=json.loads(gzip.decompress(raw))
        if pack.get('format')!=2 or not isinstance(pack.get('entries'),dict):raise ValueError('Invalid reviewed session pack')
        rows=list(pack['entries'].items())
        if any(not re.fullmatch('[0-9a-f]{16}',k) or not isinstance(v,str) or not v.strip() for k,v in rows):
            raise ValueError('Invalid reviewed session entry')
        # V7 mistakenly bound the preceding thank-you reading to the wake-up line.
        # Remove only that pack-owned baseline value, never a later independent correction.
        if previous and previous[0]=='d0c915e51f7a8146942b4bc0ada69cbc67accffd31952627c801374341416dde':
            self.db.execute('delete from baseline where key=? and turkish=?',
                (key('Thanoou!'),'Bay Ye? Lütfen uyanın.'))
        self.db.executemany('insert or replace into baseline values(?,?)',rows)
        self.db.executemany("update candidates set state='hold-existing',reason='preserve-existing-reviewed-pack' where key=? and state in ('pending-score','screened-addition')",((k,) for k,_ in rows))
        self.db.execute("insert or replace into meta values('session-reviewed-sha256',?)",(SESSION_REVIEWED_SHA256,))
        self.db.commit()

    def seed(self):
        if self.db.execute("select 1 from meta where key='seeded'").fetchone():
            self.seed_session_reviewed();return
        for name in ['gta-6.json.gz','pool-gta-6.json.gz','gta-6-compared.json.gz','gta-6-dubbing-recovered.json.gz','gta-6-reviewed.json.gz','gta-6-quality-reviewed.json.gz']:
            with gzip.open(APP/'game-packs'/name,'rt',encoding='utf-8') as f:pack=json.load(f)
            self.db.executemany('insert or replace into baseline values(?,?)',pack['entries'].items())
            self.db.executemany('insert or ignore into baseline values(?,?)',pack.get('segments',{}).items());self.db.commit()
        self.seed_session_reviewed()
        console=ANALYSIS/'consoletranslator/rea-2026-12-01/gta6-dictionary.json'
        self.observe('console-translator',console,((r['english'],r['turkish']) for r in read(console)['entries']),seed=True)
        self.source('console-translator',digest(console.read_bytes()),'baseline',delay=0)
        ui=ANALYSIS/'game-caption/rea-2026-12-01/gta6-ui-decoded.json'
        self.observe('game-caption-ui',ui,((r['en'],r['tr']) for r in read(ui)),seed=True)
        apk=ANALYSIS/'game-caption/rea-2026-12-01/apk/com.batuhankumsal.gamecaption/base.apk'
        self.source('game-caption',digest(apk.read_bytes()),'baseline',delay=0)
        self.db.execute("insert or replace into meta values('seeded',?)",(now(),));self.db.commit()

    def console(self):
        _,data,_=self.fetch('https://'+CONSOLE_HOST+'/catalog-android-0-52.json',5_000_000)
        catalog=json.loads(data);game=next(g for g in catalog['games'] if g['id']=='gta6-dictionary');info=game['dictionary']
        version=info['sha256'];added=0
        if version!=self.version('console-translator'):
            path,data,_=self.fetch(info['url'],expected=version,size=info['bytes']);pack=json.loads(data)
            if pack.get('source')!='en' or pack.get('target')!='tr':raise ValueError('Unexpected dictionary languages')
            added=self.observe('console-translator',path,((r['english'],r['turkish']) for r in pack['entries']))
        self.source('console-translator',version,'checked',{'newCandidates':added,'catalogRevision':catalog.get('revision')})

    def serial(self):
        result=command([ADB,'devices'])
        matches=[line.split()[0] for line in result.stdout.splitlines() if line.startswith('adb-R58M97D8S5M-') and line.endswith('\tdevice')]
        if len(matches)!=1:raise OSError('Configured phone is offline or ambiguous')
        return matches[0]

    def gamecaption(self):
        serial=self.serial();package='com.batuhankumsal.gamecaption'
        result=command([ADB,'-s',serial,'shell','pm','path',package])
        paths=[line.removeprefix('package:').strip() for line in result.stdout.splitlines() if line.endswith('/base.apk')]
        if len(paths)!=1 or not re.fullmatch(r'[/A-Za-z0-9_.~+=-]+',paths[0]):raise ValueError('Unrecognized APK path')
        device=paths[0];result=command([ADB,'-s',serial,'shell','sha256sum',device])
        match=re.match(r'^([a-f0-9]{64})\s',result.stdout)
        if not match:raise ValueError('APK digest unavailable')
        version=match[1];added=0
        if version!=self.version('game-caption'):
            apk=ROOT/'snapshots'/(version+'.apk');apk.parent.mkdir(parents=True,exist_ok=True)
            if not apk.exists():
                result=command([ADB,'-s',serial,'pull',device,apk],timeout=300)
                if result.returncode:raise OSError('APK copy failed')
            if digest(apk.read_bytes())!=version:raise ValueError('APK changed while copying')
            with zipfile.ZipFile(apk) as z:
                data=z.read('assets/SmartScreenDict/gta6-ui-tr-v1.bin')
                added=self.observe('game-caption-ui',apk,decode_gamecaption_ui(data))
                pool_names=[n for n in z.namelist() if re.fullmatch(r'assets/SharedPool/v\d+_global_pool\.bin',n)]
                for name in pool_names:
                    # Shared pools have no game labels; only exact full hashes of known GTA6 English are linked.
                    pool=z.read(name)
                    added+=self.observe('game-caption-shared-pool',apk,self.link_pool(pool))
        self.source('game-caption',version,'checked',{'newCandidates':added,'scope':'Installed APK dictionaries; phone required. Cloud dubbing needs its own authorized export.'})

    def link_pool(self,data):
        if data[:8]!=b'GCSP137\0':raise ValueError('Unknown shared-pool format')
        version,count=struct.unpack_from('<II',data,8);pool=16+count*40
        if version!=1 or count>3_000_000 or pool>len(data):raise ValueError('Invalid shared-pool bounds')
        known={row[1]:row[0] for row in self.db.execute('select english,fullhash from english')}
        for i in range(count):
            pos=16+i*40;h=data[pos:pos+32].hex();offset,length=struct.unpack_from('<II',data,pos+32)
            if pool+offset+length>len(data):raise ValueError('Invalid shared-pool text bound')
            if h in known:yield known[h],data[pool+offset:pool+offset+length].decode('utf-8','strict')

    def capiche(self):
        _,data,version=self.fetch('https://capiche.gg/config.js',100000)
        found=re.search(rb'"build"\s*:\s*"([^"\r\n]+)"',data)
        if not found:raise ValueError('Capiche build marker unavailable')
        remote=found[1].decode();local=read(CAPICHE/'index-context.json')['build']
        original=re.search(rb'"build"\s*:\s*"([^"\r\n]+)"',(CAPICHE/'config.js').read_bytes())
        client_baseline=original[1].decode() if original else None
        d=read(CAPICHE/'download-progress.json')
        # Reuse only non-secret update metadata already returned to the authorized downloader.
        # Never open a second session or rotate its credentials from this watcher.
        access_profile=d.get('accessProfile','primary')
        if access_profile not in ('primary','secondary-probe') and not re.fullmatch(r'auto-(?:0[1-9]|1[0-6])',access_profile):
            raise ValueError('Unknown active Capiche access profile')
        access_root=ROOT.parent/'capiche-access'
        if access_profile!='primary':access_root=access_root/access_profile
        session_path=access_root/'session.json'
        latest=None
        if session_path.exists():
            value=read(session_path).get('latest')
            if isinstance(value,str) and re.fullmatch(r'[A-Za-z0-9_-]{1,100}',value):latest=value
        state='data-update-awaiting-reconciliation' if latest and latest!=local else 'client-metadata-current' if remote==client_baseline else 'client-update-detected'
        self.source('capiche',remote,state,{'dataBuild':local,'latestDataBuild':latest,'clientBuild':remote,'scope':'Daily public client revision check; this does not verify a remote voice-data catalog or restore revoked access. Changed data builds require authorized reconciliation.'})

    def publish(self):
        rows=[]
        for k,en,tr,sources,score in self.db.execute("select key,english,turkish,sources,score from candidates where state='screened-addition' order by key"):
            rows.append({'key':k,'english':en,'turkish':tr,'sources':json.loads(sources),'score':score,'state':'screened-addition'})
        payload=json.dumps({'format':1,'game':'gta6','policy':POLICY,'rows':rows},ensure_ascii=False,separators=(',',':')).encode()
        if len(rows)>100000 or len(payload)>32*1024*1024:raise ValueError('Approved additions exceed application bounds; prior snapshot preserved')
        h=digest(payload);folder=ROOT.parent/'subtitle-updates/gta6';folder.mkdir(parents=True,exist_ok=True)
        target=folder/(h+'.json')
        if not target.exists():target.write_bytes(payload)
        pointer=folder/'current.json'
        if not pointer.exists() or read(pointer).get('sha256')!=h:atomic(pointer,{'sha256':h,'updatedAt':now(),'count':len(rows)})
        return len(rows)

    def status(self):
        states=[dict(zip(('source','version','state','checkedAt','nextEpoch','detail'),r)) for r in self.db.execute('select * from sources order by id')]
        for s in states:
            s['detail']=json.loads(s['detail'])
            s['mediaScope']=SOURCE_SCOPES.get(s['source'],{})
            s['scheduledDaily']=s['source'] in ('console-translator','game-caption','capiche')
            s['nextCheckAt']=datetime.datetime.fromtimestamp(s['nextEpoch']).astimezone().isoformat() if s['scheduledDaily'] else None
            if s['source']=='capiche':
                # Old database rows stored transient download progress from the remote check.
                # Remove those stale counters without changing the recorded check time.
                for name in ('downloaded','screenedActive','downloadStage'):s['detail'].pop(name,None)
                if s['state']=='current-pipeline':s['state']='client-metadata-current'
        counts=dict(self.db.execute('select state,count(*) from candidates group by state'))
        atomic(ROOT/'status.json',{'updatedAt':now(),'pid':os.getpid(),'intervalHours':SCAN_INTERVAL_SECONDS//3600,'schedule':'Once per 24 hours per available source; missed checks run after startup. Longer server Retry-After wins.','sources':states,'localDubbing':local_dubbing_status(),'candidates':counts,'publishedAdditions':self.publish(),'policy':POLICY,'chapterNotifications':False,'excludedSources':['cebo'],'qualityScope':'Local QE is a screen, not human semantic certification. Existing installed translations are preserved.'})

    def cycle(self,force=False):
        for name,action in [('console-translator',self.console),('game-caption',self.gamecaption),('capiche',self.capiche)]:
            old=self.db.execute('select version,next from sources where id=?',(name,)).fetchone()
            if old and old[1]>time.time() and not force:continue
            try:action()
            except Exception as error:
                state='access-required' if isinstance(error,urllib.error.HTTPError) and error.code in (401,403) else 'retry-later'
                self.source(name,old[0] if old else None,state,{'error':type(error).__name__+': '+str(error)[:250]},delay=retry_delay(error))
            self.status()
        # Do not manufacture an app token or label an unauthorized catalog as readable data.
        if not self.version('tercumen'):
            self.source('tercumen','1.0.28','awaiting-readable-export',{'package':'com.tercumen.app','catalog':'/v1/games','observedHttpStatus':401,'scope':'Installed app inspected; authenticated bulk data access not established.'})
        if self.worker is not None and self.worker.poll() is not None:self.worker=None
        score_status=read(ROOT/'score-status.json') if (ROOT/'score-status.json').exists() else {}
        if self.worker is None and score_status.get('retryAfterEpoch',0)<=time.time() and self.db.execute("select 1 from candidates where state='pending-score' limit 1").fetchone():
            log=(ROOT/'quality-worker.log').open('a',encoding='utf-8')
            python=Path(os.environ['LOCALAPPDATA'])/'CouchSubs/studio-tts/venv-xtts/Scripts/python.exe'
            self.worker=subprocess.Popen([str(python),str(Path(__file__).with_name('score_updates.py'))],stdout=log,stderr=log,creationflags=0x08000000);log.close()
        self.status()

def decode_gamecaption_ui(data):
    if data[:8]!=b'GCSD1\0\0\0' or struct.unpack_from('<I',data,8)[0]!=1:raise ValueError('Unknown UI dictionary format')
    count,start,pair_start,pairs,pool,pool_size,templates,template_start,template_size=struct.unpack_from('<9I',data,12)
    if struct.unpack_from('<I',data,48)[0]!=len(data) or start!=128 or count>2_000_000 or start+count*16>len(data) or pool+pool_size>len(data):raise ValueError('Invalid UI dictionary bounds')
    for i in range(count):
        ep,tp,el,tl,flags,pc,pi=struct.unpack_from('<IIHHBBH',data,start+i*16)
        if ep+el>pool_size or tp+tl>pool_size or (pc and pi+pc>pairs):raise ValueError('Invalid UI record bounds')
        yield data[pool+ep:pool+ep+el].decode('utf-8','strict'),data[pool+tp:pool+tp+tl].decode('utf-8','strict')

def main():
    args=argparse.ArgumentParser();args.add_argument('--once',action='store_true');args.add_argument('--force',action='store_true');args=args.parse_args()
    ROOT.mkdir(parents=True,exist_ok=True)
    lock=(ROOT/'monitor.lock').open('a+b');lock.seek(0);lock.write(b'0');lock.flush();lock.seek(0)
    try:msvcrt.locking(lock.fileno(),msvcrt.LK_NBLCK,1)
    except OSError:return
    monitor=Monitor();atomic(ROOT/'status.json',{'state':'preparing-baseline','pid':os.getpid(),'updatedAt':now()});monitor.seed()
    while not (ROOT/'stop').exists():
        try:monitor.cycle(args.force)
        except Exception as error:
            atomic(ROOT/'failure.json',{'state':'retrying','updatedAt':now(),'error':type(error).__name__+': '+str(error)[:250]})
            if args.once:raise
        args.force=False
        if args.once:break
        time.sleep(60)

if __name__=='__main__':main()
