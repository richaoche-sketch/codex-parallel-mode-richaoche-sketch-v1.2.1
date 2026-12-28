"""Install the bundled marketplace in an isolated profile and query the real stdio server."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

SRC = Path(__file__).resolve().parents[1]


class Package(unittest.TestCase):
    def test_install_handshake_and_read_only_status(self):
        with tempfile.TemporaryDirectory(prefix='parallel-package-') as directory:
            tmp=Path(directory)
            store=tmp/'本机 插件'
            home=tmp/'codex test'
            home.mkdir()
            for name in ('.agents','plugins'):
                shutil.copytree(SRC/name,store/name)
            scratch=tmp/'tmp'
            scratch.mkdir()
            env=dict(os.environ,CODEX_HOME=str(home),TMP=str(scratch),TEMP=str(scratch),
                     ALL_PROXY='http://127.0.0.1:1',HTTP_PROXY='http://127.0.0.1:1',
                     HTTPS_PROXY='http://127.0.0.1:1',CODEX_PARALLEL_HEADLESS='1')
            def run(*commands,stdin=None):
                proc=subprocess.run(commands,cwd=store,env=env,input=stdin,capture_output=True,
                                    timeout=25,encoding='utf-8')
                self.assertEqual(proc.returncode,0,proc.stderr or proc.stdout)
                return proc.stdout
            codex=shutil.which('codex')
            run(codex,'plugin','marketplace','add',str(store),'--json')
            meta=json.loads(run(codex,'plugin','add','parallel-mode@local-parallel','--json'))
            installed=Path(meta['installedPath'])
            servers=json.loads(run(codex,'mcp','list','--json'))
            plugin=next(s for s in servers if s['name']=='parallel_mode')
            self.assertTrue(plugin['enabled'])
            transport=plugin['transport']
            self.assertEqual(Path(transport['command']),installed/'ParallelMode.exe')
            for action in ['auto','force','off']:
                run(sys.executable,'-B','-I',installed/'mode.py',action)
                original=[(home/file).read_bytes() for file in ('AGENTS.md','config.toml')]
                calls=[('initialize',{'protocolVersion':'2025-06-18'}),('tools/list',{}),
                       ('tools/call',{'name':'parallel_mode_status'}),('tools/call',{'name':'force'})]
                payload=''.join(json.dumps(dict(jsonrpc='2.0',id=n,method=method,params=data))+'\n'
                                for n,(method,data) in enumerate(calls))
                supplied=env.pop('CODEX_HOME')
                env.update(transport['env'])
                try:
                    output=run(transport['command'],*transport['args'],stdin=payload)
                finally:
                    env['CODEX_HOME']=supplied
                parsed=[json.loads(line) for line in output.splitlines()]
                self.assertEqual([p['id'] for p in parsed],[0,1,2,3])
                self.assertTrue(parsed[1]['result']['tools'][0]['annotations']['readOnlyHint'])
                self.assertEqual(json.loads(parsed[2]['result']['content'][0]['text'])['mode'],action)
                self.assertIn('error',parsed[3])
                self.assertEqual(original,[(home/file).read_bytes() for file in ('AGENTS.md','config.toml')])

if __name__=='__main__': unittest.main()
