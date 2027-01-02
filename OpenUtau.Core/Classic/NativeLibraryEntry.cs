using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace OpenUtau.Classic;

/// <summary>原生 UTAU 工具的 UTF-8 命令行接口。扫描时只读文件头，不加载或执行代码。</summary>
internal static class NativeLibraryEntry
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ToolMain(int argc, IntPtr argv);

    private const string ResamplerRun = "ou_resampler_run";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ResamplerAbi();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate int ResamplerRunV1(byte* command, byte* error, int capacity);

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new();

    /// <summary>区分共享库、普通可执行文件和带解释器的 PIE，避免把后两者传给 dlopen。</summary>
    internal static bool IsElfExecutable(FileStream stream, Architecture target)
    {
        Span<byte> header = stackalloc byte[64];
        stream.Position = 0;
        stream.ReadExactly(header);
        bool wide = header[4] == 2;
        int machine = BinaryPrimitives.ReadUInt16LittleEndian(header[18..]);
        Architecture? arch = machine switch
        {
            3 => Architecture.X86,
            40 => Architecture.Arm,
            62 => Architecture.X64,
            183 => Architecture.Arm64,
            _ => null,
        };
        if (!header.StartsWith("\u007fELF"u8) || header[5] != 1 || header[6] != 1 || header[4] is not (1 or 2)
            || arch != target || wide != (target is Architecture.X64 or Architecture.Arm64))
        {
            throw new BadImageFormatException($"{Path.GetFileName(stream.Name)}: expected {target} ELF, got {arch?.ToString() ?? $"machine {machine}"}.");
        }
        int type = BinaryPrimitives.ReadUInt16LittleEndian(header[16..]);
        if (type == 2) return true;
        if (type != 3) throw new BadImageFormatException("Expected an ELF shared object (.so).");
        long offset = wide ? BinaryPrimitives.ReadInt64LittleEndian(header[32..]) : BinaryPrimitives.ReadUInt32LittleEndian(header[28..]);
        int size = BinaryPrimitives.ReadUInt16LittleEndian(header[(wide ? 54 : 42)..]);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(header[(wide ? 56 : 44)..]);
        if (count == 0 || size != (wide ? 56 : 32) || offset < 0 || offset > stream.Length - (long)count * size)
        {
            throw new BadImageFormatException("Invalid ELF program headers.");
        }
        bool dynamic = false;
        for (int i = 0; i < count; i++)
        {
            stream.Position = offset + i * size;
            stream.ReadExactly(header[..4]);
            int segment = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (segment == 3) return true; // PT_INTERP
            if (segment == 2) dynamic = true; // PT_DYNAMIC
        }
        if (!dynamic) throw new BadImageFormatException("Missing ELF dynamic segment.");
        return false;
    }

    private static (string Symbol, IntPtr Entry) Resolve(IntPtr handle, string role)
    {
        string[] symbols = [$"nextutau_{role}_main", $"utau_{role}_main", $"{role}_main"];
        foreach (string symbol in symbols)
            if (NativeLibrary.TryGetExport(handle, symbol, out IntPtr entry)) return (symbol, entry);

        // v1 接口不是 argc/argv，必须在确认角色与版本后按独立签名调用。
        if (OperatingSystem.IsWindows() && role == "resampler" && NativeLibrary.TryGetExport(handle, ResamplerRun, out IntPtr run))
        {
            if (!NativeLibrary.TryGetExport(handle, "ou_resampler_abi", out IntPtr abi))
                throw new EntryPointNotFoundException("Missing ou_resampler_abi for ou_resampler_run.");
            int version = Marshal.GetDelegateForFunctionPointer<ResamplerAbi>(abi)();
            if (version != 1) throw new NotSupportedException($"Unsupported ou_resampler_abi version {version}; expected 1.");
            return (ResamplerRun, run);
        }
        if (NativeLibrary.TryGetExport(handle, "main", out IntPtr main)) return ("main", main);
        string extra = OperatingSystem.IsWindows() && role == "resampler" ? $" / {ResamplerRun} (v1)" : string.Empty;
        throw new EntryPointNotFoundException($"Expected {string.Join(" / ", symbols)} / main{extra}.");
    }

    /// <summary>按库串行调用，避免旧式命令行引擎的全局状态在多线程渲染时互相干扰。</summary>
    internal static void Invoke(string path, string role, string[] args, CancellationToken token)
    {
        SemaphoreSlim gate = Gates.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));
        gate.Wait(token);
        try
        {
            IntPtr handle = NativeLibrary.Load(path);
            try
            {
                token.ThrowIfCancellationRequested();
                var (symbol, entry) = Resolve(handle, role);
                token.ThrowIfCancellationRequested();
                string error = string.Empty;
                int result = symbol == ResamplerRun
                    ? CallResampler(entry, args, out error)
                    : Call(Marshal.GetDelegateForFunctionPointer<ToolMain>(entry), [path, .. args]);
                token.ThrowIfCancellationRequested();
                if (result != 0)
                    throw new InvalidOperationException($"{Path.GetFileName(path)}: {symbol} returned {result}. {error}".TrimEnd());
            }
            finally
            {
                NativeLibrary.Free(handle);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    // v1 自行补入程序名；逐项加引号保留空 flags 和带空格的路径，不经 shell。
    private static unsafe int CallResampler(IntPtr entry, string[] args, out string error)
    {
        foreach (string arg in args)
            if (arg.AsSpan().ContainsAny("\"\0\r\n"))
                throw new InvalidDataException("Invalid quote, newline or NUL in resampler argument.");
        byte[] command = Encoding.UTF8.GetBytes("\"" + string.Join("\" \"", args) + "\"\0");
        Span<byte> message = stackalloc byte[1024];
        message.Clear();
        int result;
        fixed (byte* input = command, output = message)
            result = Marshal.GetDelegateForFunctionPointer<ResamplerRunV1>(entry)(input, output, message.Length);
        message[^1] = 0;
        error = result == 0 ? string.Empty : Encoding.UTF8.GetString(message[..message.IndexOf((byte)0)]);
        return result;
    }

    // argv[argc] 必须为空。独立保存原始指针，兼容会重排 argv 的参数解析器。
    private static int Call(ToolMain main, string[] args)
    {
        IntPtr[] strings = new IntPtr[args.Length + 1];
        IntPtr argv = Marshal.AllocHGlobal(strings.Length * IntPtr.Size);
        try
        {
            for (int i = 0; i < args.Length; i++) strings[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            Marshal.Copy(strings, 0, argv, strings.Length);
            return main(args.Length, argv);
        }
        finally
        {
            foreach (IntPtr ptr in strings) Marshal.FreeCoTaskMem(ptr);
            Marshal.FreeHGlobal(argv);
        }
    }
}
