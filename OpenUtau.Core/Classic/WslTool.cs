using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Classic {
    internal static class WslTool {
        const string Requirements = "Linux tools require a default WSL distribution with python3, wslpath and the tool's Linux dependencies.";

        // 命令行只放固定脚本。长音高序列、空参数和特殊字符均通过标准输入原样传递。
        const string Script = """
            import functools, json, os, subprocess, sys

            @functools.lru_cache(None)
            def wslpath(path):
                return subprocess.check_output(['wslpath', '-a', '-u', path]).decode('utf-8').rstrip('\r\n')

            job = json.load(sys.stdin.buffer)
            file = wslpath(job['file'])
            args, symbols = job['args'], job['symbols']
            args[0], args[1] = wslpath(args[0]), wslpath(args[1])
            if symbols and symbols[0] == 'nextutau_renderer_main':
                with open(args[0], 'rb') as f:
                    phrase = json.load(f)
                for phone in phrase['phones']:
                    phone['file'] = wslpath(phone['file'])
                with open(args[0], 'w', encoding='utf-8') as f:
                    json.dump(phrase, f, ensure_ascii=False)

            os.chdir(os.path.dirname(file))
            argv = [arg.encode('utf-8') for arg in [file, *args]]
            if job['executable']:
                os.execv(file, argv)

            import ctypes
            lib = ctypes.CDLL(file)
            for name in symbols:
                entry = getattr(lib, name, None)
                if entry is not None:
                    break
            else:
                sys.exit('Missing entry point: ' + ' / '.join(symbols))
            entry.argtypes = [ctypes.c_int, ctypes.POINTER(ctypes.c_char_p)]
            entry.restype = ctypes.c_int
            argc = len(argv)
            result = entry(argc, (ctypes.c_char_p * (argc + 1))(*argv, None))
            if result:
                print(f'{name} returned {result}', file=sys.stderr)
                sys.exit(result if 0 < result < 256 else 1)
            """;

        internal static void Run(string file, string[] symbols, string[] args, bool executable, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            var payload = JsonSerializer.SerializeToUtf8Bytes(new { file, symbols, args, executable });
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wsl.exe")) {
                ArgumentList = { "--exec", "python3", "-I", "-X", "utf8", "-c", Script.ReplaceLineEndings("\n") },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                Environment = { ["WSL_UTF8"] = "1" },
            };
            using var process = new Process { StartInfo = start };
            try {
                if (!process.Start()) throw new InvalidOperationException(Requirements);
            } catch (Win32Exception e) {
                throw new InvalidOperationException(Requirements, e);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            var stdout = ReadTailAsync(process.StandardOutput);
            var stderr = ReadTailAsync(process.StandardError);
            IOException? pipeError = null;
            try {
                var input = WriteAsync(process.StandardInput.BaseStream, payload);
                Task.WhenAll(input, stdout, stderr, process.WaitForExitAsync(timeout.Token))
                    .WaitAsync(timeout.Token).GetAwaiter().GetResult();
            } catch (OperationCanceledException) {
                try {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(1000);
                } catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException) { }
                token.ThrowIfCancellationRequested();
                throw new TimeoutException($"{file}: WSL timed out after 5 minutes. {Requirements}");
            } catch (IOException e) {
                // WSL 启动失败时可能先关闭输入管道，再输出实际错误。
                pipeError = e;
            }
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 || pipeError != null) {
                string detail = stderr.IsCompletedSuccessfully ? stderr.Result : "";
                if (detail.Length == 0 && stdout.IsCompletedSuccessfully) detail = stdout.Result;
                throw new InvalidOperationException($"{file}: WSL exit code {process.ExitCode}. {Requirements}\n{detail}", pipeError);
            }
        }

        static async Task WriteAsync(Stream input, byte[] payload) {
            using (input) {
                await input.WriteAsync(payload).ConfigureAwait(false);
            }
        }

        // 两路同时排空，避免工具日志写满管道；只保留末尾的诊断信息。
        static async Task<string> ReadTailAsync(StreamReader reader) {
            using (reader) {
                var buffer = new char[4096];
                var tail = new StringBuilder();
                int count;
                while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0) {
                    tail.Append(buffer, 0, count);
                    if (tail.Length > buffer.Length) tail.Remove(0, tail.Length - buffer.Length);
                }
                return tail.ToString().Trim();
            }
        }
    }
}
