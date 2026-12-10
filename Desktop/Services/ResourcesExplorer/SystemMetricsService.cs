using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace HIDE.Services.ResourcesExplorer
{
    public class SystemMetrics
    {
        public double SystemCpuPercent { get; set; }
        public double SystemMemoryPercent { get; set; }
        public long TotalPhysicalMemoryBytes { get; set; }
        public long AvailablePhysicalMemoryBytes { get; set; }
        public double SystemDiskPercent { get; set; }
        public long DiskTotalBytes { get; set; }
        public long DiskAvailableBytes { get; set; }
        public string ProcessorName { get; set; } = "Unknown";
        public int ProcessorThreadCount { get; set; }
        // Breakdown — HIDE vs Non-HIDE
        public double IdeBasicServiceCpu { get; set; }
        public double UserTerminalCpu { get; set; }
        public double CommunityExtensionCpu { get; set; }
        public double OthersCpu { get; set; }
        public double NonHIDECpu { get; set; }

        public long IdeBasicServiceMemory { get; set; }
        public long UserTerminalMemory { get; set; }
        public long CommunityExtensionMemory { get; set; }
        public long OthersMemory { get; set; }
        public long NonHIDEMemory { get; set; }

        public DateTime Timestamp { get; set; } = DateTime.Now;
    }

    public class ProcessMetric
    {
        public int Pid { get; set; }
        public string Name { get; set; } = "";
        public double CpuPercent { get; set; }
        public long PhysicalMemoryBytes { get; set; }
        public string Category { get; set; } = "Non-HIDE"; // IDE Basic Service, User Terminal, Community Extension, Others, Non-HIDE
    }

    public static class SystemMetricsService
    {
        // P/Invoke for memory
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private class MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
            public MEMORYSTATUSEX() { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)); }
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);
        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME { public uint dwLowDateTime; public uint dwHighDateTime; }

        private static ulong FileTimeToUlong(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

        private static FILETIME _prevIdle, _prevKernel, _prevUser;
        private static bool _firstCpu = true;
        private static readonly object _cpuLock = new();

        // For per-process CPU
        private static Dictionary<int, (TimeSpan prevTotal, DateTime prevTime)> _procCpuPrev = new();
        private static readonly object _procLock = new();

        public static string GetProcessorName()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                var name = key?.GetValue("ProcessorNameString") as string;
                if (!string.IsNullOrWhiteSpace(name)) return name.Trim();
            }
            catch { }
            return $"{Environment.ProcessorCount} cores";
        }

        public static double GetSystemCpuPercent()
        {
            lock (_cpuLock)
            {
                if (!GetSystemTimes(out var idle, out var kernel, out var user)) return 0;
                if (_firstCpu)
                {
                    _prevIdle = idle; _prevKernel = kernel; _prevUser = user; _firstCpu = false;
                    return 0;
                }
                ulong prevIdleU = FileTimeToUlong(_prevIdle);
                ulong prevKernelU = FileTimeToUlong(_prevKernel);
                ulong prevUserU = FileTimeToUlong(_prevUser);
                ulong curIdleU = FileTimeToUlong(idle);
                ulong curKernelU = FileTimeToUlong(kernel);
                ulong curUserU = FileTimeToUlong(user);
                ulong sys = (curKernelU + curUserU) - (prevKernelU + prevUserU);
                ulong idleDiff = curIdleU - prevIdleU;
                _prevIdle = idle; _prevKernel = kernel; _prevUser = user;
                if (sys == 0) return 0;
                double cpu = (double)(sys - idleDiff) * 100.0 / sys;
                return Math.Clamp(cpu, 0, 100);
            }
        }

        public static (long total, long avail, uint load) GetMemoryStatus()
        {
            var mem = new MEMORYSTATUSEX();
            if (GlobalMemoryStatusEx(mem))
                return ((long)mem.ullTotalPhys, (long)mem.ullAvailPhys, mem.dwMemoryLoad);
            return (0, 0, 0);
        }

        public static (double percent, long total, long avail) GetDiskStatus()
        {
            try
            {
                string sysDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
                var drive = DriveInfo.GetDrives().FirstOrDefault(d => sysDrive.StartsWith(d.Name, StringComparison.OrdinalIgnoreCase) && d.IsReady);
                if (drive != null)
                {
                    long total = drive.TotalSize;
                    long avail = drive.AvailableFreeSpace;
                    double pct = total > 0 ? (double)(total - avail) * 100.0 / total : 0;
                    return (pct, total, avail);
                }
            }
            catch { }
            return (0, 0, 0);
        }

        public static List<ProcessMetric> GetProcessMetrics()
        {
            var list = new List<ProcessMetric>();
            var now = DateTime.UtcNow;
            Process[] procs;
            try { procs = Process.GetProcesses(); } catch { return list; }
            lock (_procLock)
            {
                foreach (var p in procs)
                {
                    try
                    {
                        int pid = p.Id;
                        string name = p.ProcessName;
                        long mem = 0;
                        try { mem = p.WorkingSet64; } catch { }
                        TimeSpan total = p.TotalProcessorTime;
                        double cpu = 0;
                        if (_procCpuPrev.TryGetValue(pid, out var prev))
                        {
                            double msDelta = (now - prev.prevTime).TotalMilliseconds;
                            double cpuMs = (total - prev.prevTotal).TotalMilliseconds;
                            if (msDelta > 0)
                                cpu = cpuMs / msDelta * 100.0 / Environment.ProcessorCount;
                            cpu = Math.Clamp(cpu, 0, 100);
                        }
                        _procCpuPrev[pid] = (total, now);
                        string cat = CategorizeProcess(p);
                        list.Add(new ProcessMetric { Pid = pid, Name = name, CpuPercent = cpu, PhysicalMemoryBytes = mem, Category = cat });
                        p.Dispose();
                    }
                    catch { try { p.Dispose(); } catch { } }
                }
                // Cleanup dead pids
                var alive = new HashSet<int>(list.Select(x => x.Pid));
                var dead = _procCpuPrev.Keys.Where(k => !alive.Contains(k)).ToList();
                foreach (var d in dead) _procCpuPrev.Remove(d);
            }
            return list.OrderByDescending(x => x.PhysicalMemoryBytes).ToList();
        }

        private static string CategorizeProcess(Process p)
        {
            try
            {
                int pid = p.Id;
                int currentPid = Process.GetCurrentProcess().Id;
                if (pid == currentPid) return "IDE Basic Service";
                string name = p.ProcessName.ToLowerInvariant();
                // Terminal processes tracked via IDEWindow.TerminalSessions will be overridden later via external service hook
                // For now, heuristic based on name
                if (name is "pwsh" or "powershell" or "cmd" or "bash" or "wsl" or "conhost" or "windowsterminal")
                    return "User Terminal";
                if (name.Contains("extension") || name.Contains("hideextension"))
                    return "Community Extension";
                // Check parent chain via Toolhelp — lightweight: if parent is HIDE, tag as Others
                int ppid = GetParentPid(pid);
                if (ppid == currentPid) return "Others";
                // If grandparent is HIDE, also Others (covers e.g., xcu, python launched by IDE)
                if (ppid != 0)
                {
                    int ppPid2 = GetParentPid(ppid);
                    if (ppPid2 == currentPid) return "Others";
                    // Assistant backend: python with Xalme?
                    if (name is "python" or "pythonw" or "xcu" or "xcu.exe")
                    {
                        // Could be Others if launched by HIDE
                        if (IsHIDEAncestor(pid, currentPid)) return "Others";
                    }
                }
            }
            catch { }
            return "Non-HIDE";
        }

        private static bool IsHIDEAncestor(int pid, int hidePid)
        {
            int cur = pid;
            for (int i = 0; i < 6; i++)
            {
                int pp = GetParentPid(cur);
                if (pp == 0) break;
                if (pp == hidePid) return true;
                cur = pp;
            }
            return false;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);
        private const uint TH32CS_SNAPPROCESS = 0x00000002;
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct PROCESSENTRY32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }
        private static int GetParentPid(int pid)
        {
            IntPtr snap = IntPtr.Zero;
            try
            {
                snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
                if (snap == (IntPtr)(-1)) return 0;
                var pe = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
                if (Process32First(snap, ref pe))
                {
                    do
                    {
                        if (pe.th32ProcessID == (uint)pid) return (int)pe.th32ParentProcessID;
                    } while (Process32Next(snap, ref pe));
                }
            }
            catch { }
            finally { if (snap != IntPtr.Zero && snap != (IntPtr)(-1)) CloseHandle(snap); }
            return 0;
        }

        public static SystemMetrics CollectOnce()
        {
            double cpu = GetSystemCpuPercent();
            var (memTotal, memAvail, memLoad) = GetMemoryStatus();
            var (diskPct, diskTotal, diskAvail) = GetDiskStatus();
            var procs = GetProcessMetrics();

            // Breakdown sums
            long ideMem = 0, termMem = 0, extMem = 0, othersMem = 0;
            double ideCpu = 0, termCpu = 0, extCpu = 0, othersCpu = 0;
            foreach (var pr in procs)
            {
                switch (pr.Category)
                {
                    case "IDE Basic Service": ideMem += pr.PhysicalMemoryBytes; ideCpu += pr.CpuPercent; break;
                    case "User Terminal": termMem += pr.PhysicalMemoryBytes; termCpu += pr.CpuPercent; break;
                    case "Community Extension": extMem += pr.PhysicalMemoryBytes; extCpu += pr.CpuPercent; break;
                    case "Others": othersMem += pr.PhysicalMemoryBytes; othersCpu += pr.CpuPercent; break;
                }
            }
            long nonHIDEMem = Math.Max(0, (memTotal - memAvail) - (ideMem + termMem + extMem + othersMem));
            double nonHIDECpu = Math.Max(0, cpu - (ideCpu + termCpu + extCpu + othersCpu));
            // Clamp so sums don't exceed system due to stale samples
            double hideCpuSum = ideCpu + termCpu + extCpu + othersCpu;
            if (hideCpuSum > cpu) { double scale = cpu / Math.Max(1, hideCpuSum); ideCpu *= scale; termCpu *= scale; extCpu *= scale; othersCpu *= scale; nonHIDECpu = 0; }
            long hideMemSum = ideMem + termMem + extMem + othersMem;
            long usedMem = memTotal - memAvail;
            if (hideMemSum > usedMem) { /* shouldn't, but keep nonHIDE 0 */ nonHIDEMem = 0; }

            return new SystemMetrics
            {
                SystemCpuPercent = cpu,
                SystemMemoryPercent = memLoad,
                TotalPhysicalMemoryBytes = memTotal,
                AvailablePhysicalMemoryBytes = memAvail,
                SystemDiskPercent = diskPct,
                DiskTotalBytes = diskTotal,
                DiskAvailableBytes = diskAvail,
                ProcessorName = GetProcessorName(),
                ProcessorThreadCount = Environment.ProcessorCount,
                IdeBasicServiceCpu = ideCpu,
                UserTerminalCpu = termCpu,
                CommunityExtensionCpu = extCpu,
                OthersCpu = othersCpu,
                NonHIDECpu = nonHIDECpu,
                IdeBasicServiceMemory = ideMem,
                UserTerminalMemory = termMem,
                CommunityExtensionMemory = extMem,
                OthersMemory = othersMem,
                NonHIDEMemory = nonHIDEMem,
                Timestamp = DateTime.Now
            };
        }
    }
}
