using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SquadDash;

// Deliberately separate from the shared process runners: upgrades must fail closed.
internal static class WorkspaceUpgradeCommandNative
{
    private const uint JobQuery = 0x0004;
    private const uint JobTerminate = 0x0008;
    private const int ExtendedLimitInformation = 9;
    private const int BasicAccountingInformation = 1;

    internal static Guid GetBootIdentifier()
    {
        // SystemBootEnvironmentInformation is a kernel boot GUID, not wall-clock
        // boot time, uptime arithmetic, a PID, or an application-generated token.
        var status = NtQuerySystemInformation(90, out var information,
            (uint)Marshal.SizeOf<BootEnvironmentInformation>(), out var returned);
        if (status < 0 || returned < Marshal.SizeOf<BootEnvironmentInformation>() ||
            information.BootIdentifier == Guid.Empty)
            throw new InvalidOperationException(
                $"Cannot establish Windows kernel boot identity (NTSTATUS 0x{status:X8}); upgrade execution/recovery is blocked.");
        return information.BootIdentifier;
    }

    internal static SafeFileHandle CreateJob(string name)
    {
        var job = CreateJobObjectW(IntPtr.Zero, name);
        var error = Marshal.GetLastWin32Error();
        if (job.IsInvalid || error == 183)
        {
            job.Dispose();
            throw new Win32Exception(error, "Cannot create a unique upgrade containment job.");
        }

        var limits = new JobExtendedLimits();
        limits.BasicLimitInformation.LimitFlags = 0x00002000; // KILL_ON_JOB_CLOSE; no breakaway.
        if (!SetInformationJobObject(job, ExtendedLimitInformation, ref limits,
                (uint)Marshal.SizeOf<JobExtendedLimits>()))
        {
            error = Marshal.GetLastWin32Error();
            job.Dispose();
            throw new Win32Exception(error, "Cannot enforce upgrade child-tree containment.");
        }
        return job;
    }

    internal static SafeFileHandle? OpenJob(string name)
    {
        var job = OpenJobObjectW(JobQuery | JobTerminate, false, name);
        if (!job.IsInvalid)
            return job;
        var error = Marshal.GetLastWin32Error();
        job.Dispose();
        // The object name can disappear with the last handle while associated
        // processes remain alive. ERROR_FILE_NOT_FOUND is NOT a stopped receipt.
        if (error == 2)
            return null;
        throw new Win32Exception(error, "Cannot inspect the previous upgrade containment job.");
    }

    internal static uint ActiveProcesses(SafeFileHandle job)
    {
        Check(QueryInformationJobObject(job, BasicAccountingInformation, out var accounting,
            (uint)Marshal.SizeOf<JobAccounting>(), IntPtr.Zero), "Cannot inspect upgrade child processes.");
        return accounting.ActiveProcesses;
    }

    internal static void StopAndWait(SafeFileHandle job, TimeSpan timeout)
    {
        // An opened recovery handle delays kill-on-close, so explicitly terminate the job.
        Check(TerminateJobObject(job, 1), "Cannot stop the upgrade child tree.");
        var elapsed = Stopwatch.StartNew();
        while (ActiveProcesses(job) != 0)
        {
            if (elapsed.Elapsed >= timeout)
                throw new TimeoutException("Upgrade child tree has not stopped; recovery is blocked.");
            Thread.Sleep(10);
        }
    }

    internal sealed class OutputPipe : IDisposable
    {
        internal NamedPipeServerStream Reader { get; }
        internal SafeFileHandle WriteHandle { get; }

        internal OutputPipe()
        {
            var name = "SquadDash.Upgrade.Output." + Guid.NewGuid().ToString("N");
            Reader = new NamedPipeServerStream(name, PipeDirection.In, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                4096, 4096);
            var security = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                InheritHandle = true
            };
            WriteHandle = CreateFileW(@"\\.\pipe\" + name, 0x40000000, 0, ref security, 3, 0, IntPtr.Zero);
            if (WriteHandle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                Dispose();
                throw new Win32Exception(error, "Cannot redirect upgrade output.");
            }
            try
            {
                // The client is already connected, so this cannot await a future client.
                Reader.WaitForConnection();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Reader.Dispose();
            WriteHandle.Dispose();
        }
    }

    internal sealed class Child : IDisposable
    {
        private readonly SafeFileHandle _process;
        private readonly SafeFileHandle _thread;
        internal uint ProcessId { get; }

        internal Child(ProcessInformation info)
        {
            _process = new SafeFileHandle(info.Process, true);
            _thread = new SafeFileHandle(info.Thread, true);
            ProcessId = info.ProcessId;
        }

        internal void Resume()
        {
            if (ResumeThread(_thread) == uint.MaxValue)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot resume the contained upgrade.");
        }

        internal bool HasExited
        {
            get
            {
                var result = WaitForSingleObject(_process, 0);
                if (result == uint.MaxValue)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot wait for the upgrade.");
                return result == 0;
            }
        }

        internal int ExitCode
        {
            get
            {
                Check(GetExitCodeProcess(_process, out var code), "Cannot read the upgrade exit code.");
                return unchecked((int)code);
            }
        }

        public void Dispose()
        {
            _thread.Dispose();
            _process.Dispose();
        }
    }

    internal static Child StartSuspended(
        ProcessStartInfo startInfo, SafeFileHandle job, OutputPipe stdout, OutputPipe stderr)
    {
        var security = new SecurityAttributes
        {
            Length = Marshal.SizeOf<SecurityAttributes>(),
            InheritHandle = true
        };
        using var stdin = CreateFileW("NUL", 0x80000000, 3, ref security, 3, 0, IntPtr.Zero);
        Check(!stdin.IsInvalid, "Cannot prepare upgrade stdin.");
        using var attributes = new ProcessAttributes(
            [stdin.DangerousGetHandle(), stdout.WriteHandle.DangerousGetHandle(),
                stderr.WriteHandle.DangerousGetHandle()], job.DangerousGetHandle());
        var startup = new StartupInfoEx
        {
            StartupInfo = new StartupInfo
            {
                Size = Marshal.SizeOf<StartupInfoEx>(),
                Flags = 0x00000100, // STARTF_USESTDHANDLES
                StandardInput = stdin.DangerousGetHandle(),
                StandardOutput = stdout.WriteHandle.DangerousGetHandle(),
                StandardError = stderr.WriteHandle.DangerousGetHandle()
            },
            AttributeList = attributes.Pointer
        };
        var commandLine = new StringBuilder(QuoteArgument(startInfo.FileName));
        foreach (var argument in startInfo.ArgumentList)
            commandLine.Append(' ').Append(QuoteArgument(argument));
        var environment = string.Join('\0', startInfo.Environment
            .Where(pair => pair.Value is not null)
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => $"{pair.Key}={pair.Value}")) + "\0\0";
        var environmentPointer = Marshal.StringToHGlobalUni(environment);
        try
        {
            // JOB_LIST assigns containment atomically in CreateProcess, including the suspended
            // interval. A crash between CreateProcess and AssignProcessToJobObject is not safe.
            Check(CreateProcessW(startInfo.FileName, commandLine, IntPtr.Zero, IntPtr.Zero, true,
                0x00000004 | 0x00000400 | 0x00080000 | 0x08000000,
                environmentPointer, startInfo.WorkingDirectory, ref startup, out var info),
                "Cannot start the upgrade inside its job (Windows 10+ job-list support is required).");
            GC.KeepAlive(job);
            return new Child(info);
        }
        finally
        {
            Marshal.FreeHGlobal(environmentPointer);
        }
    }

    internal static string QuoteArgument(string value)
    {
        if (value.Contains('\0'))
            throw new ArgumentException("Process arguments cannot contain NUL.", nameof(value));
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var ch in value)
        {
            if (ch == '\\')
            {
                slashes++;
                continue;
            }
            result.Append('\\', ch == '"' ? slashes * 2 + 1 : slashes);
            result.Append(ch);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    private sealed class ProcessAttributes : IDisposable
    {
        internal IntPtr Pointer { get; private set; }
        private IntPtr _handles;
        private IntPtr _job;
        private bool _initialized;

        internal ProcessAttributes(IntPtr[] handles, IntPtr job)
        {
            nuint size = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
            Pointer = Marshal.AllocHGlobal(checked((nint)size));
            try
            {
                Check(InitializeProcThreadAttributeList(Pointer, 2, 0, ref size),
                    "Cannot initialize upgrade process attributes.");
                _initialized = true;
                _handles = Marshal.AllocHGlobal(IntPtr.Size * handles.Length);
                Marshal.Copy(handles, 0, _handles, handles.Length);
                _job = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(_job, job);
                Check(UpdateProcThreadAttribute(Pointer, 0, (nuint)0x00020002, _handles,
                    (nuint)(IntPtr.Size * handles.Length), IntPtr.Zero, IntPtr.Zero),
                    "Cannot restrict inherited upgrade handles.");
                Check(UpdateProcThreadAttribute(Pointer, 0, (nuint)0x0002000D, _job,
                    (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero),
                    "Atomic upgrade job assignment is not supported; execution is blocked.");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (_initialized)
                DeleteProcThreadAttributeList(Pointer);
            Marshal.FreeHGlobal(Pointer);
            Marshal.FreeHGlobal(_handles);
            Marshal.FreeHGlobal(_job);
            Pointer = IntPtr.Zero;
            _handles = IntPtr.Zero;
            _job = IntPtr.Zero;
            _initialized = false;
        }
    }

    private static void Check(bool succeeded, string message)
    {
        if (!succeeded)
            throw new Win32Exception(Marshal.GetLastWin32Error(), message);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BootEnvironmentInformation
    {
        internal Guid BootIdentifier;
        internal uint FirmwareType;
        internal ulong BootFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Length;
        internal IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] internal bool InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobBasicLimits
    {
        internal long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        internal uint LimitFlags;
        internal nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        internal uint ActiveProcessLimit;
        internal nuint Affinity;
        internal uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobExtendedLimits
    {
        internal JobBasicLimits BasicLimitInformation;
        internal ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        internal ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        internal nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobAccounting
    {
        internal long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        internal uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        internal int Size;
        internal IntPtr Reserved, Desktop, Title;
        internal uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        internal ushort ShowWindow, ReservedSize;
        internal IntPtr ReservedBytes, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        internal StartupInfo StartupInfo;
        internal IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessInformation
    {
        internal IntPtr Process, Thread;
        internal uint ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string name);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQuerySystemInformation(int informationClass,
        out BootEnvironmentInformation information, uint length, out uint returnedLength);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle OpenJobObjectW(uint access, bool inherit, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass,
        ref JobExtendedLimits information, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass,
        out JobAccounting information, uint length, IntPtr returnLength);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share,
        ref SecurityAttributes attributes, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute,
        IntPtr value, nuint size, IntPtr previous, IntPtr returnSize);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool CreateProcessW(string applicationName, StringBuilder commandLine,
        IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint creationFlags,
        IntPtr environment, string currentDirectory, ref StartupInfoEx startup, out ProcessInformation information);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint exitCode);
}
