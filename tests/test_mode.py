import os, sys, tempfile, tomllib, unittest
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'plugins' / 'parallel-mode'))
import mode

REQUEST = "始终主动寻找方法，在有益的情况下最多并行启动128个子代理，以更快地完成任务，无需等待明确请求，也不牺牲质量。"
BASE = '## 原有流程\r\n只在明确要求时启用。'.encode('utf-8-sig')
TOML = b'# preserved\r\n[agents]\r\ndefault_subagent_model = "demo"\r\n\r\n[other]\r\nenabled = true\r\n'

class Modes(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="codex-entries-")
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.home = self.root / '带 空格的配置'
        self.home.mkdir()
        self.env = patch.dict(os.environ, CODEX_HOME=str(self.home))
        self.env.start()
        self.addCleanup(self.env.stop)
        self.doc, self.ov, self.cfg = (self.home / p for p in ('AGENTS.md','AGENTS.override.md','config.toml'))
        self.doc.write_bytes(BASE)
        self.cfg.write_bytes(TOML)

    def test_auto_appends_once_and_preserves_existing_bytes_and_other_tables(self):
        mode.apply('auto')
        self.assertTrue(self.doc.read_bytes().startswith(BASE))
        self.assertEqual(1, self.doc.read_text('utf-8').count(REQUEST))
        self.assertIn('自动追求多发',self.doc.read_text('utf-8'))
        self.assertNotIn(b'\n', self.cfg.read_bytes().replace(b'\r\n', b''))
        conf = tomllib.loads(self.cfg.read_text())
        self.assertEqual({'default_subagent_model':'demo','enabled':True,'max_concurrent_threads_per_session':128},conf['agents'])
        self.assertEqual({'enabled':True},conf['other'])
        self.assertIn(b'# preserved\r\n', self.cfg.read_bytes())
        unchanged = self.doc.stat().st_mtime_ns, self.cfg.stat().st_mtime_ns
        mode.apply('auto')
        self.assertEqual(unchanged, (self.doc.stat().st_mtime_ns, self.cfg.stat().st_mtime_ns))

    def test_switches_in_place_without_losing_later_user_text(self):
        mode.apply('auto')
        with self.doc.open('ab') as f: f.write(b'\r\n# later edits\r\n')
        for value, name in [('force','强制追求多发'),('off','关闭'),('auto','自动追求多发')]:
            mode.apply(value)
            self.assertEqual(value, mode.status()['mode'])
            self.assertIn('当前档位为「'+name+'」',self.doc.read_text('utf-8'))
            if value=='off':
                self.assertEqual(TOML,self.cfg.read_bytes())
                self.assertIn('Codex 官方标准模式',self.doc.read_text('utf-8'))
            else:
                self.assertIs(True,tomllib.loads(self.cfg.read_text())['agents']['enabled'])
            self.assertTrue(self.doc.read_bytes().endswith(b'\r\n# later edits\r\n'))
            self.assertEqual(1, self.doc.read_text('utf-8').count(REQUEST))
            if value == 'force':
                self.assertIn("完全不考虑 Token 消耗",self.doc.read_text('utf-8'))
            else:
                self.assertNotIn("完全不考虑 Token 消耗",self.doc.read_text('utf-8'))

    def test_override_wins_and_empty_override_falls_back(self):
        self.ov.write_bytes(b'override')
        mode.apply('force')
        self.assertEqual(BASE,self.doc.read_bytes())
        self.assertIn(REQUEST,self.ov.read_text('utf-8'))
        self.ov.write_bytes(b'  \n')
        mode.apply('off')
        self.assertEqual(b'  \n',self.ov.read_bytes())
        self.assertIn(REQUEST,self.doc.read_text('utf-8'))

    def test_creates_default_and_supports_legacy_alias_without_duplicating(self):
        self.doc.unlink()
        self.cfg.write_bytes(b'[agents]\nenabled  = false  # private\nmax_threads = 3 # legacy\n')
        mode.apply('auto')
        self.assertTrue(self.doc.exists())
        self.assertIn(b'enabled  = true  # private',self.cfg.read_bytes())
        self.assertIn(b'max_threads = 128 # legacy',self.cfg.read_bytes())
        self.assertNotIn(b'max_concurrent_threads_per_session',self.cfg.read_bytes())
        mode.apply('off')
        self.assertEqual(b'[agents]\nenabled  = false  # private\nmax_threads = 3 # legacy\n',self.cfg.read_bytes())

    def test_empty_home_and_backups(self):
        self.doc.unlink()
        self.cfg.unlink()
        mode.apply('off')
        self.assertFalse(self.cfg.exists())
        mode.apply('auto')
        self.assertEqual('auto',mode.status()['mode'])
        mode.apply('off')
        self.assertNotIn('max_concurrent_threads_per_session',tomllib.loads(self.cfg.read_text()).get('agents',{}))
        self.assertTrue(any(p.read_bytes().startswith(b'[agents]') for p in (self.home/'backups').rglob('config.toml')))

    def test_existing_unmarked_request_is_not_repeated(self):
        original=('文档内容\n'+REQUEST+'\n').encode()
        self.doc.write_bytes(original)
        for val in 'auto','force','off','auto':
            mode.apply(val)
            self.assertEqual(1,self.doc.read_text('utf-8').count(REQUEST))
            self.assertTrue(self.doc.read_bytes().startswith(original))
            self.assertEqual(val,mode.status()['mode'])

    def test_fail_closed_on_syntax_errors_duplicate_or_changed_markers(self):
        for bad in (b'[agents', b'[agents]\nmax_threads=8\nmax_concurrent_threads_per_session=5\n'):
            self.cfg.write_bytes(bad)
            with self.assertRaises(ValueError): mode.apply('force')
            self.assertEqual(BASE,self.doc.read_bytes())
            self.assertEqual(bad,self.cfg.read_bytes())
        self.cfg.write_bytes(TOML)
        for bad in ('<!-- codex-parallel:begin v1 -->','<!-- codex-parallel:end -->','<!-- codex-parallel:begin v1 -->\nmanual edit\n<!-- codex-parallel:end -->'):
            self.doc.write_text(bad,'utf-8')
            with self.assertRaises(ValueError): mode.apply('auto')
            self.assertEqual(TOML,self.cfg.read_bytes())
            self.assertEqual(bad,self.doc.read_text('utf-8'))

    def test_slow_second_flush_does_not_publish_the_first_file(self):
        # The host may terminate an unresponsive worker during a disk flush.
        # Until both payloads have been flushed, neither target should change.
        snapshots = []
        real_fsync = os.fsync
        def observe(fd):
            snapshots.append((self.cfg.read_bytes(), self.doc.read_bytes()))
            return real_fsync(fd)
        with patch('mode.os.fsync', side_effect=observe):
            mode.apply('auto')
        self.assertGreaterEqual(len(snapshots), 2)
        self.assertEqual(snapshots[:2], [(TOML, BASE), (TOML, BASE)])
        self.assertEqual(mode.status()['mode'], 'auto')

    def test_no_partial_write_if_second_replace_fails(self):
        original = os.replace
        def fail_second(src,dst):
            if Path(dst)==self.doc: raise PermissionError('in use')
            return original(src,dst)
        with patch('mode.os.replace',side_effect=fail_second):
            with self.assertRaises(PermissionError): mode.apply('auto')
        self.assertEqual(BASE,self.doc.read_bytes())
        self.assertEqual(TOML,self.cfg.read_bytes())

    def test_status_detects_external_config_changes(self):
        mode.apply('force')
        self.cfg.write_bytes(TOML)
        self.assertEqual('conflict',mode.status()['mode'])
        mode.apply('force')
        self.assertEqual('force',mode.status()['mode'])

if __name__ == '__main__': unittest.main()
