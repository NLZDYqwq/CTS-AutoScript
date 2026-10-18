import json, sys, time, ctypes
PROBE = r'C:\Users\NLZDY\AppData\Roaming\CtsStudio\ui-probe.json'
u32 = ctypes.windll.user32
SW_MINIMIZE, SW_RESTORE = 6, 9

def title(h):
    if not h: return ''
    n = u32.GetWindowTextLengthW(h)
    b = ctypes.create_unicode_buffer(n + 1)
    u32.GetWindowTextW(h, b, n + 1)
    return b.value

def focus_host():
    g = u32.FindWindowW(None, 'Cell to Singularity')
    if g and u32.IsWindowVisible(g):
        u32.ShowWindow(g, SW_MINIMIZE); time.sleep(0.4)
    h = u32.FindWindowW(None, 'CTS Studio')
    if h:
        u32.ShowWindow(h, SW_RESTORE)
        u32.SetForegroundWindow(h); u32.BringWindowToTop(h)
        time.sleep(0.4)
    print('foreground =', title(u32.GetForegroundWindow()), '| host =', title(h))
    return h

def load():
    with open(PROBE, encoding='utf-8') as f: return json.load(f)

def find(key):
    for e in load().get('elements', []):
        if e.get('key') == key: return e
    return None

def click(key, wait=1.0):
    e = find(key)
    if not e: print('MISSING', key); return False
    x, y = int(round(e['cx'])), int(round(e['cy']))
    u32.SetCursorPos(x, y); time.sleep(0.25)
    u32.mouse_event(2, 0, 0, 0, 0); time.sleep(0.06); u32.mouse_event(4, 0, 0, 0, 0)
    time.sleep(wait)
    return True

if __name__ == '__main__':
    if sys.argv[1] == 'list':
        d = load(); print('view:', d.get('view'), d.get('reason'))
        for e in d.get('elements', []):
            print(e['key'], '|', (e.get('text') or '')[:26], '| checked=', e.get('checked'))
    elif sys.argv[1] == 'state':
        d = load(); print('probe mtime view =', d.get('view'), d.get('reason'))
        for e in d.get('elements', []):
            if e['key'] in ('#boostFillToggle', '#autoBoostMode3', '#boostStateText', '#lastAutoAction', '#darwinNow'):
                print(e['key'], '|', e.get('text'), '| checked=', e.get('checked'))
        print('foreground =', title(u32.GetForegroundWindow()))
    else:
        focus_host()
        for k in sys.argv[1:]:
            print('click', k, click(k))
            st = find(k)
            print('  after:', k, 'checked=', (st or {}).get('checked'))
