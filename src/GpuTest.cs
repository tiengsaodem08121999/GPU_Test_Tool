// GPU / VRAM Test Tool - portable, khong can cai dat.
// Build bang csc.exe co san cua .NET Framework 4 (xem build.bat). C# 5.
// Test chay bang DirectX 11 compute shader (co san trong Windows) => dung cho AMD / NVIDIA / Intel.
// Giam sat: NVIDIA qua nvidia-smi (di kem driver), AMD/Intel qua Windows GPU performance counters.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace GpuTest
{
    // =====================================================================
    //  Native structs / delegates (COM vtable thu cong, khong can SharpDX)
    // =====================================================================
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow; public int LuidHigh;
        public uint Flags;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct DXGI_QUERY_VIDEO_MEMORY_INFO { public ulong Budget, CurrentUsage, AvailableForReservation, CurrentReservation; }
    [StructLayout(LayoutKind.Sequential)]
    struct D3D11_BUFFER_DESC { public uint ByteWidth; public int Usage; public uint BindFlags, CPUAccessFlags, MiscFlags, StructureByteStride; }
    [StructLayout(LayoutKind.Sequential)]
    struct D3D11_UAV_DESC { public int Format; public int ViewDimension; public uint FirstElement, NumElements, Flags; }
    [StructLayout(LayoutKind.Sequential)]
    struct D3D11_MAPPED_SUBRESOURCE { public IntPtr pData; public uint RowPitch, DepthPitch; }

    delegate uint ReleaseD(IntPtr self);
    delegate int QueryInterfaceD(IntPtr self, ref Guid iid, out IntPtr obj);
    delegate int EnumAdapters1D(IntPtr self, uint i, out IntPtr ad);
    delegate int GetDesc1D(IntPtr self, out DXGI_ADAPTER_DESC1 d);
    delegate int QueryVideoMemoryInfoD(IntPtr self, uint node, int group, out DXGI_QUERY_VIDEO_MEMORY_INFO info);
    delegate int CreateBufferD(IntPtr self, ref D3D11_BUFFER_DESC d, IntPtr init, out IntPtr buf);
    delegate int CreateUavD(IntPtr self, IntPtr res, ref D3D11_UAV_DESC d, out IntPtr uav);
    delegate int CreateCsD(IntPtr self, IntPtr code, UIntPtr len, IntPtr link, out IntPtr cs);
    delegate int GetRemovedReasonD(IntPtr self);
    delegate int MapD(IntPtr self, IntPtr res, uint sub, int type, uint flags, out D3D11_MAPPED_SUBRESOURCE m);
    delegate void UnmapD(IntPtr self, IntPtr res, uint sub);
    delegate void DispatchD(IntPtr self, uint x, uint y, uint z);
    delegate void CopyResourceD(IntPtr self, IntPtr dst, IntPtr src);
    delegate void UpdateSubresourceD(IntPtr self, IntPtr dst, uint sub, IntPtr box, IntPtr src, uint rp, uint dp);
    delegate void CSSetUavsD(IntPtr self, uint start, uint num, IntPtr[] uavs, IntPtr counts);
    delegate void CSSetShaderD(IntPtr self, IntPtr cs, IntPtr inst, uint n);
    delegate void CSSetCBsD(IntPtr self, uint start, uint num, IntPtr[] bufs);
    delegate void ClearUavUintD(IntPtr self, IntPtr uav, uint[] values);
    delegate IntPtr BlobPtrD(IntPtr self);
    delegate UIntPtr BlobSizeD(IntPtr self);

    static class Native
    {
        [DllImport("dxgi.dll")] public static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);
        [DllImport("d3d11.dll")]
        public static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags,
            int[] levels, uint numLevels, uint sdk, out IntPtr device, out int level, out IntPtr context);
        [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)]
        public static extern int D3DCompile(byte[] src, UIntPtr size, string name, IntPtr defines, IntPtr include,
            string entry, string target, uint f1, uint f2, out IntPtr code, out IntPtr errors);
    }

    static class V
    {
        public static T Fn<T>(IntPtr obj, int slot) where T : class
        {
            IntPtr vt = Marshal.ReadIntPtr(obj);
            IntPtr f = Marshal.ReadIntPtr(vt, slot * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer(f, typeof(T)) as T;
        }
        public static void Release(IntPtr p) { if (p != IntPtr.Zero) Fn<ReleaseD>(p, 2)(p); }
    }

    // =====================================================================
    //  Adapter + phan nhanh
    // =====================================================================
    enum Branch { NvidiaA, NvidiaB, NvidiaOther, Amd, Other }

    class AdapterInfo
    {
        public int Index; public IntPtr Ptr; public string Name; public uint Vendor, Device;
        public long Dedicated, Shared; public uint LuidLow; public int LuidHigh;
        public Branch Branch; public string Family = ""; public bool Integrated; public bool Laptop;
        public string VendorName { get { return Vendor == 0x10DE ? "NVIDIA" : Vendor == 0x1002 ? "AMD" : Vendor == 0x8086 ? "Intel" : "0x" + Vendor.ToString("X4"); } }
        public string BranchLabel
        {
            get
            {
                switch (Branch)
                {
                    case Branch.NvidiaA: return "NVIDIA - Nhánh A (GTX 10/16, RTX 20/30)";
                    case Branch.NvidiaB: return "NVIDIA - Nhánh B (RTX 40/50)";
                    case Branch.NvidiaOther: return "NVIDIA - Đời khác (áp tiêu chí nhánh A)";
                    case Branch.Amd: return "AMD Radeon";
                    default: return "Khác (" + VendorName + ") - chỉ chạy test chung";
                }
            }
        }
        public string LuidTag { get { return string.Format("luid_0x{0:x8}_0x{1:x8}", (uint)LuidHigh, LuidLow); } }
    }

    static class Dxgi
    {
        public static IntPtr Factory;
        public static List<AdapterInfo> Enumerate()
        {
            var list = new List<AdapterInfo>();
            Guid iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
            int hr = Native.CreateDXGIFactory1(ref iid, out Factory);
            if (hr < 0) throw new Exception("CreateDXGIFactory1 lỗi 0x" + hr.ToString("X8"));
            var enumF = V.Fn<EnumAdapters1D>(Factory, 12);
            for (uint i = 0; i < 16; i++)
            {
                IntPtr ad;
                hr = enumF(Factory, i, out ad);
                if (hr < 0) break; // DXGI_ERROR_NOT_FOUND
                DXGI_ADAPTER_DESC1 d;
                V.Fn<GetDesc1D>(ad, 10)(ad, out d);
                if ((d.Flags & 2) != 0) { V.Release(ad); continue; } // software adapter
                var a = new AdapterInfo();
                a.Ptr = ad; a.Name = (d.Description ?? "").Trim(); a.Vendor = d.VendorId; a.Device = d.DeviceId;
                a.Dedicated = (long)d.DedicatedVideoMemory.ToUInt64(); a.Shared = (long)d.SharedSystemMemory.ToUInt64();
                a.LuidLow = d.LuidLow; a.LuidHigh = d.LuidHigh;
                a.Index = list.Count;
                Classify(a, null);
                list.Add(a);
            }
            return list;
        }

        public static void Classify(AdapterInfo a, string computeCap)
        {
            string n = a.Name.ToUpperInvariant();
            a.Laptop = n.Contains("LAPTOP") || n.Contains("MOBILE") || n.Contains("MAX-Q");
            a.Integrated = a.Dedicated < 512L * 1024 * 1024;
            if (a.Vendor == 0x10DE)
            {
                a.Branch = Branch.NvidiaOther; a.Family = "NVIDIA (chưa xác định đời)";
                Match m = Regex.Match(n, @"RTX\s*(\d{2})(\d{2})");
                Match g = Regex.Match(n, @"GTX\s*1([06])\d\d");
                if (m.Success)
                {
                    int s = int.Parse(m.Groups[1].Value);
                    if (s == 50) { a.Branch = Branch.NvidiaB; a.Family = "Blackwell (RTX 50)"; }
                    else if (s == 40) { a.Branch = Branch.NvidiaB; a.Family = "Ada Lovelace (RTX 40)"; }
                    else if (s == 30) { a.Branch = Branch.NvidiaA; a.Family = "Ampere (RTX 30)"; }
                    else if (s == 20) { a.Branch = Branch.NvidiaA; a.Family = "Turing (RTX 20)"; }
                }
                else if (g.Success)
                {
                    a.Branch = Branch.NvidiaA;
                    a.Family = g.Groups[1].Value == "0" ? "Pascal (GTX 10)" : "Turing (GTX 16)";
                }
                else if (Regex.IsMatch(n, @"TITAN\s*(X|XP|V|RTX)")) { a.Branch = Branch.NvidiaA; a.Family = "Titan (Pascal/Volta/Turing)"; }
                if (n.Contains(" ADA") || n.Contains("BLACKWELL")) { a.Branch = Branch.NvidiaB; a.Family = n.Contains("ADA") ? "Ada Lovelace (Pro)" : "Blackwell (Pro)"; }

                // compute capability la thong tin chinh xac nhat (neu nvidia-smi co)
                double cc;
                if (computeCap != null && double.TryParse(computeCap, NumberStyles.Float, CultureInfo.InvariantCulture, out cc))
                {
                    if (cc >= 8.9) a.Branch = Branch.NvidiaB;
                    else if (cc >= 6.0) a.Branch = Branch.NvidiaA;
                    if (a.Family.StartsWith("NVIDIA (")) a.Family = "Compute capability " + computeCap;
                }
            }
            else if (a.Vendor == 0x1002)
            {
                a.Branch = Branch.Amd;
                Match m = Regex.Match(n, @"RX\s*(\d{3,4})");
                if (m.Success)
                {
                    string d = m.Groups[1].Value;
                    if (d.Length == 4)
                        a.Family = d[0] == '9' ? "RDNA 4 (RX 9000)" : d[0] == '7' ? "RDNA 3 (RX 7000)" : d[0] == '6' ? "RDNA 2 (RX 6000)" : d[0] == '5' ? "RDNA 1 (RX 5000)" : "Radeon";
                    else
                        a.Family = (d[0] == '4' || d[0] == '5') ? "Polaris (RX 400/500)" : "Radeon";
                }
                else if (n.Contains("VEGA")) a.Family = "Vega";
                else if (n.Contains("RADEON VII")) a.Family = "Vega 20 (Radeon VII)";
                else a.Family = a.Integrated ? "Radeon iGPU (APU)" : "Radeon";
            }
            else
            {
                a.Branch = Branch.Other;
                a.Family = a.Integrated ? "GPU tích hợp" : "GPU rời";
            }
        }

        public static bool QueryMem(IntPtr adapter, out long budget, out long usage)
        {
            budget = 0; usage = 0;
            Guid iid = new Guid("645967A4-1392-4310-A798-8053CE3E93FD"); // IDXGIAdapter3
            IntPtr a3;
            if (V.Fn<QueryInterfaceD>(adapter, 0)(adapter, ref iid, out a3) < 0) return false;
            DXGI_QUERY_VIDEO_MEMORY_INFO info;
            int hr = V.Fn<QueryVideoMemoryInfoD>(a3, 14)(a3, 0, 0, out info);
            V.Release(a3);
            if (hr < 0) return false;
            budget = (long)info.Budget; usage = (long)info.CurrentUsage;
            return true;
        }
    }

    // =====================================================================
    //  D3D11 compute wrapper
    // =====================================================================
    class GpuLostException : Exception { public GpuLostException(string m) : base(m) { } }

    class D3D : IDisposable
    {
        public IntPtr Dev, Ctx, Cb;
        public int FeatureLevel;
        CreateBufferD createBuffer; CreateUavD createUav; CreateCsD createCs; GetRemovedReasonD removedReason;
        MapD map; UnmapD unmap; DispatchD dispatch; CopyResourceD copy; UpdateSubresourceD update;
        CSSetUavsD setUavs; CSSetShaderD setCs; CSSetCBsD setCbs; ClearUavUintD clearUav;
        public int LastHr;
        List<IntPtr> owned = new List<IntPtr>();

        public D3D(IntPtr adapter)
        {
            int[] fl = { 0xb100, 0xb000 };
            int lvl; IntPtr dev, ctx;
            int hr = Native.D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0, fl, 2, 7, out dev, out lvl, out ctx);
            if (hr < 0)
            {
                fl = new int[] { 0xb000 };
                hr = Native.D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0, fl, 1, 7, out dev, out lvl, out ctx);
            }
            if (hr < 0) throw new Exception("Không tạo được D3D11 device (0x" + hr.ToString("X8") + "). GPU cần hỗ trợ DirectX 11 và driver phải hoạt động.");
            Dev = dev; Ctx = ctx; FeatureLevel = lvl;
            createBuffer = V.Fn<CreateBufferD>(Dev, 3);
            createUav = V.Fn<CreateUavD>(Dev, 8);
            createCs = V.Fn<CreateCsD>(Dev, 18);
            removedReason = V.Fn<GetRemovedReasonD>(Dev, 39);
            map = V.Fn<MapD>(Ctx, 14);
            unmap = V.Fn<UnmapD>(Ctx, 15);
            dispatch = V.Fn<DispatchD>(Ctx, 41);
            copy = V.Fn<CopyResourceD>(Ctx, 47);
            update = V.Fn<UpdateSubresourceD>(Ctx, 48);
            clearUav = V.Fn<ClearUavUintD>(Ctx, 51);
            setUavs = V.Fn<CSSetUavsD>(Ctx, 68);
            setCs = V.Fn<CSSetShaderD>(Ctx, 69);
            setCbs = V.Fn<CSSetCBsD>(Ctx, 71);
            Cb = MakeBuffer(32, 0, 0x4, 0, 0, 0);
            if (Cb == IntPtr.Zero) throw new Exception("Không tạo được constant buffer.");
            owned.Add(Cb);
        }

        public IntPtr MakeBuffer(uint bytes, int usage, uint bind, uint cpu, uint misc, uint stride)
        {
            var d = new D3D11_BUFFER_DESC { ByteWidth = bytes, Usage = usage, BindFlags = bind, CPUAccessFlags = cpu, MiscFlags = misc, StructureByteStride = stride };
            IntPtr b;
            int hr = createBuffer(Dev, ref d, IntPtr.Zero, out b);
            if (hr < 0) { LastHr = hr; return IntPtr.Zero; }
            return b;
        }

        // Structured buffer uint + UAV
        public IntPtr UavBuffer(uint elements, out IntPtr uav)
        {
            uav = IntPtr.Zero;
            IntPtr b = MakeBuffer(elements * 4, 0, 0x80, 0, 0x40, 4);
            if (b == IntPtr.Zero) return IntPtr.Zero;
            var d = new D3D11_UAV_DESC { Format = 0, ViewDimension = 1, FirstElement = 0, NumElements = elements, Flags = 0 };
            int hr = createUav(Dev, b, ref d, out uav);
            if (hr < 0) { LastHr = hr; V.Release(b); uav = IntPtr.Zero; return IntPtr.Zero; }
            return b;
        }

        public IntPtr Staging(uint elements) { return MakeBuffer(elements * 4, 3, 0, 0x20000, 0x40, 4); }

        public IntPtr Compile(string src, string entry)
        {
            byte[] s = Encoding.ASCII.GetBytes(src);
            IntPtr code, err;
            int hr = Native.D3DCompile(s, (UIntPtr)s.Length, "gputest.hlsl", IntPtr.Zero, IntPtr.Zero, entry, "cs_5_0", 1u << 15, 0, out code, out err);
            if (hr < 0)
            {
                string msg = "";
                if (err != IntPtr.Zero)
                {
                    msg = Marshal.PtrToStringAnsi(V.Fn<BlobPtrD>(err, 3)(err), (int)V.Fn<BlobSizeD>(err, 4)(err).ToUInt32());
                    V.Release(err);
                }
                throw new Exception("Lỗi biên dịch shader " + entry + ": " + msg);
            }
            if (err != IntPtr.Zero) V.Release(err);
            IntPtr cs;
            hr = createCs(Dev, V.Fn<BlobPtrD>(code, 3)(code), V.Fn<BlobSizeD>(code, 4)(code), IntPtr.Zero, out cs);
            V.Release(code);
            if (hr < 0) throw new Exception("CreateComputeShader lỗi 0x" + hr.ToString("X8"));
            owned.Add(cs);
            return cs;
        }

        public void Run(IntPtr cs, IntPtr u0, IntPtr u1, uint count, uint seed, uint mode, uint iter)
        {
            uint groups = (count + 255) / 256;
            uint gx = Math.Min(groups, 32768u);
            uint gy = (groups + gx - 1) / gx;
            uint[] p = { count, seed, mode, gx, iter, 0, 0, 0 };
            GCHandle h = GCHandle.Alloc(p, GCHandleType.Pinned);
            try { update(Ctx, Cb, 0, IntPtr.Zero, h.AddrOfPinnedObject(), 0, 0); }
            finally { h.Free(); }
            setCs(Ctx, cs, IntPtr.Zero, 0);
            setCbs(Ctx, 0, 1, new IntPtr[] { Cb });
            setUavs(Ctx, 0, 2, new IntPtr[] { u0, u1 }, IntPtr.Zero);
            dispatch(Ctx, gx, gy, 1);
            setUavs(Ctx, 0, 2, new IntPtr[] { IntPtr.Zero, IntPtr.Zero }, IntPtr.Zero);
        }

        public void Clear(IntPtr uav) { clearUav(Ctx, uav, new uint[4]); }

        // Doc ve CPU => dong thoi dong bo (cho GPU xong het lenh truoc do)
        public uint[] Read(IntPtr buf, IntPtr staging, int n)
        {
            copy(Ctx, staging, buf);
            D3D11_MAPPED_SUBRESOURCE m;
            int hr = map(Ctx, staging, 0, 1, 0, out m);
            if (hr < 0) throw new GpuLostException(DescribeLost(hr));
            int[] tmp = new int[n];
            Marshal.Copy(m.pData, tmp, 0, n);
            unmap(Ctx, staging, 0);
            uint[] r = new uint[n];
            for (int i = 0; i < n; i++) r[i] = (uint)tmp[i];
            return r;
        }

        public string DescribeLost(int hr)
        {
            int reason = removedReason(Dev);
            return "GPU/driver ngừng phản hồi (Map 0x" + hr.ToString("X8") + ", lý do " + ReasonName(reason) + ")";
        }
        public static string ReasonName(int r)
        {
            switch ((uint)r)
            {
                case 0x887A0006: return "DEVICE_HUNG - GPU treo khi đang tính";
                case 0x887A0005: return "DEVICE_REMOVED - driver bị reset/GPU rớt khỏi bus";
                case 0x887A0007: return "DEVICE_RESET";
                case 0x887A0020: return "DRIVER_INTERNAL_ERROR";
                case 0: return "S_OK";
                default: return "0x" + r.ToString("X8");
            }
        }

        public void Dispose()
        {
            foreach (var p in owned) V.Release(p);
            owned.Clear();
            V.Release(Ctx); V.Release(Dev);
            Ctx = Dev = IntPtr.Zero;
        }
    }

    // =====================================================================
    //  Shader HLSL
    // =====================================================================
    static class Shaders
    {
        public const string Src = @"
cbuffer P : register(b0) { uint gCount; uint gSeed; uint gMode; uint gGX; uint gIter; uint gP1; uint gP2; uint gP3; };
RWStructuredBuffer<uint> B : register(u0);
RWStructuredBuffer<uint> R : register(u1);

uint Hash(uint x) { x ^= x >> 16; x *= 0x7feb352dU; x ^= x >> 15; x *= 0x846ca68bU; x ^= x >> 16; return x; }

uint Pat(uint i)
{
    switch (gMode)
    {
        case 0: return i ^ gSeed;
        case 1: return (i & 1u) ? 0xAAAAAAAAu : 0x55555555u;
        case 2: return (i & 1u) ? 0x55555555u : 0xAAAAAAAAu;
        case 3: return 1u << ((i + gSeed) & 31u);
        case 4: return ~(1u << ((i + gSeed) & 31u));
        case 5: return Hash(i ^ gSeed);
        case 6: return ~Hash(i ^ gSeed);
        default: return gSeed;
    }
}

uint Idx(uint3 g, uint t) { return (g.y * gGX + g.x) * 256u + t; }

void Report(uint i, uint e, uint v)
{
    uint old;
    InterlockedAdd(R[0], 1u, old);
    InterlockedOr(R[4], v ^ e);
    if (old == 0u) { R[1] = i; R[2] = e; R[3] = v; }
}

[numthreads(256,1,1)]
void MemWrite(uint3 g : SV_GroupID, uint t : SV_GroupIndex)
{
    uint i = Idx(g, t);
    if (i < gCount) B[i] = Pat(i);
}

[numthreads(256,1,1)]
void MemVerify(uint3 g : SV_GroupID, uint t : SV_GroupIndex)
{
    uint i = Idx(g, t);
    if (i >= gCount) return;
    uint v = B[i];
    uint e = Pat(i);
    if (v != e) Report(i, e, v);
}

// Tinh toan hon loan (chaotic) deterministic: 1 bit sai o bat ky vong nao se lan den ket qua cuoi.
[numthreads(256,1,1)]
void Stress(uint3 g : SV_GroupID, uint t : SV_GroupIndex)
{
    uint i = Idx(g, t);
    if (i >= gCount) return;
    float f = (float)(i & 65535u) / 65536.0f;
    float4 a = float4(f, frac(f * 3.1f), frac(f * 5.7f), frac(f * 7.3f));
    float4 b = a.yzwx * 0.5f + 0.25f;
    float4 c = a.zwxy * 0.25f + 0.5f;
    float4 d = a.wxyz * 0.75f + 0.125f;
    uint h1 = i * 2654435761u + gSeed;
    uint h2 = h1 ^ 0x9E3779B9u;
    [loop]
    for (uint k = 0; k < gIter; k++)
    {
        a = frac(mad(a, 1.6180339f, d * 0.3f));
        b = frac(mad(b, 2.7182817f, a * 0.2f));
        c = frac(mad(c, 1.4142135f, b * 0.7f));
        d = frac(mad(d, 3.1415927f, c * 0.1f));
        h1 = h1 * 1664525u + 1013904223u;
        h2 ^= h2 << 13; h2 ^= h2 >> 17; h2 ^= h2 << 5; h2 += h1;
    }
    float4 s = a + b + c + d;
    uint v = asuint(s.x) ^ (asuint(s.y) * 3u) ^ (asuint(s.z) * 5u) ^ (asuint(s.w) * 7u) ^ h1 ^ h2;
    if (gMode == 0u) { B[i] = v; }
    else { uint r = B[i]; if (r != v) Report(i, r, v); }
}
";
    }

    // =====================================================================
    //  Log + ket luan
    // =====================================================================
    enum Sev { OK, INFO, WARN, FAIL }
    class Finding { public Sev S; public string Item, Msg; }

    static class Log
    {
        static StreamWriter w;
        static readonly object lk = new object();
        public static List<Finding> Findings = new List<Finding>();
        public static void Open(string path) { w = new StreamWriter(path, false, new UTF8Encoding(true)); w.AutoFlush = true; }
        public static void Close() { if (w != null) { w.Dispose(); w = null; } }
        public static void Line(string s) { Line(s, null); }
        public static void Line(string s, ConsoleColor? c)
        {
            lock (lk)
            {
                if (c.HasValue) Console.ForegroundColor = c.Value;
                Console.WriteLine(s);
                if (c.HasValue) Console.ResetColor();
                if (w != null) w.WriteLine(s);
            }
        }
        public static void Head(string s)
        {
            Line("");
            Line("=== " + s + " " + new string('=', Math.Max(3, 70 - s.Length)), ConsoleColor.White);
        }
        public static ConsoleColor Color(Sev s)
        {
            return s == Sev.FAIL ? ConsoleColor.Red : s == Sev.WARN ? ConsoleColor.Yellow : s == Sev.INFO ? ConsoleColor.Cyan : ConsoleColor.Green;
        }
        public static void Add(Sev s, string item, string msg)
        {
            Findings.Add(new Finding { S = s, Item = item, Msg = msg });
            Line(string.Format("  [{0,-4}] {1}: {2}", s, item, msg), Color(s));
        }
    }

    // =====================================================================
    //  Giam sat: sample
    // =====================================================================
    class Sample
    {
        public double T;
        public double Temp = double.NaN, Util = double.NaN, Power = double.NaN, PowerLimit = double.NaN;
        public double Clock = double.NaN, ClockMax = double.NaN, MemClock = double.NaN, Fan = double.NaN;
        public double PcieGen = double.NaN, PcieGenMax = double.NaN, Width = double.NaN, WidthMax = double.NaN, VramUsedMB = double.NaN;
        public bool HwSlow, HwThermal, HwPowerBrake, SwThermal, SwPower;
        public string Flags()
        {
            var l = new List<string>();
            if (HwThermal) l.Add("HW-THERMAL"); if (HwPowerBrake) l.Add("HW-POWER-BRAKE");
            if (HwSlow && !HwThermal && !HwPowerBrake) l.Add("HW-SLOWDOWN");
            if (SwThermal) l.Add("SW-THERMAL"); if (SwPower) l.Add("PWR-CAP");
            return string.Join(",", l.ToArray());
        }
    }

    abstract class GpuMonitor
    {
        public abstract Sample Read();
        public abstract string Name { get; }
    }

    static class Num
    {
        public static double P(string s)
        {
            double d;
            if (s == null) return double.NaN;
            s = s.Trim().TrimEnd('%', 'W', 'C').Trim();
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : double.NaN;
        }
        public static string F(double v, string fmt, string unit)
        {
            return double.IsNaN(v) ? "N/A" : v.ToString(fmt, CultureInfo.InvariantCulture) + unit;
        }
    }

    // ---------------- NVIDIA (nvidia-smi) ----------------
    class NvSmi : GpuMonitor
    {
        public string Exe; public int Row = 0; public string ThrottlePrefix;
        public override string Name { get { return "nvidia-smi"; } }
        const string Core = "temperature.gpu,utilization.gpu,power.draw,power.limit,clocks.gr,clocks.max.gr,clocks.mem,fan.speed,pcie.link.gen.current,pcie.link.gen.max,pcie.link.width.current,pcie.link.width.max,memory.used";

        public static string Find()
        {
            string[] c = {
                Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"NVIDIA Corporation\NVSMI\nvidia-smi.exe")
            };
            foreach (var p in c) if (File.Exists(p)) return p;
            return null;
        }

        public static string Run(string exe, string args, out int code)
        {
            code = -1;
            try
            {
                var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
                using (var p = Process.Start(psi))
                {
                    p.ErrorDataReceived += delegate { };
                    p.BeginErrorReadLine();
                    string o = p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(8000)) { try { p.Kill(); } catch { } return ""; }
                    code = p.ExitCode;
                    return o;
                }
            }
            catch { return ""; }
        }

        // Tra ve cac truong cua dong (GPU) dang test, null neu loi
        public string[] Query(string fields)
        {
            int code;
            string o = Run(Exe, "--query-gpu=" + fields + " --format=csv,noheader,nounits", out code);
            if (code != 0 || o.Contains("not a valid field") || o.Contains("Invalid")) return null;
            var lines = o.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (Row >= lines.Length) return null;
            return lines[Row].Split(new[] { ", " }, StringSplitOptions.None);
        }

        public string One(string field)
        {
            var r = Query(field);
            if (r == null || r.Length == 0) return null;
            string v = r[0].Trim();
            if (v.StartsWith("[") || v == "") return null; // [N/A], [Not Supported]
            return v;
        }

        public void Init(AdapterInfo a, List<AdapterInfo> all)
        {
            // chon dong nvidia-smi tuong ung adapter (theo ten + thu tu)
            int code;
            string o = Run(Exe, "--query-gpu=name --format=csv,noheader", out code);
            var names = o.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList();
            int k = all.Where(x => x.Vendor == 0x10DE && x.Index < a.Index && x.Name == a.Name).Count();
            int seen = 0;
            for (int i = 0; i < names.Count; i++)
                if (string.Equals(names[i], a.Name, StringComparison.OrdinalIgnoreCase)) { if (seen == k) { Row = i; break; } seen++; }
            foreach (var p in new[] { "clocks_event_reasons", "clocks_throttle_reasons" })
                if (Query(p + ".active") != null) { ThrottlePrefix = p; break; }
        }

        public override Sample Read()
        {
            var s = new Sample();
            string fields = Core;
            if (ThrottlePrefix != null)
                fields += string.Format(",{0}.hw_slowdown,{0}.hw_thermal_slowdown,{0}.hw_power_brake_slowdown,{0}.sw_thermal_slowdown,{0}.sw_power_cap", ThrottlePrefix);
            var r = Query(fields);
            if (r == null && ThrottlePrefix != null) { r = Query(Core); }
            if (r == null) return s;
            s.Temp = Num.P(r[0]); s.Util = Num.P(r[1]); s.Power = Num.P(r[2]); s.PowerLimit = Num.P(r[3]);
            s.Clock = Num.P(r[4]); s.ClockMax = Num.P(r[5]); s.MemClock = Num.P(r[6]); s.Fan = Num.P(r[7]);
            s.PcieGen = Num.P(r[8]); s.PcieGenMax = Num.P(r[9]); s.Width = Num.P(r[10]); s.WidthMax = Num.P(r[11]);
            s.VramUsedMB = Num.P(r[12]);
            if (r.Length >= 18)
            {
                Func<string, bool> act = x => x.Trim().Equals("Active", StringComparison.OrdinalIgnoreCase);
                s.HwSlow = act(r[13]); s.HwThermal = act(r[14]); s.HwPowerBrake = act(r[15]); s.SwThermal = act(r[16]); s.SwPower = act(r[17]);
            }
            return s;
        }
    }

    // ---------------- AMD / Intel (Windows GPU counters) ----------------
    // Doc counter GPU cua Windows qua PDH (.NET PerformanceCounter khong thay duoc provider V2 "GPU Engine")
    class WinCounters : GpuMonitor
    {
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern int PdhOpenQuery(string src, IntPtr user, out IntPtr q);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern int PdhAddEnglishCounter(IntPtr q, string path, IntPtr user, out IntPtr c);
        [DllImport("pdh.dll")] static extern int PdhCollectQueryData(IntPtr q);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern int PdhGetFormattedCounterArray(IntPtr c, uint fmt, ref uint size, out uint count, IntPtr buf);

        string tag; IntPtr q, cUtil, cMem;
        public bool Available;
        public override string Name { get { return "Windows GPU performance counters (PDH)"; } }
        public WinCounters(AdapterInfo a)
        {
            tag = a.LuidTag.ToLowerInvariant();
            try
            {
                Available = PdhOpenQuery(null, IntPtr.Zero, out q) == 0
                    && PdhAddEnglishCounter(q, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out cUtil) == 0;
                if (Available)
                {
                    PdhAddEnglishCounter(q, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out cMem);
                    PdhCollectQueryData(q); // moc dau
                }
            }
            catch { Available = false; }
        }

        Dictionary<string, double> Values(IntPtr c)
        {
            var r = new Dictionary<string, double>();
            if (c == IntPtr.Zero) return r;
            uint size = 0, count;
            const uint FMT = 0x200 | 0x8000; // DOUBLE | NOCAP100
            PdhGetFormattedCounterArray(c, FMT, ref size, out count, IntPtr.Zero);
            if (size == 0) return r;
            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArray(c, FMT, ref size, out count, buf) != 0) return r;
                for (int i = 0; i < count; i++)
                {
                    IntPtr item = new IntPtr(buf.ToInt64() + i * 24);       // PDH_FMT_COUNTERVALUE_ITEM_W = 24 byte (x86 & x64)
                    string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) ?? "";
                    uint status = (uint)Marshal.ReadInt32(item, 8);
                    if (status > 1) continue;
                    double v = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16));
                    r[name.ToLowerInvariant()] = v;
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
            return r;
        }

        public override Sample Read()
        {
            var s = new Sample();
            if (!Available) return s;
            try
            {
                if (PdhCollectQueryData(q) != 0) return s;
                var perEng = new Dictionary<string, double>();
                foreach (var kv in Values(cUtil))
                {
                    if (!kv.Key.Contains(tag)) continue;
                    int ix = kv.Key.IndexOf("_eng_");
                    string ek = ix >= 0 ? kv.Key.Substring(ix) : kv.Key;
                    double old; perEng.TryGetValue(ek, out old); perEng[ek] = old + kv.Value;
                }
                if (perEng.Count > 0) s.Util = Math.Min(100, perEng.Values.Max());
                foreach (var kv in Values(cMem))
                    if (kv.Key.Contains(tag)) s.VramUsedMB = kv.Value / 1048576.0;
            }
            catch { }
            return s;
        }
    }

    // =====================================================================
    //  Chuong trinh chinh
    // =====================================================================
    class Options
    {
        public string Mode; public int Gpu = -1; public int VramSec, StressSec, HotSec; public long VramCapMB; public bool NoPause; public bool SelfTest;
    }

    static class Program
    {
        const long MB = 1024L * 1024;
        const uint ChunkElems = 32u * 1024 * 1024; // 128 MB / chunk (gioi han an toan cua D3D11)
        static readonly string[] PatName = { "Address-in-address", "Checker 55/AA", "Checker AA/55", "Walking 1s", "Walking 0s", "Random", "Random đảo bit", "Solid" };

        static AdapterInfo A;
        static NvSmi Smi;
        static GpuMonitor Mon;
        static List<Sample> Samples = new List<Sample>();
        static long VramErrors, StressErrors, HotErrors;
        static double FirstPerf = double.NaN, LastPerf = double.NaN;
        static DateTime TestStart;
        static bool Inject; // selftest: co tinh gay sai de chung minh tool bat duoc loi
        static string Root;

        static int Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            Root = AppDomain.CurrentDomain.BaseDirectory;
            Options o = ParseArgs(args);
            int rc = 3;
            try { rc = RunAll(o); }
            catch (Exception ex)
            {
                Log.Line("");
                Log.Line("LỖI: " + ex.Message, ConsoleColor.Red);
                Log.Line(ex.StackTrace ?? "");
            }
            finally { Log.Close(); }
            if (!o.NoPause && !Console.IsInputRedirected)
            {
                Console.WriteLine();
                Console.WriteLine("Nhấn phím bất kỳ để thoát...");
                try { Console.ReadKey(true); } catch { }
            }
            return rc;
        }

        static Options ParseArgs(string[] args)
        {
            var o = new Options();
            foreach (var raw in args)
            {
                string a = raw.Trim().TrimStart('-', '/').ToLowerInvariant();
                string k = a, v = null;
                int eq = a.IndexOf('=');
                if (eq > 0) { k = a.Substring(0, eq); v = a.Substring(eq + 1); }
                int n; int.TryParse(v, out n);
                switch (k)
                {
                    case "quick": case "standard": case "long": case "info": case "vram": case "stress": o.Mode = k; break;
                    case "gpu": o.Gpu = n; break;
                    case "minutes": o.StressSec = n * 60; break;
                    case "vramsec": o.VramSec = n; break;
                    case "stresssec": o.StressSec = n; break;
                    case "hotsec": o.HotSec = n; break;
                    case "vrammb": o.VramCapMB = n; break;
                    case "nopause": o.NoPause = true; break;
                    case "selftest": o.SelfTest = true; Inject = true; break;
                    case "help": case "?": case "h": o.Mode = "help"; break;
                }
            }
            return o;
        }

        static void Help()
        {
            Console.WriteLine(@"Cách dùng:  GpuTest.exe [chế độ] [tuỳ chọn]
  Chế độ : quick | standard | long | vram | stress | info
  Tuỳ chọn:
    gpu=N        chọn GPU số N (xem danh sách khi chạy)
    minutes=N    thời gian stress GPU (phút)
    vrammb=N     giới hạn dung lượng VRAM test (MB)
    vramsec=N stresssec=N hotsec=N   chỉnh thời gian từng bước (giây)
    nopause      không dừng chờ phím khi kết thúc
  Mã thoát: 0 = ĐẠT, 1 = CẢNH BÁO, 2 = LỖI, 3 = không chạy được");
        }

        static int RunAll(Options o)
        {
            Console.WriteLine("==================================================================");
            Console.WriteLine("   GPU / VRAM TEST TOOL  -  DirectX 11 compute, không cần cài đặt");
            Console.WriteLine("==================================================================");
            if (o.Mode == "help") { Help(); return 0; }

            var list = Dxgi.Enumerate();
            if (list.Count == 0) { Console.WriteLine("Không tìm thấy GPU phần cứng nào (driver chưa cài?)."); return 3; }

            Console.WriteLine();
            Console.WriteLine("GPU tìm thấy:");
            foreach (var x in list)
                Console.WriteLine(string.Format("  [{0}] {1}  |  {2:N0} MB  |  {3}{4}", x.Index, x.Name, x.Dedicated / MB, x.BranchLabel, x.Integrated ? "  (tích hợp)" : ""));

            // Chon GPU: mac dinh GPU roi NVIDIA/AMD dau tien
            int pick = o.Gpu;
            if (pick < 0 || pick >= list.Count)
            {
                var d = list.FirstOrDefault(x => (x.Vendor == 0x10DE || x.Vendor == 0x1002) && !x.Integrated)
                        ?? list.FirstOrDefault(x => !x.Integrated) ?? list[0];
                pick = d.Index;
                if (o.Gpu < 0 && list.Count > 1 && o.Mode == null)
                {
                    Console.Write(string.Format("Chọn GPU cần test [Enter = {0}]: ", pick));
                    string s = Console.ReadLine();
                    int n;
                    if (int.TryParse(s, out n) && n >= 0 && n < list.Count) pick = n;
                }
            }
            A = list[pick];

            string mode = o.Mode;
            if (mode == null)
            {
                Console.WriteLine();
                Console.WriteLine("Chọn chế độ test:");
                Console.WriteLine("  1. Nhanh      (~5 phút : VRAM 1' + stress 3' + VRAM nóng 30s)");
                Console.WriteLine("  2. Tiêu chuẩn (~15 phút: VRAM 3' + stress 10' + VRAM nóng 1')   <- khuyến nghị nhận/ trả máy");
                Console.WriteLine("  3. Dài        (~45 phút: VRAM 10' + stress 30' + VRAM nóng 3')  <- card cũ / nghi lỗi");
                Console.WriteLine("  4. Chỉ test VRAM (5')");
                Console.WriteLine("  5. Chỉ stress GPU (10')");
                Console.WriteLine("  6. Chỉ xem thông tin + lịch sử lỗi driver");
                Console.Write("Chọn [1-6, Enter = 2]: ");
                string s = (Console.ReadLine() ?? "").Trim();
                mode = s == "1" ? "quick" : s == "3" ? "long" : s == "4" ? "vram" : s == "5" ? "stress" : s == "6" ? "info" : "standard";
            }
            int vramSec = 0, stressSec = 0, hotSec = 0;
            switch (mode)
            {
                case "quick": vramSec = 60; stressSec = 180; hotSec = 30; break;
                case "standard": vramSec = 180; stressSec = 600; hotSec = 60; break;
                case "long": vramSec = 600; stressSec = 1800; hotSec = 180; break;
                case "vram": vramSec = 300; break;
                case "stress": stressSec = 600; break;
            }
            if (o.VramSec > 0) vramSec = o.VramSec;
            if (o.StressSec > 0 && mode != "vram" && mode != "info") stressSec = o.StressSec;
            if (o.HotSec > 0 && hotSec > 0) hotSec = o.HotSec;

            // Log
            string logDir = Path.Combine(Root, "logs");
            Directory.CreateDirectory(logDir);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string baseName = Path.Combine(logDir, "GPUTest_" + Environment.MachineName + "_" + stamp);
            Log.Open(baseName + ".txt");
            TestStart = DateTime.Now;

            Log.Head("THÔNG TIN");
            Log.Line("Máy         : " + Environment.MachineName + "   |   " + OsName());
            Log.Line("Thời gian   : " + TestStart.ToString("yyyy-MM-dd HH:mm:ss") + "   |   Chế độ: " + mode);
            Log.Line("GPU         : " + A.Name + string.Format("  (VEN_{0:X4} DEV_{1:X4})", A.Vendor, A.Device));
            Log.Line("VRAM (DXGI) : " + (A.Dedicated / MB).ToString("N0") + " MB" + (A.Integrated ? "  (GPU tích hợp - dùng RAM hệ thống)" : ""));

            GpuInfo();
            Log.Line("Nhánh test  : " + A.BranchLabel, ConsoleColor.Cyan);
            Log.Line("Dòng chip   : " + A.Family + (A.Laptop ? "  (laptop)" : ""));
            Log.Line("Giám sát    : " + Mon.Name);

            Log.Head("LỊCH SỬ LỖI DRIVER / PHẦN CỨNG (30 ngày)");
            ScanEvents(DateTime.Now.AddDays(-30), false);

            if (mode != "info")
            {
                using (var g = new D3D(A.Ptr))
                {
                    Log.Line(string.Format("DirectX feature level: {0}.{1}", (g.FeatureLevel >> 12) & 0xF, (g.FeatureLevel >> 8) & 0xF));
                    IntPtr csWrite = g.Compile(Shaders.Src, "MemWrite");
                    IntPtr csVerify = g.Compile(Shaders.Src, "MemVerify");
                    IntPtr csStress = g.Compile(Shaders.Src, "Stress");
                    try
                    {
                        if (vramSec > 0) VramTest(g, csWrite, csVerify, vramSec, o.VramCapMB, "VRAM TEST (NGUỘI)", ref VramErrors);
                        if (stressSec > 0) StressTest(g, csStress, csWrite, csVerify, stressSec);
                        if (hotSec > 0) VramTest(g, csWrite, csVerify, hotSec, o.VramCapMB, "VRAM TEST (NÓNG - ngay sau stress)", ref HotErrors);
                    }
                    catch (GpuLostException ex)
                    {
                        Log.Add(Sev.FAIL, "Ổn định", ex.Message + " -> GPU/VRAM/nguồn không ổn định khi tải nặng");
                    }
                }
                Log.Head("LỖI DRIVER TRONG LÚC TEST");
                ScanEvents(TestStart.AddSeconds(-5), true);
            }

            Evaluate(mode, stressSec);
            Checklist();
            SaveCsv(baseName + "_samples.csv");
            int rc = Summary();
            Log.Line("");
            Log.Line("Log: " + baseName + ".txt");
            return rc;
        }

        static string OsName()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    string prod = (k.GetValue("ProductName") ?? "Windows").ToString();
                    string disp = (k.GetValue("DisplayVersion") ?? k.GetValue("ReleaseId") ?? "").ToString();
                    int build; int.TryParse((k.GetValue("CurrentBuild") ?? "0").ToString(), out build);
                    if (build >= 22000) prod = prod.Replace("Windows 10", "Windows 11");
                    return prod + " " + disp + " (build " + build + ")";
                }
            }
            catch { return "Windows " + Environment.OSVersion.Version; }
        }

        // ------------------------------------------------------------------
        static void GpuInfo()
        {
            if (A.Vendor == 0x10DE)
            {
                string exe = NvSmi.Find();
                if (exe != null)
                {
                    Smi = new NvSmi { Exe = exe };
                    Smi.Init(A, Dxgi.Enumerate());
                    string cc = Smi.One("compute_cap");
                    Dxgi.Classify(A, cc);
                    Log.Line("Driver      : " + (Smi.One("driver_version") ?? "?") + "   |   VBIOS: " + (Smi.One("vbios_version") ?? "?"));
                    Log.Line("Compute cap : " + (cc ?? "N/A"));
                    Log.Line("VRAM (smi)  : " + (Smi.One("memory.total") ?? "?") + " MiB");
                    Log.Line("Công suất   : limit " + (Smi.One("power.limit") ?? "N/A") + " W | mặc định " + (Smi.One("power.default_limit") ?? "N/A") + " W | max " + (Smi.One("power.max_limit") ?? "N/A") + " W");
                    Log.Line("Xung max    : core " + (Smi.One("clocks.max.gr") ?? "?") + " MHz | mem " + (Smi.One("clocks.max.mem") ?? "?") + " MHz");
                    Log.Line("PCIe        : max Gen" + (Smi.One("pcie.link.gen.max") ?? "?") + " x" + (Smi.One("pcie.link.width.max") ?? "?")
                        + "  (GPU hỗ trợ Gen" + (Smi.One("pcie.link.gen.gpumax") ?? "?") + ", mainboard Gen" + (Smi.One("pcie.link.gen.hostmax") ?? "?") + ")");
                    Log.Line("Báo hãm xung: " + (Smi.ThrottlePrefix ?? "không đọc được"));

                    // Resizable BAR qua BAR1 total
                    int code;
                    string q = NvSmi.Run(exe, "-q -i " + Smi.Row + " -d MEMORY", out code);
                    Match m = Regex.Match(q, @"BAR1 Memory Usage\s*[\r\n]+\s*Total\s*:\s*(\d+)\s*MiB");
                    if (m.Success)
                    {
                        long bar = long.Parse(m.Groups[1].Value);
                        Log.Line("BAR1        : " + bar + " MiB  => Resizable BAR " + (bar > 256 ? "BẬT" : "TẮT"));
                        if (bar <= 256 && (A.Branch == Branch.NvidiaB || A.Family.Contains("RTX 30")))
                            Log.Add(Sev.INFO, "Resizable BAR", "Đang tắt - nên bật Above 4G Decoding + ReBAR trong BIOS để đủ hiệu năng");
                    }
                    // Power limit bi ha (hay gap o card tung dao coin)
                    double pl = Num.P(Smi.One("power.limit")), pd = Num.P(Smi.One("power.default_limit"));
                    if (!double.IsNaN(pl) && !double.IsNaN(pd) && pl < pd * 0.9)
                        Log.Add(Sev.WARN, "Power limit", string.Format("Đang bị hạ ({0:F0}W < mặc định {1:F0}W) - kiểm tra MSI Afterburner/VBIOS (card từng đào coin?)", pl, pd));
                    // Mainboard PCIe thap hon GPU
                    double gm = Num.P(Smi.One("pcie.link.gen.gpumax")), hm = Num.P(Smi.One("pcie.link.gen.hostmax"));
                    double wm = Num.P(Smi.One("pcie.link.width.max"));
                    if (!double.IsNaN(gm) && !double.IsNaN(hm) && hm < gm)
                        Log.Add(wm <= 8 ? Sev.WARN : Sev.INFO, "PCIe", string.Format("Mainboard chỉ Gen{0}, card hỗ trợ Gen{1}{2}", hm, gm, wm <= 8 ? " - card chạy x8 nên sẽ mất hiệu năng đáng kể" : ""));
                    Mon = Smi;
                    return;
                }
                Log.Add(Sev.WARN, "nvidia-smi", "Không tìm thấy (driver NVIDIA chưa cài đúng?) - chuyển sang counter của Windows, không có nhiệt/xung/nguồn");
            }
            else
            {
                // AMD / Intel: lay driver tu WMI
                try
                {
                    string ven = string.Format("VEN_{0:X4}&DEV_{1:X4}", A.Vendor, A.Device);
                    using (var s = new ManagementObjectSearcher("SELECT Name, DriverVersion, DriverDate, PNPDeviceID FROM Win32_VideoController"))
                        foreach (ManagementObject mo in s.Get())
                        {
                            string pnp = (mo["PNPDeviceID"] ?? "").ToString().ToUpperInvariant();
                            if (!pnp.Contains(ven)) continue;
                            string dd = (mo["DriverDate"] ?? "").ToString();
                            Log.Line("Driver      : " + mo["DriverVersion"] + (dd.Length >= 8 ? "  (ngày " + dd.Substring(0, 4) + "-" + dd.Substring(4, 2) + "-" + dd.Substring(6, 2) + ")" : ""));
                            break;
                        }
                }
                catch { }
                if (A.Branch == Branch.Amd)
                {
                    bool adl = File.Exists(Path.Combine(Environment.SystemDirectory, "atiadlxx.dll"));
                    Log.Line("AMD driver  : " + (adl ? "có (atiadlxx.dll)" : "KHÔNG thấy atiadlxx.dll - có thể đang dùng driver Windows mặc định"));
                    if (!adl) Log.Add(Sev.WARN, "Driver AMD", "Chưa có driver Adrenalin - cài driver chính hãng trước khi test");
                    Log.Line("Lưu ý AMD   : Windows không cung cấp nhiệt độ GPU AMD. Tool phát hiện tụt xung bằng cách đo hiệu năng theo thời gian.");
                }
            }
            Mon = new WinCounters(A);
        }

        // ------------------------------------------------------------------
        static void VramTest(D3D g, IntPtr csWrite, IntPtr csVerify, int seconds, long capMB, string title, ref long errTotal)
        {
            Log.Head(title);
            long budget, usage;
            bool hasBudget = Dxgi.QueryMem(A.Ptr, out budget, out usage);
            if (!hasBudget) { budget = A.Dedicated; usage = 0; }
            long reserve = Math.Max(300 * MB, budget / 12);
            long target = budget - usage - reserve;
            if (A.Integrated) target = Math.Min(target, 512 * MB);
            if (capMB > 0) target = Math.Min(target, capMB * MB);
            long chunkBytes = ChunkElems * 4L;
            if (target < chunkBytes) target = chunkBytes;

            var bufs = new List<IntPtr>(); var uavs = new List<IntPtr>();
            IntPtr resUav; IntPtr res = g.UavBuffer(8, out resUav);
            IntPtr stg = g.Staging(8);
            long got = 0;
            while (got + chunkBytes <= target)
            {
                IntPtr u; IntPtr b = g.UavBuffer(ChunkElems, out u);
                if (b == IntPtr.Zero) break;
                bufs.Add(b); uavs.Add(u); got += chunkBytes;
            }
            try
            {
                if (bufs.Count == 0) { Log.Add(Sev.FAIL, "VRAM", "Không cấp phát được bộ nhớ GPU nào (0x" + g.LastHr.ToString("X8") + ")"); return; }
                Log.Line(string.Format("Test {0:N0} MB / ngân sách {1:N0} MB ({2:F0}% VRAM khả dụng). Chunk 128 MB x {3}.",
                    got / MB, budget / MB, 100.0 * got / Math.Max(1, budget), bufs.Count));
                if (A.Integrated) Log.Line("(GPU tích hợp: VRAM là RAM hệ thống, chỉ test 512 MB để kiểm tra đường dữ liệu)", ConsoleColor.DarkGray);

                var sw = Stopwatch.StartNew();
                var rnd = new Random();
                long errs = 0; int pass = 0, shown = 0; uint orBits = 0;
                double bestBw = 0, lastLine = 0;
                while (true)
                {
                    pass++;
                    long passErr = 0; double bwSum = 0;
                    for (uint mode = 0; mode < 8; mode++)
                    {
                        uint seed = mode == 0 && pass == 1 ? 0u : (mode == 7 ? (pass % 2 == 0 ? 0xFFFFFFFFu : 0u) : (uint)rnd.Next());
                        var t0 = Stopwatch.StartNew();
                        for (int c = 0; c < bufs.Count; c++) g.Run(csWrite, uavs[c], IntPtr.Zero, ChunkElems, seed, mode, 0);
                        g.Clear(resUav); g.Read(res, stg, 8); // dong bo
                        double wt = t0.Elapsed.TotalSeconds;
                        double bw = got / wt / 1e9; if (bw > bestBw) bestBw = bw;
                        long pe = 0;
                        for (int c = 0; c < bufs.Count; c++)
                        {
                            g.Clear(resUav);
                            g.Run(csVerify, uavs[c], resUav, ChunkElems, (Inject && pass == 1 && mode == 5 && c == 0) ? seed ^ 0x10u : seed, mode, 0);
                            uint[] r = g.Read(res, stg, 8);
                            if (r[0] != 0)
                            {
                                pe += r[0]; orBits |= r[4];
                                if (shown < 15)
                                {
                                    shown++;
                                    long off = (long)c * chunkBytes + (long)r[1] * 4;
                                    Log.Line(string.Format("    LỖI  chunk {0,3} offset 0x{1:X10}  mong đợi 0x{2:X8}  đọc được 0x{3:X8}  bit lệch 0x{4:X8}  ({5} lỗi trong chunk)",
                                        c, off, r[2], r[3], r[2] ^ r[3], r[0]), ConsoleColor.Red);
                                }
                            }
                        }
                        errs += pe; passErr += pe; bwSum += bw;
                        if (pe > 0) Log.Line(string.Format("    -> mẫu {0}: {1} lỗi", PatName[mode], pe), ConsoleColor.Red);
                    }
                    bool done = sw.Elapsed.TotalSeconds >= seconds;
                    if (passErr > 0 || done || sw.Elapsed.TotalSeconds - lastLine >= 10)
                    {
                        lastLine = sw.Elapsed.TotalSeconds;
                        Log.Line(string.Format("  [{0}/{1}] đã xong {2,4} vòng x 8 mẫu (address, checker, walking 1/0, random, solid) | ghi {3,6:F1} GB/s | tổng lỗi: {4}",
                            Tm(sw.Elapsed.TotalSeconds), Tm(seconds), pass, bwSum / 8, errs), errs > 0 ? ConsoleColor.Red : ConsoleColor.Gray);
                    }
                    if (done) break;
                }
                errTotal += errs;
                if (errs == 0)
                    Log.Add(Sev.OK, title, string.Format("{0} vòng x 8 mẫu trên {1:N0} MB - không có lỗi bit (băng thông ghi ~{2:F0} GB/s)", pass, got / MB, bestBw));
                else
                    Log.Add(Sev.FAIL, title, string.Format("{0} lỗi bit! Các bit hay lệch: {1} -> VRAM/bộ điều khiển nhớ hỏng hoặc OC VRAM quá mức", errs, BitList(orBits)));
            }
            finally
            {
                foreach (var u in uavs) V.Release(u);
                foreach (var b in bufs) V.Release(b);
                V.Release(resUav); V.Release(res); V.Release(stg);
            }
        }

        static string BitList(uint m)
        {
            var l = new List<string>();
            for (int i = 0; i < 32; i++) if ((m & (1u << i)) != 0) l.Add(i.ToString());
            return l.Count == 0 ? "-" : (l.Count > 12 ? l.Count + " bit khác nhau (lỗi lan rộng)" : "bit " + string.Join(",", l.ToArray()));
        }

        // ------------------------------------------------------------------
        static void StressTest(D3D g, IntPtr csStress, IntPtr csWrite, IntPtr csVerify, int seconds)
        {
            Log.Head("STRESS GPU (" + (seconds / 60.0).ToString("0.#") + " phút) - tính toán + kiểm tra kết quả + quét VRAM xen kẽ");
            const uint threads = 1u << 20;
            IntPtr refUav; IntPtr refBuf = g.UavBuffer(threads, out refUav);
            IntPtr resUav; IntPtr res = g.UavBuffer(8, out resUav);
            IntPtr res2Uav; IntPtr res2 = g.UavBuffer(8, out res2Uav);
            IntPtr stg = g.Staging(8);
            var hotB = new List<IntPtr>(); var hotU = new List<IntPtr>();
            Thread monT = null; bool stop = false;
            try
            {
                // Hieu chinh: moi lan dispatch ~70 ms (tranh TDR 2 giay cua Windows)
                uint seed = 0x1234567u, iter = 64;
                for (int k = 0; k < 4; k++)
                {
                    var t = Stopwatch.StartNew();
                    g.Run(csStress, refUav, IntPtr.Zero, threads, seed, 0, iter);
                    g.Read(res, stg, 8);
                    double ms = t.Elapsed.TotalMilliseconds;
                    if (ms > 40 && k > 0) { iter = (uint)Math.Max(16, iter * 70.0 / ms); break; }
                    iter = (uint)Math.Min(1 << 20, Math.Max(iter * 2, iter * 70.0 / Math.Max(ms, 1)));
                }
                g.Run(csStress, refUav, IntPtr.Zero, threads, seed, 0, iter);
                g.Clear(resUav); g.Clear(res2Uav); g.Read(res, stg, 8);
                Log.Line(string.Format("Hiệu chỉnh: {0:N0} luồng x {1:N0} vòng lặp / lần chạy", threads, iter));

                // VRAM xen ke trong luc tai nang (toi da 8 x 128 MB)
                long budget, usage;
                if (!Dxgi.QueryMem(A.Ptr, out budget, out usage)) { budget = A.Dedicated; usage = 0; }
                int hotN = (int)Math.Min(8, (budget - usage - 400 * MB) / (ChunkElems * 4L));
                if (A.Integrated) hotN = Math.Min(hotN, 1);
                for (int i = 0; i < hotN; i++)
                {
                    IntPtr u; IntPtr b = g.UavBuffer(ChunkElems, out u);
                    if (b == IntPtr.Zero) break;
                    hotB.Add(b); hotU.Add(u);
                }
                Log.Line(string.Format("VRAM xen kẽ: {0} x 128 MB", hotB.Count));

                // Thread giam sat
                var swAll = Stopwatch.StartNew();
                monT = new Thread(() =>
                {
                    while (!stop)
                    {
                        var s = Mon.Read(); s.T = swAll.Elapsed.TotalSeconds;
                        lock (Samples) Samples.Add(s);
                        for (int i = 0; i < 20 && !stop; i++) Thread.Sleep(100);
                    }
                });
                monT.IsBackground = true; monT.Start();

                var perfWin = new List<KeyValuePair<double, double>>(); // (t, Miter/s)
                double winWork = 0, winTime = 0, lastPrint = 0;
                var rnd = new Random();
                int cycle = 0;
                uint[] r = null, r2 = null;
                while (swAll.Elapsed.TotalSeconds < seconds)
                {
                    var t = Stopwatch.StartNew();
                    for (int j = 0; j < 3; j++) g.Run(csStress, refUav, resUav, threads, (Inject && cycle == 2 && j == 0) ? seed + 1 : seed, 1, iter);
                    r = g.Read(res, stg, 8);
                    double dt = t.Elapsed.TotalSeconds;
                    winWork += 3.0 * threads * iter; winTime += dt;

                    if (hotB.Count > 0)
                    {
                        int c = cycle % hotB.Count; uint s2 = (uint)rnd.Next();
                        g.Run(csWrite, hotU[c], IntPtr.Zero, ChunkElems, s2, 5, 0);
                        g.Run(csVerify, hotU[c], res2Uav, ChunkElems, s2, 5, 0);
                        r2 = g.Read(res2, stg, 8);
                    }
                    cycle++;

                    double now = swAll.Elapsed.TotalSeconds;
                    if (winTime >= 5)
                    {
                        perfWin.Add(new KeyValuePair<double, double>(now, winWork / winTime / 1e6));
                        winWork = 0; winTime = 0;
                    }
                    if (now - lastPrint >= 10 || lastPrint == 0)
                    {
                        lastPrint = now;
                        Sample s = null;
                        lock (Samples) if (Samples.Count > 0) s = Samples[Samples.Count - 1];
                        string perf = perfWin.Count > 0 ? perfWin[perfWin.Count - 1].Value.ToString("N0") : "...";
                        long e1 = r != null ? r[0] : 0, e2 = r2 != null ? r2[0] : 0;
                        string line = string.Format("  [{0}/{1}] Nhiệt {2} | Tải {3} | Nguồn {4}/{5} | Xung {6} | Quạt {7} | PCIe {8} | Hiệu năng {9} M/s | Lỗi tính {10} | Lỗi VRAM {11}{12}",
                            Tm(now), Tm(seconds),
                            s == null ? "N/A" : Num.F(s.Temp, "0", "°C"), s == null ? "N/A" : Num.F(s.Util, "0", "%"),
                            s == null ? "N/A" : Num.F(s.Power, "0", "W"), s == null ? "N/A" : Num.F(s.PowerLimit, "0", "W"),
                            s == null ? "N/A" : Num.F(s.Clock, "0", "MHz"), s == null ? "N/A" : Num.F(s.Fan, "0", "%"),
                            s == null ? "N/A" : (double.IsNaN(s.PcieGen) ? "N/A" : "Gen" + s.PcieGen + "x" + s.Width),
                            perf, e1, e2, s != null && s.Flags() != "" ? " | HÃM: " + s.Flags() : "");
                        Log.Line(line, (e1 + e2) > 0 ? ConsoleColor.Red : ConsoleColor.Gray);
                    }
                }
                stop = true; monT.Join(3000);
                StressErrors = r != null ? r[0] : 0;
                HotErrors += r2 != null ? r2[0] : 0;
                if (r != null && r[0] > 0)
                    Log.Line(string.Format("    Lỗi tính đầu tiên: luồng {0}, đúng 0x{1:X8}, ra 0x{2:X8}", r[1], r[2], r[3]), ConsoleColor.Red);
                if (r2 != null && r2[0] > 0)
                    Log.Line(string.Format("    Lỗi VRAM khi tải nặng: bit lệch {0}", BitList(r2[4])), ConsoleColor.Red);

                // Hieu nang dau vs cuoi (bo 15s khoi dong)
                var pw = perfWin.Where(p => p.Key > 15).Select(p => p.Value).ToList();
                if (pw.Count >= 3)
                {
                    int n3 = Math.Max(1, pw.Count / 3);
                    FirstPerf = pw.Take(n3).Average(); LastPerf = pw.Skip(pw.Count - n3).Average();
                }
                if (StressErrors == 0)
                    Log.Add(Sev.OK, "Stress tính toán", string.Format("{0} chu kỳ, 0 lỗi tính toán (GPU core tính đúng khi tải nặng)", cycle));
                else
                    Log.Add(Sev.FAIL, "Stress tính toán", StressErrors + " kết quả sai! GPU core không ổn định (OC, nguồn yếu, quá nhiệt, chip lỗi)");
                if (hotB.Count > 0)
                {
                    if (r2 != null && r2[0] > 0) Log.Add(Sev.FAIL, "VRAM khi tải nặng", r2[0] + " lỗi bit khi GPU đang nóng/full tải");
                    else Log.Add(Sev.OK, "VRAM khi tải nặng", "0 lỗi");
                }
            }
            finally
            {
                stop = true;
                if (monT != null) monT.Join(3000);
                foreach (var u in hotU) V.Release(u);
                foreach (var b in hotB) V.Release(b);
                V.Release(refUav); V.Release(refBuf); V.Release(resUav); V.Release(res); V.Release(res2Uav); V.Release(res2); V.Release(stg);
            }
        }

        static string Tm(double s) { int x = (int)s; return (x / 60).ToString("00") + ":" + (x % 60).ToString("00"); }

        // ------------------------------------------------------------------
        static void ScanEvents(DateTime since, bool duringTest)
        {
            long ms = (long)Math.Max(1000, (DateTime.Now - since).TotalMilliseconds);
            string xp = "*[System[(Provider[@Name='Display'] or Provider[@Name='nvlddmkm'] or Provider[@Name='amdkmdag'] or Provider[@Name='amdwddmg'] or Provider[@Name='igfx'] or Provider[@Name='Microsoft-Windows-WHEA-Logger']) and TimeCreated[timediff(@SystemTime) <= " + ms + "]]]";
            var cnt = new Dictionary<string, int>(); var last = new Dictionary<string, DateTime>();
            try
            {
                var q = new EventLogQuery("System", PathType.LogName, xp) { ReverseDirection = true };
                using (var rd = new EventLogReader(q))
                {
                    EventRecord e; int guard = 0;
                    while ((e = rd.ReadEvent()) != null && guard++ < 5000)
                    {
                        using (e)
                        {
                            string key = e.ProviderName + " #" + e.Id;
                            int c; cnt.TryGetValue(key, out c); cnt[key] = c + 1;
                            if (!last.ContainsKey(key) && e.TimeCreated.HasValue) last[key] = e.TimeCreated.Value;
                        }
                    }
                }
            }
            catch (Exception ex) { Log.Line("  Không đọc được Event Log: " + ex.Message, ConsoleColor.DarkGray); return; }

            if (cnt.Count == 0) { Log.Add(Sev.OK, duringTest ? "Event Log (lúc test)" : "Event Log 30 ngày", "Không có lỗi driver đồ hoạ / WHEA"); return; }
            foreach (var kv in cnt.OrderByDescending(x => x.Value))
                Log.Line(string.Format("  {0,-45} x{1,-4} gần nhất {2:yyyy-MM-dd HH:mm}", kv.Key, kv.Value, last.ContainsKey(kv.Key) ? last[kv.Key] : DateTime.MinValue));
            int tdr = cnt.Where(k => k.Key == "Display #4101").Sum(k => k.Value);
            int nv = cnt.Where(k => k.Key.StartsWith("nvlddmkm")).Sum(k => k.Value);
            int amd = cnt.Where(k => k.Key.StartsWith("amd")).Sum(k => k.Value);
            int whea = cnt.Where(k => k.Key.StartsWith("Microsoft-Windows-WHEA")).Sum(k => k.Value);
            string item = duringTest ? "Event Log (lúc test)" : "Event Log 30 ngày";
            if (duringTest)
            {
                if (tdr + nv + amd > 0) Log.Add(Sev.FAIL, item, string.Format("Driver đồ hoạ báo lỗi trong lúc test (TDR 4101: {0}, nvlddmkm: {1}, amd: {2})", tdr, nv, amd));
                if (whea > 0) Log.Add(Sev.WARN, item, whea + " sự kiện WHEA (lỗi phần cứng/PCIe) trong lúc test - kiểm tra khe PCIe, riser, nguồn");
            }
            else
            {
                if (tdr > 0) Log.Add(tdr >= 3 ? Sev.WARN : Sev.INFO, item, tdr + " lần driver đồ hoạ bị reset (TDR 4101) - máy từng bị đơ/đen màn hình");
                if (nv + amd > 0) Log.Add(Sev.INFO, item, (nv + amd) + " sự kiện từ driver GPU (nvlddmkm/amdkmdag) - xem chi tiết trong Event Viewer nếu user báo lỗi");
                if (whea > 0) Log.Add(Sev.INFO, item, whea + " sự kiện WHEA - có thể do PCIe/CPU/RAM");
            }
        }

        // ------------------------------------------------------------------
        static void Evaluate(string mode, int stressSec)
        {
            Log.Head("ĐÁNH GIÁ THEO NHÁNH: " + A.BranchLabel);
            List<Sample> load;
            lock (Samples) load = Samples.Where(s => s.T > 15).ToList();

            // Hieu nang dau vs cuoi - dung cho moi hang (dac biet AMD khong co cam bien)
            if (!double.IsNaN(FirstPerf) && FirstPerf > 0)
            {
                double drop = (FirstPerf - LastPerf) / FirstPerf * 100;
                string m = string.Format("Đầu {0:N0} -> cuối {1:N0} M/s ({2:+0.0;-0.0}%)", FirstPerf, LastPerf, -drop);
                if (drop >= 20) Log.Add(Sev.WARN, "Tụt hiệu năng", m + " - GPU tự hạ xung khi nóng (keo tản nhiệt/quạt/nguồn)");
                else if (drop >= 10) Log.Add(Sev.INFO, "Tụt hiệu năng", m + " - giảm nhẹ, theo dõi thêm");
                else Log.Add(Sev.OK, "Ổn định hiệu năng", m);
            }

            if (stressSec <= 0 || load.Count == 0)
            {
                if (mode != "info" && stressSec > 0) Log.Add(Sev.INFO, "Cảm biến", "Không có mẫu giám sát");
                return;
            }

            double maxUtil = Max(load, s => s.Util);
            double avgUtil = Avg(load, s => s.Util);
            if (!double.IsNaN(avgUtil))
            {
                if (avgUtil < 80) Log.Add(Sev.INFO, "Tải GPU", string.Format("Trung bình {0:F0}% (max {1:F0}%) - chưa full tải, có thể do driver/CPU nghẽn", avgUtil, maxUtil));
                else Log.Add(Sev.OK, "Tải GPU", string.Format("Trung bình {0:F0}%", avgUtil));
            }

            if (A.Vendor != 0x10DE || Smi == null)
            {
                if (A.Branch == Branch.Amd)
                    Log.Add(Sev.INFO, "Nhiệt độ AMD", "Không đọc được qua Windows. Mở Adrenalin (Ctrl+Shift+O) khi chạy lại: Edge ≤ 90°C, Junction ≤ 105°C; chênh Junction-Edge > 25°C là keo/tiếp xúc kém");
                return;
            }

            // ---------- NVIDIA ----------
            double warnT, failT;
            if (A.Branch == Branch.NvidiaB) { warnT = 84; failT = 90; }
            else if (A.Branch == Branch.NvidiaA) { warnT = 83; failT = 91; }
            else { warnT = 83; failT = 92; }

            double maxT = Max(load, s => s.Temp), avgT = Avg(load, s => s.Temp);
            if (!double.IsNaN(maxT))
            {
                string m = string.Format("Max {0:F0}°C, TB {1:F0}°C (ngưỡng nhánh: cảnh báo {2}, lỗi {3})", maxT, avgT, warnT, failT);
                Log.Add(maxT >= failT ? Sev.FAIL : maxT >= warnT ? Sev.WARN : Sev.OK, "Nhiệt độ core", m + (maxT >= warnT ? " - vệ sinh, thay keo/pad, kiểm tra quạt" : ""));
            }

            double maxP = Max(load, s => s.Power), avgP = Avg(load, s => s.Power), pl = Avg(load, s => s.PowerLimit);
            if (!double.IsNaN(avgP))
                Log.Add(Sev.OK, "Công suất", string.Format("TB {0:F0}W, max {1:F0}W / limit {2}", avgP, maxP, Num.F(pl, "0", "W")));

            int hwTh = load.Count(s => s.HwThermal), hwPb = load.Count(s => s.HwPowerBrake), hwS = load.Count(s => s.HwSlow && !s.HwThermal && !s.HwPowerBrake);
            int swTh = load.Count(s => s.SwThermal), swP = load.Count(s => s.SwPower);
            if (Smi.ThrottlePrefix != null)
            {
                if (hwTh > 0) Log.Add(Sev.FAIL, "Hãm xung", "HW thermal slowdown (" + hwTh + " mẫu) - quá nhiệt phần cứng");
                if (hwPb > 0) Log.Add(Sev.FAIL, "Hãm xung", "HW power brake (" + hwPb + " mẫu) - tín hiệu báo nguồn ngoài: PSU yếu, dây PCIe/12VHPWR lỏng");
                if (hwS > 0) Log.Add(Sev.WARN, "Hãm xung", "HW slowdown (" + hwS + " mẫu) - phần cứng tự hạ xung (nhiệt VRM/nguồn)");
                if (swTh > 0) Log.Add(Sev.WARN, "Hãm xung", "SW thermal (" + swTh + " mẫu) - driver hạ xung vì nhiệt");
                if (swP > 0) Log.Add(Sev.INFO, "Chạm power limit", swP + "/" + load.Count + " mẫu - bình thường khi full tải");
                if (hwTh + hwPb + hwS + swTh == 0) Log.Add(Sev.OK, "Hãm xung", "Không có hãm xung do nhiệt/phần cứng");
            }

            double avgClk = Avg(load, s => s.Clock), maxClk = Max(load, s => s.ClockMax);
            if (!double.IsNaN(avgClk) && !double.IsNaN(maxClk) && maxClk > 0)
            {
                double ratio = avgClk / maxClk;
                string m = string.Format("TB {0:F0} MHz / max {1:F0} MHz ({2:F0}%)", avgClk, maxClk, ratio * 100);
                if (ratio < 0.6 && !A.Laptop) Log.Add(Sev.WARN, "Xung core", m + " - xung thấp bất thường (thiếu dây nguồn phụ? kẹt P-state? hãm nhiệt?)");
                else Log.Add(Sev.OK, "Xung core", m);
            }

            double genCur = Max(load, s => s.PcieGen), genMax = Max(load, s => s.PcieGenMax);
            double wCur = Max(load, s => s.Width), wMax = Max(load, s => s.WidthMax);
            if (!double.IsNaN(genCur) && !double.IsNaN(genMax))
            {
                string m = string.Format("Khi tải: Gen{0} x{1} (tối đa Gen{2} x{3})", genCur, wCur, genMax, wMax);
                if (genCur < genMax || (!double.IsNaN(wMax) && wCur < wMax))
                    Log.Add(Sev.WARN, "PCIe link", m + " - link bị hạ: khe bẩn, riser kém, card cắm chưa chặt, BIOS đặt Gen thấp");
                else Log.Add(Sev.OK, "PCIe link", m);
            }

            int fanDead = load.Count(s => s.Fan == 0 && s.Temp >= 75);
            if (fanDead > 0) Log.Add(Sev.WARN, "Quạt", "Báo 0% khi nhiệt ≥ 75°C - quạt hỏng / không quay");
            else if (load.Any(s => !double.IsNaN(s.Fan)))
                Log.Add(Sev.OK, "Quạt", string.Format("Max {0:F0}%", Max(load, s => s.Fan)));

            // Rieng nhanh B: dao dong cong suat (dau 12VHPWR/12V-2x6)
            if (A.Branch == Branch.NvidiaB && !double.IsNaN(avgP) && avgP > 0 && load.Count >= 5)
            {
                var ps = load.Where(s => !double.IsNaN(s.Power) && s.Util >= 90).Select(s => s.Power).ToList();
                if (ps.Count >= 5)
                {
                    double mean = ps.Average(), sd = Math.Sqrt(ps.Select(x => (x - mean) * (x - mean)).Average());
                    double minP = ps.Min();
                    string m = string.Format("Khi full tải: TB {0:F0}W, thấp nhất {1:F0}W, độ lệch {2:F0}W", mean, minP, sd);
                    if (minP < mean * 0.6) Log.Add(Sev.WARN, "Ổn định nguồn (12VHPWR)", m + " - công suất sụt mạnh lúc full tải: kiểm tra đầu cắm 12VHPWR/12V-2x6 và PSU");
                    else Log.Add(Sev.OK, "Ổn định nguồn (12VHPWR)", m);
                }
            }
        }

        static double Max(List<Sample> l, Func<Sample, double> f) { var v = l.Select(f).Where(x => !double.IsNaN(x)).ToList(); return v.Count == 0 ? double.NaN : v.Max(); }
        static double Avg(List<Sample> l, Func<Sample, double> f) { var v = l.Select(f).Where(x => !double.IsNaN(x)).ToList(); return v.Count == 0 ? double.NaN : v.Average(); }

        // ------------------------------------------------------------------
        static void Checklist()
        {
            Log.Head("KIỂM TRA TAY BỔ SUNG (" + A.BranchLabel + ")");
            var c = new List<string>();
            string up = A.Name.ToUpperInvariant();
            switch (A.Branch)
            {
                case Branch.NvidiaA:
                case Branch.NvidiaOther:
                    c.Add("Card 10/16/20/30 thường đã 4-9 năm: nhiệt > 80°C khi quạt > 70% => thay keo tản nhiệt + pad VRAM.");
                    c.Add("Nghe quạt: tiếng rè/lạch cạch = hỏng bạc đạn. Quan sát cánh quạt có quay đều khi tải không.");
                    if (A.Family.Contains("RTX 20")) c.Add("RTX 20: lỗi VRAM kiểu 'space invaders' (ô vuông/chấm màu trên màn) - kết quả VRAM test là chỉ số quan trọng nhất.");
                    if (A.Family.Contains("RTX 30") || up.Contains("3080") || up.Contains("3090"))
                        c.Add("RTX 3080/3080 Ti/3090 dùng GDDR6X: nhiệt VRAM (Memory Junction) KHÔNG đọc được bằng nvidia-smi -> dùng HWiNFO; > 100°C cần thay pad.");
                    c.Add("Card cũ/ đã qua đào coin: xem chân PCIe có ố/oxy hoá, ốc tản nhiệt có dấu tháo, VBIOS có bị mod (GPU-Z).");
                    break;
                case Branch.NvidiaB:
                    c.Add("Đầu nguồn 12VHPWR / 12V-2x6: cắm sát tận cùng (không hở khe), cáp không bẻ cong trong 35 mm đầu, nhựa không ngả vàng/cháy.");
                    c.Add("Dùng cáp nguồn đi kèm PSU (ATX 3.0/3.1) thay vì adapter chia 2-3 đầu 8-pin nếu có thể.");
                    if (up.Contains("RTX 50") || A.Family.Contains("Blackwell"))
                        c.Add("RTX 50: kiểm tra số ROP bằng GPU-Z - 5090 = 176, 5080 = 112, 5070 Ti = 96 (lô lỗi xuất xưởng thiếu 8 ROP => đổi bảo hành).");
                    c.Add("Hotspot/Memory temp không có trong nvidia-smi -> HWiNFO: Hotspot - Core > 20°C là keo/tiếp xúc kém.");
                    if (Regex.IsMatch(up, @"(4060|5060)")) c.Add("4060/4060 Ti/5060/5060 Ti chạy PCIe x8: trên mainboard PCIe 3.0 sẽ mất hiệu năng, cần ghi chú khi cấp máy.");
                    c.Add("Bật Resizable BAR (Above 4G Decoding + ReBAR) trong BIOS.");
                    break;
                case Branch.Amd:
                    c.Add("Mở Adrenalin > Performance > Metrics (Ctrl+Shift+O) trong khi chạy lại stress: Edge ≤ 90°C, Junction/Hotspot ≤ 105°C (110°C là giới hạn tối đa).");
                    if (A.Family.Contains("RDNA 1")) c.Add("RX 5000 (RDNA1): hay bị black screen do driver - xem số sự kiện Display 4101 ở trên.");
                    if (A.Family.Contains("RDNA 3")) c.Add("RX 7900 XT/XTX bản reference (MBA): lỗi buồng hơi - Junction chạm 110°C nhanh, chênh với Edge > 30°C => bảo hành.");
                    if (A.Family.Contains("Polaris")) c.Add("RX 470/480/570/580: phần lớn là card đào coin, BIOS thường bị mod timing VRAM - kiểm tra bằng GPU-Z/ATIFlash.");
                    c.Add("Cài driver Adrenalin chính hãng; nếu từng dùng driver khác hãng, gỡ sạch bằng DDU trước.");
                    break;
                default:
                    c.Add("GPU không thuộc nhánh NVIDIA/AMD: chỉ đánh giá VRAM + tính toán + lịch sử driver.");
                    break;
            }
            c.Add("Kết luận cuối nên kèm 1 test hình (game/3DMark/FurMark 10 phút) để bắt lỗi artifact hiển thị (sọc, chấm, nhấp nháy).");
            foreach (var s in c) Log.Line("  - " + s);
        }

        static void SaveCsv(string path)
        {
            lock (Samples)
            {
                if (Samples.Count == 0) return;
                var sb = new StringBuilder("t_sec,temp_c,util_pct,power_w,power_limit_w,clock_mhz,clock_max_mhz,mem_clock_mhz,fan_pct,pcie_gen,pcie_width,vram_used_mb,flags\r\n");
                foreach (var s in Samples)
                    sb.AppendLine(string.Join(",", new[] { s.T.ToString("F0"), C(s.Temp), C(s.Util), C(s.Power), C(s.PowerLimit), C(s.Clock), C(s.ClockMax), C(s.MemClock), C(s.Fan), C(s.PcieGen), C(s.Width), C(s.VramUsedMB), s.Flags() }));
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            }
        }
        static string C(double v) { return double.IsNaN(v) ? "" : v.ToString("0.#", CultureInfo.InvariantCulture); }

        static int Summary()
        {
            Log.Head("KẾT LUẬN");
            Sev worst = Sev.OK;
            foreach (var f in Log.Findings) if (f.S > worst) worst = f.S;
            foreach (var f in Log.Findings.Where(x => x.S == Sev.FAIL || x.S == Sev.WARN))
                Log.Line(string.Format("  [{0}] {1}: {2}", f.S, f.Item, f.Msg), Log.Color(f.S));
            Log.Line("");
            string v = worst == Sev.FAIL ? "KHÔNG ĐẠT (FAIL)" : worst == Sev.WARN ? "ĐẠT CÓ CẢNH BÁO (WARN)" : "ĐẠT (PASS)";
            Log.Line("  >>> " + A.Name + " : " + v + " <<<", Log.Color(worst == Sev.INFO ? Sev.OK : worst));
            return worst == Sev.FAIL ? 2 : worst == Sev.WARN ? 1 : 0;
        }
    }
}
