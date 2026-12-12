using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AIVideoFrameGeneration
{
    // Assign each child before its first instruction so descendants inherit the job.
    internal sealed class ProcessJob : IDisposable
    {
        private readonly SafeFileHandle handle;

        public ProcessJob()
        {
            handle = CreateJobObject(IntPtr.Zero, null);
            if (handle.IsInvalid) throw new Win32Exception();
            var limits = new ExtendedLimitInformation();
            limits.BasicLimitInformation.LimitFlags = 0x2000; // KILL_ON_JOB_CLOSE
            if (!SetInformationJobObject(handle, 9, ref limits, (uint)Marshal.SizeOf(limits)))
            {
                var error = new Win32Exception();
                handle.Dispose();
                throw error;
            }
        }

        public Process Start(string executable, string directory, params string[] arguments)
        {
            var command = new StringBuilder(Quote(executable));
            foreach (string argument in arguments) command.Append(' ').Append(Quote(argument));
            var startup = new StartupInformation();
            startup.Size = (uint)Marshal.SizeOf(startup);
            ProcessInformation child;
            const uint createSuspendedWithoutConsole = 0x08000004;
            if (!CreateProcess(executable, command, IntPtr.Zero, IntPtr.Zero, false,
                createSuspendedWithoutConsole, IntPtr.Zero, directory, ref startup, out child))
                throw new Win32Exception();

            Process process = null;
            try
            {
                if (!AssignProcessToJobObject(handle, child.Process)) throw new Win32Exception();
                process = Process.GetProcessById((int)child.ProcessId);
                // Retain a handle while the child is alive so ExitCode also works for short-lived tools.
                if (process.Handle == IntPtr.Zero) throw new InvalidOperationException("Could not retain the child process handle.");
                if (ResumeThread(child.Thread) == uint.MaxValue) throw new Win32Exception();
                return process;
            }
            catch
            {
                TerminateProcess(child.Process, 1);
                if (process != null) process.Dispose();
                throw;
            }
            finally
            {
                CloseHandle(child.Thread);
                CloseHandle(child.Process);
            }
        }

        private static string Quote(string argument)
        {
            var builder = new StringBuilder("\"");
            int slashes = 0;
            foreach (char character in argument)
            {
                if (character == '\\')
                {
                    slashes++;
                    continue;
                }
                builder.Append('\\', character == '"' ? slashes * 2 + 1 : slashes);
                slashes = 0;
                builder.Append(character);
            }
            return builder.Append('\\', slashes * 2).Append('"').ToString();
        }

        public void Dispose()
        {
            handle.Dispose();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimitInformation
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimitInformation
        {
            public BasicLimitInformation BasicLimitInformation;
            public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInformation
        {
            public uint Size;
            public string Reserved, Desktop, Title;
            public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
            public ushort ShowWindow, ReservedSize;
            public IntPtr ReservedPointer, StandardInput, StandardOutput, StandardError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr Process, Thread;
            public uint ProcessId, ThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass,
            ref ExtendedLimitInformation information, uint size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcess(string application, StringBuilder command, IntPtr security,
            IntPtr threadSecurity, bool inheritHandles, uint flags, IntPtr environment,
            string directory, ref StartupInformation startup, out ProcessInformation process);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(IntPtr process, uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
