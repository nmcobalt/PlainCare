using System.Runtime.InteropServices;

namespace PlainCare;

/// <summary>Thin Win32 wrappers. Read-only except SHEmptyRecycleBin and AskToClose.</summary>
internal static class Native
{
    // ---------- System memory (psapi / kernel32) ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public UIntPtr CommitTotal;        // pages
        public UIntPtr CommitLimit;        // pages
        public UIntPtr CommitPeak;         // pages
        public UIntPtr PhysicalTotal;      // pages
        public UIntPtr PhysicalAvailable;  // pages
        public UIntPtr SystemCache;        // pages
        public UIntPtr KernelTotal;        // pages
        public UIntPtr KernelPaged;        // pages
        public UIntPtr KernelNonpaged;     // pages
        public UIntPtr PageSize;           // bytes
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [DllImport("kernel32.dll", EntryPoint = "K32GetPerformanceInfo", SetLastError = true)]
    private static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION info, uint size);

    public readonly record struct PerfInfo(
        long CommitUsed, long CommitLimit, long PhysTotal, long PhysAvailable,
        long KernelPaged, long KernelNonpaged, int HandleCount, int ProcessCount);

    public static PerfInfo GetPerfInfo()
    {
        var size = (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>();
        if (!GetPerformanceInfo(out var pi, size))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        long page = (long)pi.PageSize.ToUInt64();
        long P(UIntPtr v) => (long)v.ToUInt64() * page;
        return new PerfInfo(P(pi.CommitTotal), P(pi.CommitLimit), P(pi.PhysicalTotal), P(pi.PhysicalAvailable),
            P(pi.KernelPaged), P(pi.KernelNonpaged), (int)pi.HandleCount, (int)pi.ProcessCount);
    }

    // ---------- Driver memory per pool tag ----------

    /// <summary>Nonpaged pool bytes per 4-character pool tag (Latin-1). Empty if Windows does not tell.</summary>
    public static Dictionary<string, long> GetNonPagedTags()
    {
        const int SystemPoolTagInformation = 22, RowSize = 40;   // 64-bit SYSTEM_POOLTAG
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        if (!Environment.Is64BitProcess) return result;
        int size = 1 << 20;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                int status = NtQuerySystemInformation(SystemPoolTagInformation, buf, size, out int needed);
                if (status == unchecked((int)0xC0000004)) { size = Math.Max(size * 2, needed + 65536); continue; }
                if (status != 0) return result;
                int count = Marshal.ReadInt32(buf);
                var tag = new byte[4];
                for (int i = 0; i < count; i++)
                {
                    var row = buf + 8 + i * RowSize;
                    Marshal.Copy(row, tag, 0, 4);
                    result[System.Text.Encoding.Latin1.GetString(tag)] = Marshal.ReadInt64(row, 32);   // NonPagedUsed
                }
                return result;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        return result;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, IntPtr info, int size, out int returned);

    // ---------- Process snapshot (parent ids without WMI) ----------

    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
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

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    public readonly record struct ProcEntry(int Pid, int ParentPid, string ExeName);

    /// <summary>All processes with their parent pid. ExeName includes ".exe".</summary>
    public static List<ProcEntry> SnapshotProcesses()
    {
        var list = new List<ProcEntry>(512);
        var snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == INVALID_HANDLE_VALUE) return list;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref e)) return list;
            do
            {
                list.Add(new ProcEntry((int)e.th32ProcessID, (int)e.th32ParentProcessID, e.szExeFile));
            } while (Process32NextW(snap, ref e));
        }
        finally { CloseHandle(snap); }
        return list;
    }

    // ---------- Shell (which explorer.exe owns the taskbar) ----------

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    /// <summary>Pid of the explorer.exe that runs the desktop/taskbar, or 0.</summary>
    public static int GetShellProcessId()
    {
        var h = GetShellWindow();
        if (h == IntPtr.Zero) return 0;
        GetWindowThreadProcessId(h, out var pid);
        return (int)pid;
    }

    // ---------- Normal app windows ----------

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint command);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, System.Text.StringBuilder name, int max);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessageW(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);

    public readonly record struct AppWindow(IntPtr Handle, int Pid);

    /// <summary>Visible, titled top-level windows. Console windows are left out: they belong to the terminal, not the program.</summary>
    public static List<AppWindow> GetAppWindows()
    {
        const uint GW_OWNER = 4;
        var list = new List<AppWindow>();
        EnumWindows((h, _) =>
        {
            // A dialog has a visible owner. An app window kept off the taskbar has a hidden one, and counts.
            var owner = GetWindow(h, GW_OWNER);
            if (IsWindowVisible(h) && (owner == IntPtr.Zero || !IsWindowVisible(owner)) && GetWindowTextLengthW(h) > 0)
            {
                var cls = new System.Text.StringBuilder(64);
                GetClassNameW(h, cls, cls.Capacity);
                if (cls.ToString() != "ConsoleWindowClass")
                {
                    GetWindowThreadProcessId(h, out var pid);
                    list.Add(new AppWindow(h, (int)pid));
                }
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>Same as pressing the window's X. The app may still ask the user to save.</summary>
    public static bool AskToClose(IntPtr window)
    {
        const uint WM_CLOSE = 0x0010;
        return PostMessageW(window, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    }

    // ---------- What a process is, and whether we may end it ----------

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, System.Text.StringBuilder path, ref int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationUserModelId(IntPtr process, ref int length, System.Text.StringBuilder? id);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationRestartSettings(IntPtr process, System.Text.StringBuilder? commandLine, ref int size, out int flags);

    /// <summary>Full exe path, or null if Windows does not tell.</summary>
    public static string? GetProcessPath(int pid) => WithProcess(pid, PROCESS_QUERY_LIMITED_INFORMATION, h =>
    {
        int size = 1024;
        var path = new System.Text.StringBuilder(size);
        return QueryFullProcessImageNameW(h, 0, path, ref size) ? path.ToString() : null;
    });

    /// <summary>The id a Microsoft Store (packaged) app is started with, or null for a normal exe.</summary>
    public static string? GetAppUserModelId(int pid) => WithProcess(pid, PROCESS_QUERY_LIMITED_INFORMATION, h =>
    {
        int length = 512;
        var id = new System.Text.StringBuilder(length);
        return GetApplicationUserModelId(h, ref length, id) == 0 && id.Length > 0 ? id.ToString() : null;
    });

    /// <summary>
    /// The arguments an app registered with Windows for its own restart (browsers use them to bring the tabs back), or null.
    /// </summary>
    public static string? GetRestartArguments(int pid) => WithProcess(pid, PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, h =>
    {
        int size = 2048;
        var args = new System.Text.StringBuilder(size);
        return GetApplicationRestartSettings(h, args, ref size, out _) == 0 && args.Length > 0 ? args.ToString() : null;
    });

    /// <summary>True if Windows would let us end this process. Asks for the right only; ends nothing.</summary>
    public static bool CanTerminate(int pid)
    {
        const uint PROCESS_TERMINATE = 0x0001;
        var h = OpenProcess(PROCESS_TERMINATE, false, pid);
        if (h == IntPtr.Zero) return Marshal.GetLastWin32Error() == 87; // ERROR_INVALID_PARAMETER: it has already ended
        CloseHandle(h);
        return true;
    }

    private static string? WithProcess(int pid, uint access, Func<IntPtr, string?> read)
    {
        var h = OpenProcess(access, false, pid);
        if (h == IntPtr.Zero) return null;
        try { return read(h); }
        finally { CloseHandle(h); }
    }

    // ---------- Exe icons ----------

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string file, int index, out IntPtr large, IntPtr small, uint count);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    /// <summary>The exe's own icon, or null. Safe to use on any thread.</summary>
    public static System.Windows.Media.ImageSource? GetExeIcon(string path)
    {
        if (ExtractIconExW(path, 0, out var icon, IntPtr.Zero, 1) == 0 || icon == IntPtr.Zero) return null;
        try
        {
            var image = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(icon,
                System.Windows.Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        finally { DestroyIcon(icon); }
    }

    // ---------- Listening TCP ports (iphlpapi) ----------

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int addressFamily,
        int tableClass, uint reserved);

    private const int AF_INET = 2, AF_INET6 = 23, TCP_TABLE_OWNER_PID_LISTENER = 3;

    /// <summary>A TCP socket in LISTEN state. Address is "127.0.0.1", "0.0.0.0", "::1", "::" and so on.</summary>
    public readonly record struct TcpListener(int Pid, int Port, string Address);

    /// <summary>Every listening TCP socket on this machine (IPv4 and IPv6) with its owning pid.</summary>
    public static List<TcpListener> GetTcpListeners()
    {
        var list = new List<TcpListener>();
        ReadTcpTable(AF_INET, list);
        ReadTcpTable(AF_INET6, list);
        return list;
    }

    private static void ReadTcpTable(int family, List<TcpListener> list)
    {
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TCP_TABLE_OWNER_PID_LISTENER, 0);
        for (int attempt = 0; attempt < 3 && size > 0; attempt++)
        {
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                uint rc = GetExtendedTcpTable(buf, ref size, false, family, TCP_TABLE_OWNER_PID_LISTENER, 0);
                if (rc == 122) continue; // ERROR_INSUFFICIENT_BUFFER: the table grew, size now holds the new need
                if (rc != 0) return;

                int count = Marshal.ReadInt32(buf);
                if (family == AF_INET)
                {
                    // MIB_TCPROW_OWNER_PID: state, localAddr, localPort, remoteAddr, remotePort, pid (6 x 4 bytes)
                    for (int i = 0; i < count; i++)
                    {
                        var row = buf + 4 + i * 24;
                        uint addr = (uint)Marshal.ReadInt32(row, 4);
                        int port = NetPort(Marshal.ReadInt32(row, 8));
                        int pid = Marshal.ReadInt32(row, 20);
                        var ip = new System.Net.IPAddress(addr);
                        list.Add(new TcpListener(pid, port, ip.ToString()));
                    }
                }
                else
                {
                    // MIB_TCP6ROW_OWNER_PID: localAddr[16], scope, localPort, remoteAddr[16], scope, remotePort, state, pid (56 bytes)
                    for (int i = 0; i < count; i++)
                    {
                        var row = buf + 4 + i * 56;
                        var bytes = new byte[16];
                        Marshal.Copy(row, bytes, 0, 16);
                        int port = NetPort(Marshal.ReadInt32(row, 20));
                        int pid = Marshal.ReadInt32(row, 52);
                        list.Add(new TcpListener(pid, port, new System.Net.IPAddress(bytes).ToString()));
                    }
                }
                return;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }

    private static int NetPort(int raw) => ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);

    // ---------- Another process's command line and current directory (read-only) ----------

    private const uint PROCESS_QUERY_INFORMATION = 0x0400, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, PROCESS_VM_READ = 0x0010;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, IntPtr info, int size, out int returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, IntPtr buffer, IntPtr size, out IntPtr read);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsWow64Process(IntPtr process, out bool wow64);

    /// <summary>Full command line of a process, or null if Windows does not let us read it.</summary>
    public static string? GetCommandLine(int pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            const int ProcessCommandLineInformation = 60;
            int size = 4096;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var buf = Marshal.AllocHGlobal(size);
                try
                {
                    int status = NtQueryInformationProcess(h, ProcessCommandLineInformation, buf, size, out int needed);
                    if (status == unchecked((int)0xC0000004) && needed > size) { size = needed; continue; }
                    if (status != 0) return null;
                    int len = Marshal.ReadInt16(buf) & 0xFFFF;                 // UNICODE_STRING.Length (bytes)
                    var text = Marshal.ReadIntPtr(buf, IntPtr.Size);           // UNICODE_STRING.Buffer
                    return len == 0 || text == IntPtr.Zero ? "" : Marshal.PtrToStringUni(text, len / 2);
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return null;
        }
        finally { CloseHandle(h); }
    }

    /// <summary>
    /// Current directory of a 64-bit process (read from its PEB), or null. Only a read: nothing is written.
    /// </summary>
    public static string? GetCurrentDirectory(int pid)
    {
        if (!Environment.Is64BitProcess) return null;
        var h = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            if (IsWow64Process(h, out bool wow) && wow) return null; // 32-bit target: different layout

            // PROCESS_BASIC_INFORMATION: ExitStatus, PebBaseAddress, ... (6 pointers)
            var pbi = Marshal.AllocHGlobal(6 * IntPtr.Size);
            IntPtr peb;
            try
            {
                if (NtQueryInformationProcess(h, 0, pbi, 6 * IntPtr.Size, out _) != 0) return null;
                peb = Marshal.ReadIntPtr(pbi, IntPtr.Size);
            }
            finally { Marshal.FreeHGlobal(pbi); }
            if (peb == IntPtr.Zero) return null;

            var parameters = ReadPointer(h, peb + 0x20);                 // PEB.ProcessParameters
            if (parameters == IntPtr.Zero) return null;

            // RTL_USER_PROCESS_PARAMETERS.CurrentDirectory.DosPath (UNICODE_STRING) at 0x38
            var us = Marshal.AllocHGlobal(16);
            try
            {
                if (!ReadProcessMemory(h, parameters + 0x38, us, 16, out _)) return null;
                int len = Marshal.ReadInt16(us) & 0xFFFF;
                var text = Marshal.ReadIntPtr(us, 8);
                if (len == 0 || len > 4096 || text == IntPtr.Zero) return null;
                var sbuf = Marshal.AllocHGlobal(len);
                try
                {
                    if (!ReadProcessMemory(h, text, sbuf, len, out _)) return null;
                    return Marshal.PtrToStringUni(sbuf, len / 2);
                }
                finally { Marshal.FreeHGlobal(sbuf); }
            }
            finally { Marshal.FreeHGlobal(us); }
        }
        catch
        {
            return null;
        }
        finally { CloseHandle(h); }
    }

    private static IntPtr ReadPointer(IntPtr process, IntPtr address)
    {
        var buf = Marshal.AllocHGlobal(IntPtr.Size);
        try
        {
            return ReadProcessMemory(process, address, buf, IntPtr.Size, out _) ? Marshal.ReadIntPtr(buf) : IntPtr.Zero;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    // ---------- Recycle Bin ----------

    // shellapi.h packs this to 8 on 64-bit: cbSize is followed by 4 bytes of padding (24 bytes total).
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? rootPath, ref SHQUERYRBINFO info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? rootPath, uint flags);

    private const uint SHERB_NOCONFIRMATION = 0x1, SHERB_NOPROGRESSUI = 0x2, SHERB_NOSOUND = 0x4;

    /// <summary>Size and item count of the Recycle Bin on all drives.</summary>
    public static (long Bytes, long Items) QueryRecycleBin()
    {
        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        int hr = SHQueryRecycleBinW(null, ref info);
        return hr == 0 ? (info.i64Size, info.i64NumItems) : (0, 0);
    }

    /// <summary>Empties the Recycle Bin on all drives. The app asks the user first.</summary>
    public static int EmptyRecycleBin() =>
        SHEmptyRecycleBinW(IntPtr.Zero, null, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND);
}
