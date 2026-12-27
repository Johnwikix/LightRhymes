using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using WinExSpectrumTest.Rendering;

// No text, paths, compiler options or include providers are accepted from IPC.
internal static unsafe class Program
{
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern void* MapViewOfFile(nint mapping, uint access, uint high, uint low, nuint size);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int UnmapViewOfFile(void* view);

    private static int Main(string[] args)
    {
        if (args.Length != 1 || !nint.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture,
            out var handle) || handle <= 0) return 1;
        void* view = MapViewOfFile(handle, 2, 0, 0, ShaderCompiler.DialectCapacity);
        if (view == null) return 2;
        try
        {
            var packet = new Span<byte>(view, ShaderCompiler.DialectCapacity);
            string source = ShaderCompiler.ReadDialectRequest(packet, out var stage);
            var target = ShaderCompiler.DialectTarget(stage);
            int count = Compile(source, target, packet[ShaderCompiler.DialectHeader..]);
            MemoryMarshal.Write(packet[20..], in count);
            return 0;
        }
        catch (InvalidDataException) { return 3; }
        catch (Exception) { return 4; }
        finally { UnmapViewOfFile(view); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxcBuffer
    {
        internal byte* Source;
        internal nuint Size;
        internal uint Encoding;
    }

    private static void Release(void** instance)
    {
        if (instance != null) ((delegate* unmanaged[Stdcall]<void**, uint>)(*(void***)instance)[2])(instance);
    }

    private static int Compile(string source, (string Entry, string Profile) shader, Span<byte> output)
    {
        // IDxcCompiler3 and IDxcResult ABI from the same DXC distribution
        // as Rendering/DxcAssets.targets. No subprocess or temporary files.
        nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "dxcompiler.dll"),
            typeof(Program).Assembly, DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
        void** compiler = null;
        void** result = null;
        void** blob = null;
        try
        {
            var create = (delegate* unmanaged[Stdcall]<Guid*, Guid*, void***, int>)
                NativeLibrary.GetExport(library, "DxcCreateInstance");
            Guid cls = new("73E22D93-E6CE-47F3-B5BF-F0664F39C1B0");
            Guid iid = new("228B4687-5A6A-4730-900C-9702B2203F54");
            Guid resultId = new("58346CDA-DDE7-4497-9461-6F87AF5E0659");
            if (create(&cls, &iid, &compiler) < 0 || compiler == null) throw new InvalidOperationException();
            byte[] data = Encoding.UTF8.GetBytes(source);
            fixed (byte* p = data)
            fixed (char* target = "-T", profile = shader.Profile, entry = "-E",
                ps = shader.Entry, lang = "-HV", version = "2021", optimize = "-O3", strict = "-Gis")
            {
                char** args = stackalloc char*[8] { target, profile, entry, ps, lang, version, optimize, strict };
                var input = new DxcBuffer { Source = p, Size = (nuint)data.Length, Encoding = 65001 };
                var compile = (delegate* unmanaged[Stdcall]<void**, DxcBuffer*, char**, uint, nint,
                    Guid*, void***, int>)(*(void***)compiler)[3];
                if (compile(compiler, &input, args, 8, 0, &resultId, &result) < 0 || result == null)
                    throw new InvalidOperationException();
            }
            int status;
            var methods = *(void***)result;
            if (((delegate* unmanaged[Stdcall]<void**, int*, int>)methods[3])(result, &status) < 0 || status < 0 ||
                ((delegate* unmanaged[Stdcall]<void**, void***, int>)methods[4])(result, &blob) < 0 || blob == null)
                throw new InvalidOperationException();
            var vtable = *(void***)blob;
            nuint size = ((delegate* unmanaged[Stdcall]<void**, nuint>)vtable[4])(blob);
            if (size is < 64 || size > (nuint)output.Length) throw new InvalidDataException();
            void* src = ((delegate* unmanaged[Stdcall]<void**, void*>)vtable[3])(blob);
            new ReadOnlySpan<byte>(src, (int)size).CopyTo(output);
            return (int)size;
        }
        finally
        {
            Release(blob);
            Release(result);
            Release(compiler);
            NativeLibrary.Free(library);
        }
    }
}
