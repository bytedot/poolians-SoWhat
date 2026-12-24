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
// 选球击球模式（v4.0.0 加入）：选定目标球 -> 搜索最佳进球路线 -> 按快捷键自动出杆
// - 路线搜索：用游戏自己的物理代码（见 NativePhysics）多线程模拟上千种方向/力度组合，再按稳定性、走位等打分。
// - 自动出杆：只用模拟鼠标（移动、按住左键往下拉、松开），和手动操作完全一样；不写游戏内存。
//   游戏的方向由鼠标所在像素决定，力度由拉杆像素数决定，所以松手之前可以用实际杆位再完整模拟一遍，确认会进才出杆。
// - 只在单人练习桌（对手是自己、本地玩家或练习机器人）启用；判断不出来时一律不启用。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace PoolOverlay
{
    // ------------------------------------------------------------------
    // 游戏的自动抬杆（避开库边/外框/其他球），移植自 game.dll 的杆位更新代码
    // ------------------------------------------------------------------
    class CueAvoid
    {
        public double[][] Segs;                 // 库边线段：ax, az, bx, bz, nx, nz
        public double[] Bx, By, Bz;             // 除母球外的球
        public double Cx, Cy, Cz;               // 母球球心
        public float R, E0, EMax, EUser, Hx, Hy, Hz;
        public bool Auto;                       // 未手动设置杆角/加塞时为 true（此时抬杆角有上限，超出部分改为抬高杆头）

        public struct Result { public float E, Lift, Hx, Hy; }

        public Result Eval(double yaw)
        {
            var r = new Result { Hx = Hx, Hy = Hy };
            for (int pass = 0; pass < 2; pass++)
            {
                Once(yaw, r.Hx, r.Hy, out r.E, out r.Lift);
                // 杆角越大，允许的加塞偏移越小
                double lim = Math.Max((Math.PI / 2 - r.E) * R / (Math.PI / 2), 0.006), h = Math.Sqrt(r.Hx * r.Hx + r.Hy * r.Hy);
                if (h <= lim) break;
                r.Hx = (float)(r.Hx * lim / h); r.Hy = (float)(r.Hy * lim / h);
            }
            return r;
        }

        void Once(double yaw, float hx, float hy, out float E, out float lift)
        {
            double s = Math.Sin(yaw), k = Math.Cos(yaw), lz = R + Hz;   // (s, k)：从杆头指向杆尾
            double px = Cx + k * hx + s * lz, py = Cy + hy, pz = Cz - s * hx + k * lz;
            double best = -1, bt = 1, bh = 0;
            foreach (var g in Segs)
            {
                double den = g[4] * s + g[5] * k;
                if (Math.Abs(den) < 1e-7) continue;
                double t = -(g[4] * (px - g[0]) + g[5] * (pz - g[1])) / den;
                if (t < 0 || t > 1.5) continue;
                double x = px + s * t, z = pz + k * t;
                if (Dist(x, z, g[0], g[1]) + Dist(x, z, g[2], g[3]) > Dist(g[0], g[1], g[2], g[3]) + 1e-5) continue;
                if (t < 1e-5) t = 1e-5;
                double sl = (0.025 - py) / t;
                if (sl > best) { best = sl; bt = t; bh = 0.025; }
            }
            for (int i = 0; i < Bx.Length; i++)
            {
                if (By[i] < 0) continue;
                double dx = Bx[i] - px, dz = Bz[i] - pz;
                if (dx * s + dz * k < 0) continue;
                double d = dx * k - dz * s, w = R * 4.0 / 3.0, q = 1 - d * d / (w * w);
                if (q < 0) continue;
                double h = Math.Sqrt(q) * R + R + 0.007, t = Math.Sqrt(dx * dx + dz * dz), sl = (h - py) / t;
                if (sl > best) { best = sl; bt = t; bh = h; }
            }
            double e = Math.Atan(best); lift = 0;
            if (!Auto) e = Math.Max(e, EUser);
            else if (e >= 5.0 * E0) { e = 5.0 * E0; lift = (float)(bh - Math.Tan(e) * bt - R); }
            E = (float)Math.Min(Math.Max(e, E0), EMax);
        }
        static double Dist(double ax, double az, double bx, double bz) { return Math.Sqrt((ax - bx) * (ax - bx) + (az - bz) * (az - bz)); }
    }

    // ------------------------------------------------------------------
    // 并行快速模拟：每个线程一份世界/刚体内存，共用同一份游戏物理代码（该代码不写全局状态）
    // ------------------------------------------------------------------
    class Shot
    {
        public double Yaw; public int K;        // 杆方向（杆头->杆尾的角度）、拉杆格数
        public bool DirectOnly;                 // 粗扫用：碰撞后目标球没有朝着袋口走就立即放弃
        public int[] V, W;
        // 结果
        public bool Ran;
        public int FirstHit = -1, TargetPocket = -1, CuePocket = -1, TargetCush, CueCush, Kiss, Steps;   // Kiss：目标球进袋前又被碰撞的次数
        public uint Potted;                     // 新进袋的球（CBall 下标位图）
        public float[] Rest;                    // 完整模拟时：每个球的 x,z
        public bool Good { get { return TargetPocket >= 0 && CuePocket < 0; } }
    }

    sealed unsafe partial class NativePhysics
    {
        public static int Threads = Math.Max(1, Math.Min(Environment.ProcessorCount - 2, 14));
        sealed class Ctx { public IntPtr Blk, W, Vec, Arr, Body, Holders; }
        Ctx NewCtx()
        {
            int n = nBodies;
            var c = new Ctx { Blk = Marshal.AllocHGlobal(blkSize), Arr = Marshal.AllocHGlobal(n * 4), Body = Marshal.AllocHGlobal(n * 0x70), Holders = Marshal.AllocHGlobal(n * 4) };
            Native.MoveMemory(c.Blk, blkMem, (UIntPtr)(uint)blkSize);
            c.W = IntPtr.Add(c.Blk, wMem.ToInt32() - blkMem.ToInt32()); c.Vec = IntPtr.Add(c.Blk, vecMem.ToInt32() - blkMem.ToInt32());
            FillList(c.Vec, c.Arr, c.Holders, c.Body, n);
            return c;
        }
        static void FreeCtx(Ctx c) { Marshal.FreeHGlobal(c.Blk); Marshal.FreeHGlobal(c.Arr); Marshal.FreeHGlobal(c.Body); Marshal.FreeHGlobal(c.Holders); }

        // 在整个规划过程中独占引擎
        public void WithLock(Action a) { lock (sync) a(); }

        // 并行模拟一批击球；full=false 时一旦能判断目标球进/不进就提前结束
        public void Batch(int[] pos, int[] quat, int cueIdx, int target, IList<Shot> shots, bool full, Func<bool> cancel)
        {
            lock (sync)
            {
                if (!Ready || !HasWorld || shots.Count == 0) return;
                var po = new ParallelOptions { MaxDegreeOfParallelism = Threads };
                Parallel.For(0, shots.Count, po, NewCtx, (i, st, c) =>
                {
                    if (!Ready || (cancel != null && cancel())) { st.Stop(); return c; }
                    RunOne(c, pos, quat, cueIdx, target, shots[i], full);
                    return c;
                }, FreeCtx);
            }
        }

        [HandleProcessCorruptedStateExceptions]
        void RunOne(Ctx c, int[] pos, int[] quat, int cueIdx, int target, Shot s, bool full)
        {
            try
            {
                int n = nBodies, R = ((int*)wMem)[5], cj = 0, tj = 0;
                int[] v = (int[])s.V.Clone(), w = (int[])s.W.Clone();
                fixed (int* pv = v) clamp((IntPtr)pv, 0x80000);
                fixed (int* pw = w) clamp((IntPtr)pw, 0x500000);
                Native.MoveMemory(c.W, wMem, (UIntPtr)0xa50u);
                for (int j = 0; j < n; j++)
                {
                    int ci = stepOrderToBall[j]; int* b = (int*)(c.Body.ToInt32() + j * 0x70); byte* bb = (byte*)b;
                    Marshal.Copy(bodyTemplate[ci], 0, (IntPtr)b, 0x68);
                    bool cue = ci == cueIdx;
                    if (cue) cj = j; if (ci == target) tj = j;
                    b[0] = pos[3 * ci]; b[1] = pos[3 * ci + 1]; b[2] = pos[3 * ci + 2];
                    if (cue && b[1] > R + 2000) b[1] = R;
                    for (int k = 0; k < 4; k++) b[3 + k] = quat[4 * ci + k];
                    for (int k = 7; k < 13; k++) b[k] = 0;
                    for (int k = 14; k < 20; k++) b[k] = 0;
                    bb[0x54] = bb[0x55] = bb[0x56] = (byte)(cue ? 0 : 1);
                    b[0x16] = b[1] < 0 ? 0 : -1; bb[0x5c] = 0; b[0x18] = -1; bb[0x64] = bb[0x65] = 0;
                    if (cue) { b[14] = v[0]; b[15] = 0; b[16] = v[2]; b[17] = w[0]; b[18] = w[1]; b[19] = w[2]; }
                }
                int* cb = (int*)(c.Body.ToInt32() + cj * 0x70), tb = (int*)(c.Body.ToInt32() + tj * 0x70);
                double pvx = 0, pvz = 0; int kissAt = -100, since = 0, psx = 0, psz = 0, csx = Math.Sign(v[0]), csz = Math.Sign(v[2]), deep = -0x4000, steps = 0, max = full ? 13000 : 7000;
                s.FirstHit = -1; s.TargetCush = s.CueCush = s.Kiss = 0; s.TargetPocket = s.CuePocket = -1; s.Potted = 0;
                for (; steps < max; steps++)
                {
                    Tick(c.Blk, c.W, c.Vec);
                    if (s.FirstHit < 0)
                    {
                        int partner = cb[0x18];
                        if (partner >= 0 && partner < n)
                        {
                            s.FirstHit = stepOrderToBall[partner];
                            if (s.FirstHit != target && !full) break;
                        }
                        else
                        {
                            int a = Math.Sign(cb[14]), d = Math.Sign(cb[16]);
                            if (a != 0 && a == -csx) s.CueCush++; if (d != 0 && d == -csz) s.CueCush++;
                            if (a != 0) csx = a; if (d != 0) csz = d;
                        }
                    }
                    else if (tb[1] >= 0)
                    {
                        since++;
                        if (s.DirectOnly && since == 10 && !TowardPocket(tb)) break;
                        // 不在库边却突然变向/变速 = 又碰到了别的球
                        double vx = tb[14], vz = tb[16], sp = Math.Sqrt(vx * vx + vz * vz), ps = Math.Sqrt(pvx * pvx + pvz * pvz);
                        if (since > 10 && Math.Max(sp, ps) > 20000 && since - kissAt > 10 && Math.Abs(tb[0]) < (int)(0.478 * Cfg.Q) && Math.Abs(tb[2]) < (int)(1.02 * Cfg.Q)
                            && (Math.Abs(sp - ps) > 12000 || vx * pvx + vz * pvz < 0.995 * sp * ps)) { s.Kiss++; kissAt = since; }
                        pvx = vx; pvz = vz;
                        int a = Math.Sign(tb[14]), d = Math.Sign(tb[16]);
                        // 只在库边附近的反向才算碰库（排除和其他球的碰撞）
                        if (a != 0) { if (psx == -a && Math.Abs(tb[0]) > (int)(0.478 * Cfg.Q)) s.TargetCush++; psx = a; }
                        if (d != 0) { if (psz == -d && Math.Abs(tb[2]) > (int)(1.02 * Cfg.Q)) s.TargetCush++; psz = d; }
                    }
                    if (!full)
                    {
                        if (tb[1] < deep) { s.TargetPocket = Pocket(tb); break; }
                        if (cb[1] < deep) { s.CuePocket = Pocket(cb); break; }
                        if ((steps & 31) == 31 && ((byte*)cb)[0x56] != 0 && ((byte*)tb)[0x56] != 0) break;
                        if ((steps & 31) == 31 && s.FirstHit >= 0 && ((byte*)tb)[0x56] != 0) break;
                    }
                    else if ((steps & 63) == 63)
                    {
                        bool all = true;
                        for (int j = 0; j < n && all; j++)
                        {
                            int* b = (int*)(c.Body.ToInt32() + j * 0x70);
                            if (((byte*)b)[0x56] == 0 && b[1] >= -0x26666) all = false;
                        }
                        if (all) break;
                    }
                }
                s.Steps = steps;
                if (full)
                {
                    s.Rest = new float[2 * n];
                    for (int j = 0; j < n; j++)
                    {
                        int ci = stepOrderToBall[j]; int* b = (int*)(c.Body.ToInt32() + j * 0x70);
                        s.Rest[2 * ci] = b[0] / (float)Cfg.Q; s.Rest[2 * ci + 1] = b[2] / (float)Cfg.Q;
                        if (b[1] >= 0 || pos[3 * ci + 1] < 0) continue;
                        s.Potted |= 1u << ci;
                        if (ci == target) s.TargetPocket = Pocket(b);
                        if (ci == cueIdx) s.CuePocket = Pocket(b);
                    }
                }
                s.Ran = true;
            }
            catch (Exception e) { Ready = false; Error = "物理调用异常: " + e.GetType().Name; }
        }

        bool TowardPocket(int* b)
        {
            double x = b[0] / Cfg.Q, z = b[2] / Cfg.Q, vx = b[14], vz = b[16], l = Math.Sqrt(vx * vx + vz * vz); if (l < 1) return false; vx /= l; vz /= l;
            for (int p = 0; p < 6; p++)
            {
                double dx = PocketPos[p, 0] - x, dz = PocketPos[p, 1] - z;
                if (dx * vx + dz * vz > 0 && Math.Abs(dx * vz - dz * vx) < 0.1) return true;
            }
            return false;
        }

        int Pocket(int* b)
        {
            int p = b[0x16];
            return p >= 0 && p < 6 ? p : NearestPocket(b[0] / (float)Cfg.Q, b[2] / (float)Cfg.Q);
        }
    }

    // ------------------------------------------------------------------
    // 路线规划
    // ------------------------------------------------------------------
    class ShotPlan
    {
        public int Target, TargetNum, Pocket, K, KMax, Tested;
        public double Yaw, Window, Score, Ms;
        public float Speed;
        public string Kind = "", PosKey = "";
        public Shot Shot;
        public SimResult Sim;
    }

    class Planner
    {
        public readonly NativePhysics Eng;
        public Planner(NativePhysics e) { Eng = e; }

        // 规划所需的静态输入，由 UI 线程准备好
        public class Job
        {
            public int[] Pos, Quat, Nums; public int CueIdx, Target;
            public CueAvoid Avoid; public float R, Gap, Spin, MaxSpeed; public double KStep;   // KStep：每格（1 像素）对应的力度 m/s
            public string PosKey; public volatile bool Cancel;
            public int KMax { get { return (int)Math.Ceiling(MaxSpeed / KStep - 1e-6); } }
            public float SpeedOf(int k) { return Math.Min((float)(k * KStep), MaxSpeed); }
            public double X(int i) { return Pos[3 * i] / Cfg.Q; }
            public double Z(int i) { return Pos[3 * i + 2] / Cfg.Q; }
            public Shot Make(double yaw, int k)
            {
                var e = Avoid.Eval(yaw); var s = new Shot { Yaw = yaw, K = k, V = new int[3], W = new int[3] };
                ShotModel.Compute((float)-Math.Sin(yaw), (float)-Math.Cos(yaw), e.E, e.Hx, e.Hy, Avoid.Hz, e.Lift, R, Gap, Spin, SpeedOf(k), s.V, s.W);
                return s;
            }
        }

        class Cand { public double Yaw, Width; public int K, Pocket, Cush; public double Pre; }

        public ShotPlan Run(Job j)
        {
            ShotPlan plan = null;
            Eng.WithLock(delegate { plan = RunLocked(j); });
            return plan;
        }

        ShotPlan RunLocked(Job j)
        {
            var sw = Stopwatch.StartNew(); int tested = 0;
            double cx = j.X(j.CueIdx), cz = j.Z(j.CueIdx), dx = j.X(j.Target) - cx, dz = j.Z(j.Target) - cz;
            double D = Math.Sqrt(dx * dx + dz * dz), yawT = Math.Atan2(-dx, -dz);
            double half = Math.Asin(Math.Min(1.0, 2 * j.R / Math.Max(D, 2 * j.R))) * 0.99;
            int kMax = j.KMax;

            // 第 1 步：所有能直接碰到目标球的方向 × 5 档力度，只留碰撞后朝袋口走的
            var cands = new List<Cand>();
            Scan(j, yawT - half, yawT + half, 400, new[] { 0.28, 0.42, 0.6, 0.8, 1.0 }, true, cands, ref tested);
            if (j.Cancel) return null;
            // 没有像样的直接路线：加上翻袋；还没有再找母球先吃库的路线
            if (!cands.Exists(c => c.Width > 0.0012 && c.Cush == 0)) Scan(j, yawT - half, yawT + half, 400, new[] { 0.45, 0.7, 1.0 }, false, cands, ref tested);
            if (!cands.Exists(c => c.Cush <= 1) && !j.Cancel) Scan(j, yawT + half, yawT + 2 * Math.PI - half, 2200, new[] { 0.6, 0.95 }, false, cands, ref tested);
            if (j.Cancel || cands.Count == 0) return null;

            // 第 2 步：精扫每个方向窗口的边界，求中心和宽度
            foreach (var c in cands) c.Pre = Math.Min(1, c.Width / 0.004) * 35 - 16 * c.Cush;
            cands.Sort((a, b) => b.Pre.CompareTo(a.Pre));
            var pick = new List<Cand>(); var perPocket = new int[6];
            foreach (var c in cands) if (perPocket[c.Pocket] < 8 && pick.Count < 28) { perPocket[c.Pocket]++; pick.Add(c); }
            const int FINE = 25;
            var fine = new List<Shot>();
            foreach (var c in pick) for (int i = 0; i < FINE; i++) fine.Add(j.Make(c.Yaw + c.Width * 1.3 * (i / (FINE - 1.0) - 0.5), c.K));
            Eng.Batch(j.Pos, j.Quat, j.CueIdx, j.Target, fine, false, () => j.Cancel); tested += fine.Count;
            for (int q = 0; q < pick.Count; q++)
            {
                int bs = -1, bl = 0, s0 = -1;
                for (int i = 0; i <= FINE; i++)
                {
                    bool ok = i < FINE && fine[q * FINE + i].Good && fine[q * FINE + i].TargetPocket == pick[q].Pocket;
                    if (ok && s0 < 0) s0 = i;
                    if (!ok && s0 >= 0) { if (i - s0 > bl) { bl = i - s0; bs = s0; } s0 = -1; }
                }
                double stepA = pick[q].Width * 1.3 / (FINE - 1);
                if (bl > 0) { pick[q].Yaw = fine[q * FINE + bs].Yaw + (bl - 1) * stepA / 2; pick[q].Width = bl * stepA; } else pick[q].Width = 0;
            }
            pick.RemoveAll(c => c.Width <= 0);
            if (j.Cancel || pick.Count == 0) return null;

            // 第 3 步：在窗口中心换不同力度完整模拟到所有球停下，比较走位
            var full = new List<Shot>(); var owner = new List<Cand>();
            foreach (var c in pick)
                foreach (int dk in new[] { 0, -10, 10, -22, 22, -36, 36 })
                {
                    int k = c.K + dk; if (k < 25 || k > kMax) continue;
                    foreach (double f in new[] { 0.0, -0.22, 0.22 }) { if (f != 0 && dk != 0) continue; full.Add(j.Make(c.Yaw + f * c.Width, k)); owner.Add(c); }
                }
            Eng.Batch(j.Pos, j.Quat, j.CueIdx, j.Target, full, true, () => j.Cancel); tested += full.Count;
            var order = new List<int>(); var score = new double[full.Count];
            for (int i = 0; i < full.Count; i++)
            {
                if (!full[i].Ran || !full[i].Good || full[i].FirstHit != j.Target) continue;
                score[i] = Score(j, full[i], owner[i].Width); order.Add(i);
            }
            if (j.Cancel || order.Count == 0) return null;
            order.Sort((a, b) => score[b].CompareTo(score[a]));

            // 第 4 步：对前 10 名检查抗误差能力（方向、力度稍有偏差仍能进且母球不落袋）
            int top = Math.Min(10, order.Count); var probe = new List<Shot>();
            for (int t = 0; t < top; t++)
            {
                var s = full[order[t]]; double w = owner[order[t]].Width;
                foreach (double f in new[] { -0.15, -0.05, 0.05, 0.15 }) foreach (int dk in new[] { -2, 2 }) probe.Add(j.Make(s.Yaw + f * w, Math.Max(20, Math.Min(kMax, s.K + dk))));
            }
            Eng.Batch(j.Pos, j.Quat, j.CueIdx, j.Target, probe, true, () => j.Cancel); tested += probe.Count;
            if (j.Cancel) return null;
            int best = -1; double bestScore = double.MinValue;
            for (int t = 0; t < top; t++)
            {
                int ok = 0; for (int i = 0; i < 8; i++) if (probe[8 * t + i].Good) ok++;
                double sc = score[order[t]] + 40.0 * ok / 8;
                if (sc > bestScore) { bestScore = sc; best = order[t]; }
            }
            var b0 = full[best];
            var plan = new ShotPlan
            {
                Target = j.Target, TargetNum = j.Nums[j.Target], Pocket = b0.TargetPocket, K = b0.K, KMax = kMax, Speed = j.SpeedOf(b0.K), Yaw = b0.Yaw,
                Window = owner[best].Width, Score = bestScore, Shot = b0, PosKey = j.PosKey, Kind = KindOf(b0), Tested = tested
            };
            plan.Sim = Eng.Simulate(ToInput(j, b0), 13000, 3, null);
            plan.Ms = sw.Elapsed.TotalMilliseconds;
            return plan.Sim != null ? plan : null;
        }

        public static PhysInput ToInput(Job j, Shot s)
        {
            return new PhysInput { N = j.Nums.Length, Pos = j.Pos, Quat = j.Quat, CueIndex = j.CueIdx, Nums = j.Nums, V0 = (int[])s.V.Clone(), W0 = (int[])s.W.Clone(), NeedClamp = true, Key = "plan" };
        }

        static string KindOf(Shot s)
        {
            string k = s.CueCush > 0 ? "母球先吃" + s.CueCush + "库" : s.TargetCush > 0 ? "翻袋（" + s.TargetCush + "库）" : s.Kiss > 0 ? "" : "直接进球";
            return s.Kiss > 0 ? (k.Length > 0 ? k + "+" : "") + "二次碰撞进球" : k;
        }

        void Scan(Job j, double a0, double a1, int n, double[] powers, bool direct, List<Cand> res, ref int tested)
        {
            double st = (a1 - a0) / (n - 1); var shots = new List<Shot>(n * powers.Length);
            foreach (double pw in powers) { int k = Math.Max(25, (int)Math.Round(pw * j.KMax)); for (int i = 0; i < n; i++) { var q = j.Make(a0 + i * st, k); q.DirectOnly = direct; shots.Add(q); } }
            Eng.Batch(j.Pos, j.Quat, j.CueIdx, j.Target, shots, false, () => j.Cancel); tested += shots.Count;
            for (int p = 0; p < powers.Length; p++)
            {
                int s0 = -1;
                for (int i = 0; i <= n; i++)
                {
                    var s = i < n ? shots[p * n + i] : null;
                    if (s0 >= 0 && (s == null || !s.Good || s.TargetPocket != shots[p * n + s0].TargetPocket))
                    {
                        var f = shots[p * n + (s0 + i - 1) / 2];
                        res.Add(new Cand { Yaw = a0 + (s0 + i - 1) * st / 2, Width = (i - s0) * st, K = f.K, Pocket = f.TargetPocket, Cush = f.TargetCush + f.CueCush + 2 * f.Kiss });
                        s0 = -1;
                    }
                    if (s != null && s.Good && s0 < 0) s0 = i;
                }
            }
        }

        // ---- 打分 ----
        double Score(Job j, Shot s, double width)
        {
            double sc = 100 + 35 * Math.Min(1, width / 0.004) - 18 * s.TargetCush - 16 * s.CueCush - 35 * s.Kiss - 6.0 * s.K / j.KMax;
            int n = j.Nums.Length, tn = j.Nums[j.Target]; bool eight = n == 16;
            for (int i = 0; i < n; i++)
            {
                if (i == j.Target || i == j.CueIdx || (s.Potted & (1u << i)) == 0) continue;
                int num = j.Nums[i];
                if (eight && num == 8) sc -= 200;                                   // 误进 8 号
                else sc += eight && tn != 8 && (num < 8) == (tn < 8) ? 4 : -22;      // 同组球 / 其他球
            }
            return sc + 30 * NextEase(j, s, eight, tn);
        }

        // 下一杆的难易：停球后，母球对下一颗可打球的最佳直接进球机会（0..1）
        double NextEase(Job j, Shot s, bool eight, int tn)
        {
            int n = j.Nums.Length; var left = new List<int>(); bool group = false;
            for (int i = 0; i < n; i++) if (i != j.CueIdx && j.Pos[3 * i + 1] >= 0 && (s.Potted & (1u << i)) == 0) left.Add(i);
            if (eight && tn == 8) return 1;
            if (eight) foreach (int i in left) if (j.Nums[i] != 8 && (j.Nums[i] < 8) == (tn < 8)) group = true;
            double cx = s.Rest[2 * j.CueIdx], cz = s.Rest[2 * j.CueIdx + 1], R2 = 2 * j.R, best = 0;
            if (left.Count == 0) return 1;
            foreach (int i in left)
            {
                int num = j.Nums[i];
                if (eight && (group ? num == 8 || (num < 8) != (tn < 8) : num != 8)) continue;
                double bx = s.Rest[2 * i], bz = s.Rest[2 * i + 1];
                for (int p = 0; p < 6; p++)
                {
                    double px = Eng.PocketPos[p, 0], pz = Eng.PocketPos[p, 1], ox = px - bx, oz = pz - bz, ol = Math.Sqrt(ox * ox + oz * oz);
                    if (ol < 1e-4) continue; ox /= ol; oz /= ol;
                    if (p >= 4 && Math.Abs(ox) < 0.5) continue;                      // 中袋角度太偏
                    double gx = bx - ox * R2, gz = bz - oz * R2, ax = gx - cx, az = gz - cz, al = Math.Sqrt(ax * ax + az * az);
                    if (al < 1e-4) continue;
                    double cut = (ax * ox + az * oz) / al; if (cut < 0.25) continue;
                    if (Blocked(s, left, i, bx, bz, px, pz, R2) || Blocked(s, left, i, cx, cz, gx, gz, R2)) continue;
                    best = Math.Max(best, cut / ((1 + 0.5 * al) * (1 + 0.7 * ol)) * 1.3);
                }
            }
            return Math.Min(1, best);
        }

        static bool Blocked(Shot s, List<int> balls, int skip, double x0, double z0, double x1, double z1, double R2)
        {
            double dx = x1 - x0, dz = z1 - z0, l = Math.Sqrt(dx * dx + dz * dz); if (l < 1e-6) return false; dx /= l; dz /= l;
            foreach (int i in balls)
            {
                if (i == skip) continue;
                double ox = s.Rest[2 * i] - x0, oz = s.Rest[2 * i + 1] - z0, t = ox * dx + oz * dz;
                if (t > 0 && t < l && Math.Abs(ox * dz - oz * dx) < R2 * 0.98) return true;
            }
            return false;
        }
    }

    // ------------------------------------------------------------------
    // 屏幕像素 <-> 台面坐标（y=0 平面），用于算出该把鼠标放在哪个像素
    // ------------------------------------------------------------------
    class TableMap
    {
        readonly double[] h = new double[9], inv = new double[9]; readonly int vw, vh;
        public TableMap(GameState s)
        {
            vw = s.VpW; vh = s.VpH; double[] V = s.View, P = s.Proj; int[] col = { 0, 2, 3 }, row = { 0, 1, 3 };
            for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++) { double t = 0; for (int k = 0; k < 4; k++) t += P[4 * row[r] + k] * V[4 * k + col[c]]; h[3 * r + c] = t; }
            double a = h[0], b = h[1], d = h[2], e = h[3], f = h[4], g = h[5], i = h[6], j = h[7], l = h[8], det = a * (f * l - g * j) - b * (e * l - g * i) + d * (e * j - f * i);
            double[] m = { f * l - g * j, d * j - b * l, b * g - d * f, g * i - e * l, a * l - d * i, d * e - a * g, e * j - f * i, b * i - a * j, a * f - b * e };
            for (int k = 0; k < 9; k++) inv[k] = m[k] / det;
        }
        public void ToPixel(double x, double z, out double px, out double py)
        {
            double w = h[6] * x + h[7] * z + h[8];
            px = ((h[0] * x + h[1] * z + h[2]) / w + 1) * 0.5 * vw; py = (1 - (h[3] * x + h[4] * z + h[5]) / w) * 0.5 * vh;
        }
        public V2 ToWorld(double px, double py)
        {
            double nx = px / vw * 2 - 1, ny = 1 - py / vh * 2, w = inv[6] * nx + inv[7] * ny + inv[8];
            return new V2((inv[0] * nx + inv[1] * ny + inv[2]) / w, (inv[3] * nx + inv[4] * ny + inv[5]) / w);
        }
    }

    // ------------------------------------------------------------------
    // 自动出杆
    // ------------------------------------------------------------------
    class AutoShooter
    {
        readonly GameReader reader; readonly Planner planner;
        public volatile bool Busy; public volatile string Stage = "";
        public bool Fired; public string Message = ""; public int[] ExpectRest;
        int lastX, lastY;
        public AutoShooter(GameReader r, Planner p) { reader = r; planner = p; }

        class Abort : Exception { public Abort(string m) : base(m) { } }
        struct Aim { public int X, Y; public double Yaw; }

        // ---- 出杆期间拦截真实鼠标（必须在有消息循环的 UI 线程安装/卸载） ----
        // 否则拉杆途中用户碰一下左键，游戏就会当成松杆而提前出杆。轻微抖动忽略；明显移动或按键 = 取消。
        const int TAG = 0x504F4F4C;             // 本程序自己发出的鼠标事件的标记
        Native.HookProc hookProc; IntPtr hook; DateTime hookEnd; double userMove; volatile bool userInput;
        void InstallHook()
        {
            userMove = 0; userInput = false; hookEnd = DateTime.Now.AddSeconds(12);
            hookProc = delegate (int code, IntPtr wp, IntPtr lp)
            {
                if (code < 0 || !Busy || DateTime.Now > hookEnd) return Native.CallNextHookEx(hook, code, wp, lp);
                int x = Marshal.ReadInt32(lp, 0), y = Marshal.ReadInt32(lp, 4), extra = Marshal.ReadInt32(lp, 20);
                if (extra == TAG || (wp.ToInt32() == 0x200 && x == lastX && y == lastY)) return Native.CallNextHookEx(hook, code, wp, lp);
                if (wp.ToInt32() == 0x200) { userMove += Math.Abs(x - lastX) + Math.Abs(y - lastY); if (userMove > 60) userInput = true; }
                else userInput = true;
                return (IntPtr)1;
            };
            hook = Native.SetWindowsHookEx(14, hookProc, Native.GetModuleHandle(null), 0);
        }
        public void RemoveHook() { if (hook != IntPtr.Zero) { Native.UnhookWindowsHookEx(hook); hook = IntPtr.Zero; } }

        public void Start(ShotPlan plan)
        {
            if (Busy) return;
            Busy = true; Fired = false; Message = "";
            Native.POINT c; Native.GetCursorPos(out c); lastX = c.X; lastY = c.Y; InstallHook();
            if (hook == IntPtr.Zero) { Message = "已取消自动出杆：无法锁定鼠标输入"; Busy = false; return; }
            new Thread(delegate () { Run(plan); }) { IsBackground = true, Name = "AutoShot" }.Start();
        }

        void Run(ShotPlan plan)
        {
            bool held = false; var save = new Native.POINT(); Native.GetCursorPos(out save); Native.timeBeginPeriod(1);
            try
            {
                if ((Native.GetAsyncKeyState(1) & 0x8000) != 0) throw new Abort("请先松开鼠标左键");
                GameState s = Need(plan);
                Planner.Job job = reader.MakeJob(s, plan.Target);
                if (job == null) throw new Abort("读取杆位失败");
                var map = new TableMap(s); double yaw = plan.Yaw; int k = plan.K; bool ready = false;
                for (int attempt = 0; attempt < 4 && !ready; attempt++)
                {
                    Stage = "瞄准";
                    foreach (Aim a in Pixels(s, map, yaw, k, attempt == 0 ? 1e-4 : 1e-3))
                    {
                        s = AimAt(plan, s, a);
                        // 用游戏里真实的杆位（方向、杆角、抬高量）完整模拟，确认会进
                        if (Verify(job, s, plan, job.SpeedOf(k))) { ready = true; break; }
                    }
                    if (!ready && !Refine(job, s, plan, map, ref yaw, ref k)) throw new Abort("按实际杆位找不到能稳定进球的打法");
                }
                if (!ready) throw new Abort("实际杆位与计划不符");

                Stage = "拉杆";
                double yaw0 = s.Yaw; Guard(plan);
                Mouse(2); held = true; Thread.Sleep(40);
                s = Need(plan);
                int dir = 0, dead = 0;
                for (int i = 0; ; i++)
                {
                    int have = (int)Math.Round((s.Pull - s.Gap) / s.PullPerPx), want = k - have;
                    if (want == 0) { if (++dir >= 2) break; Thread.Sleep(12); s = Need(plan); continue; }
                    dir = 0;
                    if (i > 60 || dead >= 3) throw new Abort("拉杆没有响应，请再按一次 F6 重试");
                    CheckCursor(); MoveTo(lastX, lastY + Math.Max(-30, Math.Min(30, want)));
                    float before = s.Pull; var t = Stopwatch.StartNew();
                    do { Thread.Sleep(3); s = Need(plan); } while (s.Pull == before && t.ElapsedMilliseconds < 120);
                    dead = s.Pull == before ? dead + 1 : 0;
                    CheckCursor();
                }
                // 松手前最后一次核对：方向没变、用实际拉杆距离算出的力度仍然会进
                if (Math.Abs(Wrap(s.Yaw - yaw0)) > 1e-6) throw new Abort("方向发生了变化");
                float sp = Math.Min((float)(((double)s.Pull - s.Gap) * 8.0), s.MaxSpeed);
                if (!Verify(job, s, plan, sp)) throw new Abort("最后核对未通过");
                Guard(plan);
                Mouse(4); held = false; Stage = "已出杆";
                var tw = Stopwatch.StartNew();
                while (tw.ElapsedMilliseconds < 800 && !Fired) { Thread.Sleep(5); if (reader.TableState() == 2) Fired = true; }
                if (!Fired) throw new Abort("游戏没有接受出杆");
                Message = "已自动出杆";
                Log("FIRED yaw=" + s.Yaw.ToString("R") + " k=" + k + " speed=" + sp.ToString("R") + " E=" + s.Elev + " lift=" + s.Lift + " expect=" + (ExpectRest == null ? "-" : string.Join(",", Array.ConvertAll(ExpectRest, x => x.ToString()))));
            }
            catch (Abort a) { Message = "已取消自动出杆：" + a.Message; Log("ABORT " + a.Message); }
            catch (Exception e) { Message = "自动出杆出错：" + e.Message; Log("ERROR " + e); }
            finally
            {
                // 取消时先把杆推回原位再松手，这样不会误出杆
                if (held) { try { PushBack(); } catch { } Mouse(4); }
                MoveTo(save.X, save.Y); Native.timeEndPeriod(1);
                Busy = false;
            }
        }

        // 重新读取状态并检查所有前提条件
        GameState Need(ShotPlan plan)
        {
            GameState s = reader.Read(); string why;
            if (!s.Ok || !s.HasShotInputs) throw new Abort("读取球桌状态失败");
            if (!reader.SoloTable(out why)) throw new Abort(why);
            if (s.TableState != 0) throw new Abort("球还在滚动");
            if (GameReader.PosKey(s) != plan.PosKey) throw new Abort("球的位置已变化，请重新选球");
            if (s.CueMode == 0) throw new Abort("当前出杆方式按推杆速度决定力度，不支持自动出杆");
            return s;
        }
        void Guard(ShotPlan plan)
        {
            int pid; Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out pid);
            if (reader.M == null || pid != reader.M.Pid) throw new Abort("游戏窗口不在前台");
            Need(plan); CheckCursor();
        }
        void CheckCursor()
        {
            if (userInput) throw new Abort("检测到你在操作鼠标");
            Native.POINT p; Native.GetCursorPos(out p);
            if (Math.Abs(p.X - lastX) > 3 || Math.Abs(p.Y - lastY) > 3) { Log("cursor " + p.X + "," + p.Y + " expected " + lastX + "," + lastY + " stage " + Stage); throw new Abort("检测到鼠标被移动"); }
        }
        void MoveTo(int x, int y) { lastX = x; lastY = y; Native.SetCursorPos(x, y); }
        static void Mouse(uint flag)
        {
            var i = new Native.INPUT { type = 0, flags = flag, extra = (IntPtr)TAG };
            Native.SendInput(1, ref i, Marshal.SizeOf(typeof(Native.INPUT)));
        }
        static double Wrap(double a) { while (a > Math.PI) a -= 2 * Math.PI; while (a < -Math.PI) a += 2 * Math.PI; return a; }
        static double YawOf(V2 from, V2 to) { return Math.Atan2(from.X - to.X, from.Z - to.Z); }

        // 方向误差不超过 tol 的像素（都在球桌范围内、下方留够拉杆空间），误差小的在前
        List<Aim> Pixels(GameState s, TableMap map, double yaw, int k, double tol)
        {
            var res = new List<Aim>(); var seen = new HashSet<long>(); V2 c = new V2(s.Cx, s.Cz); double ax = -Math.Sin(yaw), az = -Math.Cos(yaw);
            for (double t = 0.12; t < 2.6; t += 0.0006)
            {
                double x = c.X + ax * t, z = c.Z + az * t, px, py;
                if (Math.Abs(x) > Cfg.NoseX + 0.09 || Math.Abs(z) > Cfg.NoseZ + 0.09) break;
                map.ToPixel(x, z, out px, out py);
                int ix = (int)Math.Round(px), iy = (int)Math.Round(py);
                if (ix < 4 || iy < 4 || ix > s.VpW - 5 || iy + k > s.VpH - 8 || !seen.Add(((long)ix << 32) | (uint)iy)) continue;
                double y = YawOf(c, map.ToWorld(ix, iy));
                if (Math.Abs(Wrap(y - yaw)) <= tol) res.Add(new Aim { X = ix, Y = iy, Yaw = y });
            }
            res.Sort((p, q) => Math.Abs(Wrap(p.Yaw - yaw)).CompareTo(Math.Abs(Wrap(q.Yaw - yaw))));
            if (res.Count > 4) res.RemoveRange(4, res.Count - 4);
            return res;
        }

        // 把鼠标放到指定像素，等游戏里的球杆转到对应方向并稳定下来
        GameState AimAt(ShotPlan plan, GameState s, Aim a)
        {
            var o = new Native.POINT(0, 0); Native.ClientToScreen(s.Render, ref o);
            MoveTo(o.X + s.VpL + a.X, o.Y + s.VpT + a.Y);
            Guard(plan);
            for (int click = 0; click < 3; click++)
            {
                var t = Stopwatch.StartNew(); int stable = 0; double last = 99;
                while (t.ElapsedMilliseconds < 350)
                {
                    Thread.Sleep(8); s = Need(plan);
                    if (Math.Abs(Wrap(s.Yaw - a.Yaw)) < 3e-4) { if (s.Yaw == last) { if (++stable >= 3) return s; } else stable = 0; last = s.Yaw; } else stable = 0;
                }
                // 方向没跟过来：瞄准处于锁定状态（左键点过或滚轮微调过），点一下解锁。
                // 点在旁边而不是目标像素上：否则紧接着的拉杆按下会被系统合并成“双击”，游戏收不到按下事件
                Guard(plan); int tx = lastX, ty = lastY, side = ty - o.Y > 200 ? -1 : 1;
                MoveTo(tx, ty + side * 40 * (click + 1)); Thread.Sleep(20);
                Mouse(2); Thread.Sleep(30); Mouse(4); Thread.Sleep(60); MoveTo(tx, ty);
            }
            throw new Abort("球杆没有跟随鼠标（可能还没轮到你击球）");
        }

        bool Verify(Planner.Job j, GameState s, ShotPlan plan, float speed)
        {
            var shot = new Shot { V = new int[3], W = new int[3] };
            ShotModel.Compute((float)s.AimDir.X, (float)s.AimDir.Z, s.Elev, s.Hx, s.Hy, s.Hz, s.Lift, s.BallR, s.Gap, s.SpinFactor, speed, shot.V, shot.W);
            planner.Eng.Batch(j.Pos, j.Quat, j.CueIdx, j.Target, new[] { shot }, true, null);
            bool ok = shot.Ran && shot.Good && shot.FirstHit == j.Target;
            if (Program.Debug) { int[] cv = (int[])shot.V.Clone(), cw = (int[])shot.W.Clone(); planner.Eng.ClampVec(cv, 0x80000); planner.Eng.ClampVec(cw, 0x500000); Log("  model v0=" + cv[0] + ",0," + cv[2] + " w0=" + cw[0] + "," + cw[1] + "," + cw[2]); }
            Log(string.Format("  verify ok={0} yaw={1:F6} (plan {2:F6}) E={3:F4} lift={4:F5} hit=({5:F5},{6:F5},{7:F5}) v={8} {9:F3} first={10} pocket={11} cue={12}", ok, s.Yaw, plan.Yaw, s.Elev, s.Lift, s.Hx, s.Hy, s.Hz, speed, 0, shot.FirstHit, shot.TargetPocket, shot.CuePocket));
            if (ok)
            {
                ExpectRest = new int[shot.Rest.Length]; for (int i = 0; i < shot.Rest.Length; i++) ExpectRest[i] = (shot.Potted & (1u << (i / 2))) != 0 ? int.MinValue : (int)Math.Round(shot.Rest[i] * Cfg.Q);
            }
            return ok;
        }

        // 实际杆位下原计划不进：在附近像素和力度里重新找
        bool Refine(Planner.Job j, GameState s, ShotPlan plan, TableMap map, ref double yaw, ref int k)
        {
            j.Avoid = reader.MakeAvoid(s); double w = Math.Max(plan.Window, 0.002); var shots = new List<Shot>();
            foreach (int dk in new[] { 0, -3, 3, -8, 8, -16, 16 }) for (int i = -20; i <= 20; i++) { int kk = plan.K + dk; if (kk >= 20 && kk <= j.KMax) shots.Add(j.Make(plan.Yaw + i / 20.0 * w, kk)); }
            planner.Eng.Batch(j.Pos, j.Quat, j.CueIdx, j.Target, shots, true, null);
            int best = -1, bl = 0;
            for (int i = 0; i < shots.Count; i++)
            {
                int run = 0; while (i + run < shots.Count && shots[i + run].K == shots[i].K && shots[i + run].Good && shots[i + run].FirstHit == j.Target) run++;
                if (run > bl) { bl = run; best = i + run / 2; } i += run;
            }
            if (best < 0) return false;
            yaw = shots[best].Yaw; k = shots[best].K; return true;
        }

        void PushBack()
        {
            for (int i = 0; i < 40; i++)
            {
                GameState s = reader.Read(); if (!s.HasShotInputs || s.Pull - s.Gap < 1e-4f) return;
                Native.POINT p; Native.GetCursorPos(out p); MoveTo(p.X, p.Y - 40); Thread.Sleep(15);
            }
        }

        public static void Log(string t)
        {
            if (!Program.Debug) return;
            try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "PoolOverlay_auto.txt"), DateTime.Now.ToString("HH:mm:ss.fff ") + t + Environment.NewLine); } catch { }
        }
    }

    // ------------------------------------------------------------------
    // 自检（--plantest 输出文件）：对台面上每颗球计算路线，并核对并行模拟与单线程模拟是否逐位一致
    // ------------------------------------------------------------------
    static class PlanTest
    {
        public static void Run(string outPath)
        {
            var log = new System.Text.StringBuilder();
            try
            {
                var gr = new GameReader(); var t0 = DateTime.Now;
                while ((gr.App == 0 || gr.M == null) && (DateTime.Now - t0).TotalSeconds < 20) { gr.Tick(true); Thread.Sleep(200); }
                var eng = new NativePhysics();
                if (gr.App == 0 || !eng.Attach(gr.M, gr.GameDllBase, gr.GameDllSize, gr.Modules) || !eng.BuildWorld(gr.M, gr.App, gr)) { File.WriteAllText(outPath, "not ready " + gr.Status + " " + eng.Error); return; }
                var s = gr.Read(); string why; bool solo = gr.SoloTable(out why);
                log.AppendLine("solo=" + solo + " " + why + " state=" + s.TableState + " mode=" + s.CueMode + " E=" + s.Elev + " lift=" + s.Lift + " yaw=" + s.Yaw + " px=" + s.PullPerPx + " max=" + s.MaxSpeed);
                var av = gr.MakeAvoid(s); var ev = av.Eval(s.Yaw); log.AppendLine("avoid model E=" + ev.E + " lift=" + ev.Lift);
                var pl = new Planner(eng);
                {
                    int tb = Array.IndexOf(s.SnapNums, 1); var j = gr.MakeJob(s, tb); int keep = NativePhysics.Threads;
                    foreach (int th in new[] { 1, 2, 4, 8, 14 })
                    {
                        NativePhysics.Threads = th; var l = new List<Shot>(); for (int i = 0; i < 240; i++) l.Add(j.Make(s.Yaw + (i - 120) * 0.002, 120));
                        var sw = Stopwatch.StartNew(); eng.Batch(j.Pos, j.Quat, j.CueIdx, j.Target, l, true, null); long st = 0; foreach (var q in l) st += q.Steps;
                        log.AppendLine("threads " + th + ": 240 full sims " + sw.ElapsedMilliseconds + " ms, steps " + st + ", " + (sw.Elapsed.TotalMilliseconds * 1e6 / st).ToString("F0") + " ns/step wall");
                    }
                    NativePhysics.Threads = keep;
                }
                for (int t = 0; t < s.SnapN; t++)
                {
                    if (s.SnapNums[t] == 0 || s.SnapPos[3 * t + 1] < 0) continue;
                    var j = gr.MakeJob(s, t); if (j == null) { log.AppendLine("job null"); continue; }
                    var sw = Stopwatch.StartNew(); var p = pl.Run(j);
                    if (p == null) { log.AppendLine("ball " + s.SnapNums[t] + ": no route, " + sw.ElapsedMilliseconds + " ms " + eng.Error); continue; }
                    int diff = 0; for (int i = 0; i < s.SnapN; i++) if (p.Sim.RestX[i] != p.Shot.Rest[2 * i] || p.Sim.RestZ[i] != p.Shot.Rest[2 * i + 1]) diff++;
                    log.AppendLine(string.Format("ball {0}: {1} pocket={2}(sim {3}) cue={4} k={5}/{6} window={7:F5} score={8:F1} tested={9} {10:F0} ms  parallel-vs-serial diff balls={11}", p.TargetNum, p.Kind, p.Pocket, p.Sim.PocketOf[t], p.Sim.PocketOf[j.CueIdx], p.K, p.KMax, p.Window, p.Score, p.Tested, p.Ms, diff));
                }
            }
            catch (Exception e) { log.AppendLine(e.ToString()); }
            File.WriteAllText(outPath, log.ToString());
        }
    }
}
