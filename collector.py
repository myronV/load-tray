# Runs inside WSL2, fed over stdin by the tray program. ASCII only. Reads /proc, writes nothing to disk.
# stdin:  "I <seconds>" sets the interval, "R <path>" asks which project a path belongs to, EOF ends it.
#         "C <seconds>" says when the Claude limits are due for the first time.
# stdout: S totals, P one group of processes, T a running package script, E end of sample, M answer to R, Z idle exit.
#         L0 <who> starts a fresh list of plan limits, L <who> <measured> <window> <percent> <resets>, LX <who> <why>.
import json, os, re, shutil, subprocess, sys, threading, time
from datetime import datetime, timedelta

HZ = os.sysconf('SC_CLK_TCK')
PAGE = os.sysconf('SC_PAGE_SIZE')
ME = os.getpid()
IDLE_EXIT = 120  # a quiet collector leaves, so that it does not keep WSL awake

lock = threading.Lock()
wake = threading.Event()
state = {'interval': 10.0, 'asked': 0.0, 'first': 0.0}
claude_due, started = threading.Event(), threading.Event()
CLAUDE_EVERY = 600
roots = {}


def out(*fields):
    with lock:
        sys.stdout.write('\t'.join(str(f).replace('\t', ' ').replace('\n', ' ') for f in fields) + '\n')


def flush():
    with lock:
        sys.stdout.flush()


def project(path):
    """(repository, worktree) of a path; worktree is empty in the main checkout."""
    path = path.replace(' (deleted)', '')
    if path in roots:
        return roots[path]
    found, d = ('', ''), path
    while d and d != '/':
        g = os.path.join(d, '.git')
        if os.path.isdir(g):
            found = (os.path.basename(d), '')
            break
        if os.path.isfile(g):
            try:
                with open(g) as f:
                    target = f.read().strip()[len('gitdir: '):]
                at = target.find('/.git/worktrees/')
                if at > 0:
                    found = (os.path.basename(target[:at]), os.path.basename(d))
                else:
                    found = (os.path.basename(d), '')
            except OSError:
                pass
            break
        d = os.path.dirname(d)
    if len(roots) > 2000:
        roots.clear()
    roots[path] = found
    return found


def commands():
    for line in iter(sys.stdin.readline, ''):
        kind, _, value = line.strip().partition(' ')
        if kind == 'I':
            state['interval'] = max(1.0, float(value))
            wake.set()
            if state['interval'] <= 2 and time.time() - state['asked'] > 60:
                claude_due.set()  # the panel was opened: show fresh limits
        elif kind == 'C':
            state['first'] = float(value)
            started.set()
        elif kind == 'R':
            out('M', value, *project(value))
            flush()
    os._exit(0)


def reset_time(text):
    """Epoch seconds of "Dec 29, 11am (America/New_York)" or "3:30pm (...)", 0 when it cannot be read."""
    m = re.match(r'(?:([A-Z][a-z]{2})[a-z]* (\d+)(?:,| at)? )?(\d+)(?::(\d\d))?(am|pm)(?: \(([^)]+)\))?', text)
    if not m:
        return 0
    month, day, hour, minute, half, zone = m.groups()
    try:
        from zoneinfo import ZoneInfo
        tz = ZoneInfo(zone) if zone else None
    except Exception:
        tz = None
    now = datetime.now(tz)
    at = now.replace(hour=int(hour) % 12 + (12 if half == 'pm' else 0), minute=int(minute or 0), second=0, microsecond=0)
    try:
        if month:
            at = at.replace(month=datetime.strptime(month, '%b').month, day=int(day))
            if at < now - timedelta(days=30):
                at = at.replace(year=at.year + 1)
        elif at < now:
            at += timedelta(days=1)
    except ValueError:
        return 0
    return int(at.timestamp())


def claude_limits():
    """Asks Claude Code itself: "/usage" is answered by the program, without a request to a model."""
    home = os.path.expanduser('~')
    exe = shutil.which('claude', path=home + '/.local/bin:' + os.environ.get('PATH', ''))
    if not exe:
        return 'no claude'
    env = {k: v for k, v in os.environ.items() if not k.startswith(('CLAUDE', 'ANTHROPIC'))}
    try:
        text = subprocess.run([exe, '-p', '/usage', '--no-session-persistence', '--setting-sources', '', '--strict-mcp-config'],
                              stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                              cwd='/tmp', env=env, timeout=60).stdout.decode('utf-8', 'replace')
    except (OSError, subprocess.TimeoutExpired):
        return 'no answer'
    found = re.findall(r'^Current ([^:\n]+): (\d+(?:\.\d+)?)% used(?:.*?resets ([^\n]+))?', text, re.M)
    if not found:
        return 'no limits'
    out('L0', 'claude')
    for window, percent, resets in found:
        out('L', 'claude', int(time.time()), window, percent, reset_time(resets))
    return ''


def claude_loop():
    started.wait()
    claude_due.wait(state['first'])
    while True:
        claude_due.clear()
        state['asked'] = time.time()
        why = claude_limits()
        if why:
            out('LX', 'claude', why)
        flush()
        claude_due.wait(CLAUDE_EVERY)


def codex_limits():
    """Codex writes the limits it was told into its session logs: take the latest."""
    files = []
    for d, _, names in os.walk(os.path.expanduser('~/.codex/sessions')):
        for n in names:
            if n.endswith('.jsonl'):
                try:
                    files.append((os.stat(os.path.join(d, n)).st_mtime, os.path.join(d, n)))
                except OSError:
                    pass
    best = None
    for _, path in sorted(files, reverse=True)[:5]:
        try:
            with open(path, 'rb') as f:
                f.seek(0, 2)
                f.seek(max(0, f.tell() - (1 << 18)))
                lines = f.read().split(b'\n')
        except OSError:
            continue
        for line in reversed(lines):
            if b'"rate_limits":{"limit_id":"codex",' not in line:
                continue
            try:
                e = json.loads(line)
                at = datetime.fromisoformat(e['timestamp'].replace('Z', '+00:00')).timestamp()
                limits = e['payload']['rate_limits']
            except (ValueError, KeyError, TypeError):
                continue
            if best is None or at > best[0]:
                best = (at, limits)
            break
    if best:
        out('L0', 'codex')
        for w in (best[1].get('primary'), best[1].get('secondary')):
            if w:
                out('L', 'codex', int(best[0]), w.get('window_minutes') or 0, w.get('used_percent') or 0, int(w.get('resets_at') or 0))


def label(args):
    exe = os.path.basename(args[0]) if args else '?'
    head = ' '.join(args[:8])
    if exe in ('claude', 'codex'):
        return exe
    if '.vscode-server' in head or '.vscode-remote' in head:
        return 'vscode'
    for word in ('vitest', 'jest', 'playwright', 'eslint', 'next', 'vite', 'turbo', 'tsc', 'tsx', 'esbuild'):
        if '/' + word in head or exe == word:
            return word
    if exe.startswith('next-'):
        return 'next'
    return exe.lstrip('-').rstrip(':') or '?'


def task(args):
    """The script name in "pnpm --filter x test:pg"."""
    at = next((i for i, a in enumerate(args[:3])
               if os.path.basename(a) in ('pnpm', 'npm', 'yarn', 'pnpm.cjs', 'npm-cli.js')), -1)
    if at < 0:
        return ''
    rest, skip = [], False
    for a in args[at + 1:]:
        if skip:
            skip = False
        elif a in ('--filter', '-F', '-C', '--dir', '--prefix'):
            skip = True
        elif not a.startswith('-'):
            rest.append(a)
    if rest and rest[0] == 'run':
        rest = rest[1:]
    return '' if not rest or rest[0] in ('exec', 'dlx') else rest[0][:40]


def totals():
    with open('/proc/stat') as f:
        v = [int(x) for x in f.readline().split()[1:9]]
    mem = {}
    with open('/proc/meminfo') as f:
        for line in f:
            k, x = line.split(':')
            mem[k] = int(x.split()[0]) * 1024
    return sum(v) - v[3] - v[4], mem


info = {}  # (pid, start) -> (label, task, uid)
before = {}
busy_before, last = totals()[0], time.monotonic()
quiet = 0.0
threading.Thread(target=commands, daemon=True).start()
threading.Thread(target=claude_loop, daemon=True).start()
codex_at = 0.0

while True:
    wake.wait(state['interval'])
    wake.clear()
    pause = 1.0 - (time.monotonic() - last)
    if pause > 0:
        time.sleep(pause)
    now = time.monotonic()
    span, last = now - last, now
    with open('/proc/uptime') as f:
        uptime = float(f.read().split()[0])
    busy, mem = totals()
    current, groups, tasks, seen, user = {}, {}, set(), {}, 0.0
    found = {}  # pid -> [parent, repository, worktree, what, cpu, memory, script]
    for name in os.listdir('/proc'):
        if not name.isdigit() or int(name) == ME:
            continue
        base = '/proc/' + name
        try:
            with open(base + '/stat') as f:
                s = f.read()
            s = s[s.rindex(')') + 2:].split()
            if s[1] == str(ME):
                continue  # our own question to Claude Code
            ticks, start = int(s[11]) + int(s[12]), int(s[19])
            key = (name, start)
            if key in info:
                seen[key] = info[key]
            else:
                with open(base + '/cmdline', 'rb') as f:
                    args = f.read().decode('utf-8', 'replace').replace('\0', ' ').split()
                fresh = (label(args), task(args), os.stat(base).st_uid)
                # A process just forked still shows its parent's command line: read it again next time.
                if uptime - start / HZ > 2:
                    seen[key] = fresh
                info[key] = fresh
            what, script, uid = info[key]
            current[key] = ticks
            if uid < 1000:
                continue
            with open(base + '/statm') as f:
                m = f.read().split()
            private = (int(m[1]) - int(m[2])) * PAGE
            if key in before:
                used = ticks - before[key]
            else:
                used = ticks if uptime - start / HZ <= span + 0.1 else 0
            cpu = max(0, used) / HZ / span
            try:
                repo, tree = project(os.readlink(base + '/cwd'))
            except OSError:
                repo, tree = '', ''
            if what == 'vscode':
                repo, tree = '', ''
        except (OSError, ValueError, IndexError):
            continue
        user += cpu
        found[name] = [s[1], repo, tree, what, cpu, max(0, private), script]
    for p in found.values():
        # Work in a folder outside any repository (a build in /tmp) belongs to whoever started it.
        q, hops = p, 0
        while not q[1] and q[3] != 'vscode' and q[0] in found and hops < 30:
            q, hops = found[q[0]], hops + 1
        repo, tree = q[1], q[2]
        if p[6] and repo:
            tasks.add((repo, tree, p[6]))
        g = groups.setdefault((repo, tree, p[3]), [0, 0.0, 0])
        g[0] += 1
        g[1] += p[4]
        g[2] += p[5]
    info, before = seen, current
    out('S', '%.4f' % ((busy - busy_before) / HZ / span), mem['MemTotal'],
        mem['MemTotal'] - mem['MemAvailable'], mem['MemAvailable'] - mem['MemFree'])
    busy_before = busy
    for (repo, tree, what), (n, cpu, m) in groups.items():
        out('P', repo, tree, what, n, '%.4f' % cpu, m)
    for t in sorted(tasks):
        out('T', *t)
    out('E')
    if now - codex_at > 60:
        codex_at = now
        codex_limits()
    quiet = quiet + span if user < 0.02 else 0.0
    if quiet >= IDLE_EXIT:
        out('Z')
        flush()
        os._exit(0)
    flush()
