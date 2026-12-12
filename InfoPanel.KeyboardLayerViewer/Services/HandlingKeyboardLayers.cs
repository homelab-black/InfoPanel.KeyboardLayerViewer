using Serilog;
using Serilog.Core;
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace InfoPanel.KeyboardLayerViewer.Services
{
    internal class HookKeyboardLayers : IDisposable
    {
        private static readonly ILogger Logger = Serilog.Log.ForContext<HookKeyboardLayers>();
        private static readonly ILogger PluginLogger = new DynamicLogLevelFilter(Logger);
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_SYSKEYUP = 0x0105;
        private const int WM_QUIT = 0x0012;
        private const uint VK_F13 = 0x7C;
        private const uint VK_F24 = 0x87;

        private IntPtr _hook = IntPtr.Zero;
        private uint _threadId;

        // 最大レイヤー数（ここをプロパティにして、Callbackから参照させる）
        public static int MaxLayer { get; set; } = 12;

        // フックのデリゲートをGCから保護する（インスタンス変数として保持）
        private readonly HookProc _hookProc;

        // キーの押下状態
        private readonly bool[] _keyDown = new bool[12]; // F13-F24までカバーできるようサイズを確保

        // 現在のレイヤー（これは外部から参照されるため static のままでも、インスタンスでも可。ここではインスタンス化）
        private int _currentLayer;
        public int CurrentLayer => Volatile.Read(ref _currentLayer);

        private CancellationTokenSource? _internalCts;
        private CancellationTokenRegistration? _externalRegistration; // 外部トークンの登録を保持
        private Task? _runTask;

        public bool IsRunning => _hook != IntPtr.Zero;


        // コンストラクタでデリゲートを固定
        public HookKeyboardLayers()
        {
            PluginLogger.VerboseWithMethod();
            _hookProc = HookCallback;
        }

        private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x; public int y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hWnd;
            public uint message;
            public UIntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
            public uint lPrivate;
        }

        #region Win32 API
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, HookProc callback, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern int GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);
        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG msg);
        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG msg);
        [DllImport("user32.dll")]
        private static extern bool PeekMessage(out MSG msg, IntPtr hWnd, uint min, uint max, uint remove);
        [DllImport("user32.dll")]
        private static extern bool PostThreadMessage(uint threadId, uint msg, UIntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr GetModuleHandle(string? name);
        #endregion

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            // PluginLogger.VerboseWithMethod();
            if (nCode >= 0)
            {
                int message = wParam.ToInt32();
                var key = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);

                // メンバ変数 MaxLayer を参照
                if (key.vkCode <= VK_F24 && VK_F24 - (uint)HookKeyboardLayers.MaxLayer <= key.vkCode && VK_F13 <= key.vkCode)
                {
                    int index = (int)(VK_F24 - key.vkCode);

                    if (message == WM_KEYDOWN || message == WM_SYSKEYDOWN)
                    {
                        if (!_keyDown[index])
                        {
                            _keyDown[index] = true;
                            Volatile.Write(ref _currentLayer, index);

                            ThreadPool.QueueUserWorkItem(_ =>
                            {
                                PluginLogger.Debug($"Layer changed: {Volatile.Read(ref _currentLayer)}");
                            });
                        }
                    }
                    else if (message == WM_KEYUP || message == WM_SYSKEYUP)
                    {
                        _keyDown[index] = false;
                    }
                    return (IntPtr)1; // Windowsに渡さない
                }
            }
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        /// <summary>
        /// フックをバックグラウンドスレッドで開始します。
        /// </summary>
        public Task StartAsync(CancellationToken cancellationToken)
        {
            PluginLogger.VerboseWithMethod();

            // 再起動時に前回の登録・CTSが残っていれば破棄
            _externalRegistration?.Dispose();
            _internalCts?.Dispose();

            var cts = new CancellationTokenSource();
            _internalCts = cts;
            _externalRegistration = cancellationToken.Register(() => Stop());

            _runTask = Task.Factory.StartNew(() =>
            {
                RunHookLoop(cts.Token);
            }, cts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            return _runTask;
        }

        private void RunHookLoop(CancellationToken token)
        {
            PluginLogger.VerboseWithMethod();
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
            _threadId = GetCurrentThreadId();
            if (token.IsCancellationRequested)
            {
                return;
            }

            try
            {
                _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, GetModuleHandle(null), 0);
                if (_hook == IntPtr.Zero)
                {
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                }

                while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);

                    // _internalCts.Cancel() が呼ばれるとここが true になる
                    if (token.IsCancellationRequested) break;
                }
            }
            finally
            {
                StopHook();
                _threadId = 0;
            }
        }

        public void Stop()
        {
            PluginLogger.VerboseWithMethod();
            // 1. 内部トークンをキャンセルし、ループ内の判定を true にする
            _internalCts?.Cancel();

            // 2. GetMessage のブロックを強制解除してループを回させる
            if (_threadId != 0)
            {
                PostThreadMessage(_threadId, WM_QUIT, UIntPtr.Zero, IntPtr.Zero);
            }
        }

        private void StopHook()
        {
            PluginLogger.VerboseWithMethod();
            if (_hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            PluginLogger.VerboseWithMethod();
            Stop();

            _externalRegistration?.Dispose();
            _internalCts?.Dispose();
        }
    }
}