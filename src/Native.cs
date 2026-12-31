// Win32 declarations and a tiny COM caller. No third-party libraries are used.
using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Security;

namespace ImageCanvas
{
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEX
    {
        public int cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string lpszMenuName, lpszClassName; public IntPtr hIconSm;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct WINDOWPLACEMENT { public int length, flags, showCmd; public POINT min, max; public RECT normal; }
    [StructLayout(LayoutKind.Sequential)]
    struct MONITORINFO { public int cbSize; public RECT monitor, work; public uint flags; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct OPENFILENAME
    {
        public int lStructSize; public IntPtr hwndOwner, hInstance; public string lpstrFilter; public IntPtr lpstrCustomFilter;
        public int nMaxCustFilter, nFilterIndex; public IntPtr lpstrFile; public int nMaxFile; public IntPtr lpstrFileTitle;
        public int nMaxFileTitle; public string lpstrInitialDir, lpstrTitle; public int Flags; public short nFileOffset, nFileExtension;
        public string lpstrDefExt; public IntPtr lCustData, lpfnHook; public string lpTemplateName; public IntPtr pvReserved;
        public int dwReserved, FlagsEx;
    }

    delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [SuppressUnmanagedCodeSecurity]
    static unsafe class Win
    {
        public const uint WM_DESTROY = 0x2, WM_SIZE = 0x5, WM_PAINT = 0xF, WM_CLOSE = 0x10, WM_QUIT = 0x12, WM_ERASEBKGND = 0x14,
            WM_SETCURSOR = 0x20, WM_KEYDOWN = 0x100, WM_TIMER = 0x113, WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202,
            WM_LBUTTONDBLCLK = 0x203, WM_RBUTTONDOWN = 0x204, WM_RBUTTONUP = 0x205, WM_MBUTTONDOWN = 0x207, WM_MBUTTONUP = 0x208,
            WM_MOUSEWHEEL = 0x20A, WM_MOUSEHWHEEL = 0x20E, WM_CAPTURECHANGED = 0x215, WM_ENTERSIZEMOVE = 0x231, WM_EXITSIZEMOVE = 0x232,
            WM_MOUSELEAVE = 0x2A3, WM_DPICHANGED = 0x2E0, WM_APP_LOADED = 0x8001, WM_APP_ADD = 0x8002;

        [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern ushort RegisterClassExW(ref WNDCLASSEX c);
        [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr p);
        [DllImport("user32")] public static extern IntPtr DefWindowProcW(IntPtr h, uint m, IntPtr w, IntPtr l);
        [DllImport("user32")] public static extern bool PeekMessageW(out MSG m, IntPtr h, uint a, uint b, uint remove);
        [DllImport("user32")] public static extern bool TranslateMessage(ref MSG m);
        [DllImport("user32")] public static extern IntPtr DispatchMessageW(ref MSG m);
        [DllImport("user32")] public static extern uint MsgWaitForMultipleObjectsEx(uint n, IntPtr handles, uint ms, uint mask, uint flags);
        [DllImport("user32")] public static extern void PostQuitMessage(int code);
        [DllImport("user32")] public static extern bool PostMessageW(IntPtr h, uint m, IntPtr w, IntPtr l);
        [DllImport("user32")] public static extern bool DestroyWindow(IntPtr h);
        [DllImport("user32")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32")] public static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32")] public static extern bool ScreenToClient(IntPtr h, ref POINT p);
        [DllImport("user32")] public static extern bool ClientToScreen(IntPtr h, ref POINT p);
        [DllImport("user32")] public static extern IntPtr SetCapture(IntPtr h);
        [DllImport("user32")] public static extern bool ReleaseCapture();
        [DllImport("user32")] public static extern IntPtr LoadCursorW(IntPtr inst, IntPtr id);
        [DllImport("user32")] public static extern IntPtr LoadIconW(IntPtr inst, IntPtr id);
        [DllImport("user32")] public static extern IntPtr SetCursor(IntPtr c);
        [DllImport("user32")] public static extern short GetKeyState(int vk);
        [DllImport("user32")] public static extern IntPtr SetTimer(IntPtr h, IntPtr id, uint ms, IntPtr proc);
        [DllImport("user32")] public static extern bool KillTimer(IntPtr h, IntPtr id);
        [DllImport("user32")] public static extern uint GetDpiForWindow(IntPtr h);
        [DllImport("user32")] public static extern uint GetDpiForSystem();
        [DllImport("user32")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
        [DllImport("user32", CharSet = CharSet.Unicode)] public static extern bool SetWindowTextW(IntPtr h, string s);
        [DllImport("user32")] public static extern IntPtr GetWindowLongPtrW(IntPtr h, int i);
        [DllImport("user32")] public static extern IntPtr SetWindowLongPtrW(IntPtr h, int i, IntPtr v);
        [DllImport("user32")] public static extern bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT p);
        [DllImport("user32")] public static extern bool SetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT p);
        [DllImport("user32")] public static extern IntPtr MonitorFromWindow(IntPtr h, uint f);
        [DllImport("user32")] public static extern bool GetMonitorInfoW(IntPtr m, ref MONITORINFO i);
        [DllImport("user32")] public static extern IntPtr CreatePopupMenu();
        [DllImport("user32", CharSet = CharSet.Unicode)] public static extern bool AppendMenuW(IntPtr m, uint f, IntPtr id, string s);
        [DllImport("user32")] public static extern int TrackPopupMenuEx(IntPtr m, uint f, int x, int y, IntPtr h, IntPtr p);
        [DllImport("user32")] public static extern bool DestroyMenu(IntPtr m);
        [DllImport("user32", CharSet = CharSet.Unicode)] public static extern int MessageBoxW(IntPtr h, string t, string c, uint f);
        [DllImport("user32")] public static extern bool OpenClipboard(IntPtr h);
        [DllImport("user32")] public static extern bool CloseClipboard();
        [DllImport("user32")] public static extern IntPtr GetClipboardData(uint f);
        [DllImport("user32")] public static extern bool TrackMouseEvent(int* tme);
        [DllImport("user32")] static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32")] public static extern IntPtr CreateSolidBrush(int bgr);
        [DllImport("gdi32")] static extern int GetDeviceCaps(IntPtr dc, int i);
        public static double RefreshInterval()
        {
            IntPtr dc = GetDC(IntPtr.Zero); int hz = GetDeviceCaps(dc, 116); ReleaseDC(IntPtr.Zero, dc);
            return 1.0 / (hz >= 30 && hz <= 1000 ? hz : 60);
        }
        [DllImport("kernel32")] public static extern IntPtr GetModuleHandleW(IntPtr n);
        [DllImport("kernel32")] public static extern uint WaitForSingleObjectEx(IntPtr h, uint ms, bool alertable);
        [DllImport("kernel32")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32")] public static extern void RtlMoveMemory(void* d, void* s, IntPtr n);
        [DllImport("shell32", CharSet = CharSet.Unicode)] public static extern uint DragQueryFileW(IntPtr h, uint i, char* buf, uint n);
        [DllImport("shlwapi", CharSet = CharSet.Unicode)] public static extern int StrCmpLogicalW(string a, string b);
        [DllImport("comdlg32", CharSet = CharSet.Unicode)] public static extern bool GetOpenFileNameW(ref OPENFILENAME o);
        [DllImport("dwmapi")] public static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int cb);
        [DllImport("ole32")] public static extern int OleInitialize(IntPtr r);
        [DllImport("ole32")] public static extern int CoCreateInstance(Guid* clsid, void* outer, uint ctx, Guid* iid, void** o);
        [DllImport("ole32")] public static extern int RegisterDragDrop(IntPtr h, IDropTarget t);
        [DllImport("ole32")] public static extern int RevokeDragDrop(IntPtr h);
        [DllImport("ole32")] public static extern void ReleaseStgMedium(ref System.Runtime.InteropServices.ComTypes.STGMEDIUM m);
        [DllImport("d3d11")]
        public static extern int D3D11CreateDevice(void* adapter, int type, IntPtr sw, uint flags, int* levels, uint n, uint sdk, void** dev, int* level, void** ctx);
        [DllImport("d3dcompiler_47", CharSet = CharSet.Ansi)]
        public static extern int D3DCompile(byte* src, IntPtr len, string name, void* defs, void* inc, string entry, string target, uint f1, uint f2, void** code, void** err);

        public static bool Key(int vk) { return (GetKeyState(vk) & 0x8000) != 0; }

        public static string[] ReadHDrop(IntPtr hdrop)
        {
            uint n = DragQueryFileW(hdrop, 0xFFFFFFFF, null, 0);
            string[] r = new string[n];
            for (uint i = 0; i < n; i++)
            {
                uint len = DragQueryFileW(hdrop, i, null, 0);
                char[] buf = new char[len + 1];
                fixed (char* p = buf) DragQueryFileW(hdrop, i, p, len + 1);
                r[i] = new string(buf, 0, (int)len);
            }
            return r;
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct POINTL { public int x, y; }

    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDropTarget
    {
        [PreserveSig] int DragEnter([In, MarshalAs(UnmanagedType.Interface)] System.Runtime.InteropServices.ComTypes.IDataObject data, uint keys, POINTL pt, ref uint effect);
        [PreserveSig] int DragOver(uint keys, POINTL pt, ref uint effect);
        [PreserveSig] int DragLeave();
        [PreserveSig] int Drop([In, MarshalAs(UnmanagedType.Interface)] System.Runtime.InteropServices.ComTypes.IDataObject data, uint keys, POINTL pt, ref uint effect);
    }

    // Calls COM methods straight through the vtable with no runtime wrappers, so objects can be used from any
    // thread and a call costs a few nanoseconds. x64 only: every integer/pointer argument is one 8-byte slot.
    static unsafe class Com
    {
        delegate long F0(void* o, int slot);
        delegate long F1(void* o, int slot, void* a);
        delegate long F2(void* o, int slot, void* a, void* b);
        delegate long F3(void* o, int slot, void* a, void* b, void* c);
        delegate long F4(void* o, int slot, void* a, void* b, void* c, void* d);
        delegate long F5(void* o, int slot, void* a, void* b, void* c, void* d, void* e);
        delegate long F6(void* o, int slot, void* a, void* b, void* c, void* d, void* e, void* f);
        delegate long F7(void* o, int slot, void* a, void* b, void* c, void* d, void* e, void* f, void* g);
        static readonly F0 f0 = (F0)Make(typeof(F0)); static readonly F1 f1 = (F1)Make(typeof(F1));
        static readonly F2 f2 = (F2)Make(typeof(F2)); static readonly F3 f3 = (F3)Make(typeof(F3));
        static readonly F4 f4 = (F4)Make(typeof(F4)); static readonly F5 f5 = (F5)Make(typeof(F5));
        static readonly F6 f6 = (F6)Make(typeof(F6)); static readonly F7 f7 = (F7)Make(typeof(F7));

        static Delegate Make(Type t)
        {
            ParameterInfo[] ps = t.GetMethod("Invoke").GetParameters();
            Type[] all = new Type[ps.Length], native = new Type[ps.Length - 1];
            for (int i = 0; i < ps.Length; i++) all[i] = ps[i].ParameterType;
            for (int i = 0; i < native.Length; i++) native[i] = typeof(void*);
            DynamicMethod dm = new DynamicMethod("ComCall", typeof(long), all, typeof(Com).Module, true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            for (int i = 2; i < ps.Length; i++) il.Emit(OpCodes.Ldarg, (short)i);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldind_I);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4_8); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Conv_I); il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldind_I);
            il.EmitCalli(OpCodes.Calli, CallingConvention.StdCall, typeof(long), native);
            il.Emit(OpCodes.Ret);
            return dm.CreateDelegate(t);
        }

        public static long Call(void* o, int s) { return f0(o, s); }
        public static long Call(void* o, int s, void* a) { return f1(o, s, a); }
        public static long Call(void* o, int s, void* a, void* b) { return f2(o, s, a, b); }
        public static long Call(void* o, int s, void* a, void* b, void* c) { return f3(o, s, a, b, c); }
        public static long Call(void* o, int s, void* a, void* b, void* c, void* d) { return f4(o, s, a, b, c, d); }
        public static long Call(void* o, int s, void* a, void* b, void* c, void* d, void* e) { return f5(o, s, a, b, c, d, e); }
        public static long Call(void* o, int s, void* a, void* b, void* c, void* d, void* e, void* f) { return f6(o, s, a, b, c, d, e, f); }
        public static long Call(void* o, int s, void* a, void* b, void* c, void* d, void* e, void* f, void* g) { return f7(o, s, a, b, c, d, e, f, g); }

        public static bool Ok(long hr) { return (int)hr >= 0; }
        public static void Check(long hr, string what)
        {
            if ((int)hr < 0) throw new Exception(what + " failed (0x" + ((int)hr).ToString("X8") + ")");
        }
        public static void* Query(void* o, Guid iid)
        {
            void* r = null;
            return Ok(f2(o, 0, &iid, &r)) ? r : null;
        }
        public static void AddRef(void* o) { f0(o, 1); }
        public static void Release(void* o) { if (o != null) f0(o, 2); }
        public static void Release(ref void* o) { if (o != null) { f0(o, 2); o = null; } }
    }
}
