// Poolians Assistant (PoolOverlay)
// Copyright (C) 2026 bytedot (bztg.org)
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with this program. If not, see <https://www.gnu.org/licenses/>.
//
// Disclaimer: For educational, research, and offline practice purposes only.
// Use at your own risk; see README.md / README_EN.md for the full disclaimer.
//
// Pool 2D - Poolians 台球轨迹辅助线 v4.1.0（外部叠加层）
// v4.1.0（2026-12-23）：适配 2026-12-23 游戏更新——球桌模块改为从内存加载（不在模块列表里）、指针列表改用地址派生密钥、
//                     数据位置前移、物理步进被内联进帧更新函数（改为只执行代码副本里的那一块）。
// v4.0.0（2026-12-15）：选球击球模式——选定目标球后自动搜索最佳进球路线，按快捷键自动出杆（见 AutoShot.cs；仅限单人练习桌）。
// v3（2026-12-01）：适配 2026-11-30 游戏更新（不再依赖类名/固定偏移）、按新版出杆代码重写击球模型（抬杆/避障抬杆）、
//                   拉杆时按实际力度预测、只在球桌画面可见时绘制。
// - 只用 ReadProcessMemory 读取游戏，不注入、不写入游戏进程，也不修改任何游戏文件。
// - 物理预测：把游戏进程中已解密的 game.dll 代码“只读复制”到本程序(32 位)的同一地址，
//   在本进程内调用游戏自己的定点数物理步进函数，对当前球局做逐步模拟（与游戏结果逐位一致）。
// - 击球模型（逆向自游戏的出杆/命令构建代码）：方向=球杆朝向，杆角=CCueMove3D+0x58（避障后的实际杆角），
//   加塞=击球点偏移 CCueMove3D+0x1C..0x24，避障抬高=CCueMove3D+0x8C；
//   力度：拉杆出杆方式下由拉杆距离决定（拉杆时实时读取），否则用预览力度（推杆速度在出杆前无法得知）。
// 编译：build.bat（Windows 自带 .NET Framework 4 csc.exe，x86）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PoolOverlay
{
    // ------------------------------------------------------------------
    // 回退用的近似几何（原生物理不可用时使用）
    // ------------------------------------------------------------------
    static class Cfg
    {
        public const double NoseX = 0.5280, NoseZ = 1.0698;
        public const double CornerOpenZ = 1.012, SideOpenZ = 0.062, CornerOpenX = 0.470;
        public const double CushionRatio = 0.72;
        public const double DefaultRadius = 0.0323;
        public static readonly double[,] Pockets = {
            { 0.528, -1.07, 0.05 }, { 0.528, 1.07, 0.05 }, { -0.528, -1.07, 0.05 }, { -0.528, 1.07, 0.05 },
            { 0.566, 0.0, 0.05 }, { -0.566, 0.0, 0.05 } };
        public const double Q = 524288.0;   // 游戏定点数 Q19
    }

    struct V2
    {
        public double X, Z;
        public V2(double x, double z) { X = x; Z = z; }
        public static V2 operator +(V2 a, V2 b) { return new V2(a.X + b.X, a.Z + b.Z); }
        public static V2 operator -(V2 a, V2 b) { return new V2(a.X - b.X, a.Z - b.Z); }
        public static V2 operator *(V2 a, double s) { return new V2(a.X * s, a.Z * s); }
        public double Dot(V2 b) { return X * b.X + Z * b.Z; }
        public double Len { get { return Math.Sqrt(X * X + Z * Z); } }
        public V2 Norm() { double l = Len; return l > 1e-12 ? new V2(X / l, Z / l) : new V2(0, 0); }
    }

    // ------------------------------------------------------------------
    // Win32
    // ------------------------------------------------------------------
    static class Native
    {
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] public static extern bool GetExitCodeProcess(IntPtr h, out uint code);
        [DllImport("kernel32.dll")] public static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, int size, out int read);
        [DllImport("kernel32.dll")] public static extern int VirtualQueryEx(IntPtr h, IntPtr addr, out MBI mbi, int len);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr VirtualAlloc(IntPtr addr, UIntPtr size, uint type, uint protect);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool VirtualFree(IntPtr addr, UIntPtr size, uint type);
        [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] public static extern bool FlushInstructionCache(IntPtr proc, IntPtr addr, UIntPtr size);
        [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")] public static extern void MoveMemory(IntPtr dst, IntPtr src, UIntPtr n);
        [StructLayout(LayoutKind.Sequential)]
        public struct MBI { public IntPtr BaseAddress, AllocationBase; public uint AllocationProtect; public IntPtr RegionSize; public uint State, Protect, Type; }

        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr h, ref POINT p);
        public delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr l);
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int W, H; public SIZE(int w, int h) { W = w; H = h; } }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] public struct BLEND { public byte Op, Flags, Alpha, Format; }
        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPels, biYPels, biClrUsed, biClrImportant; }
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr sec, uint off);
        [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref POINT ptDst, ref SIZE size, IntPtr src, ref POINT ptSrc, int key, ref BLEND blend, int flags);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int idx);
        [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int idx, int v);
        [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public int dx, dy; public uint data, flags, time; public IntPtr extra; }
        [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint n, ref INPUT i, int size);
        public delegate IntPtr HookProc(int code, IntPtr wp, IntPtr lp);
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, HookProc p, IntPtr mod, uint tid);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr wp, IntPtr lp);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string n);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] public static extern IntPtr GetProcAddress(IntPtr h, string n);
        [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint ms);
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("shcore.dll")] public static extern int SetProcessDpiAwareness(int v);
    }

    // ------------------------------------------------------------------
    // 进程内存读取（只读）
    // ------------------------------------------------------------------
    class Mem : IDisposable
    {
        public readonly int Pid;
        IntPtr h;
        readonly byte[] b4 = new byte[4], b16 = new byte[16], b64 = new byte[64];
        readonly object rlock = new object();
        public Mem(int pid)
        {
            Pid = pid;
            h = Native.OpenProcess(0x0410, false, pid);
            if (h == IntPtr.Zero) throw new Exception("OpenProcess failed: " + Marshal.GetLastWin32Error());
        }
        public bool Alive { get { uint c; return Native.GetExitCodeProcess(h, out c) && c == 259; } }
        static IntPtr P(uint a) { return new IntPtr(unchecked((int)a)); }
        public bool Read(uint addr, byte[] buf, int size)
        {
            int n;
            return addr >= 0x10000 && Native.ReadProcessMemory(h, P(addr), buf, size, out n) && n == size;
        }
        public byte[] Bytes(uint addr, int size) { var b = new byte[size]; return Read(addr, b, size) ? b : null; }
        public uint U32(uint a) { lock (rlock) return Read(a, b4, 4) ? BitConverter.ToUInt32(b4, 0) : 0; }
        public int I32(uint a) { lock (rlock) return Read(a, b4, 4) ? BitConverter.ToInt32(b4, 0) : 0; }
        public float F32(uint a) { lock (rlock) return Read(a, b4, 4) ? BitConverter.ToSingle(b4, 0) : float.NaN; }
        public byte U8(uint a) { lock (rlock) return Read(a, b4, 1) ? b4[0] : (byte)0; }
        public bool Vec3(uint a, out double x, out double y, out double z)
        {
            lock (rlock)
            {
                x = y = z = 0;
                if (!Read(a, b16, 12)) return false;
                x = BitConverter.ToSingle(b16, 0); y = BitConverter.ToSingle(b16, 4); z = BitConverter.ToSingle(b16, 8);
                return !(double.IsNaN(x) || double.IsNaN(y) || double.IsNaN(z));
            }
        }
        public bool Quat(uint a, out double w, out double x, out double y, out double z)
        {
            lock (rlock)
            {
                w = x = y = z = 0;
                if (!Read(a, b16, 16)) return false;
                w = BitConverter.ToSingle(b16, 0); x = BitConverter.ToSingle(b16, 4); y = BitConverter.ToSingle(b16, 8); z = BitConverter.ToSingle(b16, 12);
                return true;
            }
        }
        public double[] Mat4(uint a)
        {
            lock (rlock)
            {
                if (!Read(a, b64, 64)) return null;
                var m = new double[16];
                for (int i = 0; i < 16; i++) m[i] = BitConverter.ToSingle(b64, i * 4);
                return m;
            }
        }
        public byte[] ReadImage(uint baseAddr, int size)
        {
            var img = new byte[size];
            var chunk = new byte[0x10000];
            var page = new byte[0x1000];
            for (int off = 0; off < size; off += 0x10000)
            {
                int n = Math.Min(0x10000, size - off);
                if (Read(baseAddr + (uint)off, chunk, n)) { Buffer.BlockCopy(chunk, 0, img, off, n); continue; }
                for (int po = 0; po < n; po += 0x1000)
                {
                    int pn = Math.Min(0x1000, n - po);
                    if (Read(baseAddr + (uint)(off + po), page, pn)) Buffer.BlockCopy(page, 0, img, off + po, pn);
                }
            }
            return img;
        }
        // 私有内存里带 PE 头的映像：base, SizeOfImage, 导出目录 RVA。
        // 2026-12-23 起游戏把球桌模块直接从内存加载，它不再出现在系统的模块列表里。
        public List<uint[]> PrivateImages()
        {
            var res = new List<uint[]>(); var hdr = new byte[0x400];
            ulong addr = 0x10000; int mbiSize = Marshal.SizeOf(typeof(Native.MBI));
            while (addr < 0xFFFF0000UL)
            {
                Native.MBI mbi;
                if (Native.VirtualQueryEx(h, P((uint)addr), out mbi, mbiSize) == 0) break;
                ulong rb = (uint)mbi.BaseAddress.ToInt32(), rs = (uint)mbi.RegionSize.ToInt32();
                if (rs == 0) break;
                if (mbi.State == 0x1000 && mbi.Type == 0x20000 && mbi.BaseAddress == mbi.AllocationBase && Read((uint)rb, hdr, hdr.Length) && hdr[0] == 0x4D && hdr[1] == 0x5A)
                {
                    int nt = BitConverter.ToInt32(hdr, 0x3c);
                    if (nt > 0 && nt < 0x300 && BitConverter.ToUInt32(hdr, nt) == 0x4550 && BitConverter.ToUInt16(hdr, nt + 4) == 0x14c)
                        res.Add(new uint[] { (uint)rb, BitConverter.ToUInt32(hdr, nt + 0x50), BitConverter.ToUInt32(hdr, nt + 0x78) });
                }
                addr = rb + rs;
            }
            return res;
        }

        public List<uint> ScanDword(uint value, int max)
        {
            var res = new List<uint>();
            var buf = new byte[0x40000];
            ulong addr = 0x10000;
            int mbiSize = Marshal.SizeOf(typeof(Native.MBI));
            while (addr < 0xFFFF0000UL && res.Count < max)
            {
                Native.MBI mbi;
                if (Native.VirtualQueryEx(h, P((uint)addr), out mbi, mbiSize) == 0) break;
                ulong rb = (uint)mbi.BaseAddress.ToInt32(), rs = (uint)mbi.RegionSize.ToInt32();
                if (rs == 0) break;
                bool writable = (mbi.Protect & 0xCC) != 0 && (mbi.Protect & 0x101) == 0;
                if (mbi.State == 0x1000 && writable && mbi.Type != 0x1000000)
                {
                    for (ulong off = 0; off < rs; off += (ulong)buf.Length)
                    {
                        int n = (int)Math.Min((ulong)buf.Length, rs - off);
                        if (!Read((uint)(rb + off), buf, n)) continue;
                        for (int i = 0; i + 4 <= n; i += 4)
                            if (BitConverter.ToUInt32(buf, i) == value) res.Add((uint)(rb + off) + (uint)i);
                    }
                }
                addr = rb + rs;
            }
            return res;
        }
        public void Dispose() { if (h != IntPtr.Zero) { Native.CloseHandle(h); h = IntPtr.Zero; } }
    }

    // ------------------------------------------------------------------
    // 游戏状态
    // ------------------------------------------------------------------
    class BallState { public int Num; public V2 P; public double Y; public bool OnTable; }

    // 一次物理预测所需的全部输入（定点数快照 + 击球参数）
    class PhysInput
    {
        public int N;
        public int[] Pos, Quat;           // CBall 顺序，Q19
        public int CueIndex;               // 母球在 CBall 顺序中的下标
        public int[] V0 = new int[3], W0 = new int[3];
        public bool NeedClamp;             // 由后台线程调用游戏的限幅函数
        public int[] Nums;
        public string Key;                 // 用于判断输入是否变化
    }

    class GameState
    {
        public bool Ok;
        public double[] View, Proj;
        public int VpL, VpT, VpW, VpH;
        public IntPtr Render;              // 球桌的渲染窗口（来自 Ogre 渲染目标）
        public double R = Cfg.DefaultRadius;
        public List<BallState> Balls = new List<BallState>();
        public BallState Cue;
        public V2 AimDir;
        public bool CueVisible;
        public string Status = "";
        // 物理快照与击球输入
        public int SnapN;
        public int[] SnapPos, SnapQuat;
        public int[] SnapNums;
        public float Elev, Hx, Hy, Hz, Gap, BallR, SpinFactor, MaxSpeed, Lift, Pull;
        public int CueMode;                // 出杆方式：0 = 推杆速度决定力度，非 0 = 拉杆距离决定力度
        public bool HasShotInputs;
        // 选球击球模式用到的杆位数据
        public double Yaw;                 // 杆头 -> 杆尾的水平角度
        public float Cx, Cy, Cz, E0, EMax, EUser, PullPerPx;
        public bool AutoElev;
        public int TableState;             // 0 = 等待击球，2 = 球在滚动
    }

    class GameReader : IDisposable
    {
        // 球桌对象（CBilliardApp）内的偏移。2026-11-30 的游戏更新去掉了游戏类的类型信息(RTTI)，
        // 所以改为按数据特征定位：世界物理参数块里的定点数常量、摄像机与视口互相指向、每个球对象的实体挂在自己的场景节点上。
        public const uint OffCam = 0x1d0;
        // 以下几项随游戏版本变化（2026-12-23 的更新把它们前移了 0xC～0x10），连接时自动探测：
        // 世界物理参数块、球对象列表、刚体列表在球桌对象里的位置，以及指针列表的密钥来源
        public uint OffW = 0x2780, OffBalls = 0x2658, OffBodies = 0x2098;
        public bool AddrKey = true;           // true：密钥由列表自身的地址算出（2026-12-23 起）；false：密钥存在列表后面 +0x10 处
        public uint OffSnap { get { return OffW + 0xb2c; } }     // 定点数快照（球数、位置、+0x124 起是朝向）
        static readonly uint[][] KnownLayouts = { new uint[] { 0x2780, 0x2658, 0x2098, 1 }, new uint[] { 0x2790, 0x2664, 0x2098, 0 } };
        public Mem M;
        public uint App, CueMove, CueBall, VtApp, GameDllBase;
        public int GameDllSize;
        public Dictionary<string, uint[]> Modules = new Dictionary<string, uint[]>(StringComparer.OrdinalIgnoreCase);
        public string Status = "等待游戏 Poolians.exe …";
        public int ScanCount, InvalidCount, FailCount;
        uint ptrApp; DateTime ptrRefresh = DateTime.MinValue;
        uint[] ptrBall = new uint[0], ptrNode, ptrEnt; int[] ptrNum; float[] ptrRad;
        public ulong BodySig;                 // 球/刚体对象的指纹：重新摆球后对象会重建，物理引擎需要跟着重建
        byte[] lastCue; uint lastCueObj; DateTime lastCueOk = DateTime.MinValue;
        volatile bool scanning;
        DateTime nextScan = DateTime.MinValue;

        List<uint[]> gameMods = new List<uint[]>();   // 候选的球桌模块：从内存加载时可能残留不止一份，找到球桌对象后才确定用哪一份
        public bool InGame(uint a)
        {
            if (GameDllBase != 0) return a >= GameDllBase && a - GameDllBase < (uint)GameDllSize;
            foreach (uint[] g in gameMods) if (a >= g[0] && a - g[0] < g[1]) return true;
            return false;
        }

        // allowScan：游戏在前台时才做（耗时的）全内存查找
        public void Tick(bool allowScan)
        {
            if (M != null && !M.Alive) Detach("游戏已退出");
            if (M == null)
            {
                if (DateTime.Now < nextScan) return;
                nextScan = DateTime.Now.AddSeconds(2);
                var ps = Process.GetProcessesByName("Poolians");
                if (ps.Length == 0) { Status = "等待游戏 Poolians.exe …"; return; }
                try { M = new Mem(ps[0].Id); } catch (Exception e) { Status = "无法打开游戏进程: " + e.Message; return; }
            }
            if (App != 0)
            {
                // 连续多次校验失败才认为球桌已关闭（避免读到游戏中途状态时误判）
                if (ValidApp(App)) InvalidCount = 0;
                else if (++InvalidCount >= 8) { App = 0; CueMove = 0; CueBall = 0; InvalidCount = 0; Status = "球桌已关闭，等待进入球桌 …"; }
            }
            if (!allowScan || scanning || DateTime.Now < nextScan) return;
            Mem m = M;
            if (App == 0)
            {
                nextScan = DateTime.Now.AddSeconds(Math.Min(2 + FailCount, 10));
                scanning = true;
                ThreadPool.QueueUserWorkItem(delegate { try { Scan(m); } catch (Exception e) { Status = "扫描出错: " + e.Message; } finally { scanning = false; } });
            }
            else if (CueMove == 0)
            {
                // 球杆控制对象没找到（或已重建）：后台补找
                nextScan = DateTime.Now.AddSeconds(4);
                scanning = true;
                uint app = App;
                ThreadPool.QueueUserWorkItem(delegate { try { uint cm = FindCueMove(m, app); if (App == app) CueMove = cm; } catch { } finally { scanning = false; } });
            }
        }

        void Detach(string why)
        {
            if (M != null) M.Dispose();
            M = null; App = 0; CueMove = 0; CueBall = 0; VtApp = 0; GameDllBase = 0; FailCount = 0; Status = why;
        }

        void Scan(Mem m)
        {
            ScanCount++;
            if (m == null) return;
            var mods = new Dictionary<string, uint[]>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (ProcessModule pm in Process.GetProcessById(m.Pid).Modules)
                    mods[pm.ModuleName] = new uint[] { (uint)pm.BaseAddress.ToInt32(), (uint)pm.ModuleMemorySize };
            }
            catch { }
            uint[] gm; var cands = new List<uint[]>();
            if (mods.TryGetValue("game.dll", out gm)) cands.Add(gm); else cands = FindMemoryModules(m);
            if (cands.Count == 0) { Status = "未在球桌中（球桌模块未加载）"; FailCount = 0; return; }
            gameMods = cands; GameDllBase = 0; Modules = mods;
            Status = "正在查找球桌对象 …";
            uint app = FindApp(m);
            if (app == 0) { FailCount++; Status = "未找到球桌对象（请进入球桌）"; return; }
            FailCount = 0;
            VtApp = m.U32(app);
            foreach (uint[] g in cands) if (VtApp >= g[0] && VtApp - g[0] < g[1]) { GameDllBase = g[0]; GameDllSize = (int)g[1]; }
            CueMove = FindCueMove(m, app);
            App = app;
            Status = "已连接";
        }

        // 从内存加载的球桌模块：私有内存里的 PE 映像，导出名仍是 game.dll
        List<uint[]> FindMemoryModules(Mem m)
        {
            var res = new List<uint[]>();
            foreach (uint[] im in m.PrivateImages())
            {
                if (im[2] == 0 || im[1] < 0x100000) continue;
                byte[] nm = m.Bytes(im[0] + m.U32(im[0] + im[2] + 12), 9);
                if (nm != null && Encoding.ASCII.GetString(nm).ToLowerInvariant() == "game.dll\0") res.Add(new uint[] { im[0], im[1] });
            }
            return res;
        }

        // 世界物理参数块（Q19 定点数）：+0x0C = 1.0，+0x14 = 球半径，+0x20/+0x24 = 台面半长/半宽
        uint FindApp(Mem m)
        {
            const double Q = Cfg.Q;
            foreach (uint h in m.ScanDword(0x80000, 1 << 20))
            {
                uint w = h - 0x0c;
                byte[] wb = m.Bytes(w, 0x28);
                if (wb == null) continue;
                int r = BitConverter.ToInt32(wb, 0x14), hl = BitConverter.ToInt32(wb, 0x20), hw = BitConverter.ToInt32(wb, 0x24);
                if (r < 0.01 * Q || r > 0.1 * Q || hl < 0.3 * Q || hl > 3 * Q || hw < 0.2 * Q || hw > 2 * Q) continue;
                if (TryLayout(m, w)) return w - OffW;
            }
            return 0;
        }

        // 确定参数块在球桌对象里的位置和两个指针列表：先试已知的布局，都不对再在附近搜索
        bool TryLayout(Mem m, uint w)
        {
            uint sW = OffW, sB = OffBalls, sP = OffBodies; bool sK = AddrKey;
            foreach (uint[] l in KnownLayouts)
            {
                OffW = l[0]; OffBalls = l[1]; OffBodies = l[2]; AddrKey = l[3] != 0;
                if (ValidAppFull(m, w - OffW) && BodiesOk(m, w - OffW)) return true;
            }
            for (uint ow = 0x2600; ow <= 0x2900; ow += 4)
            {
                uint app = w - ow, cam = m.U32(app + OffCam);
                if (!InGame(m.U32(app)) || cam < 0x10000 || m.U32(m.U32(cam + 0x4d0) + 4) != cam) continue;
                OffW = ow;
                for (int k = 1; k >= 0; k--)
                    for (uint ob = ow - 0x200; ob < ow; ob += 4)
                    {
                        OffBalls = ob; AddrKey = k != 0;
                        if (!ValidAppFull(m, app)) continue;
                        for (uint op = 0x2000; op < 0x2200; op += 4) { OffBodies = op; if (BodiesOk(m, app)) return true; }
                    }
            }
            OffW = sW; OffBalls = sB; OffBodies = sP; AddrKey = sK;
            return false;
        }

        // 刚体列表：个数与球相同，且每个刚体都是某个球的 +0x78
        bool BodiesOk(Mem m, uint app)
        {
            int n = BallCount(m, app);
            if (n == 0 || ListCount(m, app + OffBodies) != n) return false;
            var set = new HashSet<uint>();
            for (int i = 0; i < n; i++) set.Add(m.U32(DecodeBall(m, app, i) + 0x78));
            for (int j = 0; j < n; j++) if (!set.Contains(ListItem(m, app + OffBodies, j))) return false;
            return true;
        }

        // 完整结构校验（只在查找时做）
        bool ValidAppFull(Mem m, uint app)
        {
            if (!InGame(m.U32(app))) return false;
            uint cam = m.U32(app + OffCam);
            if (cam < 0x10000) return false;
            uint vp = m.U32(cam + 0x4d0);
            if (vp < 0x10000 || m.U32(vp + 4) != cam) return false;
            int n = BallCount(m, app);
            if (n == 0) return false;
            for (int i = 0; i < n; i++)
            {
                uint b = DecodeBall(m, app, i);
                if (b < 0x10000 || !InGame(m.U32(b))) return false;
                uint node = m.U32(b + 0x28), ent = m.U32(b + 0x30);
                if (node < 0x10000 || ent < 0x10000 || m.U32(ent + 0x2c) != node) return false;
            }
            return true;
        }

        // 球杆控制对象（CCueMove3D）：+0x50 指向母球，+0x70..+0x7C 是固定的几何常量
        uint FindCueMove(Mem m, uint app)
        {
            if (m == null) return 0;
            uint cueBall = 0;
            int n = BallCount(m, app);
            for (int i = 0; i < n; i++) { uint b = DecodeBall(m, app, i); if (b != 0 && m.U32(b + 0x3c) == 0) { cueBall = b; break; } }
            if (cueBall == 0) return 0;
            CueBall = cueBall;
            float R = m.F32(cueBall + 0x40);
            foreach (uint h in m.ScanDword(cueBall, 1024))
            {
                uint c = h - 0x50;
                byte[] f = m.Bytes(c + 0x58, 0x28);
                if (f == null || !InGame(m.U32(c))) continue;
                float elev = BitConverter.ToSingle(f, 0), gap = BitConverter.ToSingle(f, 0x18), k = BitConverter.ToSingle(f, 0x1c),
                      br = BitConverter.ToSingle(f, 0x20), tip = BitConverter.ToSingle(f, 0x24);
                if (Math.Abs(br - R) < 0.002f && gap >= 0 && gap < 0.05f && k > 0.1f && k < 5f && tip >= 0 && tip < 0.05f && Math.Abs(elev) < 2f)
                    return c;
            }
            return 0;
        }

        // 每帧的快速校验
        bool ValidApp(uint app)
        {
            Mem m = M;
            if (m == null || m.U32(app) != VtApp) return false;
            uint cam = m.U32(app + OffCam);
            uint vp = m.U32(cam + 0x4d0);
            if (cam == 0 || vp == 0 || m.U32(vp + 4) != cam) return false;
            // 渲染窗口已销毁 = 球桌已关闭（防止停留在已释放的旧对象上）
            if (hwndApp == app && hwndOff >= 0 && !Native.IsWindow(new IntPtr((int)m.U32(m.U32(vp + 8) + (uint)hwndOff)))) return false;
            return BallCount(m, app) > 0 && InGame(m.U32(DecodeBall(m, app, 0)));
        }

        // Ogre 渲染目标（视口 +8）里保存着渲染窗口句柄：按“属于游戏进程、客户区与视口一样大”找出它的偏移
        int hwndOff = -1; uint hwndApp; DateTime hwndRetry = DateTime.MinValue;
        IntPtr RenderWindow(Mem m, uint app, uint vp, int vw, int vh)
        {
            uint tgt = m.U32(vp + 8);
            if (tgt < 0x10000) return IntPtr.Zero;
            if (hwndApp != app) { hwndApp = app; hwndOff = -1; hwndRetry = DateTime.MinValue; }
            if (hwndOff < 0)
            {
                if (DateTime.Now < hwndRetry) return IntPtr.Zero;
                hwndRetry = DateTime.Now.AddSeconds(1);
                byte[] tb = m.Bytes(tgt, 0x400);
                if (tb == null) return IntPtr.Zero;
                for (int o = 0; o < tb.Length && hwndOff < 0; o += 4)
                {
                    IntPtr h = new IntPtr(BitConverter.ToInt32(tb, o));
                    if (h == IntPtr.Zero || !Native.IsWindow(h)) continue;
                    int pid; Native.GetWindowThreadProcessId(h, out pid);
                    Native.RECT rc;
                    if (pid == m.Pid && Native.GetClientRect(h, out rc) && rc.R == vw && rc.B == vh) hwndOff = o;
                }
                if (hwndOff < 0) return IntPtr.Zero;
            }
            IntPtr w = new IntPtr((int)m.U32(tgt + (uint)hwndOff));
            return Native.IsWindow(w) ? w : IntPtr.Zero;
        }

        // 加密的指针列表：{首, 尾, 容量}，第 i 项解出来是“指向对象指针的指针”
        public int ListCount(Mem m, uint vec)
        {
            uint vb = m.U32(vec), ve = m.U32(vec + 4);
            if (vb == 0 || ve <= vb || (ve - vb) % 4 != 0 || (ve - vb) / 4 > 40) return 0;
            return (int)((ve - vb) / 4);
        }
        public uint ListItem(Mem m, uint vec, int i)
        {
            uint key = AddrKey ? (((vec >> 8) ^ vec) >> 4) ^ vec : m.U32(vec + 0x10);
            return m.U32(m.U32(m.U32(vec) + (uint)(4 * i)) ^ (uint)i ^ key);
        }
        int BallCount(Mem m, uint app) { return ListCount(m, app + OffBalls); }
        uint DecodeBall(Mem m, uint app, int i) { return ListItem(m, app + OffBalls, i); }
        public uint DecodeBall(uint app, int i) { return DecodeBall(M, app, i); }

        public GameState Read()
        {
            var s = new GameState();
            s.Status = Status;
            Mem m = M;
            uint app = App;
            if (m == null || app == 0) return s;
            uint cam = m.U32(app + OffCam);
            uint vp = m.U32(cam + 0x4d0);
            s.View = m.Mat4(cam + 0x25c);
            s.Proj = m.Mat4(cam + 0x21c);
            s.VpL = m.I32(vp + 0x1c); s.VpT = m.I32(vp + 0x20); s.VpW = m.I32(vp + 0x24); s.VpH = m.I32(vp + 0x28);
            if (s.View == null || s.Proj == null || s.VpW <= 0 || s.VpH <= 0) return s;
            s.Render = RenderWindow(m, app, vp, s.VpW, s.VpH);

            if (ptrApp != app || DateTime.Now >= ptrRefresh)
            {
                int cnt = BallCount(m, app);
                if (cnt <= 0) return s;
                ptrBall = new uint[cnt]; ptrNode = new uint[cnt]; ptrEnt = new uint[cnt]; ptrNum = new int[cnt]; ptrRad = new float[cnt];
                for (int i = 0; i < cnt; i++)
                {
                    uint bl = DecodeBall(m, app, i);
                    ptrBall[i] = bl;
                    if (bl == 0 || !InGame(m.U32(bl))) { ptrBall[i] = 0; continue; }
                    ptrNode[i] = m.U32(bl + 0x28); ptrEnt[i] = m.U32(bl + 0x30); ptrNum[i] = (int)m.U32(bl + 0x3c); ptrRad[i] = m.F32(bl + 0x40);
                }
                ulong bs = 14695981039346656037UL;
                for (int i = 0; i < cnt; i++) { bs = (bs ^ ptrBall[i]) * 1099511628211UL; if (ptrBall[i] != 0) bs = (bs ^ m.U32(ptrBall[i] + 0x78)) * 1099511628211UL; }
                uint bv0 = m.U32(app + OffBodies), bv1 = m.U32(app + OffBodies + 4); byte[] bv = bv1 > bv0 && bv1 - bv0 <= 256 ? m.Bytes(bv0, (int)(bv1 - bv0)) : null;
                if (bv != null) foreach (byte x1 in bv) bs = (bs ^ x1) * 1099511628211UL;
                BodySig = bs;
                ptrApp = app; ptrRefresh = DateTime.Now.AddSeconds(2);
            }
            int n = ptrBall.Length;
            for (int i = 0; i < n; i++)
            {
                uint ball = ptrBall[i];
                if (ball == 0) continue;
                uint node = ptrNode[i], ent = ptrEnt[i];
                double x, y, z;
                if (!m.Vec3(node + 0xa4, out x, out y, out z)) continue;
                float rad = ptrRad[i];
                if (rad > 0.005f && rad < 0.1f) s.R = rad;
                var b = new BallState();
                b.Num = ptrNum[i];
                b.P = new V2(x, z); b.Y = y;
                bool visible = m.U8(ent + 0x31) != 0;
                b.OnTable = visible && Math.Abs(x) < Cfg.NoseX + 0.02 && Math.Abs(z) < Cfg.NoseZ + 0.02 && y > -0.02 && y < 0.25;
                s.Balls.Add(b);
                if (b.Num == 0) s.Cue = b;
            }
            uint cue = m.U32(app + 0x388);
            uint cnode = m.U32(cue + 0x28), cent = m.U32(cue + 0x30);
            double qw, qx, qy, qz;
            if (s.Cue != null && m.Quat(cnode + 0x94, out qw, out qx, out qy, out qz))
            {
                var d = new V2(-2 * (qx * qz + qw * qy), -(1 - 2 * (qx * qx + qy * qy)));
                s.AimDir = d.Norm();
                s.CueVisible = m.U8(cent + 0x31) != 0 && s.AimDir.Len > 0.5;
            }
            // 定点数快照（游戏发球命令就是从这里取的）
            int sn = m.I32(app + OffSnap);
            if (sn > 0 && sn <= 32 && sn == n)
            {
                byte[] pb = m.Bytes(app + OffSnap + 4, 12 * sn), qb = m.Bytes(app + OffSnap + 0x124, 16 * sn);
                if (pb != null && qb != null)
                {
                    s.SnapN = sn;
                    s.SnapPos = new int[3 * sn]; Buffer.BlockCopy(pb, 0, s.SnapPos, 0, pb.Length);
                    s.SnapQuat = new int[4 * sn]; Buffer.BlockCopy(qb, 0, s.SnapQuat, 0, qb.Length);
                    s.SnapNums = ptrNum;
                }
            }
            uint cm = CueMove;
            if (cm != 0 && CueBall != 0 && m.U32(cm + 0x50) != CueBall) { CueMove = 0; cm = 0; lastCue = null; }   // 对象已重建，后台会重新查找
            if (cm != lastCueObj) { lastCue = null; lastCueObj = cm; }
            if (cm != 0)
            {
                // 一次读出整个球杆对象并做一致性检查：游戏每帧重算杆位时（避障计算）会短暂把杆角改回默认值，
                // 读到这种中间状态就沿用上一次的有效数据
                byte[] cb = m.Bytes(cm, 0xd8);
                if (cb != null)
                {
                    float pull = BitConverter.ToSingle(cb, 0x08), hy = BitConverter.ToSingle(cb, 0x20), E = BitConverter.ToSingle(cb, 0x58), lift = BitConverter.ToSingle(cb, 0x8c);
                    float cqw = BitConverter.ToSingle(cb, 0x40), cqx = BitConverter.ToSingle(cb, 0x44), cqy = BitConverter.ToSingle(cb, 0x48), cqz = BitConverter.ToSingle(cb, 0x4c);
                    double sE = Math.Sin(E), tipDy = BitConverter.ToSingle(cb, 0x2c) - BitConverter.ToSingle(cb, 0x14);
                    bool consistent = Math.Abs(2.0 * (cqy * cqz - cqw * cqx) - sE) < 2e-3 && Math.Abs(tipDy - (hy + lift + pull * sE)) < 2e-3;
                    if (consistent || lastCue == null || (DateTime.Now - lastCueOk).TotalMilliseconds > 500) lastCue = cb;
                    if (consistent) lastCueOk = DateTime.Now;
                }
                byte[] c = lastCue;
                if (c != null)
                {
                    s.Pull = BitConverter.ToSingle(c, 0x08);
                    s.Hx = BitConverter.ToSingle(c, 0x1c); s.Hy = BitConverter.ToSingle(c, 0x20); s.Hz = BitConverter.ToSingle(c, 0x24);
                    s.Elev = BitConverter.ToSingle(c, 0x58); s.Gap = BitConverter.ToSingle(c, 0x70); s.BallR = BitConverter.ToSingle(c, 0x78);
                    s.Lift = BitConverter.ToSingle(c, 0x8c);           // 避障时杆头额外抬高的量
                    s.CueMode = m.I32(cm + 0x258);                     // 外层对象 +0x270
                    s.SpinFactor = m.F32(app + 0x1ff4);
                    s.Yaw = BitConverter.ToSingle(c, 0x54); s.EUser = BitConverter.ToSingle(c, 0x5c); s.E0 = BitConverter.ToSingle(c, 0x68); s.EMax = BitConverter.ToSingle(c, 0x6c);
                    s.Cx = BitConverter.ToSingle(c, 0x10); s.Cy = BitConverter.ToSingle(c, 0x14); s.Cz = BitConverter.ToSingle(c, 0x18);
                    s.AutoElev = c[0xc8] != 0;
                    s.PullPerPx = BitConverter.ToSingle(c, 0x7c) * m.F32(app + 0xb4);   // 鼠标每移动 1 像素对应的拉杆距离
                    bool brk = m.U8(m.U32(app + 0x370) + 0x366) != 0;
                    int ms = m.I32(app + OffW + (brk ? 0x48u : 0x4cu));
                    s.MaxSpeed = (float)(ms / Cfg.Q - 0.01);
                    s.HasShotInputs = !float.IsNaN(s.Elev) && s.BallR > 0.005f && s.BallR < 0.1f && s.MaxSpeed > 0.1f && s.MaxSpeed < 50f
                                      && Math.Abs(s.Hx) < 0.1f && Math.Abs(s.Hy) < 0.1f && Math.Abs(s.Hz) < 0.1f
                                      && !float.IsNaN(s.Lift) && Math.Abs(s.Lift) < 0.5f && s.Pull >= 0 && s.Pull < 2f;
                }
            }
            s.TableState = m.I32(app + 0x1fec);
            s.Ok = s.Cue != null;
            return s;
        }

        public int TableState() { Mem m = M; return m == null || App == 0 ? -1 : m.I32(App + 0x1fec); }
        public void ForceRefresh() { ptrRefresh = DateTime.MinValue; }

        // 是否为单人练习桌：对局记录 [app+0x30c] 的 +0x10 是人数，+0x24/+0x34 是两个席位的玩家 ID。
        // 游戏自己也用“两个席位都是自己”来识别练习局；本地玩家、练习机器人用固定的负数 ID。
        // 只要有一项不确定就返回 false。
        public bool SoloTable(out string why)
        {
            why = "选球击球模式只能在单人练习桌上使用";
            Mem m = M; uint app = App;
            if (m == null || app == 0) { why = "未连接到球桌"; return false; }
            uint sess = m.U32(app + 0x30c), me = m.U32(app + 0x290);
            byte[] b = sess < 0x10000 ? null : m.Bytes(sess, 0x40);
            if (b == null || me < 0x10000 || m.U8(app + 0x2001) != 0) return false;
            int myId = m.I32(me + 0x10), n = b[0x10];
            if (myId <= 0 || n != 2) return false;
            for (int i = 0; i < n; i++)
            {
                int id = BitConverter.ToInt32(b, 0x24 + 0x10 * i);
                bool local = id >= -29 && id <= -23, robot = id >= -20 && id <= -15;   // 不含金币机器人(-14)
                if (id != myId && !local && !robot) return false;
            }
            why = ""; return true;
        }

        // 击球时的球位（手中球以画面位置为准）
        public static int[] ShotPos(GameState s, out int cueIdx)
        {
            cueIdx = s.SnapNums == null ? -1 : Array.IndexOf(s.SnapNums, 0);
            if (cueIdx < 0 || s.SnapPos == null) return null;
            int[] pos = s.SnapPos;
            if (s.Cue != null)
            {
                double sx = pos[3 * cueIdx] / Cfg.Q, sz = pos[3 * cueIdx + 2] / Cfg.Q;
                if (Math.Abs(sx - s.Cue.P.X) > 0.002 || Math.Abs(sz - s.Cue.P.Z) > 0.002)
                {
                    // 正在摆放手中球：用画面中的母球位置
                    pos = (int[])pos.Clone();
                    pos[3 * cueIdx] = (int)Math.Round(s.Cue.P.X * Cfg.Q);
                    pos[3 * cueIdx + 2] = (int)Math.Round(s.Cue.P.Z * Cfg.Q);
                }
            }
            return pos;
        }

        public static string PosKey(GameState s)
        {
            int ci; int[] pos = ShotPos(s, out ci); if (pos == null) return "-";
            ulong h = 14695981039346656037UL; foreach (int x in pos) h = (h ^ (uint)x) * 1099511628211UL;
            return h.ToString("x");
        }

        public CueAvoid MakeAvoid(GameState s)
        {
            Mem m = M; uint W = App + OffW; var segs = new List<double[]>();
            uint c0 = m.U32(W + 0xa28), c1 = m.U32(W + 0xa2c);
            for (uint p = c0; p < c1 && segs.Count < 200; p += 4)
            {
                byte[] b = m.Bytes(m.U32(p) + 4, 108); if (b == null) return null;
                for (int k = 0; k < 3; k++)
                {
                    var q = new double[9]; for (int i = 0; i < 9; i++) q[i] = BitConverter.ToInt32(b, 36 * k + 4 * i) / Cfg.Q;
                    segs.Add(new[] { q[0], q[2], q[3], q[5], q[6], q[8] });
                }
            }
            double hl = m.I32(W + 0x20) / Cfg.Q + 0.036, hw = m.I32(W + 0x24) / Cfg.Q + 0.036;
            segs.Add(new[] { -hw, hl, hw, hl, 0, -1.0 }); segs.Add(new[] { -hw, -hl, hw, -hl, 0, 1.0 });
            segs.Add(new[] { -hw, -hl, -hw, hl, 1.0, 0 }); segs.Add(new[] { hw, -hl, hw, hl, -1.0, 0 });
            var bx = new List<double>(); var by = new List<double>(); var bz = new List<double>();
            foreach (var b in s.Balls) if (b.Num != 0) { bx.Add(b.P.X); by.Add(b.Y); bz.Add(b.P.Z); }
            return new CueAvoid
            {
                Segs = segs.ToArray(), Bx = bx.ToArray(), By = by.ToArray(), Bz = bz.ToArray(), Cx = s.Cx, Cy = s.Cy, Cz = s.Cz,
                R = s.BallR, E0 = s.E0, EMax = s.EMax, EUser = s.EUser, Hx = s.Hx, Hy = s.Hy, Hz = s.Hz, Auto = s.AutoElev
            };
        }

        public Planner.Job MakeJob(GameState s, int target)
        {
            int ci; int[] pos = ShotPos(s, out ci);
            if (!s.HasShotInputs || pos == null || target < 0 || target == ci || s.PullPerPx <= 0) return null;
            var av = MakeAvoid(s); if (av == null) return null;
            return new Planner.Job { Pos = pos, Quat = s.SnapQuat, Nums = s.SnapNums, CueIdx = ci, Target = target, Avoid = av, R = s.BallR, Gap = s.Gap, Spin = s.SpinFactor, MaxSpeed = s.MaxSpeed, KStep = 8.0 * s.PullPerPx, PosKey = PosKey(s) };
        }

        public void Dispose() { Detach(""); }
    }

    // ------------------------------------------------------------------
    // 击球模型（与游戏出杆代码一致：game.dll RVA 0x4350 / 0x5980 / 0xdcc0，限幅为原生 CLAMP）
    // ------------------------------------------------------------------
    static class ShotModel
    {
        static int ToFixed(double x) { double v = x * Cfg.Q; return (int)(v < 0 ? v - 0.5 : v + 0.5); }

        // 计算母球初速度与角速度（Q19），clamp 由原生引擎完成。
        // 冲量 P = 力度 × 球杆轴向；杆头相对球心（球杆坐标系）= (hx, hy + lift + g·sinE, R + hz + g·cosE)，
        // g 为出杆瞬间杆头离球的距离（拉杆方式 = 间隙，推杆方式 = 0），lift 为避障时杆头的额外抬高；
        // 角速度 = 旋转系数 × clamp(10·asin(|Py|/|P|), 1, 13) × (D̂ × P)
        public static void Compute(float ax, float az, float elev, float hx, float hy, float hz, float lift, float R, float g,
                                   float spinFactor, float speed, int[] v, int[] w)
        {
            float cE = (float)Math.Cos(elev), sE = (float)Math.Sin(elev);
            float Px = speed * ax * cE, Py = -speed * sE, Pz = speed * az * cE;
            float zl = R + hz + g * cE, yl = hy + lift + g * sE;
            float Dx = -ax * zl - az * hx, Dy = yl, Dz = -az * zl + ax * hx;
            float wx = 0, wy = 0, wz = 0;
            float dl = (float)Math.Sqrt(Dx * Dx + Dy * Dy + Dz * Dz);
            if (dl > 1e-4f)
            {
                float ux = Dx / dl, uy = Dy / dl, uz = Dz / dl;
                // w = -(P x u) = u x P
                wx = uy * Pz - uz * Py; wy = uz * Px - ux * Pz; wz = ux * Py - uy * Px;
                float s = (float)Math.Sqrt(Px * Px + Py * Py + Pz * Pz);
                float k = 1f;
                if (s > 1e-5f)
                {
                    float r = Math.Abs(Py) / s;
                    k = (float)Math.Asin(Math.Min(1f, r)) * 10f;
                    if (k < 1f) k = 1f;
                    if (k > 13f) k = 13f;
                }
                float f = spinFactor * k;
                wx *= f; wy *= f; wz *= f;
            }
            v[0] = ToFixed(Px); v[1] = ToFixed(Py); v[2] = ToFixed(Pz);
            w[0] = ToFixed(wx); w[1] = ToFixed(wy); w[2] = ToFixed(wz);
        }
    }

    // ------------------------------------------------------------------
    // 原生物理：在本进程中执行游戏自己的定点数物理代码
    // ------------------------------------------------------------------
    class SimResult
    {
        public int N;
        public List<float>[] Paths;     // 每个球（CBall 顺序）的 x,z 序列
        public bool[] Moved;
        public int[] PocketOf;          // -1 = 未进袋，否则袋口下标
        public float[] RestX, RestZ;
        public int FirstHit = -1;       // 被母球首先碰到的球（CBall 顺序）
        public float GhostX, GhostZ; public bool HasGhost;
        public float[,] PocketPos;
        public int Steps;
        public string Key;
        public double Ms;
    }

    sealed unsafe partial class NativePhysics : IDisposable
    {
        // 物理步进函数、速度限幅函数、运行库导入槽位都按特征自动定位，不再写死某个游戏版本的偏移
        const string CRT_NEW = "??2@YAPAXI@Z", CRT_DEL = "??3@YAXPAX@Z", CRT_MOVE = "memmove", CRT_LENERR = "?_Xlength_error@std@@YAXPBD@Z";
        static readonly string[] CrtMath = { "_CIsqrt", "_CIsin", "_CIcos", "_CIatan", "_CIasin", "_CItan" };
        // x87 寄存器约定的 CRT 数学函数（参数/返回值都在 ST0）
        static readonly byte[][] MathStub = {
            new byte[] { 0xD9, 0xFA, 0xC3 },                                                        // fsqrt
            new byte[] { 0xD9, 0xFE, 0xC3 },                                                        // fsin
            new byte[] { 0xD9, 0xFF, 0xC3 },                                                        // fcos
            new byte[] { 0xD9, 0xE8, 0xD9, 0xF3, 0xC3 },                                            // fld1; fpatan
            new byte[] { 0xD9, 0xC0, 0xD8, 0xC8, 0xD9, 0xE8, 0xDE, 0xE1, 0xD9, 0xFA, 0xD9, 0xF3, 0xC3 }, // asin(x) = atan2(x, sqrt(1-x*x))
            new byte[] { 0xD9, 0xF2, 0xDD, 0xD8, 0xC3 },                                            // fptan; fstp st0
        };
        static readonly byte[] SigStepCall = { 0x8D, 0x9F, 0x90, 0x27, 0x00, 0x00, 0xE8 };  // lea ebx,[edi+2790h] ; call STEP
        static readonly byte[] SigStepK1 = { 0x68, 0x66, 0x66, 0x4E, 0x00 };                // push 4E6666h
        static readonly byte[] SigStepK2 = { 0x68, 0x48, 0xE1, 0x0A, 0x00 };                // push 0AE148h
        static readonly byte[] SigClampK1 = { 0x00, 0x00, 0xD0, 0x07 }, SigClampK2 = { 0x00, 0x00, 0x58, 0x01 };
        static readonly byte[] SigClampCall = { 0xB8, 0x00, 0x00, 0x50, 0x00, 0x50 };         // mov eax,500000h ; push eax
        public bool Ready;
        public string Error = "";
        public uint Base, RvaStep, RvaClamp;
        // 2026-12-23 起物理步进被内联进了每帧更新函数：没有独立函数可调用，改为在本进程的代码副本里只执行那一块代码
        // （跳板搭好栈帧后跳到块的入口，块的出口改成跳回跳板）
        bool inlineMode; int rvaEntry, rvaExit, slotThis, slotVec; uint iOffW, iOffBodies;
        int size;
        readonly object sync = new object();
        IntPtr img, thunks;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void StepDel(IntPtr w, IntPtr vec);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void ClampDel(IntPtr v, int m);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr NewDel(UIntPtr n);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void DelDel(IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr MoveDel(IntPtr d, IntPtr s, UIntPtr n);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void LenErrDel(IntPtr msg);
        StepDel step; ClampDel clamp;
        NewDel dNew; DelDel dDel; MoveDel dMove; LenErrDel dLen;

        // 世界数据（本进程内的副本）
        IntPtr wMem, cushMem, pockMem, cushVec, pockVec, bodyMem, holders, vecMem;
        IntPtr blkMem, arrMem; int blkSize;     // 伪造的球桌对象（内含世界参数块和刚体列表头）、刚体列表的表项
        int nBodies;
        byte[][] bodyTemplate;      // CBall 顺序
        int[] stepOrderToBall;      // 游戏物理向量顺序 -> CBall 下标
        public float[,] PocketPos = new float[6, 2];
        public uint WorldApp; public ulong WorldSig;

        static IntPtr P(uint a) { return new IntPtr(unchecked((int)a)); }

        // ---- 特征搜索 ----
        static int IndexOf(byte[] hay, byte[] needle, int start, int end)
        {
            byte f = needle[0];
            int last = Math.Min(end, hay.Length) - needle.Length;
            for (int i = Math.Max(0, start); i <= last; i++)
            {
                if (hay[i] != f) continue;
                int k = 1;
                while (k < needle.Length && hay[i + k] == needle[k]) k++;
                if (k == needle.Length) return i;
            }
            return -1;
        }

        // 函数起点：MSVC 用 0xCC 把函数填充到 16 字节对齐
        static int FuncStart(byte[] im, int off, int lo)
        {
            for (int o = off; o > lo && off - o < 0x10000; o--)
                if ((o & 15) == 0 && im[o - 1] == 0xCC && im[o] != 0xCC) return o;
            return -1;
        }

        static List<int[]> Sections(byte[] im)
        {
            var res = new List<int[]>();
            int nt = BitConverter.ToInt32(im, 0x3c);
            if (nt <= 0 || nt > 0x1000 || BitConverter.ToUInt32(im, nt) != 0x4550) return res;
            int ns = BitConverter.ToUInt16(im, nt + 6), opt = BitConverter.ToUInt16(im, nt + 0x14);
            for (int i = 0; i < ns && i < 96; i++)
            {
                int o = nt + 0x18 + opt + 40 * i;
                if (o + 40 > im.Length) break;
                res.Add(new[] { BitConverter.ToInt32(im, o + 12), BitConverter.ToInt32(im, o + 8), BitConverter.ToInt32(im, o + 36) });   // VA, 大小, 属性
            }
            return res;
        }

        // 带通配符（-1）的字节特征搜索
        static int FindPat(byte[] im, int lo, int hi, int[] pat)
        {
            int last = Math.Min(hi, im.Length) - pat.Length;
            for (int i = Math.Max(0, lo); i <= last; i++)
            {
                int k = 0;
                while (k < pat.Length && (pat[k] < 0 || im[i + k] == pat[k])) k++;
                if (k == pat.Length) return i;
            }
            return -1;
        }

        // 内联的物理块：
        //   入口  mov ebx,[esp+a] ; mov eax,[ebx+W+14h] ; mov ecx,[ebx+W+44h] ; add ebx,W      （紧跟在“解密全部刚体坐标”的循环后）
        //   之前  lea esi,[ebx+刚体列表] ... mov [esp+b],esi
        //   出口  mov edi,[esp+b] ; mov ecx,[edi+4] ; sub ecx,[edi] ; xor eax,eax ; sar ecx,2  （“重新加密坐标”的循环开头）
        bool FindInline(byte[] im, int lo, int hi)
        {
            int k1 = IndexOf(im, SigStepK1, lo, hi), k2 = IndexOf(im, SigStepK2, lo, hi);
            if (k1 < 0 || k2 < 0) return false;
            int[] pe = { 0x8B, 0x5C, 0x24, -1, 0x8B, 0x83, -1, -1, -1, -1, 0x8B, 0x8B, -1, -1, -1, -1, 0x81, 0xC3, -1, -1, -1, -1 };
            int e = -1;
            for (int p = FindPat(im, Math.Max(lo, k1 - 0x600), k1, pe); p >= 0; p = FindPat(im, p + 1, k1, pe)) e = p;
            if (e < 0) return false;
            uint w = BitConverter.ToUInt32(im, e + 18);
            if (BitConverter.ToUInt32(im, e + 6) != w + 0x14 || BitConverter.ToUInt32(im, e + 12) != w + 0x44 || w < 0x1000 || w > 0x8000) return false;
            int lea = FindPat(im, e - 0xc0, e, new[] { 0x8D, 0xB3, -1, -1, -1, -1 });
            if (lea < 0) return false;
            int sv = FindPat(im, lea, e, new[] { 0x89, 0x74, 0x24, -1 });
            if (sv < 0) return false;
            uint ob = BitConverter.ToUInt32(im, lea + 2);
            if (ob < 0x100 || ob > 0x8000) return false;
            int x = FindPat(im, k2, Math.Min(hi, k2 + 0x1800), new[] { 0x8B, 0x7C, 0x24, im[sv + 3], 0x8B, 0x4F, 0x04, 0x2B, 0x0F, 0x33, 0xC0, 0xC1, 0xF9, 0x02 });
            if (x < 0) return false;
            rvaEntry = e; rvaExit = x; slotThis = im[e + 3]; slotVec = im[sv + 3]; iOffW = w; iOffBodies = ob;
            return slotThis < 0x80 && slotVec < 0x80;
        }

        static bool IsStep(byte[] im, int f, int hi)
        {
            if (f < 0 || f + 3 > hi || im[f] != 0x6A || im[f + 1] != 0xFF || im[f + 2] != 0x68) return false;
            int end = Math.Min(hi, f + 0x2400);
            return IndexOf(im, SigStepK1, f, end) >= 0 && IndexOf(im, SigStepK2, f, end) >= 0;
        }

        static int FindStep(byte[] im, int lo, int hi)
        {
            // 主更新函数里：push esi(刚体向量) ; lea ebx,[edi+2790h](世界) ; call STEP
            for (int p = IndexOf(im, SigStepCall, lo, hi); p >= 0; p = IndexOf(im, SigStepCall, p + 1, hi))
            {
                int t = p + 11 + BitConverter.ToInt32(im, p + 7);
                if (t >= lo && t < hi && IsStep(im, t, hi)) return t;
            }
            for (int p = IndexOf(im, SigStepK1, lo, hi); p >= 0; p = IndexOf(im, SigStepK1, p + 1, hi))
            {
                int f = FuncStart(im, p, lo);
                if (IsStep(im, f, hi)) return f;
            }
            return -1;
        }

        static bool IsClamp(byte[] im, int f, int hi)
        {
            if (f < 0 || f + 8 > hi) return false;
            if (im[f] != 0x83 || im[f + 1] != 0xEC || im[f + 2] != 0x0C || im[f + 3] != 0x53 || im[f + 6] != 0x8B || im[f + 7] != 0xF0) return false;
            int end = Math.Min(hi, f + 0x300);
            return IndexOf(im, SigClampK1, f, end) >= 0 && IndexOf(im, SigClampK2, f, end) >= 0;
        }

        static int FindClamp(byte[] im, int lo, int hi)
        {
            for (int p = IndexOf(im, SigClampK1, lo, hi); p >= 0; p = IndexOf(im, SigClampK1, p + 1, hi))
            {
                int f = FuncStart(im, p, lo);
                if (IsClamp(im, f, hi)) return f;
            }
            for (int p = IndexOf(im, SigClampCall, lo, hi); p >= 0; p = IndexOf(im, SigClampCall, p + 1, hi))
                for (int q = p + 6; q < p + 20 && q + 5 <= hi; q++)
                {
                    if (im[q] != 0xE8) continue;
                    int t = q + 5 + BitConverter.ToInt32(im, q + 1);
                    if (t >= lo && t < hi && IsClamp(im, t, hi)) return t;
                }
            return -1;
        }

        static Dictionary<string, uint> Exports(byte[] mi, uint b)
        {
            var res = new Dictionary<string, uint>();
            try
            {
                int nt = BitConverter.ToInt32(mi, 0x3c);
                int ed = BitConverter.ToInt32(mi, nt + 0x78);
                if (ed <= 0 || ed + 0x28 > mi.Length) return res;
                int nfun = BitConverter.ToInt32(mi, ed + 0x14), nnames = BitConverter.ToInt32(mi, ed + 0x18);
                int af = BitConverter.ToInt32(mi, ed + 0x1c), an = BitConverter.ToInt32(mi, ed + 0x20), ao = BitConverter.ToInt32(mi, ed + 0x24);
                for (int i = 0; i < nnames && i < 65536; i++)
                {
                    int ord = BitConverter.ToUInt16(mi, ao + 2 * i);
                    if (ord >= nfun) continue;
                    int nr = BitConverter.ToInt32(mi, an + 4 * i), e = nr;
                    if (nr <= 0 || nr >= mi.Length) continue;
                    while (e < mi.Length && mi[e] != 0 && e - nr < 256) e++;
                    res[Encoding.ASCII.GetString(mi, nr, e - nr)] = b + BitConverter.ToUInt32(mi, af + 4 * ord);
                }
            }
            catch { }
            return res;
        }

        // 在 game.dll 的非代码节里找出指向游戏进程中 msvcr100/msvcp100 指定导出函数的槽位
        static Dictionary<string, List<int>> FindCrtSlots(Mem m, byte[] image, List<int[]> secs, Dictionary<string, uint[]> mods)
        {
            var wanted = new List<string> { CRT_NEW, CRT_DEL, CRT_MOVE, CRT_LENERR };
            wanted.AddRange(CrtMath);
            var addr = new Dictionary<uint, string>();
            if (mods != null)
                foreach (var kv in mods)
                {
                    string mn = kv.Key.ToLowerInvariant();
                    if (!mn.StartsWith("msvcr1") && !mn.StartsWith("msvcp1")) continue;
                    byte[] mi = m.ReadImage(kv.Value[0], (int)kv.Value[1]);
                    foreach (var e in Exports(mi, kv.Value[0]))
                        if (wanted.Contains(e.Key) && !addr.ContainsKey(e.Value)) addr[e.Value] = e.Key;
                }
            var res = new Dictionary<string, List<int>>();
            if (addr.Count == 0) return res;
            foreach (var s in secs)
            {
                if ((s[2] & 0x20000000) != 0) continue;
                int end = Math.Min(image.Length, s[0] + s[1]) - 4;
                for (int o = s[0] & ~3; o >= 0 && o <= end; o += 4)
                {
                    string nm;
                    if (!addr.TryGetValue(BitConverter.ToUInt32(image, o), out nm)) continue;
                    List<int> l;
                    if (!res.TryGetValue(nm, out l)) res[nm] = l = new List<int>();
                    l.Add(o);
                }
            }
            return res;
        }

        static void PatchSlots(uint gBase, Dictionary<string, List<int>> slots, string name, int value)
        {
            List<int> l;
            if (slots.TryGetValue(name, out l)) foreach (int o in l) Marshal.WriteInt32(P(gBase + (uint)o), value);
        }

        public bool Attach(Mem m, uint gBase, int gSize, Dictionary<string, uint[]> mods) { lock (sync) return AttachLocked(m, gBase, gSize, mods); }
        bool AttachLocked(Mem m, uint gBase, int gSize, Dictionary<string, uint[]> mods)
        {
            Detach();
            Error = "";
            try
            {
                byte[] image = m.ReadImage(gBase, gSize);
                var secs = Sections(image);
                int codeLo = -1, codeHi = -1;
                foreach (var sc in secs)
                    if ((sc[2] & 0x20000000) != 0) { codeLo = sc[0]; codeHi = Math.Min(image.Length, sc[0] + sc[1]); break; }
                if (codeLo <= 0) { Error = "无法解析 game.dll"; return false; }
                int rStep = FindStep(image, codeLo, codeHi), rClamp = FindClamp(image, codeLo, codeHi);
                inlineMode = rStep < 0 && FindInline(image, codeLo, codeHi);
                Dbg.Log(string.Format("step rva {0:X} clamp rva {1:X} inline={2} entry {3:X} exit {4:X} slots {5:X}/{6:X} offW {7:X} offBodies {8:X}", rStep, rClamp, inlineMode, rvaEntry, rvaExit, slotThis, slotVec, iOffW, iOffBodies));
                if ((rStep < 0 && !inlineMode) || rClamp < 0) { Error = "当前游戏版本中找不到物理函数"; return false; }
                var slots = FindCrtSlots(m, image, secs, mods);
                if (!slots.ContainsKey(CRT_NEW) || !slots.ContainsKey(CRT_DEL) || !slots.ContainsKey(CRT_MOVE))
                { Error = "找不到物理代码用到的运行库函数"; return false; }
                foreach (var kv in slots) Dbg.Log("crt " + kv.Key + " @" + string.Join(",", kv.Value.ConvertAll(x => x.ToString("X")).ToArray()));
                img = Native.VirtualAlloc(P(gBase), (UIntPtr)(uint)gSize, 0x3000, 0x40);
                if (img == IntPtr.Zero || (uint)img.ToInt32() != gBase)
                {
                    if (img != IntPtr.Zero) Native.VirtualFree(img, UIntPtr.Zero, 0x8000);
                    img = IntPtr.Zero;
                    Error = "本进程中 0x" + gBase.ToString("X") + " 地址已被占用";
                    return false;
                }
                Base = gBase; size = gSize; RvaStep = (uint)rStep; RvaClamp = (uint)rClamp;
                Dbg.Log("image reserved at " + gBase.ToString("X"));
                Marshal.Copy(image, 0, img, image.Length); Dbg.Log("image copied " + image.Length);
                // CRT 替代函数
                dNew = delegate (UIntPtr n) { return Marshal.AllocHGlobal(new IntPtr((int)Math.Max(1u, n.ToUInt32()))); };
                dDel = delegate (IntPtr p) { if (p != IntPtr.Zero) Marshal.FreeHGlobal(p); };
                dMove = delegate (IntPtr d, IntPtr s, UIntPtr n) { Native.MoveMemory(d, s, n); return d; };
                dLen = delegate (IntPtr msg) { };
                // 优先直接用系统 msvcrt 的同约定函数（省去原生/托管切换，且线程安全），取不到再用托管实现
                IntPtr crt = Native.GetModuleHandle("msvcrt.dll");
                IntPtr fNew = Native.GetProcAddress(crt, "malloc"), fDel = Native.GetProcAddress(crt, "free"), fMove = Native.GetProcAddress(crt, "memmove");
                if (crt == IntPtr.Zero || fNew == IntPtr.Zero || fDel == IntPtr.Zero || fMove == IntPtr.Zero)
                { fNew = Marshal.GetFunctionPointerForDelegate(dNew); fDel = Marshal.GetFunctionPointerForDelegate(dDel); fMove = Marshal.GetFunctionPointerForDelegate(dMove); }
                PatchSlots(gBase, slots, CRT_NEW, fNew.ToInt32());
                PatchSlots(gBase, slots, CRT_DEL, fDel.ToInt32());
                PatchSlots(gBase, slots, CRT_MOVE, fMove.ToInt32());
                PatchSlots(gBase, slots, CRT_LENERR, Marshal.GetFunctionPointerForDelegate(dLen).ToInt32());
                // 调用桩：cdecl(arg1, arg2) -> 设置 EBX/EAX 后调用游戏函数
                thunks = Native.VirtualAlloc(IntPtr.Zero, (UIntPtr)0x1000u, 0x3000, 0x40);
                uint t = (uint)thunks.ToInt32();
                var code = new List<byte>();
                if (!inlineMode)
                {
                    // StepThunk @0: push ebp,ebx,esi,edi; mov ebx,[esp+14h]; push [esp+18h]; call STEP; pop edi,esi,ebx,ebp; ret
                    code.AddRange(new byte[] { 0x55, 0x53, 0x56, 0x57, 0x8B, 0x5C, 0x24, 0x14, 0xFF, 0x74, 0x24, 0x18, 0xE8 });
                    code.AddRange(BitConverter.GetBytes((int)(gBase + RvaStep - (t + 17))));
                    code.AddRange(new byte[] { 0x5F, 0x5E, 0x5B, 0x5D, 0xC3 });
                }
                else
                {
                    // TickThunk @0 (cdecl, 参数 = 伪造的球桌对象):
                    //   push ebp; mov ebp,esp; push ebx,esi,edi; and esp,-8; sub esp,0A00h      （原函数的栈帧约 840h 字节）
                    //   mov eax,[ebp+8]; mov [esp+a],eax; lea esi,[eax+刚体列表]; mov [esp+b],esi; jmp 入口
                    // @37 出口: lea esp,[ebp-12]; pop edi,esi,ebx,ebp; ret
                    code.AddRange(new byte[] { 0x55, 0x8B, 0xEC, 0x53, 0x56, 0x57, 0x83, 0xE4, 0xF8, 0x81, 0xEC, 0x00, 0x0A, 0x00, 0x00, 0x8B, 0x45, 0x08, 0x89, 0x44, 0x24, (byte)slotThis, 0x8D, 0xB0 });
                    code.AddRange(BitConverter.GetBytes(iOffBodies));
                    code.AddRange(new byte[] { 0x89, 0x74, 0x24, (byte)slotVec, 0xE9 });
                    code.AddRange(BitConverter.GetBytes((int)(gBase + (uint)rvaEntry - (t + 37))));
                    code.AddRange(new byte[] { 0x8D, 0x65, 0xF4, 0x5F, 0x5E, 0x5B, 0x5D, 0xC3 });
                    // 在本进程的代码副本里把块的出口改成跳回跳板；“列表过长”的报错路径也一样处理
                    var exits = new List<int> { rvaExit };
                    List<int> le;
                    if (slots.TryGetValue(CRT_LENERR, out le))
                        foreach (int o in le)
                        {
                            byte[] a = BitConverter.GetBytes(gBase + (uint)o);
                            int q = FindPat(image, rvaExit, Math.Min(codeHi, rvaExit + 0x1000), new[] { 0x68, -1, -1, -1, -1, 0xFF, 0x15, a[0], a[1], a[2], a[3] });
                            if (q >= 0) exits.Add(q);
                        }
                    foreach (int x in exits)
                    {
                        Marshal.WriteByte(P(gBase + (uint)x), 0xE9);
                        Marshal.WriteInt32(P(gBase + (uint)x + 1), (int)(t + 37 - (gBase + (uint)x + 5)));
                    }
                    Dbg.Log("inline exits patched: " + string.Join(",", exits.ConvertAll(x => x.ToString("X")).ToArray()));
                }
                while (code.Count < 64) code.Add(0xCC);
                // ClampThunk @64: mov eax,[esp+14h]
                code.AddRange(new byte[] { 0x55, 0x53, 0x56, 0x57, 0x8B, 0x44, 0x24, 0x14, 0xFF, 0x74, 0x24, 0x18, 0xE8 });
                code.AddRange(BitConverter.GetBytes((int)(gBase + RvaClamp - (t + 64 + 17))));
                code.AddRange(new byte[] { 0x5F, 0x5E, 0x5B, 0x5D, 0xC3 });
                for (int k = 0; k < CrtMath.Length; k++)
                {
                    while (code.Count % 16 != 0) code.Add(0xCC);
                    int off = code.Count;
                    code.AddRange(MathStub[k]);
                    PatchSlots(gBase, slots, CrtMath[k], (int)(t + (uint)off));
                }
                Marshal.Copy(code.ToArray(), 0, thunks, code.Count);
                Native.FlushInstructionCache(Native.GetCurrentProcess(), img, (UIntPtr)(uint)gSize);
                step = (StepDel)Marshal.GetDelegateForFunctionPointer(thunks, typeof(StepDel));
                clamp = (ClampDel)Marshal.GetDelegateForFunctionPointer(IntPtr.Add(thunks, 64), typeof(ClampDel));
                Ready = true; Dbg.Log("thunks at " + t.ToString("X"));
                return true;
            }
            catch (Exception e) { Error = e.Message; Detach(); return false; }
        }

        // 复制世界参数、库边、袋口、刚体模板
        public bool BuildWorld(Mem m, uint app, GameReader gr) { lock (sync) return BuildWorldLocked(m, app, gr); }
        bool BuildWorldLocked(Mem m, uint app, GameReader gr)
        {
            FreeWorld();
            uint W = app + gr.OffW;
            byte[] wb = m.Bytes(W, 0xa48);
            if (wb == null) return false;
            uint cv = m.U32(W + 0xa28), ce = m.U32(W + 0xa2c), pv = m.U32(W + 0xa38), pe = m.U32(W + 0xa3c);
            int nc = (int)((ce - cv) / 4), np = (int)((pe - pv) / 4);
            if (nc <= 0 || nc > 64 || np <= 0 || np > 16) return false;
            // 一整块“伪造的球桌对象”：内联模式下代码按 this+偏移 访问参数块和刚体列表；旧模式下两者只是恰好放在同一块里
            uint oW = inlineMode ? iOffW : 0, oV = inlineMode ? iOffBodies : 0xa60;
            blkSize = (int)Math.Max(oW + 0xa50, oV + 0x20) + 0x20;
            blkMem = Marshal.AllocHGlobal(blkSize);
            for (int i = 0; i < blkSize; i += 4) Marshal.WriteInt32(blkMem, i, 0);
            wMem = IntPtr.Add(blkMem, (int)oW); vecMem = IntPtr.Add(blkMem, (int)oV);
            Marshal.Copy(wb, 0, wMem, wb.Length);
            cushMem = Marshal.AllocHGlobal(nc * 0x80); cushVec = Marshal.AllocHGlobal(nc * 4);
            for (int i = 0; i < nc; i++)
            {
                byte[] cb = m.Bytes(m.U32(cv + (uint)(4 * i)), 0x70);
                if (cb == null) return false;
                Marshal.Copy(cb, 0, IntPtr.Add(cushMem, i * 0x80), cb.Length);
                Marshal.WriteIntPtr(cushVec, i * 4, IntPtr.Add(cushMem, i * 0x80));
            }
            pockMem = Marshal.AllocHGlobal(np * 0x10); pockVec = Marshal.AllocHGlobal(np * 4);
            for (int i = 0; i < np; i++)
            {
                byte[] pb = m.Bytes(m.U32(pv + (uint)(4 * i)), 12);
                if (pb == null) return false;
                Marshal.Copy(pb, 0, IntPtr.Add(pockMem, i * 0x10), 12);
                Marshal.WriteIntPtr(pockVec, i * 4, IntPtr.Add(pockMem, i * 0x10));
                if (i < 6) { PocketPos[i, 0] = BitConverter.ToInt32(pb, 0) / (float)Cfg.Q; PocketPos[i, 1] = BitConverter.ToInt32(pb, 8) / (float)Cfg.Q; }
            }
            Marshal.WriteIntPtr(wMem, 0xa28, cushVec); Marshal.WriteIntPtr(wMem, 0xa2c, IntPtr.Add(cushVec, nc * 4)); Marshal.WriteIntPtr(wMem, 0xa30, IntPtr.Add(cushVec, nc * 4));
            Marshal.WriteIntPtr(wMem, 0xa38, pockVec); Marshal.WriteIntPtr(wMem, 0xa3c, IntPtr.Add(pockVec, np * 4)); Marshal.WriteIntPtr(wMem, 0xa40, IntPtr.Add(pockVec, np * 4));
            Marshal.WriteInt32(wMem, 0x50, 0); Marshal.WriteInt32(wMem, 0x54, 0); Marshal.WriteInt32(wMem, 0x58, 0);
            Marshal.WriteByte(wMem, 0x60, 0);   // 不记录碰撞事件（音效）
            // 刚体：CBall 顺序的模板 + 游戏物理向量顺序
            int n = gr.ListCount(m, app + gr.OffBalls);
            if (n <= 0 || n > 32) return false;
            var bodyAddr = new uint[n];
            bodyTemplate = new byte[n][];
            for (int i = 0; i < n; i++)
            {
                uint cb = gr.ListItem(m, app + gr.OffBalls, i);
                bodyAddr[i] = m.U32(cb + 0x78);
                bodyTemplate[i] = m.Bytes(bodyAddr[i], 0x68);
                if (bodyTemplate[i] == null) return false;
            }
            int pn = gr.ListCount(m, app + gr.OffBodies);
            stepOrderToBall = new int[n];
            if (pn == n)
            {
                for (int j = 0; j < n; j++)
                {
                    uint body = gr.ListItem(m, app + gr.OffBodies, j);
                    int ci = Array.IndexOf(bodyAddr, body);
                    if (ci < 0) { for (int k = 0; k < n; k++) stepOrderToBall[k] = k; break; }
                    stepOrderToBall[j] = ci;
                }
            }
            else for (int k = 0; k < n; k++) stepOrderToBall[k] = k;
            nBodies = n;
            bodyMem = Marshal.AllocHGlobal(n * 0x70);
            holders = Marshal.AllocHGlobal(n * 4);
            arrMem = Marshal.AllocHGlobal(n * 4);
            FillList(vecMem, arrMem, holders, bodyMem, n);
            WorldApp = app; Dbg.Log("world built n=" + n + " cushions=" + nc + " pockets=" + np);
            return true;
        }

        // 刚体列表：表项 = “指向刚体指针的指针” 异或 下标 异或 密钥（新版密钥由列表头自身的地址算出，旧版密钥为 0）
        void FillList(IntPtr vec, IntPtr arr, IntPtr hold, IntPtr body, int n)
        {
            int* v = (int*)vec, a = (int*)arr, h = (int*)hold; uint va = (uint)vec.ToInt32();
            int key = inlineMode ? (int)(va ^ (((va >> 8) ^ va) >> 4)) : 0;
            for (int j = 0; j < n; j++) { h[j] = body.ToInt32() + j * 0x70; a[j] = (hold.ToInt32() + 4 * j) ^ j ^ key; }
            v[0] = arr.ToInt32(); v[1] = v[2] = arr.ToInt32() + 4 * n;
            if (!inlineMode) { v[3] = 0; v[4] = 0; }
        }
        // 执行一步物理：内联模式传伪造的球桌对象，旧模式传参数块和刚体列表
        void Tick(IntPtr blk, IntPtr w, IntPtr vec) { if (inlineMode) step(blk, IntPtr.Zero); else step(w, vec); }

        public bool HasWorld { get { return wMem != IntPtr.Zero && nBodies > 0; } }
        public int BodyCount { get { return nBodies; } }

        [HandleProcessCorruptedStateExceptions]
        public void ClampVec(int[] v, int m)
        {
            if (!Ready) return;
            IntPtr p = Marshal.AllocHGlobal(16);
            try
            {
                Marshal.Copy(v, 0, p, 3);
                clamp(p, m);
                Marshal.Copy(p, v, 0, 3);
            }
            catch (Exception) { Ready = false; Error = "调用游戏函数失败"; }
            finally { Marshal.FreeHGlobal(p); }
        }

        // 模拟直到全部静止。cancel() 返回 true 时提前结束（返回 null）
        public SimResult Simulate(PhysInput inp, int maxSteps, int recordEvery, Func<bool> cancel)
        {
            lock (sync) return SimulateLocked(inp, maxSteps, recordEvery, cancel);
        }

        [HandleProcessCorruptedStateExceptions]
        SimResult SimulateLocked(PhysInput inp, int maxSteps, int recordEvery, Func<bool> cancel)
        {
            if (!Ready || !HasWorld || inp.N != nBodies) return null;
            if (inp.NeedClamp)
            {
                ClampVec(inp.V0, 0x80000);
                ClampVec(inp.W0, 0x500000);
                inp.V0[1] = 0;
                inp.NeedClamp = false;
            }
            int n = nBodies;
            var sw = Stopwatch.StartNew();
            var res = new SimResult { N = n, Key = inp.Key, PocketPos = PocketPos };
            res.Paths = new List<float>[n]; res.Moved = new bool[n]; res.PocketOf = new int[n]; res.RestX = new float[n]; res.RestZ = new float[n];
            int R = Marshal.ReadInt32(wMem, 0x14);
            // 初始化刚体（与游戏执行发球命令时一致）
            for (int j = 0; j < n; j++)
            {
                int ci = stepOrderToBall[j];
                IntPtr b = IntPtr.Add(bodyMem, j * 0x70);
                Marshal.Copy(bodyTemplate[ci], 0, b, 0x68);
                int x = inp.Pos[3 * ci], y = inp.Pos[3 * ci + 1], z = inp.Pos[3 * ci + 2];
                if (ci == inp.CueIndex && y > R + 2000) y = R;   // 手中球落到台面
                Marshal.WriteInt32(b, 0, x); Marshal.WriteInt32(b, 4, y); Marshal.WriteInt32(b, 8, z);
                for (int k = 0; k < 4; k++) Marshal.WriteInt32(b, 0xc + 4 * k, inp.Quat[4 * ci + k]);
                for (int off = 0x1c; off < 0x34; off += 4) Marshal.WriteInt32(b, off, 0);
                for (int off = 0x38; off < 0x50; off += 4) Marshal.WriteInt32(b, off, 0);
                bool moving = ci == inp.CueIndex;
                Marshal.WriteByte(b, 0x54, (byte)(moving ? 0 : 1)); Marshal.WriteByte(b, 0x55, (byte)(moving ? 0 : 1)); Marshal.WriteByte(b, 0x56, (byte)(moving ? 0 : 1));
                Marshal.WriteInt32(b, 0x58, y < 0 ? 0 : -1);
                Marshal.WriteByte(b, 0x5c, 0);
                Marshal.WriteInt32(b, 0x60, -1);
                Marshal.WriteByte(b, 0x64, 0); Marshal.WriteByte(b, 0x65, 0);
                if (moving)
                {
                    Marshal.WriteInt32(b, 0x38, inp.V0[0]); Marshal.WriteInt32(b, 0x3c, 0); Marshal.WriteInt32(b, 0x40, inp.V0[2]);
                    Marshal.WriteInt32(b, 0x44, inp.W0[0]); Marshal.WriteInt32(b, 0x48, inp.W0[1]); Marshal.WriteInt32(b, 0x4c, inp.W0[2]);
                }
                res.Paths[ci] = new List<float>();
                res.PocketOf[ci] = -1;
                res.Paths[ci].Add(x / (float)Cfg.Q); res.Paths[ci].Add(z / (float)Cfg.Q);
            }
            int cueJ = Array.IndexOf(stepOrderToBall, inp.CueIndex);
            var lastX = new int[n]; var lastZ = new int[n];
            for (int j = 0; j < n; j++) { lastX[j] = Marshal.ReadInt32(bodyMem, j * 0x70); lastZ[j] = Marshal.ReadInt32(bodyMem, j * 0x70 + 8); }
            int steps = 0;
            try
            {
                Dbg.Log("sim start");
                for (; steps < maxSteps; steps++)
                {
                    Tick(blkMem, wMem, vecMem);

                    if (!res.HasGhost && cueJ >= 0)
                    {
                        int partner = Marshal.ReadInt32(bodyMem, cueJ * 0x70 + 0x60);
                        if (partner >= 0 && partner < n)
                        {
                            res.HasGhost = true; res.FirstHit = stepOrderToBall[partner];
                            res.GhostX = Marshal.ReadInt32(bodyMem, cueJ * 0x70) / (float)Cfg.Q;
                            res.GhostZ = Marshal.ReadInt32(bodyMem, cueJ * 0x70 + 8) / (float)Cfg.Q;
                        }
                    }
                    if (steps % recordEvery == 0)
                    {
                        for (int j = 0; j < n; j++)
                        {
                            int x = Marshal.ReadInt32(bodyMem, j * 0x70), z = Marshal.ReadInt32(bodyMem, j * 0x70 + 8);
                            int dx = x - lastX[j], dz = z - lastZ[j];
                            if ((long)dx * dx + (long)dz * dz > 500L * 500L)
                            {
                                int ci = stepOrderToBall[j];
                                res.Paths[ci].Add(x / (float)Cfg.Q); res.Paths[ci].Add(z / (float)Cfg.Q);
                                lastX[j] = x; lastZ[j] = z; res.Moved[ci] = true;
                            }
                        }
                    }
                    if ((steps & 63) == 63)
                    {
                        if (cancel != null && cancel()) return null;
                        bool all = true;
                        for (int j = 0; j < n && all; j++)
                        {
                            IntPtr b = IntPtr.Add(bodyMem, j * 0x70);
                            if (Marshal.ReadByte(b, 0x56) == 0 && Marshal.ReadInt32(b, 4) >= -0x26666) all = false;
                        }
                        if (all) break;
                    }
                }
            }
            catch (Exception e) { Ready = false; Error = "物理调用异常: " + e.GetType().Name; return null; }
            for (int j = 0; j < n; j++)
            {
                int ci = stepOrderToBall[j];
                IntPtr b = IntPtr.Add(bodyMem, j * 0x70);
                int x = Marshal.ReadInt32(b, 0), y = Marshal.ReadInt32(b, 4), z = Marshal.ReadInt32(b, 8);
                res.RestX[ci] = x / (float)Cfg.Q; res.RestZ[ci] = z / (float)Cfg.Q;
                if (res.Moved[ci]) { res.Paths[ci].Add(res.RestX[ci]); res.Paths[ci].Add(res.RestZ[ci]); }
                int pk = Marshal.ReadInt32(b, 0x58);
                if (inp.Pos[3 * ci + 1] >= 0 && pk >= 0 && pk < 6 && (y < 0 || res.Moved[ci])) res.PocketOf[ci] = pk;
                if (inp.Pos[3 * ci + 1] >= 0 && y < 0 && res.PocketOf[ci] < 0) res.PocketOf[ci] = NearestPocket(res.RestX[ci], res.RestZ[ci]);
            }
            res.Steps = steps;
            res.Ms = sw.Elapsed.TotalMilliseconds;
            return res;
        }

        int NearestPocket(float x, float z)
        {
            int best = 0; float bd = float.MaxValue;
            for (int k = 0; k < 6; k++) { float dx = x - PocketPos[k, 0], dz = z - PocketPos[k, 1]; float d = dx * dx + dz * dz; if (d < bd) { bd = d; best = k; } }
            return best;
        }

        void FreeWorld()
        {
            foreach (IntPtr p in new[] { blkMem, arrMem, cushMem, pockMem, cushVec, pockVec, bodyMem, holders })
                if (p != IntPtr.Zero) Marshal.FreeHGlobal(p);
            wMem = cushMem = pockMem = cushVec = pockVec = bodyMem = holders = vecMem = blkMem = arrMem = IntPtr.Zero;
            nBodies = 0; WorldApp = 0;
        }

        public void Detach()
        {
            lock (sync) DetachLocked();
        }
        void DetachLocked()
        {
            Ready = false;
            FreeWorld();
            if (img != IntPtr.Zero) { Native.VirtualFree(img, UIntPtr.Zero, 0x8000); img = IntPtr.Zero; }
            if (thunks != IntPtr.Zero) { Native.VirtualFree(thunks, UIntPtr.Zero, 0x8000); thunks = IntPtr.Zero; }
            Base = 0;
        }

        public void Dispose() { Detach(); }
    }

    // ------------------------------------------------------------------
    // 后台预测线程
    // ------------------------------------------------------------------
    sealed class Predictor : IDisposable
    {
        readonly NativePhysics eng;
        readonly Thread th;
        readonly AutoResetEvent ev = new AutoResetEvent(false);
        readonly object lk = new object();
        PhysInput pending;
        volatile bool stop;
        int version;
        public volatile SimResult Latest;
        public volatile string LastInfo = "";
        public int Runs;
        public Predictor(NativePhysics e)
        {
            eng = e;
            th = new Thread(Run) { IsBackground = true, Name = "PoolPhysics" };
            th.Start();
        }
        public void Request(PhysInput inp) { lock (lk) { pending = inp; version++; } ev.Set(); }
        bool Outdated(int v) { lock (lk) return version != v || stop; }
        void Run()
        {
            while (!stop)
            {
                ev.WaitOne(500);
                PhysInput inp; int myVer;
                lock (lk) { inp = pending; pending = null; myVer = version; }
                if (inp == null || stop) continue;
                try
                {
                    var r = eng.Simulate(inp, 13000, 3, () => Outdated(myVer));
                    if (r != null) Latest = r;
                    LastInfo = r != null ? ("ok " + r.Steps) : ("null ready=" + eng.Ready + " err=" + eng.Error + " n=" + inp.N + "/" + eng.BodyCount);
                    Runs++;
                }
                catch (Exception e) { LastInfo = "EXC " + e.GetType().Name + ": " + e.Message; }
            }
        }
        public void Dispose() { stop = true; ev.Set(); }
    }

    // ------------------------------------------------------------------
    // 回退：近似几何轨迹（原生物理不可用时）
    // ------------------------------------------------------------------
    enum HitKind { None, Ball, CushionX, CushionZ, Pocket }
    struct Hit { public HitKind Kind; public double T; public int Index; public V2 At; }
    class Segment { public List<V2> Pts = new List<V2>(); public Hit End; }
    class Tracer
    {
        readonly List<BallState> balls; readonly double R, XL, ZL;
        public Tracer(List<BallState> b, double r) { balls = b; R = r; XL = Cfg.NoseX - r; ZL = Cfg.NoseZ - r; }
        public Hit Cast(V2 p, V2 d, int ignA, int ignB)
        {
            var h = new Hit { Kind = HitKind.None, T = double.MaxValue, Index = -1 };
            double D = 2 * R;
            for (int i = 0; i < balls.Count; i++)
            {
                if (i == ignA || i == ignB || !balls[i].OnTable) continue;
                V2 w = balls[i].P - p;
                double proj = w.Dot(d);
                if (proj <= 0) continue;
                double perp2 = w.Dot(w) - proj * proj;
                if (perp2 >= D * D) continue;
                double t = Math.Max(0, proj - Math.Sqrt(D * D - perp2));
                if (t < h.T) { h.T = t; h.Kind = HitKind.Ball; h.Index = i; }
            }
            double tx = d.X > 1e-12 ? (XL - p.X) / d.X : d.X < -1e-12 ? (-XL - p.X) / d.X : double.MaxValue;
            double tz = d.Z > 1e-12 ? (ZL - p.Z) / d.Z : d.Z < -1e-12 ? (-ZL - p.Z) / d.Z : double.MaxValue;
            tx = Math.Max(0, tx); tz = Math.Max(0, tz);
            if (Math.Min(tx, tz) < h.T)
            {
                if (tx <= tz)
                {
                    V2 at = p + d * tx; double az = Math.Abs(at.Z);
                    h.T = tx; h.Kind = (az >= Cfg.CornerOpenZ || az <= Cfg.SideOpenZ) ? HitKind.Pocket : HitKind.CushionX;
                }
                else
                {
                    V2 at = p + d * tz;
                    h.T = tz; h.Kind = Math.Abs(at.X) >= Cfg.CornerOpenX ? HitKind.Pocket : HitKind.CushionZ;
                }
                h.Index = -1;
            }
            h.At = p + d * h.T;
            if (h.Kind == HitKind.Pocket) h.Index = NearestPocket(h.At);
            return h;
        }
        public static int NearestPocket(V2 at)
        {
            int best = 0; double bd = double.MaxValue;
            for (int k = 0; k < Cfg.Pockets.GetLength(0); k++)
            {
                double dx = at.X - Cfg.Pockets[k, 0], dz = at.Z - Cfg.Pockets[k, 1], dd = dx * dx + dz * dz;
                if (dd < bd) { bd = dd; best = k; }
            }
            return best;
        }
        public Segment Trace(V2 p, V2 d, int maxBounce, int ignA, int ignB)
        {
            var seg = new Segment();
            seg.Pts.Add(p);
            int bounces = 0;
            for (int guard = 0; guard < 12; guard++)
            {
                Hit h = Cast(p, d, ignA, ignB);
                seg.Pts.Add(h.At);
                seg.End = h;
                if (h.Kind == HitKind.CushionX || h.Kind == HitKind.CushionZ)
                {
                    if (bounces >= maxBounce) break;
                    bounces++;
                    d = h.Kind == HitKind.CushionX ? new V2(-Cfg.CushionRatio * d.X, d.Z).Norm() : new V2(d.X, -Cfg.CushionRatio * d.Z).Norm();
                    p = h.At;
                    continue;
                }
                break;
            }
            return seg;
        }
    }

    // ------------------------------------------------------------------
    // 叠加层窗口
    // ------------------------------------------------------------------
    class OverlayForm : Form
    {
        const int WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20, WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x8000000;
        const int HK_TOGGLE = 1, HK_PWR_DOWN = 2, HK_PWR_UP = 3, HK_SELECT = 4, HK_FIRE = 5;
        readonly GameReader reader = new GameReader();
        readonly NativePhysics engine = new NativePhysics();
        Predictor predictor; Planner planner; AutoShooter shooter;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly NotifyIcon tray = new NotifyIcon();
        ToolStripMenuItem miShow, miExact;
        readonly List<ToolStripMenuItem> powerItems = new List<ToolStripMenuItem>();
        bool enabled = true, useExact = true, showOthers = true;
        int powerPct = 100;
        int cueBounces = 2;
        IntPtr cachedRender; DateTime renderLookup = DateTime.MinValue; int cachedVw, cachedVh;
        IntPtr screenDC, memDC, hBmp, oldBmp, bits;
        Bitmap canvas; Graphics g;
        int cw, ch;
        string lastSig = null;
        bool shownSomething;
        string lastStatus = "";
        string engineNote = "";
        DateTime nextEngineTry = DateTime.MinValue;

        public OverlayForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(0, 0, 1, 1);
            Text = "PoolOverlay";

            var menu = new ContextMenuStrip();
            miShow = new ToolStripMenuItem("显示辅助线 (F8)", null, delegate { Toggle(); });
            miShow.Checked = true;
            menu.Items.Add(miShow);
            miExact = new ToolStripMenuItem("精确物理模拟（游戏原生物理）", null, delegate { useExact = !useExact; miExact.Checked = useExact; lastSig = null; });
            miExact.Checked = true;
            menu.Items.Add(miExact);
            var miOthers = new ToolStripMenuItem("显示其他被撞球的完整轨迹", null);
            miOthers.Checked = showOthers;
            miOthers.Click += delegate { showOthers = !showOthers; miOthers.Checked = showOthers; lastSig = null; };
            menu.Items.Add(miOthers);
            var miP = new ToolStripMenuItem("预览力度（F9 减 / F10 加）");
            foreach (int pct in new[] { 20, 30, 40, 50, 60, 70, 80, 90, 100 })
            {
                int pp = pct;
                var it = new ToolStripMenuItem(pct + "%", null, delegate { SetPower(pp); });
                it.Tag = pct;
                powerItems.Add(it);
                miP.DropDownItems.Add(it);
            }
            menu.Items.Add(miP);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("选球模式 (F6)", null, delegate { SelectKey(); }));
            menu.Items.Add(new ToolStripMenuItem("执行选定的击球 (F7)", null, delegate { FireKey(); }));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("退出", null, delegate { Close(); }));
            tray.ContextMenuStrip = menu;
            tray.Icon = MakeIcon();
            tray.Text = "台球轨迹辅助线";
            tray.Visible = true;
            tray.DoubleClick += delegate { Toggle(); };
            SetPower(powerPct);

            timer.Interval = 25;
            timer.Tick += delegate { OnTick(); };
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE; return cp; }
        }
        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.RegisterHotKey(Handle, HK_TOGGLE, 0, (uint)Keys.F8);
            Native.RegisterHotKey(Handle, HK_PWR_DOWN, 0, (uint)Keys.F9);
            Native.RegisterHotKey(Handle, HK_PWR_UP, 0, (uint)Keys.F10);
            bool hk = Native.RegisterHotKey(Handle, HK_SELECT, 0x4000, (uint)Keys.F6) & Native.RegisterHotKey(Handle, HK_FIRE, 0x4000, (uint)Keys.F7);
            screenDC = Native.GetDC(IntPtr.Zero);
            memDC = Native.CreateCompatibleDC(screenDC);
            predictor = new Predictor(engine); planner = new Planner(engine); shooter = new AutoShooter(reader, planner);
            timer.Start();
            tray.ShowBalloonTip(3000, "台球轨迹辅助线 v4.1.0", "已启动。F6 选球并计算最佳进球路线，F7 自动出杆（仅限单人练习桌）。F9/F10 调预览力度，F8 显示/隐藏。" + (hk ? "" : "注意：F6/F7 被其他程序占用，请改用托盘菜单。"), ToolTipIcon.Info);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312)
            {
                int id = m.WParam.ToInt32();
                if (id == HK_TOGGLE) Toggle();
                else if (id == HK_PWR_DOWN) SetPower(Math.Max(10, powerPct - 5));
                else if (id == HK_PWR_UP) SetPower(Math.Min(100, powerPct + 5));
                else if (id == HK_SELECT) SelectKey();
                else if (id == HK_FIRE) FireKey();
            }
            else if (m.Msg == 0x21) { m.Result = (IntPtr)3; return; }                  // 点击叠加层时不抢走游戏的焦点
            else if (m.Msg == 0x201 && mode == AutoMode.Select) { int lp = m.LParam.ToInt32(); PickAt((short)(lp & 0xffff), (short)(lp >> 16)); return; }
            else if (m.Msg == 0x204 && mode == AutoMode.Select) { SetMode(AutoMode.Off); return; }
            base.WndProc(ref m);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            Native.UnregisterHotKey(Handle, HK_TOGGLE); Native.UnregisterHotKey(Handle, HK_PWR_DOWN); Native.UnregisterHotKey(Handle, HK_PWR_UP); Native.UnregisterHotKey(Handle, HK_SELECT); Native.UnregisterHotKey(Handle, HK_FIRE);
            tray.Visible = false; tray.Dispose();
            if (shooter != null) shooter.RemoveHook();
            if (predictor != null) predictor.Dispose();
            FreeCanvas();
            if (memDC != IntPtr.Zero) Native.DeleteDC(memDC);
            if (screenDC != IntPtr.Zero) Native.ReleaseDC(IntPtr.Zero, screenDC);
            reader.Dispose();
            base.OnFormClosed(e);
        }

        void Toggle() { enabled = !enabled; miShow.Checked = enabled; lastSig = null; }
        void SetPower(int pct)
        {
            powerPct = pct;
            foreach (var it in powerItems) it.Checked = (int)it.Tag == pct;
            lastSig = null;
        }

        static Icon MakeIcon()
        {
            var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
            using (var gg = Graphics.FromImage(bmp))
            {
                gg.SmoothingMode = SmoothingMode.AntiAlias;
                gg.Clear(Color.Transparent);
                gg.FillEllipse(new SolidBrush(Color.FromArgb(255, 245, 245, 240)), 3, 3, 26, 26);
                gg.DrawEllipse(new Pen(Color.FromArgb(255, 40, 40, 40), 2), 3, 3, 26, 26);
                gg.DrawLine(new Pen(Color.FromArgb(255, 255, 200, 40), 3), 16, 16, 31, 1);
            }
            return Icon.FromHandle(bmp.GetHicon());
        }

        // 备用：按视口大小找可见的渲染窗口（必须完全一致；找不到就不画，避免画到大厅界面上）
        IntPtr FindRenderWindow(int pid, int vw, int vh)
        {
            IntPtr found = IntPtr.Zero;
            Native.EnumWindows(delegate (IntPtr hw, IntPtr l)
            {
                int p; Native.GetWindowThreadProcessId(hw, out p);
                if (p != pid || !Native.IsWindowVisible(hw)) return true;
                Native.RECT rc; Native.GetClientRect(hw, out rc);
                if (rc.R == vw && rc.B == vh) { found = hw; return false; }
                Native.EnumChildWindows(hw, delegate (IntPtr c, IntPtr l2)
                {
                    if (!Native.IsWindowVisible(c)) return true;
                    Native.RECT r2; Native.GetClientRect(c, out r2);
                    if (r2.R == vw && r2.B == vh) { found = c; return false; }
                    return true;
                }, IntPtr.Zero);
                return found == IntPtr.Zero;
            }, IntPtr.Zero);
            return found;
        }

        // 确保原生物理引擎与当前球桌同步
        void EnsureEngine()
        {
            if (!useExact || reader.M == null || reader.App == 0 || reader.GameDllBase == 0) return;
            if (engine.Ready && engine.Base == reader.GameDllBase && engine.WorldApp == reader.App && engine.WorldSig == reader.BodySig && engine.HasWorld) return;
            if (engine.HasWorld && engine.WorldSig != reader.BodySig) nextEngineTry = DateTime.MinValue;   // 重新摆球后立即重建
            if (DateTime.Now < nextEngineTry) return;
            nextEngineTry = DateTime.Now.AddSeconds(3);
            if (!engine.Ready || engine.Base != reader.GameDllBase)
            {
                if (!engine.Attach(reader.M, reader.GameDllBase, reader.GameDllSize, reader.Modules)) { engineNote = "精确模拟不可用：" + engine.Error; return; }
            }
            if (!engine.BuildWorld(reader.M, reader.App, reader)) { engineNote = "精确模拟：读取球桌数据失败"; return; }
            engine.WorldSig = reader.BodySig;
            engineNote = "";
        }

        PhysInput MakeInput(GameState s)
        {
            if (!s.HasShotInputs || s.SnapN == 0 || s.SnapN != engine.BodyCount) return null;
            int cueIdx; int[] pos = GameReader.ShotPos(s, out cueIdx);
            if (pos == null) return null;
            var inp = new PhysInput { N = s.SnapN, Pos = pos, Quat = s.SnapQuat, CueIndex = cueIdx, Nums = s.SnapNums };
            float speed = s.MaxSpeed * powerPct / 100f;
            livePower = false;
            if (s.CueMode != 0 && s.Pull - s.Gap > 0.01f)
            {
                // 拉杆出杆：松手时的力度 = 8 ×（拉杆距离 − 间隙），不超过上限（与游戏一致），拉杆过程中就能知道
                float pw = (float)(((double)s.Pull - s.Gap) * 8.0);
                speed = Math.Min(pw, s.MaxSpeed);
                livePower = true;
                livePct = (int)Math.Round(100.0 * speed / s.MaxSpeed);
            }
            float g = s.CueMode == 0 ? 0f : s.Gap;
            int[] v = new int[3], w = new int[3];
            ShotModel.Compute((float)s.AimDir.X, (float)s.AimDir.Z, s.Elev, s.Hx, s.Hy, s.Hz, s.Lift, s.BallR, g, s.SpinFactor, speed, v, w);
            inp.V0 = v; inp.W0 = w; inp.NeedClamp = true;
            ulong kh = 14695981039346656037UL;
            foreach (int x in pos) kh = Mix(kh, x);
            foreach (int x in s.SnapQuat) kh = Mix(kh, x);
            kh = Mix(kh, v[0]); kh = Mix(kh, v[2]); kh = Mix(kh, w[0]); kh = Mix(kh, w[1]); kh = Mix(kh, w[2]);
            inp.Key = kh.ToString("x");
            return inp;
        }

        string lastReqKey;
        DateTime nextDump = DateTime.MinValue, nextTickLog = DateTime.MinValue;
        bool debugAim, warnedFail, livePower;
        int livePct;
        DateTime nextFailCheck = DateTime.MinValue;

        // 游戏界面里的球桌控件（Qt 窗口名 mGameWidget）是否正在显示
        static bool TableWidgetVisible(int pid)
        {
            bool vis = false;
            var sb = new StringBuilder(64);
            Native.EnumWindows(delegate (IntPtr hw, IntPtr l)
            {
                int p; Native.GetWindowThreadProcessId(hw, out p);
                if (p != pid || !Native.IsWindowVisible(hw)) return true;
                Native.EnumChildWindows(hw, delegate (IntPtr c, IntPtr l2)
                {
                    sb.Length = 0; Native.GetWindowText(c, sb, 64);
                    if (sb.ToString() == "mGameWidget" && Native.IsWindowVisible(c)) { vis = true; return false; }
                    return true;
                }, IntPtr.Zero);
                return !vis;
            }, IntPtr.Zero);
            return vis;
        }

        readonly int myPid = Process.GetCurrentProcess().Id;

        void OnTick()
        {
            // 自动出杆期间由出杆线程独占读取，界面保持不变
            if (mode == AutoMode.Firing && fireStarted)
            {
                if (shooter.Busy) return;
                shooter.RemoveHook();
                Flash(shooter.Message, 5); SetMode(AutoMode.Off);
            }
            int fgPid0 = 0;
            Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out fgPid0);
            bool gameFg = reader.M != null && (fgPid0 == reader.M.Pid || fgPid0 == myPid);
            reader.Tick(gameFg || Program.Debug);
            if (reader.Status != lastStatus) { lastStatus = reader.Status; tray.Text = Trunc("台球辅助线: " + reader.Status, 63); }
            if (reader.FailCount >= 3 && !warnedFail && reader.M != null && DateTime.Now >= nextFailCheck)
            {
                // 球桌画面就在屏幕上却一直找不到球桌数据：明确提示，而不是什么都不显示
                nextFailCheck = DateTime.Now.AddSeconds(2);
                if (TableWidgetVisible(reader.M.Pid))
                {
                    warnedFail = true;
                    tray.ShowBalloonTip(8000, "台球轨迹辅助线", "球桌画面已打开，但没能识别出球桌数据，暂时无法显示辅助线。可能是游戏更新改变了数据结构。", ToolTipIcon.Warning);
                }
            }
            if (!Program.Debug)
            {
                // 快速判断：游戏不在前台/未开启时不做任何读取
                if (!enabled || reader.App == 0 || !gameFg)
                {
                    if (mode == AutoMode.Firing) { SetMode(AutoMode.Off); Notice("已取消自动出杆：游戏窗口不在前台", 4); }
                    if (shownSomething) { Present(Point.Empty, false); shownSomething = false; lastSig = null; }
                    timer.Interval = 60;
                    return;
                }
                timer.Interval = 25;
            }
            GameState s = reader.Read();
            debugAim = false;
            if (Program.Debug && s.Ok)
            {
                try
                {
                    string f = Path.Combine(Path.GetTempPath(), "PoolOverlay_aim.txt");
                    if (File.Exists(f))
                    {
                        double a = double.Parse(File.ReadAllText(f).Trim(), System.Globalization.CultureInfo.InvariantCulture) * Math.PI / 180;
                        s.AimDir = new V2(Math.Sin(a), -Math.Cos(a));
                        s.CueVisible = true;
                        debugAim = true;
                    }
                }
                catch { }
            }
            if (mode != AutoMode.Planning) EnsureEngine();
            StepAuto(s);

            bool show = enabled && s.Ok && s.CueVisible;
            if (Program.Debug && DateTime.Now >= nextTickLog)
            {
                nextTickLog = DateTime.Now.AddSeconds(1);
                IntPtr fgw = Native.GetForegroundWindow(); int fgp; Native.GetWindowThreadProcessId(fgw, out fgp);
                try
                {
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "PoolOverlay_tick.txt"), string.Format("{0:HH:mm:ss} status={1} app={2:X} cm={3:X} ok={4} cueVis={5} snap={6} shotIn={7} eng={8}/{9} note={10} fgPid={11} gamePid={12} scans={13} pred={14} runs={15} render={16:X} renderVis={17}" + Environment.NewLine,
                        DateTime.Now, s.Status, reader.App, reader.CueMove, s.Ok, s.CueVisible, s.SnapN, s.HasShotInputs, engine.Ready, engine.HasWorld, engineNote, fgp, reader.M != null ? reader.M.Pid : 0, reader.ScanCount, predictor != null ? predictor.LastInfo : "-", predictor != null ? predictor.Runs : -1, s.Render.ToInt32(), s.Render != IntPtr.Zero && Native.IsWindowVisible(s.Render)));
                }
                catch { }
            }
            IntPtr top = IntPtr.Zero, render = IntPtr.Zero;
            if (show)
            {
                render = s.Render;
                if (render == IntPtr.Zero)
                {
                    if (DateTime.Now >= renderLookup || cachedVw != s.VpW || cachedVh != s.VpH || !Native.IsWindowVisible(cachedRender))
                    {
                        cachedRender = FindRenderWindow(reader.M.Pid, s.VpW, s.VpH);
                        cachedVw = s.VpW; cachedVh = s.VpH; renderLookup = DateTime.Now.AddSeconds(1);
                    }
                    render = cachedRender;
                }
                top = render != IntPtr.Zero ? Native.GetAncestor(render, 2) : IntPtr.Zero;
                // 球桌画面必须真的可见（切到大厅/房间列表时渲染窗口会被隐藏）
                if (render == IntPtr.Zero || !Native.IsWindowVisible(render) || Native.IsIconic(top)) show = false;
                else
                {
                    IntPtr fg = Native.GetForegroundWindow();
                    int fpid; Native.GetWindowThreadProcessId(fg, out fpid);
                    if (fpid != reader.M.Pid && fpid != myPid && !debugAim) show = false;
                }
            }
            if (!show)
            {
                if (mode == AutoMode.Firing) { SetMode(AutoMode.Off); Notice("已取消自动出杆：没有可用的球杆", 4); }
                if (shownSomething) { Present(Point.Empty, false); shownSomething = false; lastSig = null; }
                return;
            }
            SimResult sim = null;
            bool exact = useExact && engine.Ready && engine.HasWorld;
            if (exact)
            {
                PhysInput inp = MakeInput(s);
                if (inp != null)
                {
                    if (inp.Key != lastReqKey) { lastReqKey = inp.Key; predictor.Request(inp); }
                    var lr = predictor.Latest;
                    if (lr != null && lr.Key == inp.Key) sim = lr;
                    else if (lr != null && lr.N == inp.N) sim = lr;   // 新结果出来前先显示上一帧
                }
                else exact = false;
            }
            var origin = new Native.POINT(0, 0);
            Native.ClientToScreen(render, ref origin);
            Point scr = new Point(origin.X + s.VpL, origin.Y + s.VpT);

            string sig = Signature(s, scr) + (sim != null ? sim.Key.GetHashCode().ToString() + sim.Steps : "x") + powerPct + exact + engineNote + showOthers + AutoSig(s, scr);
            if (sig == lastSig) return;
            lastSig = sig;

            EnsureCanvas(s.VpW, s.VpH);
            g.Clear(Color.Transparent);
            cur = s;
            if (mode != AutoMode.Off) DrawAuto(s);
            else
            {
                if (exact && sim != null) DrawSim(s, sim);
                else DrawPrediction(s);
                DrawInfo(s, exact && sim != null);
            }
            if (flash.Length > 0) DrawText(flash, 0.045f, Color.FromArgb(255, 255, 214, 64));
            Present(scr, true);
            shownSomething = true;
            if (mode == AutoMode.Firing && !fireStarted) { fireStarted = true; shooter.Start(plan); }
            if (Program.Debug)
            {
                nextDump = DateTime.Now.AddMilliseconds(400);
                try
                {
                    string dir = Path.GetTempPath();
                    canvas.Save(Path.Combine(dir, "PoolOverlay_layer.png"), ImageFormat.Png);
                    File.WriteAllText(Path.Combine(dir, "PoolOverlay_state.txt"), string.Format("status={0} screen={1},{2} vp={3}x{4} exact={5} sim={6} steps={7} ms={8:F1} firstHit={9} note={10}",
                        s.Status, scr.X, scr.Y, s.VpW, s.VpH, exact, sim != null, sim != null ? sim.Steps : 0, sim != null ? sim.Ms : 0, sim != null ? sim.FirstHit : -2, engineNote));
                }
                catch { }
            }
        }

        static string Trunc(string t, int n) { return t.Length <= n ? t : t.Substring(0, n); }

        static ulong Mix(ulong h, double v) { long q = (long)Math.Round(v * 1e6); h ^= (ulong)q; return h * 1099511628211UL; }
        string Signature(GameState s, Point scr)
        {
            ulong h = 14695981039346656037UL;
            h = Mix(h, scr.X); h = Mix(h, scr.Y); h = Mix(h, s.VpW); h = Mix(h, s.VpH);
            h = Mix(h, s.AimDir.X); h = Mix(h, s.AimDir.Z); h = Mix(h, s.Hx); h = Mix(h, s.Hy); h = Mix(h, s.Hz); h = Mix(h, s.Elev);
            h = Mix(h, s.Lift); h = Mix(h, s.Pull);
            foreach (var b in s.Balls) { h = Mix(h, b.Num); h = Mix(h, b.P.X); h = Mix(h, b.P.Z); h = Mix(h, b.OnTable ? 1 : 0); }
            for (int i = 0; i < 16; i++) { h = Mix(h, s.View[i]); h = Mix(h, s.Proj[i]); }
            return h.ToString("x");
        }

        // ---- 绘制 ----
        void EnsureCanvas(int w, int h)
        {
            if (canvas != null && w == cw && h == ch) return;
            FreeCanvas();
            var bi = new Native.BITMAPINFOHEADER();
            bi.biSize = Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
            bi.biWidth = w; bi.biHeight = -h; bi.biPlanes = 1; bi.biBitCount = 32;
            hBmp = Native.CreateDIBSection(memDC, ref bi, 0, out bits, IntPtr.Zero, 0);
            oldBmp = Native.SelectObject(memDC, hBmp);
            canvas = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, bits);
            g = Graphics.FromImage(canvas);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            cw = w; ch = h;
        }

        void FreeCanvas()
        {
            if (g != null) { g.Dispose(); g = null; }
            if (canvas != null) { canvas.Dispose(); canvas = null; }
            if (hBmp != IntPtr.Zero) { Native.SelectObject(memDC, oldBmp); Native.DeleteObject(hBmp); hBmp = IntPtr.Zero; }
        }

        void Present(Point at, bool visible)
        {
            if (canvas == null) EnsureCanvas(16, 16);
            if (!visible) g.Clear(Color.Transparent);
            var dst = new Native.POINT(at.X, at.Y);
            var size = new Native.SIZE(cw, ch);
            var src = new Native.POINT(0, 0);
            var blend = new Native.BLEND { Op = 0, Flags = 0, Alpha = 255, Format = 1 };
            Native.UpdateLayeredWindow(Handle, screenDC, ref dst, ref size, memDC, ref src, 0, ref blend, 2);
        }

        GameState cur;
        PointF W2S(double x, double z, double y)
        {
            double[] V = cur.View, P = cur.Proj;
            double vx = V[0] * x + V[1] * y + V[2] * z + V[3];
            double vy = V[4] * x + V[5] * y + V[6] * z + V[7];
            double vz = V[8] * x + V[9] * y + V[10] * z + V[11];
            double vw = V[12] * x + V[13] * y + V[14] * z + V[15];
            double cx = P[0] * vx + P[1] * vy + P[2] * vz + P[3] * vw;
            double cy = P[4] * vx + P[5] * vy + P[6] * vz + P[7] * vw;
            double cwv = P[12] * vx + P[13] * vy + P[14] * vz + P[15] * vw;
            if (Math.Abs(cwv) < 1e-9) cwv = 1e-9;
            return new PointF((float)((cx / cwv + 1) * 0.5 * cur.VpW), (float)((1 - cy / cwv) * 0.5 * cur.VpH));
        }
        PointF W2S(V2 p) { return W2S(p.X, p.Z, cur.R); }
        float PxPerUnit() { var a = W2S(new V2(0, 0)); var b = W2S(new V2(0, 1)); var c = W2S(new V2(1, 0)); return (float)((Dist(a, b) + Dist(a, c)) / 2); }
        static double Dist(PointF a, PointF b) { return Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y)); }

        static readonly Color ColCue = Color.FromArgb(235, 255, 255, 255);
        static readonly Color ColObj = Color.FromArgb(240, 255, 214, 64);
        static readonly Color ColOther = Color.FromArgb(170, 255, 160, 90);
        static readonly Color ColAfter = Color.FromArgb(220, 120, 210, 255);
        static readonly Color ColPocket = Color.FromArgb(240, 80, 255, 130);
        static readonly Color ColShadow = Color.FromArgb(110, 0, 0, 0);

        // ---- 精确模拟结果 ----
        void DrawSim(GameState s, SimResult r)
        {
            float ppu = PxPerUnit();
            float lw = Math.Max(2f, ppu * 0.0026f);
            float rpx = (float)(s.R * ppu);
            int cueIdx = Array.IndexOf(s.SnapNums, 0);
            // 其他被带动的球：默认只标出会进的袋；开启“显示其他球轨迹”后画出完整路线
            for (int i = 0; i < r.N; i++)
            {
                if (i == cueIdx || i == r.FirstHit || !r.Moved[i]) continue;
                if (showOthers)
                {
                    DrawPolyline(r.Paths[i], ColOther, lw * 0.8f, false);
                    DrawRestOrPocket(r, i, ColOther, rpx, lw * 0.8f);
                }
                else if (r.PocketOf[i] >= 0) DrawRestOrPocket(r, i, ColOther, rpx, lw * 0.8f);
            }
            // 第一目标球
            if (r.FirstHit >= 0 && r.Moved[r.FirstHit])
            {
                DrawPolyline(r.Paths[r.FirstHit], ColObj, lw * 1.1f, false);
                DrawRestOrPocket(r, r.FirstHit, ColObj, rpx, lw);
            }
            // 母球：碰球前实线，碰球后虚线
            if (cueIdx >= 0)
            {
                var path = r.Paths[cueIdx];
                if (r.HasGhost)
                {
                    int split = SplitIndex(path, r.GhostX, r.GhostZ);
                    var before = path.GetRange(0, Math.Min(path.Count, split + 2));
                    before.Add(r.GhostX); before.Add(r.GhostZ);
                    var after = new List<float> { r.GhostX, r.GhostZ };
                    if (split + 2 < path.Count) after.AddRange(path.GetRange(split + 2, path.Count - split - 2));
                    DrawPolyline(after, ColAfter, lw * 0.95f, true);
                    DrawPolyline(before, ColCue, lw, false);
                    var gp = W2S(r.GhostX, r.GhostZ, s.R);
                    using (var pen = new Pen(ColShadow, lw + 2)) g.DrawEllipse(pen, gp.X - rpx, gp.Y - rpx, 2 * rpx, 2 * rpx);
                    using (var pen = new Pen(ColCue, lw)) g.DrawEllipse(pen, gp.X - rpx, gp.Y - rpx, 2 * rpx, 2 * rpx);
                }
                else DrawPolyline(path, ColCue, lw, false);
                DrawRestOrPocket(r, cueIdx, r.HasGhost ? ColAfter : ColCue, rpx, lw);
            }
        }

        static int SplitIndex(List<float> path, float gx, float gz)
        {
            int best = 0; float bd = float.MaxValue;
            for (int i = 0; i + 1 < path.Count; i += 2)
            {
                float dx = path[i] - gx, dz = path[i + 1] - gz, d = dx * dx + dz * dz;
                if (d < bd) { bd = d; best = i; }
            }
            return best;
        }

        void DrawPolyline(List<float> pts, Color col, float width, bool dashed)
        {
            if (pts == null || pts.Count < 4) return;
            var p = new PointF[pts.Count / 2];
            for (int i = 0; i < p.Length; i++) p[i] = W2S(pts[2 * i], pts[2 * i + 1], cur.R);
            using (var sh = new Pen(ColShadow, width + 2.5f))
            using (var pen = new Pen(col, width))
            {
                sh.LineJoin = pen.LineJoin = LineJoin.Round;
                sh.StartCap = sh.EndCap = pen.StartCap = pen.EndCap = LineCap.Round;
                if (dashed) { pen.DashPattern = new float[] { 3f, 2.2f }; sh.DashPattern = new float[] { 3f, 2.2f }; }
                g.DrawLines(sh, p);
                g.DrawLines(pen, p);
            }
        }

        void DrawRestOrPocket(SimResult r, int i, Color col, float rpx, float lw)
        {
            if (r.PocketOf[i] >= 0)
            {
                int k = r.PocketOf[i];
                var c = W2S(r.PocketPos[k, 0], r.PocketPos[k, 1], cur.R);
                float pr = (float)(0.05 * PxPerUnit()) + lw * 1.5f;
                using (var pen = new Pen(ColShadow, lw * 1.6f + 2)) g.DrawEllipse(pen, c.X - pr, c.Y - pr, 2 * pr, 2 * pr);
                using (var pen = new Pen(ColPocket, lw * 1.6f)) g.DrawEllipse(pen, c.X - pr, c.Y - pr, 2 * pr, 2 * pr);
            }
            else if (r.Moved[i])
            {
                var c = W2S(r.RestX[i], r.RestZ[i], cur.R);
                using (var pen = new Pen(col, lw * 0.8f)) { pen.DashPattern = new float[] { 2f, 1.5f }; g.DrawEllipse(pen, c.X - rpx, c.Y - rpx, 2 * rpx, 2 * rpx); }
            }
        }

        void DrawInfo(GameState s, bool exact)
        {
            string txt = exact ? (livePower ? string.Format("力度 {0}%（按拉杆距离）", livePct) : string.Format("预览力度 {0}%  (F9/F10)", powerPct))
                               : (engineNote.Length > 0 ? engineNote : "近似模式");
            DrawText(txt, 0.012f, Color.FromArgb(230, 255, 255, 255));
        }

        void DrawText(string txt, float yFrac, Color col)
        {
            float fs = Math.Max(11f, cur.VpH / 75f);
            using (var f = new Font("Microsoft YaHei UI", fs, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                var sz = g.MeasureString(txt, f);
                var pt = new PointF(cur.VpW * 0.47f - sz.Width / 2, cur.VpH * yFrac);
                using (var b = new SolidBrush(Color.FromArgb(150, 0, 0, 0))) g.DrawString(txt, f, b, pt.X + 1.5f, pt.Y + 1.5f);
                using (var b = new SolidBrush(col)) g.DrawString(txt, f, b, pt);
            }
        }

        // ------------------------------------------------------------------
        // 选球击球模式
        // ------------------------------------------------------------------
        enum AutoMode { Off, Select, Planning, Ready, Firing }
        AutoMode mode = AutoMode.Off; bool fireStarted;
        ShotPlan plan; Planner.Job job; int hover = -1;
        volatile ShotPlan planOut; volatile bool planDone;
        string flash = ""; DateTime flashUntil;

        void Flash(string t, double sec) { flash = t; flashUntil = DateTime.Now.AddSeconds(sec); lastSig = null; AutoShooter.Log("MSG " + t); }

        // 快捷键的提示：辅助线画面没在显示时（没有球杆、不在球桌）改用托盘气泡，避免按了没反应
        void Notice(string t, double sec) { Flash(t, sec); if (!shownSomething) tray.ShowBalloonTip(2500, "台球轨迹辅助线", t, ToolTipIcon.Info); }

        void SetMode(AutoMode m)
        {
            if (mode == AutoMode.Planning && m != AutoMode.Ready && job != null) job.Cancel = true;
            mode = m; hover = -1; fireStarted = false; lastSig = null;
            if (m == AutoMode.Off || m == AutoMode.Select) plan = null;
            // 选球时叠加层接收鼠标点击，其他时候完全穿透
            int ex = Native.GetWindowLong(Handle, -20);
            Native.SetWindowLong(Handle, -20, m == AutoMode.Select ? ex & ~WS_EX_TRANSPARENT : ex | WS_EX_TRANSPARENT);
            Cursor = m == AutoMode.Select ? Cursors.Hand : Cursors.Default;
        }

        void SelectKey()
        {
            if (mode == AutoMode.Firing) return;
            if (mode == AutoMode.Select) { SetMode(AutoMode.Off); return; }
            string why;
            if (!enabled) Toggle();
            if (!reader.SoloTable(out why)) { SetMode(AutoMode.Off); Notice(why, 4); return; }
            GameState s = reader.Read();
            if (!s.Ok || s.TableState != 0 || !s.CueVisible) { SetMode(AutoMode.Off); Notice(s.Ok && s.TableState == 2 ? "球还在滚动，停稳后再选球" : "还没出现球杆（如需要请先摆好母球）", 3); return; }
            if (!engine.Ready || !engine.HasWorld) { Notice("物理引擎未就绪，无法计算路线", 4); return; }
            flash = ""; reader.ForceRefresh(); SetMode(AutoMode.Select);
        }

        void FireKey()
        {
            if (mode == AutoMode.Ready && plan != null) { mode = AutoMode.Firing; fireStarted = false; lastSig = null; }
            else if (mode == AutoMode.Planning) Flash("正在计算路线，请稍候", 2);
            else if (mode != AutoMode.Firing) Notice("请先按 F6 选择目标球", 3);
        }

        int BallAt(GameState s, double x, double y)
        {
            cur = s; int best = -1; double bd = s.R * PxPerUnit() * 1.7;
            if (s.SnapNums == null) return -1;
            foreach (var b in s.Balls)
            {
                if (b.Num == 0 || !b.OnTable) continue;
                double d = Dist(W2S(b.P), new PointF((float)x, (float)y));
                if (d < bd) { bd = d; best = Array.IndexOf(s.SnapNums, b.Num); }
            }
            return best;
        }

        void PickAt(int x, int y)
        {
            GameState s = reader.Read(); if (!s.Ok) return;
            int t = BallAt(s, x, y); if (t < 0) return;
            EnsureEngine();
            if (s.CueMode == 0) { SetMode(AutoMode.Off); Flash("当前出杆方式按推杆速度决定力度，不支持自动出杆", 4); return; }
            job = reader.MakeJob(s, t);
            if (job == null || engine.BodyCount != s.SnapN) { Flash("读取球桌数据失败，请重试", 3); return; }
            SetMode(AutoMode.Planning); planDone = false; planOut = null;
            var jb = job;
            ThreadPool.QueueUserWorkItem(delegate
            {
                ShotPlan r = null; try { r = planner.Run(jb); } catch (Exception e) { AutoShooter.Log("PLAN ERROR " + e); }
                if (jb == job && !jb.Cancel) { planOut = r; planDone = true; }
            });
        }

        void StepAuto(GameState s)
        {
            if (flash.Length > 0 && DateTime.Now > flashUntil) { flash = ""; lastSig = null; }
            if (mode == AutoMode.Off || mode == AutoMode.Firing || !s.Ok) return;
            if (s.TableState == 2) { SetMode(AutoMode.Off); return; }
            if (mode == AutoMode.Select)
            {
                var o = new Native.POINT(0, 0); Native.POINT c; Native.GetCursorPos(out c);
                if (s.Render != IntPtr.Zero && Native.ClientToScreen(s.Render, ref o)) hover = BallAt(s, c.X - o.X - s.VpL, c.Y - o.Y - s.VpT);
            }
            else if (mode == AutoMode.Planning && planDone)
            {
                plan = planOut; planDone = false;
                if (plan == null) { int num = job.Nums[job.Target]; SetMode(AutoMode.Select); Flash(num + " 号球没有找到能进的路线，请换一颗", 5); }
                else
                {
                    AutoShooter.Log(string.Format("PLAN ball={0} pocket={1} k={2}/{3} speed={4:F2} yaw={5:F5} window={6:F5} score={7:F1} kind={8} tested={9} ms={10:F0}", plan.TargetNum, plan.Pocket, plan.K, plan.KMax, plan.Speed, plan.Yaw, plan.Window, plan.Score, plan.Kind, plan.Tested, plan.Ms));
                    SetMode(AutoMode.Ready);
                }
            }
            if (mode == AutoMode.Ready && GameReader.PosKey(s) != plan.PosKey) { SetMode(AutoMode.Off); Flash("球的位置已变化，请重新选球", 3); }
        }

        string AutoSig(GameState s, Point scr) { return "|" + mode + hover + flash + (plan != null ? plan.Yaw.ToString("R") + plan.K : ""); }

        void DrawAuto(GameState s)
        {
            float ppu = PxPerUnit(), rpx = (float)(s.R * ppu), lw = Math.Max(2f, ppu * 0.0026f);
            if (mode == AutoMode.Select)
            {
                g.Clear(Color.FromArgb(1, 0, 0, 0));     // 近乎透明，但能接住鼠标点击
                foreach (var b in s.Balls)
                {
                    if (b.Num == 0 || !b.OnTable) continue;
                    var c = W2S(b.P); bool h = hover >= 0 && s.SnapNums[hover] == b.Num; float r = rpx * (h ? 1.35f : 1.15f);
                    using (var pen = new Pen(h ? ColPocket : Color.FromArgb(120, 255, 255, 255), h ? lw * 1.6f : lw * 0.7f)) g.DrawEllipse(pen, c.X - r, c.Y - r, 2 * r, 2 * r);
                }
                DrawText(hover >= 0 ? "选球模式：单击选定 " + s.SnapNums[hover] + " 号球" : "选球模式：单击要打进的球（F6 或右键取消）", 0.012f, Color.FromArgb(240, 255, 255, 255));
                return;
            }
            int t = mode == AutoMode.Planning ? job.Target : plan.Target;
            if (plan != null && plan.Sim != null) DrawSim(s, plan.Sim);
            foreach (var b in s.Balls) if (b.Num == s.SnapNums[t])
                {
                    var c = W2S(b.P); float r = rpx * 1.35f;
                    using (var pen = new Pen(ColPocket, lw * 1.4f)) g.DrawEllipse(pen, c.X - r, c.Y - r, 2 * r, 2 * r);
                }
            string txt = mode == AutoMode.Planning ? "正在计算 " + s.SnapNums[t] + " 号球的最佳进球路线 …"
                : string.Format("{0} 号球：{1}，力度 {2}%", plan.TargetNum, plan.Kind, (int)Math.Round(100.0 * plan.Speed / s.MaxSpeed)) + (mode == AutoMode.Firing ? "　正在自动出杆，请勿移动鼠标 …" : "　F7 自动出杆 · F6 重新选球");
            DrawText(txt, 0.012f, Color.FromArgb(240, 255, 255, 255));
        }

        // ---- 回退：近似几何 ----
        void DrawPrediction(GameState s)
        {
            var tr = new Tracer(s.Balls, s.R);
            int cueIdx = s.Balls.IndexOf(s.Cue);
            float ppu = PxPerUnit();
            float lw = Math.Max(2f, ppu * 0.0028f);
            float rpx = (float)(s.R * ppu);
            Segment cue = tr.Trace(s.Cue.P, s.AimDir, cueBounces, cueIdx, -1);
            DrawPath(cue, ColCue, lw, false, true);
            if (cue.End.Kind == HitKind.Ball)
            {
                int oi = cue.End.Index;
                V2 ghost = cue.End.At;
                V2 obj = s.Balls[oi].P;
                V2 n = (obj - ghost).Norm();
                V2 dIn = (cue.Pts[cue.Pts.Count - 1] - cue.Pts[cue.Pts.Count - 2]).Norm();
                Segment op = tr.Trace(obj, n, 2, oi, cueIdx);
                DrawPath(op, ColObj, lw * 1.15f, false, true);
                DrawEnd(op, ColObj, rpx, lw);
                V2 t = dIn - n * dIn.Dot(n);
                if (t.Len > 0.03)
                {
                    Segment ca = tr.Trace(ghost, t.Norm(), 1, cueIdx, oi);
                    DrawPath(ca, ColAfter, lw * 0.9f, true, false);
                    DrawEnd(ca, ColAfter, rpx, lw * 0.9f);
                }
                var gp = W2S(ghost);
                using (var pen = new Pen(ColShadow, lw + 2)) g.DrawEllipse(pen, gp.X - rpx, gp.Y - rpx, 2 * rpx, 2 * rpx);
                using (var pen = new Pen(ColCue, lw)) g.DrawEllipse(pen, gp.X - rpx, gp.Y - rpx, 2 * rpx, 2 * rpx);
            }
            else DrawEnd(cue, ColCue, rpx, lw);
        }

        void DrawPath(Segment seg, Color col, float width, bool dashed, bool startAtEdge)
        {
            if (seg.Pts.Count < 2) return;
            var pts = new PointF[seg.Pts.Count];
            for (int i = 0; i < pts.Length; i++) pts[i] = W2S(seg.Pts[i]);
            if (startAtEdge)
            {
                V2 a = seg.Pts[0], b = seg.Pts[1];
                if ((b - a).Len > cur.R * 1.2) pts[0] = W2S(a + (b - a).Norm() * cur.R);
            }
            for (int i = 0; i + 1 < pts.Length; i++)
            {
                double f = Math.Pow(0.72, i);
                Color c = Color.FromArgb((int)(col.A * f), col);
                Color sc = Color.FromArgb((int)(ColShadow.A * f), ColShadow);
                using (var sh = new Pen(sc, width + 2.5f))
                using (var pen = new Pen(c, width))
                {
                    sh.StartCap = sh.EndCap = pen.StartCap = pen.EndCap = LineCap.Round;
                    if (dashed) { pen.DashPattern = new float[] { 3f, 2.2f }; sh.DashPattern = new float[] { 3f, 2.2f }; }
                    g.DrawLine(sh, pts[i], pts[i + 1]);
                    g.DrawLine(pen, pts[i], pts[i + 1]);
                }
            }
        }

        void DrawEnd(Segment seg, Color col, float rpx, float lw)
        {
            if (seg.Pts.Count < 2) return;
            Hit e = seg.End;
            if (e.Kind == HitKind.Pocket)
            {
                var c = W2S(new V2(Cfg.Pockets[e.Index, 0], Cfg.Pockets[e.Index, 1]));
                float pr = (float)(Cfg.Pockets[e.Index, 2] * PxPerUnit()) + lw * 2;
                using (var pen = new Pen(ColShadow, lw * 1.6f + 2)) g.DrawEllipse(pen, c.X - pr, c.Y - pr, 2 * pr, 2 * pr);
                using (var pen = new Pen(ColPocket, lw * 1.6f)) g.DrawEllipse(pen, c.X - pr, c.Y - pr, 2 * pr, 2 * pr);
            }
            else if (e.Kind == HitKind.Ball)
            {
                var c = W2S(e.At);
                using (var pen = new Pen(Color.FromArgb(150, col), lw * 0.8f)) g.DrawEllipse(pen, c.X - rpx, c.Y - rpx, 2 * rpx, 2 * rpx);
            }
        }
    }

    // ------------------------------------------------------------------
    // 自检：用录制的真实击球验证原生物理（--selftest 文件）
    // ------------------------------------------------------------------
    static class SelfTest
    {
        public static void Run(string file)
        {
            var log = new StringBuilder();
            string outPath = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "PoolOverlay_selftest.txt");
            try
            {
                var gr = new GameReader();
                var t0 = DateTime.Now;
                while ((gr.App == 0 || gr.M == null) && (DateTime.Now - t0).TotalSeconds < 20) { gr.Tick(true); Thread.Sleep(200); }
                if (gr.App == 0) { log.AppendLine("未连接到球桌: " + gr.Status); File.WriteAllText(outPath, log.ToString()); return; }
                var eng = new NativePhysics();
                if (!eng.Attach(gr.M, gr.GameDllBase, gr.GameDllSize, gr.Modules)) { log.AppendLine("Attach 失败: " + eng.Error); File.WriteAllText(outPath, log.ToString()); return; }
                if (!eng.BuildWorld(gr.M, gr.App, gr)) { log.AppendLine("BuildWorld 失败"); File.WriteAllText(outPath, log.ToString()); return; }
                log.AppendLine("引擎就绪 base=0x" + eng.Base.ToString("X") + " bodies=" + eng.BodyCount);
                var st = gr.Read();
                string[] tok = File.ReadAllText(file).Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                int p = 0;
                int count = int.Parse(tok[p++]);
                for (int k = 0; k < count; k++)
                {
                    int n = int.Parse(tok[p++]);
                    var inp = new PhysInput { N = n, Pos = new int[3 * n], Quat = new int[4 * n], CueIndex = Array.IndexOf(st.SnapNums, 0), Key = "t" + k };
                    for (int i = 0; i < 3 * n; i++) inp.Pos[i] = int.Parse(tok[p++]);
                    for (int i = 0; i < 4 * n; i++) inp.Quat[i] = int.Parse(tok[p++]);
                    for (int i = 0; i < 3; i++) inp.V0[i] = int.Parse(tok[p++]);
                    for (int i = 0; i < 3; i++) inp.W0[i] = int.Parse(tok[p++]);
                    var post = new int[3 * n];
                    for (int i = 0; i < 3 * n; i++) post[i] = int.Parse(tok[p++]);
                    var r = eng.Simulate(inp, 30000, 3, null);
                    if (r == null) { log.AppendLine("shot " + k + ": 模拟失败 " + eng.Error); continue; }
                    double worst = 0; int pocketMismatch = 0, moved = 0, pocketed = 0;
                    var detail = new StringBuilder();
                    for (int i = 0; i < n; i++)
                    {
                        int num = st.SnapNums != null && i < st.SnapNums.Length ? st.SnapNums[i] : i;
                        if (r.Moved[i]) moved++;
                        bool simP = r.PocketOf[i] >= 0 || (inp.Pos[3 * i + 1] < 0);
                        bool realP = post[3 * i + 1] < 0;
                        if (realP && inp.Pos[3 * i + 1] >= 0) pocketed++;
                        if (simP != realP) { pocketMismatch++; detail.AppendLine(string.Format("    ball {0}: pocket mismatch sim={1} real={2}", num, simP, realP)); continue; }
                        if (realP) continue;
                        double dx = r.RestX[i] - post[3 * i] / Cfg.Q, dz = r.RestZ[i] - post[3 * i + 2] / Cfg.Q;
                        double d = Math.Sqrt(dx * dx + dz * dz);
                        worst = Math.Max(worst, d);
                        if (d > 0) detail.AppendLine(string.Format("    ball {0}: sim ({1:F5}, {2:F5}) real ({3:F5}, {4:F5}) err {5:F6} m", num, r.RestX[i], r.RestZ[i], post[3 * i] / Cfg.Q, post[3 * i + 2] / Cfg.Q, d));
                    }
                    log.AppendLine(string.Format("shot {0}: steps={1} time={2:F1}ms moved={6} pocketed={7} worst={3:F6} m pocketMismatch={4} firstHit={5}", k, r.Steps, r.Ms, worst, pocketMismatch, r.FirstHit, moved, pocketed));
                    log.Append(detail.ToString());
                }
            }
            catch (Exception e) { log.AppendLine("异常: " + e); }
            File.WriteAllText(outPath, log.ToString());
        }
    }

    static class Dbg
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int VehDel(IntPtr pExc);
        [DllImport("kernel32.dll")] public static extern IntPtr AddVectoredExceptionHandler(uint first, VehDel h);
        public static VehDel veh;
        public static void InstallVeh()
        {
            veh = delegate (IntPtr pExc)
            {
                try
                {
                    IntPtr rec = Marshal.ReadIntPtr(pExc, 0), ctx = Marshal.ReadIntPtr(pExc, 4);
                    uint code = (uint)Marshal.ReadInt32(rec, 0);
                    uint addr = (uint)Marshal.ReadInt32(rec, 12);
                    int np = Marshal.ReadInt32(rec, 16);
                    uint i0 = np > 0 ? (uint)Marshal.ReadInt32(rec, 20) : 0, i1 = np > 1 ? (uint)Marshal.ReadInt32(rec, 24) : 0;
                    // x86 CONTEXT: Edi@0x9c Esi@0xa0 Ebx@0xa4 Edx@0xa8 Ecx@0xac Eax@0xb0 Ebp@0xb4 Eip@0xb8 Esp@0xc4
                    Log(string.Format("EXC code={0:X8} at={1:X8} info0={2:X} info1={3:X8} eax={4:X8} ebx={5:X8} ecx={6:X8} edx={7:X8} esi={8:X8} edi={9:X8} ebp={10:X8} esp={11:X8}",
                        code, addr, i0, i1, Marshal.ReadInt32(ctx, 0xb0), Marshal.ReadInt32(ctx, 0xa4), Marshal.ReadInt32(ctx, 0xac), Marshal.ReadInt32(ctx, 0xa8),
                        Marshal.ReadInt32(ctx, 0xa0), Marshal.ReadInt32(ctx, 0x9c), Marshal.ReadInt32(ctx, 0xb4), Marshal.ReadInt32(ctx, 0xc4)));
                }
                catch { }
                return 0;
            };
            AddVectoredExceptionHandler(1, veh);
        }
        public static string File;
        public static void Log(string s) { if (File == null) return; try { System.IO.File.AppendAllText(File, DateTime.Now.ToString("HH:mm:ss.fff ") + s + Environment.NewLine); } catch { } }
    }

    static class Program
    {
        public static bool Debug;
        [STAThread]
        static void Main(string[] args)
        {
            try { Native.SetProcessDpiAwareness(2); } catch { try { Native.SetProcessDPIAware(); } catch { } }
            foreach (var a in args) if (a == "--debug") Program.Debug = true;
            if (args.Length >= 2 && args[0] == "--plantest") { PlanTest.Run(args[1]); return; }
            if (args.Length >= 2 && args[0] == "--selftest")
            {
                Dbg.File = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "PoolOverlay_debug.log");
                Dbg.InstallVeh();
                SelfTest.Run(args[1]); return;
            }
            bool created;
            using (var mtx = new Mutex(true, "PoolOverlay_Poolians_SingleInstance", out created))
            {
                if (!created) { MessageBox.Show("台球轨迹辅助线已经在运行（见右下角托盘图标）。", "PoolOverlay"); return; }
                Application.EnableVisualStyles();
                var f = new OverlayForm();
                f.Show();
                Application.Run(f);
            }
        }
    }
}
