using System.Drawing;
using System.Runtime.InteropServices;

namespace UsbDisplay;

public enum InputMode { Touch, Mouse, Off }

/// <summary>Đưa cảm ứng / chuột từ thiết bị vào Windows trên đúng màn hình đang stream.</summary>
public sealed class InputInjector
{
    public volatile InputMode Mode = InputMode.Touch;
    Rectangle _target;
    public Action<string> Log;

    public InputInjector(Rectangle target) => _target = target;
    public void SetTarget(Rectangle r) => _target = r;
    public Rectangle Target => _target;

    Point Map(float nx, float ny)
    {
        var r = _target;
        int x = r.Left + (int)Math.Round(Math.Clamp(nx, 0f, 1f) * (r.Width - 1));
        int y = r.Top + (int)Math.Round(Math.Clamp(ny, 0f, 1f) * (r.Height - 1));
        return new Point(x, y);
    }

    // ===================== Touch injection =====================

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct POINTER_INFO
    {
        public int pointerType;
        public uint pointerId;
        public uint frameId;
        public uint pointerFlags;
        public IntPtr sourceDevice;
        public IntPtr hwndTarget;
        public POINT ptPixelLocation;
        public POINT ptHimetricLocation;
        public POINT ptPixelLocationRaw;
        public POINT ptHimetricLocationRaw;
        public uint dwTime;
        public uint historyCount;
        public int InputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct POINTER_TOUCH_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint touchFlags;
        public uint touchMask;
        public RECT rcContact;
        public RECT rcContactRaw;
        public uint orientation;
        public uint pressure;
    }

    [DllImport("user32.dll", SetLastError = true)] static extern bool InitializeTouchInjection(uint maxCount, uint dwMode);
    [DllImport("user32.dll", SetLastError = true)] static extern bool InjectTouchInput(uint count, [In] POINTER_TOUCH_INFO[] contacts);

    // API "synthetic pointer" (Windows 10 1809+). Khác với InjectTouchInput (chỉ nhận điểm nằm trên màn hình
    // vật lý – trả lỗi 87 trên màn hình ảo IddCx), API này chấp nhận mọi màn hình, kể cả Virtual Display Driver.
    [StructLayout(LayoutKind.Sequential)]
    struct POINTER_TYPE_INFO { public int type; public POINTER_TOUCH_INFO touchInfo; }

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr CreateSyntheticPointerDevice(int pointerType, uint maxCount, int mode);
    [DllImport("user32.dll", SetLastError = true)] static extern bool InjectSyntheticPointerInput(IntPtr device, [In] POINTER_TYPE_INFO[] info, uint count);

    IntPtr _synthDevice;

    bool Inject(POINTER_TOUCH_INFO[] contacts, out int error)
    {
        error = 0;
        if (_synthDevice != IntPtr.Zero)
        {
            // InjectSyntheticPointerInput nhận toạ độ tính từ góc trên-trái của toàn bộ desktop ảo
            // (SM_XVIRTUALSCREEN/SM_YVIRTUALSCREEN), không phải từ màn hình chính như InjectTouchInput.
            // Khi có màn hình nằm bên trái/phía trên màn hình chính (toạ độ âm) mà không bù thì cảm ứng bị lệch.
            int ox = GetSystemMetrics(76), oy = GetSystemMetrics(77);
            var arr = new POINTER_TYPE_INFO[contacts.Length];
            for (int i = 0; i < arr.Length; i++)
            {
                var c = contacts[i];
                c.pointerInfo.ptPixelLocation.x -= ox;
                c.pointerInfo.ptPixelLocation.y -= oy;
                c.rcContact.left -= ox; c.rcContact.right -= ox;
                c.rcContact.top -= oy; c.rcContact.bottom -= oy;
                arr[i] = new POINTER_TYPE_INFO { type = PT_TOUCH, touchInfo = c };
            }
            if (InjectSyntheticPointerInput(_synthDevice, arr, (uint)arr.Length)) return true;
        }
        else if (InjectTouchInput((uint)contacts.Length, contacts)) return true;
        error = Marshal.GetLastWin32Error();
        return false;
    }

    const int PT_TOUCH = 2;
    const uint INRANGE = 0x2, INCONTACT = 0x4, CANCELED = 0x8000;
    const uint DOWN = 0x10000, UPDATE = 0x20000, UP = 0x40000;
    const uint TOUCH_MASK_CONTACTAREA = 1, TOUCH_MASK_PRESSURE = 4;
    const int MAX_CONTACTS = 10;

    bool _touchInit, _touchFailed;
    readonly Dictionary<int, int> _idToSlot = new();
    readonly Dictionary<int, Point> _lastPos = new();
    bool _loggedTouchErr;
    int _touchErrors, _touchOk;
    public int TouchOk => _touchOk;
    public int TouchErrors => _touchErrors;

    // Android MotionEvent action codes
    const int A_DOWN = 0, A_UP = 1, A_MOVE = 2, A_CANCEL = 3, A_POINTER_DOWN = 5, A_POINTER_UP = 6;

    public struct TouchPointer { public int Id; public float X, Y, Pressure; }

    // Trạng thái giả lập chuột bằng 1 ngón
    bool _mouseDragging;
    int _mouseButtons;

    public int TouchEvents, MouseEvents;

    public void OnTouch(int action, int actionId, TouchPointer[] pts)
    {
        TouchEvents++;
        if (Mode == InputMode.Off) return;
        if (Mode == InputMode.Mouse || _touchFailed)
        {
            TouchAsMouse(action, actionId, pts);
            return;
        }
        if (!_touchInit)
        {
            _touchInit = true;
            try { _synthDevice = CreateSyntheticPointerDevice(PT_TOUCH, MAX_CONTACTS, 1 /* POINTER_FEEDBACK_DEFAULT */); }
            catch (EntryPointNotFoundException) { _synthDevice = IntPtr.Zero; }
            if (_synthDevice != IntPtr.Zero)
                Log?.Invoke("Cảm ứng: dùng Synthetic Pointer API (hỗ trợ màn hình ảo).");
            else if (!InitializeTouchInjection(MAX_CONTACTS, 1 /* TOUCH_FEEDBACK_DEFAULT */))
            {
                _touchFailed = true;
                Log?.Invoke($"Không khởi tạo được touch injection (lỗi {Marshal.GetLastWin32Error()}), chuyển sang chế độ chuột.");
                TouchAsMouse(action, actionId, pts);
                return;
            }
        }

        var list = new List<POINTER_TOUCH_INFO>(pts.Length);
        var toFree = new List<int>();
        foreach (var p in pts)
        {
            bool isAction = p.Id == actionId;
            uint flags;
            var pos = Map(p.X, p.Y);
            if ((action == A_DOWN || action == A_POINTER_DOWN) && isAction)
            {
                if (_idToSlot.ContainsKey(p.Id)) flags = UPDATE | INRANGE | INCONTACT;
                else
                {
                    int slot = AllocSlot();
                    if (slot < 0) continue;
                    _idToSlot[p.Id] = slot;
                    flags = DOWN | INRANGE | INCONTACT;
                }
            }
            else if (action == A_CANCEL)
            {
                if (!_idToSlot.ContainsKey(p.Id)) continue;
                flags = UP | CANCELED;
                pos = _lastPos.GetValueOrDefault(p.Id, pos);
                toFree.Add(p.Id);
            }
            else if ((action == A_UP || action == A_POINTER_UP) && isAction)
            {
                if (!_idToSlot.ContainsKey(p.Id)) continue;
                flags = UP;
                toFree.Add(p.Id);
            }
            else
            {
                if (!_idToSlot.ContainsKey(p.Id))
                {
                    int slot = AllocSlot();
                    if (slot < 0) continue;
                    _idToSlot[p.Id] = slot;
                    flags = DOWN | INRANGE | INCONTACT;
                }
                else flags = UPDATE | INRANGE | INCONTACT;
            }
            _lastPos[p.Id] = pos;
            var c = new POINTER_TOUCH_INFO();
            c.pointerInfo.pointerType = PT_TOUCH;
            c.pointerInfo.pointerId = (uint)_idToSlot[p.Id];
            c.pointerInfo.pointerFlags = flags;
            c.pointerInfo.ptPixelLocation = new POINT { x = pos.X, y = pos.Y };
            c.touchMask = TOUCH_MASK_CONTACTAREA | TOUCH_MASK_PRESSURE;
            c.rcContact = new RECT { left = pos.X - 2, top = pos.Y - 2, right = pos.X + 2, bottom = pos.Y + 2 };
            c.pressure = (uint)Math.Clamp(p.Pressure * 1024f, 1f, 1024f);
            list.Add(c);
        }
        if (list.Count > 0 && !Inject(list.ToArray(), out int err))
        {
            _touchErrors++;
            if (!_loggedTouchErr)
            {
                _loggedTouchErr = true;
                Log?.Invoke($"Inject cảm ứng lỗi {err}");
            }
            // Lỗi liên tục ngay từ đầu => cảm ứng giả lập không dùng được trên màn hình này: chuyển sang chuột
            if (_touchErrors >= 3 && _touchOk == 0)
            {
                _touchFailed = true;
                Log?.Invoke("Cảm ứng giả lập bị Windows từ chối trên màn hình này – tự chuyển sang giả lập chuột.");
            }
        }
        else if (list.Count > 0) _touchOk++;
        foreach (var id in toFree) { _idToSlot.Remove(id); _lastPos.Remove(id); }
        if (action == A_UP || action == A_CANCEL) { _idToSlot.Clear(); _lastPos.Clear(); }
    }

    int AllocSlot()
    {
        for (int s = 0; s < MAX_CONTACTS; s++)
            if (!_idToSlot.ContainsValue(s)) return s;
        return -1;
    }

    void TouchAsMouse(int action, int actionId, TouchPointer[] pts)
    {
        // chỉ ngón đầu tiên điều khiển chuột
        var p = pts.FirstOrDefault(x => x.Id == 0);
        if (pts.Length == 0) return;
        if (pts.All(x => x.Id != 0)) p = pts[0];
        var pos = Map(p.X, p.Y);
        switch (action)
        {
            case A_DOWN:
                MouseMove(pos);
                SendMouse(MOUSEEVENTF_LEFTDOWN);
                _mouseDragging = true;
                break;
            case A_MOVE:
                if (_mouseDragging) MouseMove(pos);
                break;
            case A_UP:
            case A_CANCEL:
                if (_mouseDragging) { MouseMove(pos); SendMouse(MOUSEEVENTF_LEFTUP); }
                _mouseDragging = false;
                break;
        }
    }

    // ===================== Mouse (SendInput) =====================

    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    struct INPUT { public uint type; public MOUSEINPUT mi; }

    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);

    const uint MOUSEEVENTF_MOVE = 0x1, MOUSEEVENTF_LEFTDOWN = 0x2, MOUSEEVENTF_LEFTUP = 0x4,
        MOUSEEVENTF_RIGHTDOWN = 0x8, MOUSEEVENTF_RIGHTUP = 0x10, MOUSEEVENTF_MIDDLEDOWN = 0x20, MOUSEEVENTF_MIDDLEUP = 0x40,
        MOUSEEVENTF_WHEEL = 0x800, MOUSEEVENTF_HWHEEL = 0x1000, MOUSEEVENTF_VIRTUALDESK = 0x4000, MOUSEEVENTF_ABSOLUTE = 0x8000;

    static void SendMouse(uint flags, int data = 0)
    {
        var inp = new INPUT { type = 0, mi = new MOUSEINPUT { dwFlags = flags, mouseData = (uint)data } };
        SendInput(1, new[] { inp }, Marshal.SizeOf<INPUT>());
    }

    static void MouseMove(Point p)
    {
        int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77), vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
        int ax = (int)((p.X - vx) * 65535L / Math.Max(vw - 1, 1));
        int ay = (int)((p.Y - vy) * 65535L / Math.Max(vh - 1, 1));
        var inp = new INPUT
        {
            type = 0,
            mi = new MOUSEINPUT { dx = ax, dy = ay, dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK }
        };
        SendInput(1, new[] { inp }, Marshal.SizeOf<INPUT>());
    }

    /// <summary>Chuột vật lý cắm vào máy tính bảng / điện thoại.</summary>
    public void OnMouse(int kind, float x, float y, int buttons, float vscroll, float hscroll)
    {
        MouseEvents++;
        if (Mode == InputMode.Off) return;
        var pos = Map(x, y);
        MouseMove(pos);
        if (kind == 1)
        {
            if (vscroll != 0) SendMouse(MOUSEEVENTF_WHEEL, (int)Math.Round(vscroll * 120));
            if (hscroll != 0) SendMouse(MOUSEEVENTF_HWHEEL, (int)Math.Round(hscroll * 120));
            return;
        }
        int changed = buttons ^ _mouseButtons;
        if ((changed & 1) != 0) SendMouse((buttons & 1) != 0 ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP);
        if ((changed & 2) != 0) SendMouse((buttons & 2) != 0 ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP);
        if ((changed & 4) != 0) SendMouse((buttons & 4) != 0 ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP);
        _mouseButtons = buttons;
    }
}
