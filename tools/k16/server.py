"""K16 loopback server, channel observer and raw in-game evidence replay."""
import json
import os
import re
import shutil
import socket
import subprocess as sp
import time
from collections import Counter
from pathlib import Path

import psutil
from PIL import Image
import network_evidence as ne
import session as mp
from status import query
from common import read, write, digest, check

sha = digest
stamp = time.time
log = print


def getport(port=0):
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", port))
        return listener.getsockname()[1]


def checkport(port):
    try:
        return getport(port) == port
    except OSError:
        return False


class PluginServer:
 def __init__(self,id,folder):
  self.w=w=folder/'server';w.mkdir()
  self.path=folder/'server.json';self.console=folder/'server.log';self.proc=None
  self.i=id;self.mode='plugin';self.port=getport()
  k,m=BASE,SERVER
  shutil.copyfile(BASE/'server/server.jar',w/'server.jar')
  for sub in ('libraries','cache','versions'):
   if (k/'server'/sub).exists():shutil.copytree(k/'server'/sub,w/sub)
  for sub in ['tmp','plugins/bStats']:(w/sub).mkdir(exist_ok=True,parents=True)
  (w/'plugins/bStats/config.yml').write_text('enabled: false\n','ascii')
  for f in [BUKKIT,BASE/'server/CIChannelAudit.jar',TRACE]:
   shutil.copyfile(f,w/'plugins'/f.name)
   assert digest(f)==digest(w/'plugins'/f.name)
  props=['server-ip=127.0.0.1','server-port='+str(self.port),'online-mode=false','enable-rcon=false','enable-query=false','enable-jmx-monitoring=false','management-server-enabled=false','enforce-secure-profile=false','view-distance=3','simulation-distance=3','max-players=4','difficulty=peaceful','allow-flight=true','level-name=world','level-seed=712504','generate-structures=false','spawn-protection=0','motd=K16 isolated '+id]
  (w/'bukkit.yml').write_text('settings:\n  connection-throttle: -1\n','ascii')
  (w/'server.properties').write_text('\n'.join(props)+'\n','ascii')
  self.jar=digest(BUKKIT)
  cmd=[str(SERVER_HOME/'bin/java.exe'),'-Xms384m','-Xmx1536m','-XX:ActiveProcessorCount=3','-Djava.io.tmpdir=tmp','-Duser.home='+str(w),'-Dfile.encoding=UTF-8','-Duser.language=en','-Dlog4j2.formatMsgNoLookups=true','-Dterminal.ansi=false','-Dterminal.jline=false','-DIReallyKnowWhatIAmDoingISwear=true','-jar','server.jar','--nojline','nogui']
  self.result=dict(id=id,port=self.port,cmd=cmd,start=stamp(),mc=MC,build=m['build'],core=digest(w/'server.jar'),provider_sha256=self.jar,artifacts={q.name:digest(q) for q in (w/'plugins').glob('*.jar')},rosters=[],proofref=m['sha256'])
  self.save()
 def channel_users(self,phase):
  pos=self.console.stat().st_size;self.send('ciplayertrace');self.wait('CI_LINK_DONE',20,pos)
  raw=self.console.read_bytes()[pos:].decode('utf8','replace')
  players=re.findall(r'CI_LINK check ([A-Za-z0-9]+) ([0-9a-f-]{36}) listening=(true|false)',raw,re.I)
  self.result[phase]=players;self.save();return players
 def save(self):write(self.path,self.result)
 def check(self):check(self.proc.poll() is None,'服务端提前退出 '+str(self.proc.poll()))
 def send(self,command):
  self.proc.stdin.write((command+'\n').encode());self.proc.stdin.flush()
 def wait(self,expr,timeout,offset=0,callback=None):
  limit=time.monotonic()+timeout
  while time.monotonic()<limit:
   if callback:callback()
   self.check()
   with self.console.open('rb') as f:
    f.seek(offset);data=f.read().decode('utf8','replace')
   hit=re.search(expr,data,re.I|re.M)
   if hit:return hit
   time.sleep(.2)
  raise TimeoutError('未观察到 '+expr)
 def start(self):
  m=self.result;w=self.w
  check(checkport(self.port), "port conflict")
  check((Path.cwd() / "local-permission").is_file(), "missing local EULA authorization")
  (w/"eula.txt").write_text("# Temporary local server authorization\neula=true\n","ascii")
  assert 'server-ip=127.0.0.1\n' in (w/'server.properties').read_text()
  with self.console.open('wb') as f:
   self.proc=sp.Popen(m['cmd'],cwd=w,stdout=f,stderr=sp.STDOUT,stdin=sp.PIPE,creationflags=sp.CREATE_NO_WINDOW)
  m['pid']=self.proc.pid;self.save()
  self.wait(r'Done \([\d.,]+s\)!',180)
  socks=psutil.Process(m['pid']).net_connections(kind='tcp')
  m['listeners']=[(x.laddr.ip,x.laddr.port) for x in socks if x.status=='LISTEN']
  assert m['listeners']==[('127.0.0.1',self.port)]
  m['status']=query(self.port)
  check(m['status']['protocol']==PROTOCOL,'协议号偏差')
  m['ready']=stamp();self.save()
  if (w/'plugins/CIChannelAudit.jar').exists():
   self.send('ciobserve');self.wait('CI_AUDIT_ready',15)
   a={k:v for k,v in (x.split('=',1) for x in (w/'plugins/CIChannelAudit/ready.properties').read_text(encoding='latin1').splitlines() if '=' in x)}
   self.world=a['world'];m['channel']=a;self.save()
   if self.mode=='plugin':
    check(a['enabled']=='true' and a['pluginVersion']==RELEASE and a['owned']==a['receivers']==a['senders']=='1','V2 插件未正常独占注册')
   else:check(a.get('owned','0')=='0' and a.get('enabled','false')=='false','双装时插件没有自停')
  else:
   self.send('save-all flush');self.wait('Saved the game|Saved the world',25)
   self.world=digest(w/'world/level.dat')
  m['world']=self.world;self.save()
  log('ready',self.i,self.mode,self.port)
 def players(self,names,timeout,check):
  start=time.monotonic()
  while time.monotonic()-start<timeout:
   pos=self.console.stat().st_size;self.send('list')
   mm=self.wait(r'(?:There are |: )(\d+)(?: of a max of |/)\d+ players online: ?(.*)$',12,pos,check)
   l=mm[2].strip().split(', ') if mm[2].strip() else []
   if set(l)==set(names) and int(mm[1])==len(names):
    self.result['rosters'].append([stamp(),l]);self.save();return l
   time.sleep(.8)
  raise TimeoutError('名单未收敛')
 def finish(self):
  if not self.proc:return
  if self.proc.poll()==None:
   try:self.send('stop')
   except OSError:pass
   try:self.proc.wait(60)
   except sp.TimeoutExpired:self.proc.terminate();self.proc.wait(15);self.result['forced']=True
  self.result.update(exit_code=self.proc.returncode,released=checkport(self.port),end=stamp())
  self.save()
def evidence(ev):
 s=read(ev/'session.json');m=read(ev/'server.json')
 assert s['jar_sha256']==digest(CLIENT) and m['provider_sha256']==s['server_sha256']==digest(BUKKIT) and m['provider_sha256'] in m['artifacts'].values()
 assert m['exit_code']==0 and m['released'] and not m.get('forced') and s['world']==m['world']
 assert m['core']==SERVER['sha256']
 assert m['listeners']==[['127.0.0.1',m['port']]] and m['status']['protocol']==PROTOCOL
 for phase in ['afterLogin','afterTransfers']:
  assert set(q[0] for q in m[phase])==set(mp.LOCAL_PLAYERS.values()) and len(m[phase])==2
  assert all(q[2]=='true' and q[1].replace('-','')==s['players'][q[0][-1]] for q in m[phase])
 for role in 'AB':
  raw=(ev/f'client-{role}.log').read_text('utf8',errors='replace')
  assert raw.count(f"CHATIMAGE_RELEASE {ev.name} {s['jar_sha256']} {MC} {V} {JAVA}")==1
  mods=read(ev/(role+'.json'))['mods'];assert len(mods)==len(EXPECTED) and set(mods.values())==EXPECTED
  observe=ev/(role+'-system.jsonl')
  if observe.exists():
   received=[e for e in mp.events(ev/f'events/{role}.jsonl') if e['type'] in ('TEXT_RECEIVED','CHAT_RECEIVED')]
   rows=mp.events(observe);assert len(rows)==len(received)>0
   for d,r in zip(rows,received):assert d['player']==r['from'] and d['text'].endswith('<'+d['name']+'> '+r['message'])

 report=ne.verify_network(ev,expected=dict(server_sha256=s['server_sha256'],plan_id=BINDING['itemHash'],runtime_mc=MC,world=m['world'],matrix_binding=BINDING),through=s['through'],reconnect=s['through']=='R01')
 check(report['evidence_complete'],str(report)[:1200])
 if (ev/'verified.json').exists():
  check(json.loads(json.dumps(report))==read(ev/'verified.json'),'replay changed')
 else:write(ev/'verified.json',report)
 return report
def verify(record):
 ev=Path.cwd()/record['evidence']
 assert ev.resolve().parent==RUNS and read(ev/'result.json')==record
 assert (ev/'verified.json').is_file()
 proof=evidence(ev)
 server=read(ev/'server.json');ses=read(ev/'session.json');raw=(ev/'server.log').read_text('utf8',errors='replace')
 assert ses['runtime_mc']==MC and ses['loader_version']==V and ses['branch']==VERSION
 assert ses['driver_sha256']==sha(DRIVER)
 assert server['channel']['enabled']=='true' and server['channel']['owned']==server['channel']['receivers']==server['channel']['senders']=='1'
 assert {p.name:sha(p) for p in (ev/'server/plugins').glob('*.jar')}==server['artifacts']
 assert sha(ev/'server/server.jar')==server['core']
 assert server['build']==SERVER['build'] and server['mc']==MC and server['id']==ID
 assert server['artifacts'][TRACE.name]==sha(TRACE)
 expected=['R01'] if ses['through']=='R01' else ['N01','N02','N03','N04','N05']
 assert proof['cases']==expected and len(proof['transmissions'])==(2 if expected==['R01'] else 6)
 for role in 'AB':
  info=read(ev/(role+'.json'));game=Path(info['game']); assert game.resolve().is_relative_to(Path.cwd())
  assert info['mods']=={p.name:sha(p) for p in (game/'mods').glob('*.jar')}
  events=mp.events(ev/'events'/(role+'.jsonl'));counts=Counter(e['type'] for e in events)
  needed=3 if ses['through']=='R01' and role=='A' else 1
  assert counts['JOINED']==counts['HELLO']==counts['WELCOME']==needed
  assert counts['EXIT']==counts['TEXT_SENT']==counts['TEXT_RECEIVED']==1
  assert counts['DRAINED']==counts['DISCONNECTED']==needed-1
  assert counts['CHAT_SENT']==sum(t['sender']==role for t in proof['transmissions'])
  assert counts['CHAT_RECEIVED']==sum(t['receiver']==role for t in proof['transmissions'])
  assert raw.count('CI_LINK join '+mp.LOCAL_PLAYERS[role]+' ')==raw.count('CI_LINK quit '+mp.LOCAL_PLAYERS[role]+' ')==needed
  assert len(list(ev.glob(role+'-world-*.png')))==needed
  for img in ev.glob(role+'-world-*.png'):
   with Image.open(img) as image:image.verify()
 assert len(list((ev/'frames').rglob('*.png')))==record['frames']
 return dict(through=ses['through'],sha256=sha(ev/'verified.json'),cases=proof['cases'],port=server['port'],released=server['released'],world=server['world'],frames=record['frames'],transfers=len(proof['transmissions']))
