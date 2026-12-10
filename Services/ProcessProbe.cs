using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace MoviePilot_V3.Services
{
    /// <summary>
    /// 进程探测器：全部在进程内完成，不启动任何子进程，用于替换"每 5 秒拉起一次
    /// powershell.exe 查 WMI"的热路径（实测单次 780 毫秒，相当于常驻十几个百分点的 CPU）。
    /// 三条通道，按成本从低到高排列：
    ///  1) 已知 PID 存活校验：OpenProcess + WaitForSingleObject(0)，约几十微秒；
    ///  2) python.exe 枚举：CreateToolhelp32Snapshot 一次快照，几百个进程约 1 毫秒；
    ///  3) 命令行读取：NtQueryInformationProcess 取 PEB 里的 CommandLine，只对本面板的
    ///     python 候选做，用于保持与原来 PowerShell 查询完全一致的特征匹配。
    /// 任何一步因权限失败都退化为"按可执行文件路径判断"，不会误判成运行中。
    /// </summary>
    internal static class ProcessProbe
    {
        private const uint SnapshotProcesses = 0x00000002;
        private const uint ProcessQueryInformation = 0x0400;
        private const uint ProcessVmRead = 0x0010;
        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const uint SyncObject = 0x00100000;
        private const uint WaitObject0 = 0x00000000;
        private const uint WaitTimeout = 0x00000102;
        private const uint WaitFailed = 0xFFFFFFFF;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry32W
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
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessBasicInformation
        {
            public IntPtr Reserved1;
            public IntPtr PebBaseAddress;
            public IntPtr Reserved2_0;
            public IntPtr Reserved2_1;
            public IntPtr UniqueProcessId;
            public IntPtr Reserved3;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32W entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32W entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageNameW(IntPtr handle, uint flags, StringBuilder name, ref uint size);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(IntPtr handle, int infoClass, ref ProcessBasicInformation info, int infoLength, out int returnLength);

        [DllImport("ntdll.dll")]
        private static extern int NtQuerySystemInformation(int infoClass, IntPtr info, int infoLength, out int returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr handle, IntPtr baseAddress, byte[] buffer, IntPtr size, out IntPtr bytesRead);

        // 当前进程位数决定 PEB 里的字段偏移：x64 下 PEB.ProcessParameters = 0x20，
        // RTL_USER_PROCESS_PARAMETERS.CommandLine = 0x70；x86 下分别是 0x10 和 0x40
        private static readonly bool Is64Bit = IntPtr.Size == 8;
        private static readonly int PebProcessParametersOffset = Is64Bit ? 0x20 : 0x10;
        private static readonly int ProcessParametersCommandLineOffset = Is64Bit ? 0x70 : 0x40;

        // 上次成功枚举进程表所用的缓冲区大小（字节），下次直接复用，省掉"缓冲区不够"的试探
        private static int lastSnapshotBufferSize;

        /// <summary>
        /// 进程是否存活：用同步句柄等 0 毫秒看是否已置信号，比 Process.GetProcessById
        /// 少一次内核对象包装，也避免了"进程刚退出"时的异常路径。
        /// </summary>
        public static bool IsAlive(int pid)
        {
            if (pid <= 0) return false;
            IntPtr h = OpenProcess(SyncObject, false, (uint)pid);
            if (h == IntPtr.Zero) return false;
            try
            {
                uint r = WaitForSingleObject(h, 0);
                return r == WaitTimeout;
            }
            finally
            {
                CloseHandle(h);
            }
        }

        /// <summary>
        /// 取进程可执行文件全路径；进程已退出或无权访问时返回 null。
        /// </summary>
        public static string TryGetImagePath(int pid)
        {
            if (pid <= 0) return null;
            IntPtr h = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                uint size = 1024;
                StringBuilder sb = new StringBuilder((int)size);
                if (!QueryFullProcessImageNameW(h, 0, sb, ref size)) return null;
                return sb.ToString();
            }
            finally
            {
                CloseHandle(h);
            }
        }

        /// <summary>
        /// 一次系统调用列出所有进程名（PID → 小写可执行文件名）。
        /// 首选 NtQuerySystemInformation(SystemProcessInformation)：一次内核调用返回整张表，
        /// 本机（近 500 个进程、装有安全软件）实测 1~3 毫秒；Toolhelp 快照要逐个进程回查询，
        /// 同样规模下约 50 毫秒，仅在 NtQuery 不可用时兜底。
        /// </summary>
        public static Dictionary<int, string> SnapshotProcessNames()
        {
            Dictionary<int, string> fast = TrySnapshotViaNtQuery();
            if (fast != null) return fast;
            return SnapshotProcessNamesViaToolhelp();
        }

        /// <summary>
        /// x64 下 SYSTEM_PROCESS_INFORMATION 的字段偏移：
        /// NextEntryOffset=0、ImageName(UNICODE_STRING)=56（Buffer 指针在 64）、UniqueProcessId=80。
        /// 只实现 x64（面板本身只发 x64 版本），其它位数返回 null 走 Toolhelp。
        /// </summary>
        private static Dictionary<int, string> TrySnapshotViaNtQuery()
        {
            if (!Is64Bit) return null;
            const int SystemProcessInformation = 5;
            const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
            Dictionary<int, string> map = new Dictionary<int, string>(512);
            // 缓冲区大小跨调用沿用：本机（近 500 进程）一次完整枚举约需 1.1 MB，
            // 每次重新试探大小会多花两三次系统调用，直接按上次成功的大小起步
            int size = Math.Max(lastSnapshotBufferSize, 1536 * 1024);
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                int returnLength;
                int status;
                while (true)
                {
                    status = NtQuerySystemInformation(SystemProcessInformation, buffer, size, out returnLength);
                    if (status == StatusInfoLengthMismatch)
                    {
                        // 缓冲区不够：按系统返回的需要长度重开（+64KB 余量）
                        size = Math.Max(size * 2, returnLength + 64 * 1024);
                        if (size > 32 * 1024 * 1024) return null;
                        Marshal.FreeHGlobal(buffer);
                        buffer = Marshal.AllocHGlobal(size);
                        continue;
                    }
                    if (status == 0)
                    {
                        lastSnapshotBufferSize = size;
                    }
                    break;
                }
                if (status != 0) return null;

                long offset = 0;
                while (true)
                {
                    IntPtr entry = new IntPtr(buffer.ToInt64() + offset);
                    int nextOffset = Marshal.ReadInt32(entry, 0);
                    IntPtr pidPtr = Marshal.ReadIntPtr(entry, 80);
                    int pid = pidPtr.ToInt32();

                    // UNICODE_STRING：Length(2) / MaxLength(2) / 4 字节对齐填充 / Buffer(8)
                    int nameLength = Marshal.ReadInt16(entry, 56) & 0xFFFF;
                    IntPtr nameBuffer = Marshal.ReadIntPtr(entry, 64);
                    if (pid > 0 && nameLength > 0 && nameLength <= 512 && nameBuffer != IntPtr.Zero)
                    {
                        string name = Marshal.PtrToStringUni(nameBuffer, nameLength / 2);
                        if (!string.IsNullOrEmpty(name)) map[pid] = name.ToLowerInvariant();
                    }

                    if (nextOffset <= 0) break;
                    offset += nextOffset;
                    if (offset > size - 128) break; // 防御：越界即停
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("NtQuerySystemInformation 枚举进程失败: " + ex.Message);
                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
            return map.Count > 0 ? map : null;
        }

        /// <summary>
        /// Toolhelp 快照兜底：逐个进程回查询，几百个进程约 50 毫秒。返回 PID → 小写文件名。
        /// </summary>
        private static Dictionary<int, string> SnapshotProcessNamesViaToolhelp()
        {
            Dictionary<int, string> map = new Dictionary<int, string>(512);
            IntPtr snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
            if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return map;
            try
            {
                ProcessEntry32W entry = new ProcessEntry32W();
                entry.dwSize = (uint)Marshal.SizeOf(typeof(ProcessEntry32W));
                if (!Process32FirstW(snapshot, ref entry)) return map;
                do
                {
                    if (entry.th32ProcessID != 0 && entry.szExeFile != null)
                    {
                        map[(int)entry.th32ProcessID] = entry.szExeFile.ToLowerInvariant();
                    }
                    entry.dwSize = (uint)Marshal.SizeOf(typeof(ProcessEntry32W));
                }
                while (Process32NextW(snapshot, ref entry));
            }
            finally
            {
                CloseHandle(snapshot);
            }
            return map;
        }

        /// <summary>
        /// 读目标进程的完整命令行（经 PEB）；读不到（权限不足 / 位数不一致 / 进程已退出）返回 null。
        /// 只匹配本面板自己的 python 进程，均与面板同用户同位数，正常情况都能读到。
        /// </summary>
        public static string TryGetCommandLine(int pid)
        {
            if (pid <= 0) return null;
            IntPtr h = OpenProcess(ProcessQueryInformation | ProcessVmRead, false, (uint)pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                ProcessBasicInformation pbi = new ProcessBasicInformation();
                int retLen;
                if (NtQueryInformationProcess(h, 0, ref pbi, Marshal.SizeOf(typeof(ProcessBasicInformation)), out retLen) != 0) return null;
                if (pbi.PebBaseAddress == IntPtr.Zero) return null;

                byte[] buf = new byte[IntPtr.Size];
                if (!ReadBytes(h, pbi.PebBaseAddress + PebProcessParametersOffset, buf, IntPtr.Size)) return null;
                IntPtr parameters = ReadPointer(buf);
                if (parameters == IntPtr.Zero) return null;

                byte[] us = new byte[16];
                if (!ReadBytes(h, parameters + ProcessParametersCommandLineOffset, us, 16)) return null;
                int length = BitConverter.ToUInt16(us, 0);
                IntPtr buffer = ReadPointer(us, 8);
                if (length <= 0 || length > 32767 * 2 || buffer == IntPtr.Zero) return null;

                byte[] text = new byte[length];
                if (!ReadBytes(h, buffer, text, length)) return null;
                return Encoding.Unicode.GetString(text);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("读取进程命令行失败: " + ex.Message);
                return null;
            }
            finally
            {
                CloseHandle(h);
            }
        }

        private static bool ReadBytes(IntPtr handle, IntPtr address, byte[] buffer, int count)
        {
            IntPtr read;
            return ReadProcessMemory(handle, address, buffer, new IntPtr(count), out read) && read.ToInt64() == count;
        }

        private static IntPtr ReadPointer(byte[] buffer)
        {
            return ReadPointer(buffer, 0);
        }

        private static IntPtr ReadPointer(byte[] buffer, int offset)
        {
            if (Is64Bit)
            {
                long v = BitConverter.ToInt64(buffer, offset);
                return new IntPtr(v);
            }
            int v32 = BitConverter.ToInt32(buffer, offset);
            return new IntPtr(v32);
        }
    }
}
