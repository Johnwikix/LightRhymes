using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using WinExSpectrumTest.Rendering;

namespace WinExSpectrumTest.Service;

internal static partial class WallpaperDialectCompiler
{
    private static unsafe class Native
    {
        // The application and the AOT child are both x64. Attribute values
        // and structure layouts come from the Windows SDK winbase/winnt.h.
        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes
        {
            internal uint Size;
            internal nint Descriptor;
            internal int Inherit;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MandatoryLabel
        {
            internal byte* Sid;
            internal uint Attributes;
        }

        [StructLayout(LayoutKind.Explicit, Size = 144)]
        private struct ExtendedJobLimits
        {
            [FieldOffset(0)] internal long ProcessTime;
            [FieldOffset(16)] internal uint Flags;
            [FieldOffset(40)] internal uint ActiveProcesses;
            [FieldOffset(112)] internal nuint ProcessMemory;
        }

        [StructLayout(LayoutKind.Explicit, Size = 112)]
        private struct ExtendedStartup
        {
            [FieldOffset(0)] internal uint Size;
            [FieldOffset(104)] internal void* Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInfo
        {
            internal nint Process, Thread;
            internal uint ProcessId, ThreadId;
        }

        private const string Kernel = "kernel32.dll", Security = "advapi32.dll";
        [DllImport(Kernel, SetLastError = true, ExactSpelling = true)]
        private static extern nint CreateFileMappingW(nint file, SecurityAttributes* security,
            uint protect, uint high, uint low, nint name);
        [DllImport(Kernel, SetLastError = true)]
        private static extern void* MapViewOfFile(SafeFileHandle file, uint access, uint high, uint low, nuint bytes);
        [DllImport(Kernel)]
        internal static extern int UnmapViewOfFile(void* address);
        [DllImport(Kernel, SetLastError = true, ExactSpelling = true)]
        private static extern nint CreateJobObjectW(nint security, nint name);
        [DllImport(Kernel, SetLastError = true)]
        private static extern int SetInformationJobObject(SafeFileHandle job, int kind, ExtendedJobLimits* limits, uint size);
        [DllImport(Security, SetLastError = true)]
        private static extern int OpenProcessToken(nint process, uint desiredAccess, out nint token);
        [DllImport(Security, SetLastError = true)]
        private static extern int CreateRestrictedToken(SafeFileHandle original, uint flags, uint disabledCount,
            nint disabled, uint privilegeCount, nint privileges, uint restrictedCount, nint restricted, out nint token);
        [DllImport(Security, SetLastError = true)]
        private static extern int SetTokenInformation(SafeFileHandle token, int kind, MandatoryLabel* label, uint size);
        [DllImport(Kernel, SetLastError = true)]
        private static extern int InitializeProcThreadAttributeList(void* list, int count, int flags, nuint* bytes);
        [DllImport(Kernel, SetLastError = true)]
        private static extern int UpdateProcThreadAttribute(void* list, uint flags, nuint key, void* value, nuint bytes,
            nint previous, nint previousSize);
        [DllImport(Kernel)]
        private static extern void DeleteProcThreadAttributeList(void* list);
        [DllImport(Security, SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int CreateProcessAsUserW(SafeFileHandle token, string exe, char* command,
            nint processAttributes, nint threadAttributes, int inherit, uint flags, char* environment,
            string directory, ExtendedStartup* startup, ProcessInfo* process);
        [DllImport(Kernel, SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeFileHandle process, uint timeout);
        [DllImport(Kernel, SetLastError = true)]
        private static extern int GetExitCodeProcess(SafeFileHandle process, out uint result);

        private static void Require(int success)
        {
            if (success == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        private static SafeFileHandle Own(nint value)
        {
            if (value == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            return new(value, ownsHandle: true);
        }

        internal static SafeFileHandle Section()
        {
            var attributes = new SecurityAttributes { Size = (uint)sizeof(SecurityAttributes), Inherit = 1 };
            return Own(CreateFileMappingW(-1, &attributes, 4, 0, ShaderCompiler.DialectCapacity, 0));
        }

        internal static void* Map(SafeFileHandle mapping)
        {
            void* address = MapViewOfFile(mapping, 2, 0, 0, ShaderCompiler.DialectCapacity);
            if (address == null) throw new Win32Exception(Marshal.GetLastPInvokeError());
            return address;
        }

        private static SafeFileHandle RestrictedToken()
        {
            Require(OpenProcessToken(-1, 0x8B, out nint raw)); // query, duplicate, assign primary, adjust default
            using var current = Own(raw);
            Require(CreateRestrictedToken(current, 1, 0, 0, 0, 0, 0, 0, out nint reduced)); // DISABLE_MAX_PRIVILEGE
            var token = Own(reduced);
            try
            {
                byte* low = stackalloc byte[12] { 1, 1, 0, 0, 0, 0, 0, 16, 0, 16, 0, 0 }; // S-1-16-4096
                var label = new MandatoryLabel { Sid = low, Attributes = 0x20 };
                Require(SetTokenInformation(token, 25, &label, (uint)sizeof(MandatoryLabel) + 12));
                return token;
            }
            catch { token.Dispose(); throw; }
        }

        internal static void Run(string directory, string executable, SafeFileHandle section, CancellationToken cancel)
        {
            if (IntPtr.Size != 8) throw new NotSupportedException();
            using var token = RestrictedToken();
            using var job = Own(CreateJobObjectW(0, 0));
            var limits = new ExtendedJobLimits
            {
                Flags = 0x2000 | 0x100 | 8 | 2, // KILL_ON_JOB_CLOSE | PROCESS_MEMORY | ACTIVE_PROCESS | PROCESS_TIME
                ActiveProcesses = 1,
                ProcessMemory = 192 * 1024 * 1024,
                ProcessTime = 3 * TimeSpan.TicksPerSecond
            };
            Require(SetInformationJobObject(job, 9, &limits, (uint)sizeof(ExtendedJobLimits)));
            using var process = Start(directory, executable, token, job, section);
            var start = Stopwatch.GetTimestamp();
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                uint result = WaitForSingleObject(process, 25);
                if (result == 0) break;
                if (result != 258) throw new Win32Exception(Marshal.GetLastPInvokeError());
                if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(5)) throw new TimeoutException();
            }
            Require(GetExitCodeProcess(process, out uint code));
            if (code != 0) throw new NotSupportedException($"Isolated compiler exited with code {code:X8}.");
            cancel.ThrowIfCancellationRequested();
        }

        private static SafeFileHandle Start(string directory, string executable, SafeFileHandle token,
            SafeFileHandle job, SafeFileHandle section)
        {
            nuint size = 0;
            InitializeProcThreadAttributeList(null, 2, 0, &size);
            if (size is 0 or > 4096) throw new NotSupportedException();
            byte* list = stackalloc byte[(int)size];
            Require(InitializeProcThreadAttributeList(list, 2, 0, &size));
            try
            {
                // Both the single inherited handle and job are committed at process
                // creation. Never retry without isolation if a parent job disallows it.
                nint handle = section.DangerousGetHandle(), jobHandle = job.DangerousGetHandle();
                Require(UpdateProcThreadAttribute(list, 0, 0x20002, &handle, 8, 0, 0)); // HANDLE_LIST
                Require(UpdateProcThreadAttribute(list, 0, 0x2000D, &jobHandle, 8, 0, 0)); // JOB_LIST
                var startup = new ExtendedStartup { Size = (uint)sizeof(ExtendedStartup), Attributes = list };
                ProcessInfo info;
                const uint flags = 0x08000000 | 0x00080000 | 0x400; // NO_WINDOW | EXTENDED_STARTUPINFO | UNICODE_ENVIRONMENT
                var command = ("WallpaperShaderWorker.exe " + handle.ToString(CultureInfo.InvariantCulture) + "\0").ToCharArray();
                string system = Environment.SystemDirectory;
                string environment = "PATH=" + system + "\0SystemRoot=" + System.IO.Path.GetDirectoryName(system) + "\0\0";
                fixed (char* line = command, block = environment)
                    Require(CreateProcessAsUserW(token, executable, line, 0, 0, 1, flags, block, directory, &startup, &info));
                using var thread = Own(info.Thread);
                return Own(info.Process);
            }
            finally
            {
                DeleteProcThreadAttributeList(list);
                GC.KeepAlive(section);
                GC.KeepAlive(job);
            }
        }
    }
}
