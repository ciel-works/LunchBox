using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace LunchBox;

/// <summary>
/// キッズロック：子どもがキーボードやマウスを触っても、PC には何も届かない「あそび画面」。
/// ・全部のモニタを最前面のウインドウで覆う（マウスはこのウインドウが受けるだけ）
/// ・キーボードは低レベルフックで押下をすべて止める（Win キー・Alt+Tab・Alt+F4 なども届かない）
/// ・押したキーの名前、マウスのボタン名を画面に出す。左ドラッグでお絵かき
/// ・解除は、決めた組み合わせのキー（既定 Shift+Win+L）だけ。画面に解除キーを出すかは設定で選べる
/// 止められないもの：Ctrl+Alt+Delete、電源ボタン、タッチパッドの 3 本指ジェスチャ（Windows の仕様）。
/// LunchBox が落ちたときはフックもウインドウも消えるので、操作不能のまま残ることはない。
/// </summary>
internal sealed class KidsLock : IDisposable
{
    private readonly List<KidsLockForm> _forms = new();
    private readonly N.HookProc _proc;
    private IntPtr _hook;
    private readonly DispatcherTimer _guard;
    private int _guardTicks;
    private uint _mods;                 // フックで追っている修飾キーの状態（MOD_*）
    private readonly HashSet<uint> _down = new();
    private bool _armed;                // 解除キーを受け付けるか（開始に使ったキーを離すまでは受け付けない）
    private const int UnlockWindowMs = 3000;   // 修飾キーを押してから解除キーまでの猶予
    /// <summary>解除に必要な連続回数</summary>
    public const int UnlockPresses = 3;
    private const int UnlockGapMs = 2000;      // 連続とみなす間隔
    private int _unlockCount;           // 続けて押された解除キーの回数
    private long _unlockAt;             // 解除キーを最後に数えた時刻
    private readonly HashSet<uint> _passUp = new();   // 開始前から押されていたキー（離すだけは通す）
    private readonly AccessibilityHotkeys _access = new();
    private readonly long[] _modAt = new long[4];   // 修飾キーを最後に押した時刻（Alt・Ctrl・Shift・Win）
    private long _otherAt;              // 解除に関係ないキーを最後に押した時刻
    private int _rejected;              // 解除キーに似た入力を無視した回数
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private Thread? _hookThread;
    private uint _hookThreadId;
    private bool _subscribed;
    private readonly Random _rnd = new();
    private DateTime _lockedAt;
    private int _keyCount, _clickCount;

    public bool IsLocked { get; private set; }
    public uint UnlockModifiers { get; set; } = HotKeyService.MOD_SHIFT | HotKeyService.MOD_WIN;
    public uint UnlockVirtualKey { get; set; } = 0x4C;
    public bool ShowHint { get; set; } = true;
    /// <summary>フックが止めたキーの数（確認用）</summary>
    internal int BlockedKeys => _keyCount;

    public KidsLock()
    {
        _proc = HookCallback;
        _guard = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _guard.Tick += (_, _) => Guard();
    }

    public void Toggle() { if (IsLocked) Unlock("解除キー"); else Lock(); }

    public void Lock()
    {
        if (IsLocked) return;
        if (UnlockVirtualKey == 0) { Logger.Log("キッズロック: 解除キーが未設定なので開始しません"); return; }
        try
        {
            _mods = CurrentMods();
            _down.Clear();
            // 開始に使ったキーが押されたままなら、いったん離すまで解除として扱わない（押しっぱなしで即解除になるのを防ぐ）
            _armed = N.GetAsyncKeyState((int)UnlockVirtualKey) >= 0;
            _keyCount = _clickCount = _rejected = 0;
            long now = Environment.TickCount64;
            for (int i = 0; i < _modAt.Length; i++) _modAt[i] = now;   // 開始時に押していた修飾キーは「いま押した」扱い
            _otherAt = 0;
            _unlockCount = 0; _unlockAt = 0;
            _passUp.Clear();
            foreach (int k in new[] { 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C, (int)UnlockVirtualKey })
                if (N.GetAsyncKeyState(k) < 0) _passUp.Add((uint)k);
            _access.Disable();   // Shift 5 回の「固定キー機能」などの呼び出しを、ロック中だけ止める
            BuildForms();
            InstallHook();
            IsLocked = true;
            _lockedAt = DateTime.Now;
            if (!_subscribed) { Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayChanged; _subscribed = true; }
            _guardTicks = 0;
            _guard.Start();
            Logger.Log($"キッズロック: 開始（モニタ {_forms.Count} 枚・解除＝{HotKeyText.Format(UnlockModifiers, UnlockVirtualKey)}・フック={(_hook != IntPtr.Zero ? "あり" : "付けられず")}）");
        }
        catch (Exception ex)
        {
            Logger.Log("キッズロック: 開始に失敗: " + ex);
            Unlock("開始に失敗");
        }
    }

    public void Unlock(string reason)
    {
        bool was = IsLocked;
        IsLocked = false;
        _guard.Stop();
        RemoveHook();
        if (_subscribed) { Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayChanged; _subscribed = false; }
        CloseForms();
        _access.Restore();
        _down.Clear();
        _passUp.Clear();
        _mods = 0;
        if (was) Logger.Log($"キッズロック: 解除（{reason}・{(DateTime.Now - _lockedAt).TotalSeconds:F0} 秒・止めたキー {_keyCount} 回・クリック {_clickCount} 回・解除キーに似た入力の無視 {_rejected} 回）");
    }

    // ---------- ウインドウ ----------

    private void BuildForms()
    {
        CloseForms();
        string hint = ShowHint ? $"かいじょ：{HotKeyText.Format(UnlockModifiers, UnlockVirtualKey)} を つづけて {UnlockPresses}かい　　／　　Delete で おえかきを けす" : "";
        foreach (var s in Screen.AllScreens)
        {
            var f = new KidsLockForm(this, hint);
            _forms.Add(f);
            f.ShowOn(s.Bounds);
        }
        var main = _forms.FirstOrDefault();
        if (main is not null) { main.Activate(); N.SetForegroundWindow(main.Handle); }
    }

    private void CloseForms()
    {
        foreach (var f in _forms) { try { f.AllowClose = true; f.Close(); f.Dispose(); } catch { } }
        _forms.Clear();
    }

    private void OnDisplayChanged(object? sender, EventArgs e)
    {
        if (!IsLocked) return;
        // 画面の抜き差しがあったら覆い直す（お絵かきは消える）
        try { BuildForms(); Logger.Log($"キッズロック: 画面構成が変わったので覆い直しました（{_forms.Count} 枚）"); }
        catch (Exception ex) { Logger.Log("キッズロック: 覆い直しに失敗: " + ex.Message); }
    }

    /// <summary>最前面と前面を保つ。フックは Windows に黙って外されることがあるので、定期的に付け直す</summary>
    private void Guard()
    {
        if (!IsLocked) return;
        try
        {
            IntPtr fg = N.GetForegroundWindow();
            bool ours = false;
            foreach (var f in _forms)
            {
                if (f.IsDisposed) continue;
                if (f.Handle == fg) ours = true;
                N.SetWindowPos(f.Handle, N.HWND_TOPMOST, 0, 0, 0, 0, N.SWP_NOMOVE | N.SWP_NOSIZE | N.SWP_NOACTIVATE);
            }
            if (!ours && _forms.Count > 0 && !_forms[0].IsDisposed) N.SetForegroundWindow(_forms[0].Handle);
            if (++_guardTicks % 10 == 0 && _hookThread is not null) N.PostThreadMessage(_hookThreadId, N.WM_APP_REHOOK, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex) { Logger.Log("キッズロック: 見張りでエラー: " + ex.Message); }
    }

    // ---------- キーボード ----------

    /// <summary>
    /// フックは専用のスレッドで受ける（11/23）。画面の描画と同じスレッドで受けると、描画で詰まったときに
    /// Windows がフックを飛ばしてキーを通してしまい（時間切れ）、「離した」を取りこぼして修飾キーが押されたままに見える。
    /// </summary>
    private void InstallHook()
    {
        if (_hookThread is not null) return;
        using var ready = new ManualResetEventSlim();
        var t = new Thread(() =>
        {
            _hookThreadId = N.GetCurrentThreadId();
            N.PeekMessage(out _, IntPtr.Zero, 0, 0, 0);   // メッセージの受け口を先に作る
            _hook = N.SetWindowsHookEx(N.WH_KEYBOARD_LL, _proc, N.GetModuleHandle(null), 0);
            ready.Set();
            while (N.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == N.WM_APP_REHOOK)
                {
                    // Windows に黙って外されていた場合に備えて付け直す
                    IntPtr fresh = N.SetWindowsHookEx(N.WH_KEYBOARD_LL, _proc, N.GetModuleHandle(null), 0);
                    if (fresh != IntPtr.Zero) { if (_hook != IntPtr.Zero) N.UnhookWindowsHookEx(_hook); _hook = fresh; }
                }
            }
            if (_hook != IntPtr.Zero) { N.UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }
        })
        { IsBackground = true, Name = "LunchBox KidsLock hook", Priority = ThreadPriority.AboveNormal };
        _hookThread = t;
        t.Start();
        ready.Wait(2000);
    }

    private void RemoveHook()
    {
        var t = _hookThread;
        if (t is null) return;
        _hookThread = null;
        N.PostThreadMessage(_hookThreadId, N.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        if (Thread.CurrentThread != t) t.Join(1500);
    }

    private static uint ModOf(uint vk) => vk switch
    {
        0x10 or 0xA0 or 0xA1 => HotKeyService.MOD_SHIFT,
        0x11 or 0xA2 or 0xA3 => HotKeyService.MOD_CONTROL,
        0x12 or 0xA4 or 0xA5 => HotKeyService.MOD_ALT,
        0x5B or 0x5C => HotKeyService.MOD_WIN,
        _ => 0,
    };

    private static uint CurrentMods()
    {
        uint m = 0;
        if (N.GetAsyncKeyState(0x10) < 0) m |= HotKeyService.MOD_SHIFT;
        if (N.GetAsyncKeyState(0x11) < 0) m |= HotKeyService.MOD_CONTROL;
        if (N.GetAsyncKeyState(0x12) < 0) m |= HotKeyService.MOD_ALT;
        if (N.GetAsyncKeyState(0x5B) < 0 || N.GetAsyncKeyState(0x5C) < 0) m |= HotKeyService.MOD_WIN;
        return m;
    }

    private static int ModIndex(uint mod) => mod switch
    {
        HotKeyService.MOD_ALT => 0, HotKeyService.MOD_CONTROL => 1, HotKeyService.MOD_SHIFT => 2, _ => 3,
    };

    /// <summary>解除に使う修飾キーのうち、いちばん前に押されたものの時刻</summary>
    private long OldestUnlockModAt()
    {
        long oldest = long.MaxValue;
        foreach (uint m in new[] { HotKeyService.MOD_ALT, HotKeyService.MOD_CONTROL, HotKeyService.MOD_SHIFT, HotKeyService.MOD_WIN })
            if ((UnlockModifiers & m) != 0) oldest = Math.Min(oldest, _modAt[ModIndex(m)]);
        return oldest == long.MaxValue ? 0 : oldest;
    }

    /// <summary>
    /// 直近（猶予の時間内）に押された修飾キーだけを数える。ずっと前に押したまま・離したのを取りこぼして残っているものは数えない。
    /// こうしないと、解除に使わない修飾キー（Ctrl など）が「押されたまま」に見えたとき、正しい解除キーでも解除できなくなる。
    /// </summary>
    private uint RecentMods(long now)
    {
        uint m = 0;
        foreach (uint bit in new[] { HotKeyService.MOD_ALT, HotKeyService.MOD_CONTROL, HotKeyService.MOD_SHIFT, HotKeyService.MOD_WIN })
            if ((_mods & bit) != 0 && now - _modAt[ModIndex(bit)] <= UnlockWindowMs) m |= bit;
        return m;
    }

    /// <summary>解除キーが押されたとき、解除してよいか。だめなら理由を返す</summary>
    private string? UnlockBlockedReason(long now)
    {
        long oldest = OldestUnlockModAt();
        if (now - oldest > UnlockWindowMs) return $"修飾キーを押してから {now - oldest} ms 経っている";
        if (_otherAt >= oldest) return "修飾キーと解除キーのあいだに別のキーが押された";
        return null;
    }

    private IntPtr HookCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0 || !IsLocked) return N.CallNextHookEx(_hook, code, wParam, lParam);
        try
        {
            uint vk = (uint)Marshal.ReadInt32(lParam);
            int msg = wParam.ToInt32();
            bool isDown = msg is N.WM_KEYDOWN or N.WM_SYSKEYDOWN;
            uint mod = ModOf(vk);
            if (!isDown)
            {
                // 離す側も止める（11/23）。通すと、Shift を離す操作が 5 回届いて「固定キー機能」の確認が出ていた。
                // ただし開始前から押していたキー（開始に使ったホットキーなど）の離すだけは通す（押されたままにしないため）
                if (mod != 0) _mods &= ~mod;
                _down.Remove(vk);
                if (vk == UnlockVirtualKey) _armed = true;
                return _passUp.Remove(vk) ? N.CallNextHookEx(_hook, code, wParam, lParam) : new IntPtr(1);
            }
            long now = Environment.TickCount64;
            if (mod != 0)
            {
                _mods |= mod;
                _modAt[ModIndex(mod)] = now;
                if ((mod & UnlockModifiers) == 0) _otherAt = now;   // 解除に使わない修飾キーも「別のキー」に数える
            }
            bool repeat = !_down.Add(vk);
            if (mod == 0 && vk == UnlockVirtualKey && (_mods & UnlockModifiers) == UnlockModifiers)
            {
                // 解除は「修飾キーを押す → すぐ解除キー」を、続けて UnlockPresses 回（偶然 1 回押されることがあるため）。
                // 修飾キーは押したままでも、毎回押し直してもよい。あいだに別のキーが入る・間があくと数え直し。
                // 修飾キーを押さえたまま他のキーを叩いている・離したのを取りこぼして押されたままに見えている、では数えない
                if (_armed && !repeat)
                {
                    string? why = null;
                    bool follow = _unlockCount > 0 && now - _unlockAt <= UnlockGapMs && _otherAt < _unlockAt;
                    if (follow) _unlockCount++;
                    else if (RecentMods(now) != UnlockModifiers) why = "修飾キーを押してから時間が経っている";
                    else if ((why = UnlockBlockedReason(now)) is null) _unlockCount = 1;
                    if (why is null)
                    {
                        _unlockAt = now;
                        int count = _unlockCount;
                        if (count >= UnlockPresses) _ui.BeginInvoke(() => Unlock($"解除キー {count} 回"));
                        else _ui.BeginInvoke(() => OnUnlockProgress(count));
                    }
                    else
                    {
                        _unlockCount = 0;
                        _otherAt = now;
                        _rejected++;
                        if (_rejected <= 5) { string w = why; _ui.BeginInvoke(() => Logger.Log("キッズロック: 解除キーに似た入力を無視しました（" + w + "）")); }
                    }
                }
                return new IntPtr(1);
            }
            if (mod == 0) _otherAt = now;
            if (!repeat)
            {
                _keyCount++;
                uint m = _mods;
                _ui.BeginInvoke(() => OnKey(vk, m));
            }
            return new IntPtr(1);   // 押下はすべてここで止める
        }
        catch
        {
            return new IntPtr(1);
        }
    }

    /// <summary>フックが効いていないときの保険：ウインドウに届いたキーも同じように扱う</summary>
    internal void FallbackKey(Keys keyData)
    {
        if (!IsLocked) return;
        uint vk = (uint)(keyData & Keys.KeyCode);
        uint m = 0;
        if ((keyData & Keys.Shift) != 0) m |= HotKeyService.MOD_SHIFT;
        if ((keyData & Keys.Control) != 0) m |= HotKeyService.MOD_CONTROL;
        if ((keyData & Keys.Alt) != 0) m |= HotKeyService.MOD_ALT;
        if (ModOf(vk) == 0 && vk == UnlockVirtualKey && m == (UnlockModifiers & ~HotKeyService.MOD_WIN) && (UnlockModifiers & HotKeyService.MOD_WIN) == 0)
        {
            Unlock("解除キー（フックなし）");
            return;
        }
        OnKey(vk, m);
    }

    private void OnKey(uint vk, uint mods)
    {
        if (!IsLocked) return;
        if (vk is 0x2E or 0x08 or 0x1B) { foreach (var f in _forms) f.ClearDrawing(); }
        string? text = KeyLabel(vk);
        if (text is null) return;
        // どのモニタを見ていても分かるように、全部のモニタに同じものを出す（位置は割合で決める）
        double rx = 0.12 + _rnd.NextDouble() * 0.76, ry = 0.15 + _rnd.NextDouble() * 0.6;
        Color c = KidsLockForm.Bright(_rnd.Next(360));
        foreach (var f in _forms) f.AddPop(text, rx, ry, c, text.Length <= 2);
    }

    internal void CountClick() => _clickCount++;

    /// <summary>解除キーを数えた（まだ回数が足りない）。解除キーを画面に出す設定のときだけ、あと何回かを出す</summary>
    private void OnUnlockProgress(int count)
    {
        if (!IsLocked || !ShowHint) return;
        string text = $"あと {UnlockPresses - count}かい";
        foreach (var f in _forms) f.AddPop(text, 0.5, 0.86, Color.FromArgb(0xB0, 0xBC, 0xD6), false);
    }

    /// <summary>子ども向けのキー名。修飾キーも出す（押したことが分かるように）</summary>
    internal static string? KeyLabel(uint vk)
    {
        if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
        if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
        if (vk >= 0x60 && vk <= 0x69) return ((char)('0' + (vk - 0x60))).ToString();
        if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x6F);
        return vk switch
        {
            0x20 => "スペース",
            0x0D => "エンター",
            0x08 => "バックスペース",
            0x09 => "タブ",
            0x1B => "エスケープ",
            0x2E => "デリート",
            0x2D => "インサート",
            0x24 => "ホーム",
            0x23 => "エンド",
            0x21 => "ページアップ",
            0x22 => "ページダウン",
            0x25 => "←",
            0x26 => "↑",
            0x27 => "→",
            0x28 => "↓",
            0x10 or 0xA0 or 0xA1 => "シフト",
            0x11 or 0xA2 or 0xA3 => "コントロール",
            0x12 or 0xA4 or 0xA5 => "オルト",
            0x5B or 0x5C => "ウィンドウズ",
            0x5D => "メニュー",
            0x14 or 0xF0 => "キャプスロック",
            0x1D => "むへんかん",
            0x1C => "へんかん",
            0x15 or 0xF2 => "かたかな ひらがな",
            0x19 or 0xF3 or 0xF4 => "はんかく ぜんかく",
            0x90 => "ナムロック",
            0x2C => "プリントスクリーン",
            0x13 => "ポーズ",
            0x91 => "スクロールロック",
            0x6A => "＊",
            0x6B => "＋",
            0x6D => "－",
            0x6E => "．",
            0x6F => "／",
            0xBA => "：",
            0xBB => "；",
            0xBC => "，",
            0xBD => "－",
            0xBE => "．",
            0xBF => "／",
            0xC0 => "＠",
            0xDB => "「",
            0xDC => "￥",
            0xDD => "」",
            0xDE => "＾",
            0xE2 => "＿",
            0xAD => "おとを けす",
            0xAE => "おとを ちいさく",
            0xAF => "おとを おおきく",
            _ => "？",
        };
    }

    public void Dispose()
    {
        try { Unlock("LunchBox の終了"); } catch { }
    }

    internal static class N
    {
        public const int WH_KEYBOARD_LL = 13, WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104;
        public const uint WM_QUIT = 0x0012, WM_APP_REHOOK = 0x8001;
        [StructLayout(LayoutKind.Sequential)] public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int x; public int y; }
        [DllImport("user32.dll")] public static extern int GetMessage(out MSG msg, IntPtr h, uint min, uint max);
        [DllImport("user32.dll")] public static extern bool PeekMessage(out MSG msg, IntPtr h, uint min, uint max, uint remove);
        [DllImport("user32.dll")] public static extern bool PostThreadMessage(uint thread, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
        public const int WS_EX_TOOLWINDOW = 0x80, WS_EX_TOPMOST = 0x8;
        public const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;
        public static readonly IntPtr HWND_TOPMOST = new(-1);
        public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr mod, uint thread);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string? name);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    }
}

/// <summary>
/// Windows の「固定キー機能（Shift を 5 回）」「フィルターキー機能（右 Shift を 8 秒）」「切り替えキー機能（NumLock を 5 秒）」の
/// 呼び出しを、キッズロック中だけ止める。これらはフックより手前で数えられるので、キーを止めるだけでは防げない。
/// 変えるのは「ショートカットで呼び出す」の有無だけで、機能そのものの入・切には触らない。保存はしない（この場かぎり）ので、
/// 戻せずに終わってもサインアウトで元に戻る。
/// </summary>
internal sealed class AccessibilityHotkeys
{
    private const uint SPI_GETFILTERKEYS = 0x32, SPI_SETFILTERKEYS = 0x33, SPI_GETTOGGLEKEYS = 0x34, SPI_SETTOGGLEKEYS = 0x35,
        SPI_GETSTICKYKEYS = 0x3A, SPI_SETSTICKYKEYS = 0x3B;
    private const uint HotkeyActive = 0x4;   // SKF_/FKF_/TKF_HOTKEYACTIVE は同じ値

    [StructLayout(LayoutKind.Sequential)] private struct Two { public uint cbSize, dwFlags; }
    [StructLayout(LayoutKind.Sequential)] private struct Filter { public uint cbSize, dwFlags, iWaitMSec, iDelayMSec, iRepeatMSec, iBounceMSec; }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SystemParametersInfo(uint action, uint param, ref Two data, uint winIni);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SystemParametersInfo(uint action, uint param, ref Filter data, uint winIni);

    private Two _sticky, _toggle;
    private Filter _filter;
    private bool _haveSticky, _haveToggle, _haveFilter;

    /// <summary>確認用：いま「Shift 5 回で固定キー機能」が有効か</summary>
    internal static bool StickyHotkeyActive
    {
        get { var s = new Two { cbSize = 8 }; return SystemParametersInfo(SPI_GETSTICKYKEYS, 8, ref s, 0) && (s.dwFlags & HotkeyActive) != 0; }
    }

    public void Disable()
    {
        try
        {
            if (!_haveSticky)
            {
                _sticky = new Two { cbSize = 8 };
                if (SystemParametersInfo(SPI_GETSTICKYKEYS, 8, ref _sticky, 0) && (_sticky.dwFlags & HotkeyActive) != 0)
                {
                    var off = _sticky; off.dwFlags &= ~HotkeyActive;
                    _haveSticky = SystemParametersInfo(SPI_SETSTICKYKEYS, 8, ref off, 0);
                }
            }
            if (!_haveToggle)
            {
                _toggle = new Two { cbSize = 8 };
                if (SystemParametersInfo(SPI_GETTOGGLEKEYS, 8, ref _toggle, 0) && (_toggle.dwFlags & HotkeyActive) != 0)
                {
                    var off = _toggle; off.dwFlags &= ~HotkeyActive;
                    _haveToggle = SystemParametersInfo(SPI_SETTOGGLEKEYS, 8, ref off, 0);
                }
            }
            if (!_haveFilter)
            {
                _filter = new Filter { cbSize = 24 };
                if (SystemParametersInfo(SPI_GETFILTERKEYS, 24, ref _filter, 0) && (_filter.dwFlags & HotkeyActive) != 0)
                {
                    var off = _filter; off.dwFlags &= ~HotkeyActive;
                    _haveFilter = SystemParametersInfo(SPI_SETFILTERKEYS, 24, ref off, 0);
                }
            }
            Logger.Log($"キッズロック: ショートカットでの呼び出しを一時停止（固定キー={_haveSticky}・切り替えキー={_haveToggle}・フィルターキー={_haveFilter}）");
        }
        catch (Exception ex) { Logger.Log("キッズロック: 固定キー機能などの一時停止に失敗: " + ex.Message); }
    }

    public void Restore()
    {
        try
        {
            if (_haveSticky) { SystemParametersInfo(SPI_SETSTICKYKEYS, 8, ref _sticky, 0); _haveSticky = false; }
            if (_haveToggle) { SystemParametersInfo(SPI_SETTOGGLEKEYS, 8, ref _toggle, 0); _haveToggle = false; }
            if (_haveFilter) { SystemParametersInfo(SPI_SETFILTERKEYS, 24, ref _filter, 0); _haveFilter = false; }
        }
        catch (Exception ex) { Logger.Log("キッズロック: 固定キー機能などを元に戻せませんでした: " + ex.Message); }
    }
}

/// <summary>モニタ 1 枚を覆うあそび画面。お絵かきはビットマップに描きためる（ロック中だけ持ち、解除で捨てる）</summary>
internal sealed class KidsLockForm : Form
{
    private sealed class Pop
    {
        public string Text = ""; public float X, Y; public Color Color; public long Born; public bool Big;
    }

    private const int PopLifeMs = 1500, MaxPops = 24;
    private Font? _fontBig, _fontSmall;
    private float _fontUnit;
    private static readonly Color Back = Color.FromArgb(0x14, 0x1B, 0x2D);
    private static readonly string Face = PickFace();

    private readonly KidsLock _owner;
    private readonly string _hint;
    private readonly List<Pop> _pops = new();
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly System.Windows.Forms.Timer _anim;
    private Bitmap? _canvas;
    private Point _last;
    private bool _drawing;
    private int _hue;

    public bool AllowClose { get; set; }

    public KidsLockForm(KidsLock owner, string hint)
    {
        _owner = owner;
        _hint = hint;
        Text = "LunchBox キッズロック";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Back;
        KeyPreview = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);
        _anim = new System.Windows.Forms.Timer { Interval = 33 };
        _anim.Tick += (_, _) => Step();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= KidsLock.N.WS_EX_TOOLWINDOW | KidsLock.N.WS_EX_TOPMOST;
            return cp;
        }
    }

    public void ShowOn(Rectangle bounds)
    {
        IntPtr h = Handle;
        KidsLock.N.SetWindowPos(h, KidsLock.N.HWND_TOPMOST, bounds.X, bounds.Y, bounds.Width, bounds.Height, 0);
        Show();
        // 拡大率の違うモニタでは大きさが変わることがあるので、出した後にもう一度合わせる
        KidsLock.N.SetWindowPos(h, KidsLock.N.HWND_TOPMOST, bounds.X, bounds.Y, bounds.Width, bounds.Height, KidsLock.N.SWP_SHOWWINDOW);
    }

    private static string PickFace()
    {
        foreach (string name in new[] { "BIZ UDPゴシック", "Yu Gothic UI", "Meiryo UI" })
        {
            try { using var f = new FontFamily(name); return name; } catch { }
        }
        return SystemFonts.DefaultFont.FontFamily.Name;
    }

    /// <summary>暗い背景で映える明るい色（色相 0〜359）</summary>
    internal static Color Bright(int hue)
    {
        double h = (hue % 360) / 60.0;
        double x = 1 - Math.Abs(h % 2 - 1);
        (double r, double g, double b) = ((int)h) switch
        {
            0 => (1.0, x, 0.0), 1 => (x, 1.0, 0.0), 2 => (0.0, 1.0, x), 3 => (0.0, x, 1.0), 4 => (x, 0.0, 1.0), _ => (1.0, 0.0, x),
        };
        // 少し白を混ぜてやわらかくする
        int C(double v) => (int)(255 * (0.25 + 0.75 * v));
        return Color.FromArgb(C(r), C(g), C(b));
    }

    // ---------- 入力（PC には届かない。ここで受けて表示するだけ） ----------

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // フックが効いていればここには来ない。届いた場合も何もさせず、表示だけする
        _owner.FallbackKey(keyData);
        return true;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        _owner.CountClick();
        string name = e.Button switch
        {
            MouseButtons.Left => "ひだりクリック",
            MouseButtons.Right => "みぎクリック",
            MouseButtons.Middle => "まんなかクリック",
            MouseButtons.XButton1 => "もどるボタン",
            MouseButtons.XButton2 => "すすむボタン",
            _ => "クリック",
        };
        Color c = Bright(_hue);
        AddPopAt(name, e.X, e.Y - 40, c, false);
        if (e.Button == MouseButtons.Left) { _drawing = true; _last = e.Location; Capture = true; Dot(e.Location, 7, c); }
        else Dot(e.Location, 22, c);   // 左以外は大きな丸のスタンプ
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!_drawing || e.Location == _last) return;
        EnsureCanvas();
        if (_canvas is null) return;
        _hue = (_hue + 2) % 360;
        using (var g = Graphics.FromImage(_canvas))
        using (var pen = new Pen(Bright(_hue), 12f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.DrawLine(pen, _last, e.Location);
        }
        var r = Rectangle.FromLTRB(Math.Min(_last.X, e.X) - 10, Math.Min(_last.Y, e.Y) - 10, Math.Max(_last.X, e.X) + 10, Math.Max(_last.Y, e.Y) + 10);
        _last = e.Location;
        Invalidate(r);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { _drawing = false; Capture = false; }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        AddPopAt(e.Delta > 0 ? "ホイール ↑" : "ホイール ↓", e.X, e.Y - 40, Bright(_hue), false);
        _hue = (_hue + 25) % 360;
    }

    private void Dot(Point p, int radius, Color c)
    {
        EnsureCanvas();
        if (_canvas is null) return;
        using (var g = Graphics.FromImage(_canvas))
        using (var b = new SolidBrush(c))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.FillEllipse(b, p.X - radius, p.Y - radius, radius * 2, radius * 2);
        }
        _hue = (_hue + 25) % 360;
        Invalidate(new Rectangle(p.X - radius - 2, p.Y - radius - 2, radius * 2 + 4, radius * 2 + 4));
    }

    private void EnsureCanvas()
    {
        if (_canvas is not null && _canvas.Size == ClientSize) return;
        if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
        var old = _canvas;
        _canvas = new Bitmap(ClientSize.Width, ClientSize.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(_canvas))
        {
            g.Clear(Back);
            if (old is not null) g.DrawImageUnscaled(old, 0, 0);
        }
        old?.Dispose();
    }

    public void ClearDrawing()
    {
        _canvas?.Dispose();
        _canvas = null;
        Invalidate();
    }

    // ---------- リアクション ----------

    /// <summary>位置を画面に対する割合で指定して出す（全モニタ共通の出し方）</summary>
    public void AddPop(string text, double rx, double ry, Color c, bool big)
        => AddPopAt(text, (float)(ClientSize.Width * rx), (float)(ClientSize.Height * ry), c, big);

    private void AddPopAt(string text, float x, float y, Color c, bool big)
    {
        if (_pops.Count >= MaxPops) _pops.RemoveAt(0);
        _pops.Add(new Pop { Text = text, X = x, Y = y, Color = c, Born = _clock.ElapsedMilliseconds, Big = big });
        if (!_anim.Enabled) _anim.Start();
        Invalidate();
    }

    private void Step()
    {
        long now = _clock.ElapsedMilliseconds;
        _pops.RemoveAll(p => now - p.Born > PopLifeMs);
        if (_pops.Count == 0) _anim.Stop();   // 何も出ていない間はタイマーを止める
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        if (_canvas is not null) g.DrawImageUnscaled(_canvas, 0, 0);
        else g.Clear(Back);

        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        float unit = Math.Max(600, ClientSize.Height) / 1080f;
        if (_pops.Count == 0 && _canvas is null)
        {
            using var f = new Font(Face, 34f * unit, FontStyle.Bold, GraphicsUnit.Pixel);
            using var b = new SolidBrush(Color.FromArgb(0x5A, 0x6A, 0x8C));
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("キーボードを おしてみよう\nマウスで おえかき できるよ", f, b, ClientRectangle, sf);
        }
        long now = _clock.ElapsedMilliseconds;
        // フォントは作り置きして、大きさの変化は拡大縮小でつける（毎回作ると描画が重くなり、連打で画面が詰まる）
        if (_fontBig is null || _fontUnit != unit)
        {
            _fontBig?.Dispose(); _fontSmall?.Dispose();
            _fontBig = new Font(Face, 230f * unit, FontStyle.Bold, GraphicsUnit.Pixel);
            _fontSmall = new Font(Face, 76f * unit, FontStyle.Bold, GraphicsUnit.Pixel);
            _fontUnit = unit;
        }
        using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        using (var b = new SolidBrush(Color.White))
        {
            foreach (var p in _pops)
            {
                float t = Math.Clamp((now - p.Born) / (float)PopLifeMs, 0f, 1f);
                // 出だしで大きくなり、少しずつ上へ動きながら消える
                float grow = t < 0.15f ? 0.6f + t / 0.15f * 0.4f : 1f;
                int alpha = t < 0.6f ? 255 : (int)(255 * (1f - (t - 0.6f) / 0.4f));
                b.Color = Color.FromArgb(Math.Clamp(alpha, 0, 255), p.Color);
                var state = g.Save();
                g.TranslateTransform(p.X, p.Y - t * 60f * unit);
                if (grow != 1f) g.ScaleTransform(grow, grow);
                g.DrawString(p.Text, p.Big ? _fontBig : _fontSmall!, b, 0f, 0f, sf);
                g.Restore(state);
            }
        }
        if (_hint.Length > 0)
        {
            using var f = new Font(Face, 16f * unit, FontStyle.Regular, GraphicsUnit.Pixel);
            using var b = new SolidBrush(Color.FromArgb(0x55, 0x60, 0x7A));
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Far };
            g.DrawString(_hint, f, b, new RectangleF(0, 0, ClientSize.Width, ClientSize.Height - 10f * unit), sf);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Alt+F4 などでは閉じない（解除キーだけ）
        if (!AllowClose && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; return; }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _anim.Stop(); _anim.Dispose();
            _canvas?.Dispose(); _canvas = null;
            _fontBig?.Dispose(); _fontSmall?.Dispose(); _fontBig = _fontSmall = null;
        }
        base.Dispose(disposing);
    }
}
