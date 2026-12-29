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
    internal static unsafe class Native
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
        [DllImport(Kernel, SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int CreateProcessW(string exe, char* command,
            nint processAttributes, nint threadAttributes, int inherit, uint flags, char* environment,
            string directory, ExtendedStartup* startup, ProcessInfo* process);
        [DllImport(Kernel, SetLastError = true)]
        internal static extern uint WaitForSingleObject(SafeFileHandle process, uint timeout);
        [DllImport(Kernel, SetLastError = true)]
        internal static extern int GetExitCodeProcess(SafeFileHandle process, out uint result);
        [DllImport(Kernel, SetLastError = true, ExactSpelling = true)]
        private static extern nint CreateEventW(SecurityAttributes* security, int manual, int initial, nint name);
        [DllImport(Kernel, SetLastError = true)]
        internal static extern int SetEvent(SafeFileHandle signal);

        private static void Require(int success)
        {
            if (success == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        private static SafeFileHandle Own(nint value)
        {
            if (value == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            return new(value, ownsHandle: true);
        }

        internal static SafeFileHandle Signal()
        {
            var attributes = new SecurityAttributes { Size = (uint)sizeof(SecurityAttributes), Inherit = 1 };
            return Own(CreateEventW(&attributes, 0, 0, 0));
        }

        internal static SafeFileHandle Section(uint capacity = ShaderCompiler.DialectCapacity)
        {
            var attributes = new SecurityAttributes { Size = (uint)sizeof(SecurityAttributes), Inherit = 1 };
            return Own(CreateFileMappingW(-1, &attributes, 4, 0, capacity, 0));
        }

        internal static void* Map(SafeFileHandle mapping, nuint capacity = ShaderCompiler.DialectCapacity)
        {
            void* address = MapViewOfFile(mapping, 2, 0, 0, capacity);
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

        // A resident interpreter has a per-dispatch interrupt and wall deadline.
        // The one-shot compiler also gets a total process CPU budget.
        internal static SafeFileHandle Job(bool resident)
        {
            if (IntPtr.Size != 8) throw new NotSupportedException();
            var job = Own(CreateJobObjectW(0, 0));
            var limits = new ExtendedJobLimits
            {
                Flags = 0x2000 | 0x100 | 8 | (resident ? 0u : 2u),
                ActiveProcesses = 1,
                ProcessMemory = 192 * 1024 * 1024,
                ProcessTime = resident ? 0 : 3 * TimeSpan.TicksPerSecond
            };
            try
            {
                Require(SetInformationJobObject(job, 9, &limits, (uint)sizeof(ExtendedJobLimits)));
                return job;
            }
            catch { job.Dispose(); throw; }
        }

        internal static void Run(string directory, string executable, SafeFileHandle section, CancellationToken cancel)
        {
            using var token = RestrictedToken();
            using var job = Job(resident: false);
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

        [DllImport("userenv.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int CreateAppContainerProfile(string name, string displayName, string description,
            nint capabilities, uint count, out nint sid);
        [DllImport("userenv.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int DeleteAppContainerProfile(string name);
        [DllImport(Security)]
        private static extern nint FreeSid(nint sid);

        internal sealed class Container : IDisposable
        {
            private readonly string _name = "Spectrum.Scene." + Guid.NewGuid().ToString("N");
            private nint _sid;
            internal nint Sid => _sid;

            internal Container()
            {
                int hr = CreateAppContainerProfile(_name, "SceneScript", "SceneScript", 0, 0, out _sid);
                if (hr != 0) throw new Win32Exception(hr);
            }

            public void Dispose()
            {
                nint sid = Interlocked.Exchange(ref _sid, 0);
                if (sid == 0) return;
                FreeSid(sid);
                int hr = DeleteAppContainerProfile(_name);
                // A pending process-token release can outlive the final wait by
                // a short interval. Retry transient sharing and busy errors only.
                for (int retry = 0; retry < 3 && hr is unchecked((int)0x80070020) or unchecked((int)0x800700AA); retry++)
                {
                    Thread.Sleep(25 << retry);
                    hr = DeleteAppContainerProfile(_name);
                }
                if (hr != 0) throw new Win32Exception(hr);
            }
        }

        internal static SafeFileHandle StartInterpreter(Container container, string directory, string executable,
            SafeFileHandle job, SafeFileHandle section, SafeFileHandle request, SafeFileHandle response)
        {
            return Start(directory, executable, null, job, section, request, response, container.Sid);
        }

        internal static SafeFileHandle StartFont(Container container, string directory, string executable,
            SafeFileHandle job, SafeFileHandle section) =>
            Start(directory, executable, null, job, section, sid: container.Sid);

        private static SafeFileHandle Start(string directory, string executable, SafeFileHandle? token,
            SafeFileHandle job, SafeFileHandle section, SafeFileHandle? request = null, SafeFileHandle? response = null, nint sid = 0)
        {
            bool interpreter = request != null && response != null;
            bool isolated = sid != 0;
            if (!isolated && token == null) throw new NotSupportedException("Missing worker isolation.");
            int attributeCount = isolated ? 4 : 2;
            nuint size = 0;
            InitializeProcThreadAttributeList(null, attributeCount, 0, &size);
            if (size is 0 or > 4096) throw new NotSupportedException();
            byte* list = stackalloc byte[(int)size];
            Require(InitializeProcThreadAttributeList(list, attributeCount, 0, &size));
            try
            {
                // Both the inherited handle list and job are committed at process
                // creation. Never retry without isolation if a parent job disallows it.
                nint handle = section.DangerousGetHandle(), jobHandle = job.DangerousGetHandle();
                nint* handles = stackalloc nint[3] { handle, request?.DangerousGetHandle() ?? 0, response?.DangerousGetHandle() ?? 0 };
                Require(UpdateProcThreadAttribute(list, 0, 0x20002, handles, interpreter ? 24u : 8u, 0, 0)); // HANDLE_LIST
                Require(UpdateProcThreadAttribute(list, 0, 0x2000D, &jobHandle, 8, 0, 0)); // JOB_LIST
                if (isolated)
                {
                    nint* capabilities = stackalloc nint[3] { sid, 0, 0 };
                    Require(UpdateProcThreadAttribute(list, 0, 0x20009, capabilities, 24, 0, 0));
                    ulong mitigation = (1UL << 36) | (1UL << 28); // prohibit dynamic code and Win32k
                    Require(UpdateProcThreadAttribute(list, 0, 0x20007, &mitigation, 8, 0, 0));
                }
                var startup = new ExtendedStartup { Size = (uint)sizeof(ExtendedStartup), Attributes = list };
                ProcessInfo info;
                const uint flags = 0x08000000 | 0x00080000 | 0x400; // NO_WINDOW | EXTENDED_STARTUPINFO | UNICODE_ENVIRONMENT
                var command = (interpreter
                    ? FormattableString.Invariant($"WallpaperSceneWorker.exe {handle} {handles[1]} {handles[2]}\0")
                    : (isolated ? "WallpaperFontWorker.exe " : "WallpaperShaderWorker.exe ") +
                        handle.ToString(CultureInfo.InvariantCulture) + "\0").ToCharArray();
                string system = Environment.SystemDirectory;
                string environment = "PATH=" + system + "\0SystemRoot=" + System.IO.Path.GetDirectoryName(system) + "\0\0";
                if (isolated)
                    environment = "LOCALAPPDATA=" + Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                        + "\0TEMP=" + system + "\0TMP=" + system + "\0" + environment;
                fixed (char* line = command, block = environment)
                    Require(isolated
                        ? CreateProcessW(executable, line, 0, 0, 1, flags, block, system, &startup, &info)
                        : CreateProcessAsUserW(token!, executable, line, 0, 0, 1, flags, block, directory, &startup, &info));
                using var thread = Own(info.Thread);
                return Own(info.Process);
            }
            finally
            {
                DeleteProcThreadAttributeList(list);
                GC.KeepAlive(section);
                GC.KeepAlive(request);
                GC.KeepAlive(response);
                GC.KeepAlive(job);
            }
        }
    }
}
