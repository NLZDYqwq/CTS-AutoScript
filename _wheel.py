import sys, time, ctypes, json
u32 = ctypes.windll.user32
PROBE = r'C:\Users\NLZDY\AppData\Roaming\CtsStudio\ui-probe.json'
MOUSEEVENTF_WHEEL = 0x0800

def wheel(notches, x=900, y=400):
    u32.SetCursorPos(x, y); time.sleep(0.2)
    for _ in range(notches):
        u32.mouse_event(MOUSEEVENTF_WHEEL, 0, 0, 120, 0); time.sleep(0.05)
    time.sleep(0.4)

if __name__ == '__main__':
    n = int(sys.argv[1]) if len(sys.argv) > 1 else 15
    wheel(abs(n), 900, 400)
    print('wheel', 'up' if n > 0 else 'down', abs(n))
