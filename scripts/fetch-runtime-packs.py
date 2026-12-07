"""Recover slow NuGet runtime-pack transfers from Microsoft's public feed.
Packages remain signed .nupkg archives; NuGet verifies and installs them normally.
"""
import concurrent.futures, json, pathlib, urllib.request, time, zipfile
root=pathlib.Path(__file__).resolve().parents[1]/'.tools'/'package-feed'
root.mkdir(parents=True,exist_ok=True)
index='https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public/nuget/v3/index.json'
with urllib.request.urlopen(index,timeout=30) as r: metadata=json.load(r)
base=next(x['@id'] for x in metadata['resources'] if x['@type'].startswith('PackageBaseAddress'))
for package in ['microsoft.netcore.app.runtime.win-x64','microsoft.windowsdesktop.app.runtime.win-x64','microsoft.net.illink.tasks']:
    version='10.0.15';name=f'{package}.{version}.nupkg';target=root/name
    if target.exists() and zipfile.is_zipfile(target):
        print('Already downloaded:',name,flush=True);continue
    url=base+f'{package}/{version}/{name}?download={time.time_ns()}'
    request=urllib.request.Request(url,headers={'Range':'bytes=0-0'})
    with urllib.request.urlopen(request,timeout=45) as r:
        location=r.url;data=r.read();content_range=r.headers.get('Content-Range')
        if not content_range:
            target.write_bytes(data)
            if not zipfile.is_zipfile(target):raise ValueError('Invalid package archive')
            print('Downloaded:',name,len(data),flush=True);continue
        size=int(content_range.split('/')[-1])
    chunksize=2*1024*1024;parts=root/(name+'.parts');parts.mkdir(exist_ok=True)
    def fetch(i):
        path=parts/str(i);start=i*chunksize;end=min(size,start+chunksize)-1
        if path.exists() and path.stat().st_size==end-start+1:return
        for attempt in range(3):
            try:
                req=urllib.request.Request(location,headers={'Range':f'bytes={start}-{end}'})
                with urllib.request.urlopen(req,timeout=60) as response:payload=response.read()
                if len(payload)!=end-start+1:raise ValueError('Range mismatch')
                path.write_bytes(payload);return
            except Exception:
                if attempt==2:raise
                time.sleep(2)
    with concurrent.futures.ThreadPoolExecutor(max_workers=8) as workers:list(workers.map(fetch,range((size+chunksize-1)//chunksize)))
    with target.open('wb') as output:
        for i in range((size+chunksize-1)//chunksize):output.write((parts/str(i)).read_bytes())
    if not zipfile.is_zipfile(target):raise ValueError('Invalid package archive')
    print('Downloaded:',name,size,flush=True)
