using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace O2Play
{
    public class Win32WindowWrapper : System.Windows.Forms.IWin32Window
    {
        public IntPtr Handle { get; }
        public Win32WindowWrapper(IntPtr handle) => Handle = handle;
    }

    public static class IpcManager
    {
        public const string MutexName = "O2Play_SingleInstance_Mutex";
        public const string PipeName = "O2Play_IPC_Pipe";

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr ProcessId);

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("user32.dll", EntryPoint = "AllowSetForegroundWindow")]
        private static extern bool NativeAllowSetForegroundWindow(int dwProcessId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        public static bool AllowSetForegroundWindow(int dwProcessId) => NativeAllowSetForegroundWindow(dwProcessId);

        private static readonly IntPtr HWND_ALWAYSONTOP = new IntPtr(-1);
        private static readonly IntPtr HWND_NOALWAYSONTOP = new IntPtr(-2);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;

        public const int SW_RESTORE = 9;
        public const int SW_SHOW = 5;
        public const int ASFW_ANY = -1;

        public static void SetAlwaysOnTop(IntPtr hWnd, bool alwaysOnTop)
        {
            if (hWnd == IntPtr.Zero) return;
            try
            {
                IntPtr insertAfter = alwaysOnTop ? HWND_ALWAYSONTOP : HWND_NOALWAYSONTOP;
                SetWindowPos(hWnd, insertAfter, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            }
            catch (Exception)
            {
                // Window state toggle is best-effort and may fail if the window is tearing down.
            }
        }

        public static void ForceForegroundWindow(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return;
            try
            {
                ShowWindow(hWnd, IsIconic(hWnd) ? SW_RESTORE : SW_SHOW);

                IntPtr fgWnd = GetForegroundWindow();
                if (fgWnd == hWnd) return;

                uint fgThread = GetWindowThreadProcessId(fgWnd, IntPtr.Zero);
                uint appThread = GetWindowThreadProcessId(hWnd, IntPtr.Zero);

                if (fgThread != appThread)
                {
                    AttachThreadInput(fgThread, appThread, true);
                    SetForegroundWindow(hWnd);
                    AttachThreadInput(fgThread, appThread, false);
                }
                else
                {
                    SetForegroundWindow(hWnd);
                }
            }
            catch (Exception)
            {
                // Windows foreground lock restrictions can prevent focus stealing without fatal impact.
            }
        }

        public static bool TryAcquireSingleInstance(out Mutex? mutex)
        {
            try
            {
                mutex = new Mutex(true, MutexName, out bool isFirstInstance);
                return isFirstInstance;
            }
            catch (AbandonedMutexException)
            {
                mutex = new Mutex(true, MutexName, out _);
                return true;
            }
        }

        public static bool ForwardArgumentsToRunningInstance(string[] args)
        {
            try
            {
                AllowSetForegroundWindow(ASFW_ANY);
                using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                client.Connect(1500);
                using var writer = new StreamWriter(client, Encoding.UTF8);
                foreach (var arg in args)
                {
                    writer.WriteLine(arg);
                }
                writer.Flush();
                return true;
            }
            catch (Exception ex)
            {
                Logger.Error($"[IPC Client] Failed to forward args: {ex.Message}");
                return false;
            }
        }

        private const int MaxIpcPayloadChars = 16384;
        private const int MaxIpcArgs = 32;

        public static void StartIpcServer(Action<string[]> onCommandReceived, CancellationToken token)
        {
            Task.Run(() => RunIpcServerLoopAsync(onCommandReceived, token), token);
        }

        private static async Task RunIpcServerLoopAsync(Action<string[]> onCommandReceived, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await AcceptAndDispatchClientAsync(onCommandReceived, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) break;
                    Logger.Error($"[IPC Server] {ex.Message}");
                    if (!await DelayBeforeRetryAsync(token)) break;
                }
            }
        }

        private static async Task AcceptAndDispatchClientAsync(Action<string[]> onCommandReceived, CancellationToken token)
        {
            await using var server = new NamedPipeServerStream(
                PipeName,
                PipeDirection.In,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            await server.WaitForConnectionAsync(token);
            string[] args = await ReadIpcArgumentsAsync(server, token);
            onCommandReceived(args);
        }

        private static async Task<string[]> ReadIpcArgumentsAsync(NamedPipeServerStream server, CancellationToken token)
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            readCts.CancelAfter(TimeSpan.FromSeconds(3));

            using var reader = new StreamReader(server, Encoding.UTF8);
            var buffer = new char[4096];
            var sb = new StringBuilder();
            while (sb.Length < MaxIpcPayloadChars)
            {
                int toRead = Math.Min(buffer.Length, MaxIpcPayloadChars - sb.Length);
                int read = await reader.ReadAsync(buffer.AsMemory(0, toRead), readCts.Token);
                if (read == 0) break;
                sb.Append(buffer, 0, read);
            }

            var list = new List<string>();
            using var strReader = new StringReader(sb.ToString());
            string? line;
            while (list.Count < MaxIpcArgs && (line = strReader.ReadLine()) != null)
            {
                list.Add(line);
            }

            return list.ToArray();
        }

        private static async Task<bool> DelayBeforeRetryAsync(CancellationToken token)
        {
            try
            {
                await Task.Delay(100, token);
                return true;
            }
            catch (OperationCanceledException)
            {
                // Server shutdown cancelled the retry delay.
                return false;
            }
        }
    }
}
