"""Exercise release failure paths with a fake Docker executable, never a real daemon."""
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parents[1]
BASH = Path('C:/Program Files/Git/bin/bash.exe') if os.name == 'nt' else Path(shutil.which('bash'))
ARTIFACTS = ROOT / '.artifacts'
ARTIFACTS.mkdir(exist_ok=True)
WORK = Path(tempfile.mkdtemp(prefix='rollout-checks-', dir=ARTIFACTS))
FIRST = 'registry.example.invalid/archive@sha256:' + 'a' * 64
SECOND = 'registry.example.invalid/archive@sha256:' + 'b' * 64
passed = []

STUB = r'''
import json, os, pathlib, re, sys
root=pathlib.Path(os.environ['RR_TEST_ROOT']); args=sys.argv[1:]
with (root/'docker.log').open('a') as log: log.write(json.dumps(args)+'\n')
state_path=root/'docker-state.json'; state=json.loads(state_path.read_text())
def save(): state_path.write_text(json.dumps(state))
if args[0]=='pull': sys.exit(0)
if args[0]!='compose': sys.exit(99)
if 'pull' in args:
    state['dependencies_pulled']=args[-2:]==['postgres','gateway']; save(); sys.exit(0)
if 'ps' in args:
    if state['running']: print('synthetic-container')
    sys.exit(0)
if 'up' in args:
    if 'postgres' in args and not state.get('dependencies_pulled'): sys.exit(97)
    images=dict(line.split('=',1) for line in (root/'.rolling/images.env').read_text().splitlines())
    for key in ('RR_IMAGE_BLUE','RR_IMAGE_GREEN'):
        if key in os.environ: images[key]=os.environ[key]
    for service in args[args.index('up')+1:]:
        if service in ['postgres','gateway','api','api_next']:
            state['running'][service]=images.get('RR_IMAGE_BLUE' if service=='api' else 'RR_IMAGE_GREEN','')
    save(); sys.exit(0)
if 'exec' in args and 'wget' in args:
    url=args[-1]
    if url.endswith('/config/'):
        print(json.dumps({'upstreams':[{'dial':state['live']+':8080'}]})); sys.exit(0)
    slot=re.fullmatch(r'http://(api|api_next):8080/health/ready',url).group(1)
    sys.exit(1 if os.environ.get('RR_FAIL_READY')==slot or slot not in state['running'] else 0)
if 'exec' in args and 'caddy' in args:
    command=args[args.index('caddy')+1]
    if command=='validate': sys.exit(1 if os.environ.get('RR_FAIL_VALIDATE') else 0)
    if command=='reload':
        slot=re.search(r'reverse_proxy (api|api_next):8080',(root/'gateway/Caddyfile').read_text()).group(1)
        fail=os.environ.get('RR_FAIL_RELOAD','')
        if fail=='always': sys.exit(1)
        if fail=='ignored' and not state.get('failed_once'):
            state['failed_once']=True; save(); sys.exit(0)
        if fail=='after_apply' and not state.get('failed_once'):
            state['live']=slot; state['failed_once']=True; save(); sys.exit(1)
        state['live']=slot; save(); sys.exit(0)
sys.exit(98)
'''

def check(value, label):
    if not value:
        raise AssertionError(label)
    passed.append(label)
    print('PASS', label, flush=True)

class Fixture:
    def __init__(self, name):
        self.root = WORK / name
        self.root.mkdir()
        (self.root / 'gateway').mkdir()
        (self.root / '.env').write_text('RR_DOMAIN=deployment.example.invalid\n')
        for source in ['rolling-deploy.sh', 'compose.yaml', 'compose.rolling.yaml', 'gateway/Caddyfile']:
            (self.root / source).write_text((ROOT / 'deploy' / source).read_text(encoding='utf-8'), encoding='utf-8', newline='\n')
        self.bin = self.root / 'bin'
        self.bin.mkdir()
        (self.root / 'fake-docker.py').write_text(STUB)
        wrappers = {
            'docker': '#!/bin/sh\nexec "$RR_PYTHON" "$RR_TEST_ROOT/fake-docker.py" "$@"\n',
            'flock': '#!/bin/sh\ntest "${RR_LOCK_BUSY:-0}" = 0\n',
            'stat': '#!/bin/sh\nprintf "%s\\n" "${RR_TEST_MODE:-700}"\n',
            'sleep': '#!/bin/sh\nprintf "%s\\n" "$1" >> "$RR_TEST_ROOT/sleeps.log"\n',
        }
        for name, body in wrappers.items():
            path = self.bin / name
            path.write_text(body, newline='\n')
            path.chmod(0o755)
        self.model = {'live': 'api', 'running': {}}
        self.save_model()

    def save_model(self):
        (self.root / 'docker-state.json').write_text(json.dumps(self.model))

    def run(self, *args, ok=True, **extra):
        env = os.environ.copy()
        # Restrict lookup to stubs and Unix utilities. No real Docker binary is reachable.
        utilities = 'C:/Program Files/Git/usr/bin' if os.name == 'nt' else '/usr/bin:/bin'
        env.update(PATH=str(self.bin) + os.pathsep + utilities,
                   RR_PYTHON=Path(sys.executable).as_posix(), RR_TEST_ROOT=self.root.as_posix(),
                   RR_TEST_BIN=self.bin.as_posix(), MSYS2_ARG_CONV_EXCL='*', **extra)
        env.pop('BASH_ENV', None)
        env.pop('ENV', None)
        driver = 'testbin="$RR_TEST_BIN"; if command -v cygpath >/dev/null 2>&1; then testbin=$(cygpath -u "$testbin"); fi; export PATH="$testbin:/usr/bin:/bin"; hash -r; test "$(command -v docker)" = "$testbin/docker" || exit 99; . ./rolling-deploy.sh "$@"'
        result = subprocess.run([str(BASH), '--noprofile', '--norc', '-c', driver, './rolling-deploy.sh', *args], cwd=self.root, env=env,
                                text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=45)
        with (self.root / 'runs.log').open('a', encoding='utf-8') as log:
            log.write(str(args) + '\n' + result.stdout + '\n')
        self.model = json.loads((self.root / 'docker-state.json').read_text())
        if (result.returncode == 0) != ok:
            raise AssertionError(f'{args}: unexpected exit {result.returncode}\n{result.stdout}')
        return result

    def init(self):
        self.run('init', FIRST)
        self.age()
        return self

    def age(self):
        (self.root / '.rolling/switched-at').write_text(str(int(time.time()) - 125))

    def active(self):
        return (self.root / '.rolling/active').read_text().strip()

    def calls(self):
        path = self.root / 'docker.log'
        return [json.loads(line) for line in path.read_text().splitlines()] if path.exists() else []

def main():
    invalid = Fixture('invalid')
    invalid.run('init', 'registry.example.invalid/archive:latest', ok=False)
    check(not invalid.calls(), 'mutable image tags rejected before Docker operations')
    locked = Fixture('locked')
    locked.run('init', FIRST, ok=False, RR_LOCK_BUSY='1')
    check(not locked.calls(), 'busy deployment lock prevents all Docker operations')
    permissions = Fixture('permissions')
    permissions.run('init', FIRST, ok=False, RR_TEST_MODE='755')
    check(not permissions.calls(), 'non-private state directory is rejected')
    existing = Fixture('existing')
    existing.model['running']['api'] = FIRST
    existing.save_model()
    existing.run('init', FIRST, ok=False)
    check(not (existing.root / '.rolling/images.env').exists(), 'init never replaces an unmanaged running installation')
    retry = Fixture('init-retry')
    retry.run('init', FIRST, ok=False, RR_FAIL_READY='api')
    retry.run('init', FIRST)
    check(retry.active() == 'api' and not (retry.root / '.rolling/initializing').exists(), 'failed initial readiness can retry the same pinned image')
    f = Fixture('success').init()
    check(f.active() == 'api' and f.model['running']['api'] == FIRST, 'initial deployment records only a ready active slot')
    check(f.model['dependencies_pulled'], 'cold initialization fetches postgres and gateway before a no-pull startup')
    f.run('update', SECOND, ok=False)
    check('api_next' not in f.model['running'], 'update requires explicit compatibility review before replacing a slot')
    f.run('update', SECOND, '--compatible', RR_IMAGE_BLUE='unsafe:latest', RR_IMAGE_GREEN='unsafe:latest')
    check(f.active() == 'api_next' and f.model['live'] == 'api_next', 'ready candidate receives traffic and active state commits')
    check(f.model['running']['api'] == FIRST, 'previous API image remains running after successful cutover')
    check(f.model['running']['api_next'] == SECOND, 'shell environment cannot replace the pinned candidate image')
    f.age()
    f.run('rollback', '--compatible')
    check(f.active() == 'api' and f.model['live'] == 'api', 'rollback restores the previous compatible slot')
    check(all(not set(call).intersection({'down','stop','rm'}) for call in f.calls()), 'rollout never stops the active API or deletes volumes')
    not_ready = Fixture('not-ready').init()
    previous_images = (not_ready.root / '.rolling/images.env').read_text()
    not_ready.run('update', SECOND, '--compatible', ok=False, RR_FAIL_READY='api_next')
    check(not_ready.active() == not_ready.model['live'] == 'api', 'unready candidate leaves live routing unchanged')
    check((not_ready.root / '.rolling/images.env').read_text() == previous_images, 'failed candidate restores the pinned image configuration')
    check(not (not_ready.root / '.rolling/deployment-in-progress').exists(), 'failed pre-switch attempt clears its recovered transaction marker')
    invalid_config = Fixture('invalid-config').init()
    invalid_config.run('update', SECOND, '--compatible', ok=False, RR_FAIL_VALIDATE='1')
    check(invalid_config.model['live'] == invalid_config.active() == 'api', 'invalid gateway candidate cannot change traffic')
    reload_failure = Fixture('reload-failure').init()
    reload_failure.run('update', SECOND, '--compatible', ok=False, RR_FAIL_RELOAD='after_apply')
    check(reload_failure.model['live'] == reload_failure.active() == 'api', 'failed reload is rolled back even when the new route was already applied')
    ignored = Fixture('ignored-reload').init()
    ignored.run('update', SECOND, '--compatible', ok=False, RR_FAIL_RELOAD='ignored')
    check(ignored.model['live'] == ignored.active() == 'api', 'reload success without live route change never commits the candidate')
    recovery = Fixture('recovery').init()
    recovery.run('update', SECOND, '--compatible', ok=False, RR_FAIL_RELOAD='always')
    check((recovery.root / '.rolling/deployment-in-progress').exists(), 'unconfirmed gateway recovery leaves a persistent marker')
    recovery.run('update', SECOND, '--compatible', ok=False)
    recovery.run('recover')
    check(recovery.active() == recovery.model['live'] == 'api' and not (recovery.root / '.rolling/incomplete-switch').exists(), 'explicit recovery restores routing before allowing another deployment')
    mismatch = Fixture('mismatch').init()
    mismatch.model['live'] = 'api_next'
    mismatch.save_model()
    mismatch.run('update', SECOND, '--compatible', ok=False)
    check('api_next' not in mismatch.model['running'], 'live versus recorded routing mismatch fails before candidate replacement')
    drain = Fixture('drain')
    drain.run('init', FIRST)
    drain.run('update', SECOND, '--compatible')
    delays = [int(line) for line in (drain.root / 'sleeps.log').read_text().splitlines()]
    check(sum(delays) >= 100 and max(delays) <= 30, 'recently switched slot is given a bounded drain interval before reuse')
    report = {'passed': len(passed), 'checks': passed, 'mode': 'mocked Docker and readiness; no real containers or traffic',
              'realDeploymentVerified': False, 'artifacts': str(WORK)}
    (ARTIFACTS / 'rollout-script-checks.json').write_text(json.dumps(report, indent=2), encoding='utf-8')
    print(f'PASS {len(passed)} rollout checks; Docker was mocked. Artifacts: {WORK}')

if __name__ == '__main__':
    main()
