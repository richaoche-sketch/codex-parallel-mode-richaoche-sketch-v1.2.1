"""Manage only the parallel-mode block and two Codex agent settings. Python 3.11+."""
import argparse
import contextlib
import datetime
import json
import os
from pathlib import Path
import re
import sys
import tempfile
import tomllib

BEGIN = '<!-- codex-parallel:begin v1 -->'
END = '<!-- codex-parallel:end -->'
REQUEST = '始终主动寻找方法，在有益的情况下最多并行启动128个子代理，以更快地完成任务，无需等待明确请求，也不牺牲质量。'
LABELS = {'off':'关闭','auto':'自动追求多发','force':'强制追求多发'}
CAP = 'max_concurrent_threads_per_session'
LEGACY = 'max_threads'


def home_path():
    custom = os.getenv('CODEX_HOME','').strip()
    path = Path(custom).expanduser() if custom else Path.home()/'.codex'
    if not path.is_absolute() or not path.is_dir():
        raise ValueError('Codex 目录不存在或路径不明确，请检查 CODEX_HOME。')
    return path.resolve(strict=True)


def read(path):
    if path.is_symlink() or (path.exists() and path.stat().st_nlink > 1):
        raise ValueError('请先核对链接文件的实际位置。'+str(path))
    try:
        return path.read_bytes()
    except FileNotFoundError:
        return None


def effective_doc(home):
    alt = home/'AGENTS.override.md'
    if (read(alt) or b'').decode('utf-8').strip():
        return alt
    return home/'AGENTS.md'


def block(value,existing=False):
    lines = [BEGIN, '## 子代理并行模式', '', '当前档位为「'+LABELS[value]+'」。']
    if value == 'off':
        lines += ['恢复 Codex 官方标准模式。额外的主动分配、强制多发和逐次授权要求均已停用。是否使用子代理及其数量遵循 Codex 默认行为、当前配置和用户当次指令。以下或上文的自动档原句仅作保留，本档不执行。']
        if not existing:
            lines += ['> '+REQUEST]
    else:
        lines += [
            '用户已通过本档明确要求在每个适用的本机主线程任务中启用并行，持续有效直到切档。本段取代上文逐任务再次授权的要求。保留其余协作和独立验收流程，子线程不再转派。遵守更高优先级指令、用户当次限制、项目规则、权限与运行时上限。',
            '本档执行文档中已有的自动并行原句。' if existing else REQUEST]
        if value == 'auto':
            lines += ['由系统按任务需要自动分配子代理。优先并行处理独立工作，收益不足时可使用单线程。']
        else:
            lines += [
                '本档明确要求最大程度并行。对每个允许委派的任务，尽早分解并尽可能用满可用子代理名额，最多同时 128 个。允许重复推导、冗余验证、比较备选方案和额外消耗，完全不考虑 Token 消耗，不因节省用量而减少并行度。',
                '让并行写入各自负责互不重叠的文件，冗余任务只读。主线程汇总、消除冲突并核验结果，不以数量牺牲质量。']
    return '\n'.join(lines+[END])


def locate(text):
    if '<!-- codex-parallel:' not in text:
        return None
    if text.count(BEGIN)!=1 or text.count(END)!=1 or text.count('<!-- codex-parallel:')!=2:
        raise ValueError('并行指令标记不完整或重复，原文件已保留。')
    start = text.index(BEGIN)
    stop = text.index(END)+len(END)
    body = text[start:stop].replace('\r\n','\n')
    for value in LABELS:
        if body==block(value) or body==block(value,True):
            return start,stop,value
    raise ValueError('并行指令区内有手工修改，已停止写入以保留你的内容。')


def newline(text):
    return '\r\n' if '\r\n' in text else '\n'


def update_doc(text,value):
    span = locate(text)
    nl = newline(text)
    outside = text if not span else text[:span[0]]+text[span[1]:]
    chunk = block(value,REQUEST in outside).replace('\n',nl)
    if span:
        return text[:span[0]]+chunk+text[span[1]:]
    space = '' if not text or text.endswith(nl*2) else (nl if text.endswith(nl) else nl*2)
    return text+space+chunk+nl


def parse(text):
    data = tomllib.loads(text.removeprefix('\ufeff'))
    section = data.get('agents',{})
    if not isinstance(section,dict) or (LEGACY in section and CAP in section):
        raise ValueError('请检查 config.toml 中的 [agents] 表或重复的并发上限。')
    for key,kind in [('enabled',bool),(CAP,int),(LEGACY,int)]:
        if key in section and type(section[key]) is not kind:
            raise ValueError('请检查 [agents] 下的 '+key+' 值类型。')
    return data


def agent_options(conf):
    return {k:v for k,v in conf.items() if k in ('enabled',CAP,LEGACY)}


def defaults(home):
    # The first pre-change snapshot is immutable. Restore just the two options
    # we manage. Other Codex settings can be edited freely between switches.
    folder = home/'backups'/'parallel-mode'
    first = min((p for p in folder.glob('????????-??????-??????') if p.is_dir()),default=None)
    if first is None:
        return {}
    before = (read(first/'config.toml') or b'').decode('utf-8')
    return agent_options(parse(before).get('agents',{}))


def update_config(text,value,baseline):
    expected = parse(text)
    newline_char = newline(text)
    section = expected.setdefault('agents',{})
    cap_key = LEGACY if LEGACY in section else CAP
    targets = {'enabled':True,cap_key:128} if value!='off' else baseline
    if agent_options(section)==targets:
        return text
    # Keep all other fields, including comments, untouched. Validate against the parsed tree.
    header = re.compile(r'''(?m)^[ \t]*\[\s*(?:agents|"agents"|'agents')\s*\][ \t]*(?:#[^\r\n]*)?(?:\r?\n|\Z)''')
    found = list(header.finditer(text))
    if not found:
        if section:
            raise ValueError('遇到内联或点号形式的 agents 设置，已保留原配置。请改用 [agents] 表。')
        text += ('' if not text or text.endswith('\n') else newline_char) + ('[agents]'+newline_char)
        found = list(header.finditer(text))
    if len(found)!=1:
        raise ValueError('无法唯一定位 [agents]。')
    start = found[0].end()
    match = re.search(r'(?m)^[ \t]*\[',text[start:])
    end = start+match.start() if match else len(text)
    body = text[start:end]
    insert = []
    for key in ('enabled',CAP,LEGACY):
        target = targets.get(key)
        string = str(target).lower()
        if key in section:
            if target is None:
                remove = re.compile(r'''(?m)^[ \t]*["']?'''+key+r'''["']?[ \t]*=[ \t]*(?:true|false|[+]?[0-9][\d_]*)[ \t]*(?:\r?\n|\Z)''')
                body,count=remove.subn('',body)
                if count!=1:
                    raise ValueError('配置项 '+key+' 已被手动编辑，请检查后再切换。')
                del section[key]
                continue
            pat = re.compile(r'''(?m)^([ \t]*["']?'''+key+r'''["']?[ \t]*=[ \t]*)(?:true|false|[+]?[0-9][\d_]*)(?=[ \t]*(?:#[^\r\n]*)?\r?$)''')
            body, count = pat.subn(lambda m:m[1]+string,body)
            if count!=1:
                raise ValueError('无法安全更新 [agents] 下的 '+key+'。')
        elif target is not None:
            insert.append(key+' = '+string+newline_char)
        if target is not None:
            section[key]=target
    prefix = text[:start]
    if not prefix.endswith('\n'):
        prefix += newline_char
    updated = prefix+''.join(insert)+body+text[end:]
    if parse(updated)!=expected:
        raise ValueError('配置验证未通过，已保留原文件。')
    return updated


def status():
    home = home_path()
    doc = effective_doc(home)
    cfg = home/'config.toml'
    span = locate((read(doc) or b'').decode('utf-8'))
    conf = parse((read(cfg) or b'').decode('utf-8')).get('agents',{})
    enabled = conf.get('enabled',True)
    limit = conf.get(CAP,conf.get(LEGACY))
    value = span[2] if span else 'unset'
    if span and value!='off' and (limit!=128 or not enabled):
        value='conflict'
    return {'mode':value, 'doc':str(doc), 'config':str(cfg), 'limit':limit, 'enabled':enabled}


@contextlib.contextmanager
def exclusive(home):
    import msvcrt
    lockdir = home/'backups'/'parallel-mode'
    lockdir.mkdir(parents=True,exist_ok=True)
    with (lockdir/'.write.lock').open('a+b') as handle:
        handle.seek(0)
        msvcrt.locking(handle.fileno(),msvcrt.LK_NBLCK,1)
        try:
            yield lockdir
        finally:
            handle.seek(0)
            msvcrt.locking(handle.fileno(),msvcrt.LK_UNLCK,1)


@contextlib.contextmanager
def staged(path,new):
    handle = tempfile.NamedTemporaryFile(dir=path.parent,prefix='.'+path.name+'.',delete=False)
    temp = Path(handle.name)
    try:
        with handle:
            handle.write(new)
            handle.flush()
            os.fsync(handle.fileno())
        yield temp
    finally:
        temp.unlink(missing_ok=True)


def publish(path,old,temp):
    if read(path)!=old:
        raise RuntimeError('文件已被其他程序修改，请重新选择档位。')
    if old is None:
        os.rename(temp,path)  # Windows never replaces an existing target on rename.
    else:
        os.replace(temp,path)


def replace(path,old,new):
    with staged(path,new) as temp:
        publish(path,old,temp)


def apply(value):
    if value not in LABELS:
        raise ValueError('无效档位')
    home=home_path()
    with exclusive(home) as backups:
        doc=effective_doc(home)
        cfg=home/'config.toml'
        original = {cfg:read(cfg), doc:read(doc)}
        config_text = (original[cfg] or b'').decode('utf-8')
        baseline = defaults(home)
        if not any(backups.glob('????????-??????-??????')) and not locate((original[doc] or b'').decode('utf-8')):
            baseline = agent_options(parse(config_text).get('agents',{}))
        new = {cfg:update_config(config_text,value,baseline).encode('utf-8'),
               doc:update_doc((original[doc] or b'').decode('utf-8'),value).encode('utf-8')}
        if new[cfg]==b'' and original[cfg] is None:
            new[cfg] = None
        changes = [p for p in new if new[p]!=original[p]]
        if not changes:
            return status()
        if not locate(new[doc].decode('utf-8')):
            raise RuntimeError('指令验证失败。')
        saved = backups/datetime.datetime.now().strftime('%Y%m%d-%H%M%S-%f')
        saved.mkdir()
        for path,data in original.items():
            if data is not None: (saved/path.name).write_bytes(data)
        done=[]
        try:
            # Finish all potentially slow data writes before exposing either
            # change. Keep the compare-and-replace check on each destination.
            with contextlib.ExitStack() as pending:
                ready={p:pending.enter_context(staged(p,new[p])) for p in changes}
                for path in changes:
                    if doc!=effective_doc(home):
                        raise RuntimeError('全局覆盖文件发生变化，请重新选择。')
                    publish(path,original[path],ready[path])
                    done.append(path)
            result=status()
            if result['mode']!=value or result['doc']!=str(doc):
                raise RuntimeError('保存后的档位与所选档位不一致。')
            return result
        except BaseException:
            for path in reversed(done):
                if original[path] is None:
                    if read(path)==new[path]: path.unlink()
                else:
                    replace(path,new[path],original[path])
            raise


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('action',choices=('status',*LABELS))
    args=parser.parse_args()
    try:
        result = status() if args.action=='status' else apply(args.action)
    except (ValueError, OSError, RuntimeError) as e:
        print(json.dumps({'error':str(e)}))
        return 1
    print(json.dumps(result))
    return 0

if __name__=='__main__':
    sys.exit(main())
