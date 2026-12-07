"""Download the pinned official SDK archive in resumable ranges and verify SHA512."""
from pathlib import Path
from concurrent.futures import ThreadPoolExecutor
import hashlib, urllib.request, time, zipfile
root=Path(__file__).resolve().parents[1]/'.tools'
root.mkdir(exist_ok=True)
url='https://dotnetcli.blob.core.windows.net/dotnet/Sdk/10.0.404/dotnet-sdk-10.0.404-win-x64.zip'
expected='330ddd2665b43cd2e428216a0d8ea1ac7bb19b5434fdc530e62010dc3b52823a620bf95489d628e1ed6f5122401793ee4887cca4a019122361a1231497f632ee'
with urllib.request.urlopen(urllib.request.Request(url,method='HEAD'),timeout=30) as r: size=int(r.headers['Content-Length'])
chunk=2*1024*1024
parts=root/'sdk-parts';parts.mkdir(exist_ok=True)
archive=root/'dotnet-sdk.zip'
if archive.exists():
 with archive.open('rb') as source:
  for i in range(archive.stat().st_size//chunk):
   data=source.read(chunk); p=parts/str(i)
   if not p.exists(): p.write_bytes(data)
def fetch(i):
 p=parts/str(i);start=i*chunk;end=min(size,start+chunk)-1
 if p.exists() and p.stat().st_size==end-start+1:return
 for attempt in range(6):
  try:
   req=urllib.request.Request(url,headers={'Range':f'bytes={start}-{end}'})
   with urllib.request.urlopen(req,timeout=90) as r:data=r.read()
   if len(data)!=end-start+1:raise ValueError('Range length mismatch')
   p.write_bytes(data);return
  except Exception:
   if attempt==5:raise
   time.sleep(2+attempt)
with ThreadPoolExecutor(max_workers=12) as pool:
 for n,_ in enumerate(pool.map(fetch,range((size+chunk-1)//chunk))):
  if n%20==0:print(f'Verified range downloads: {n}',flush=True)
with archive.open('wb') as out:
 for i in range((size+chunk-1)//chunk):out.write((parts/str(i)).read_bytes())
if hashlib.file_digest(archive.open('rb'),'sha512').hexdigest()!=expected:raise ValueError('SDK SHA512 mismatch')
with zipfile.ZipFile(archive) as z:z.extractall(root/'dotnet')
print('SDK ready: '+str(root/'dotnet'/'dotnet.exe'),flush=True)
