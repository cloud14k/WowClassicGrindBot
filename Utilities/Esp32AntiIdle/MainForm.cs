using System.Diagnostics;
using System.Text.Json;
using System.Runtime.InteropServices;
using HidShared;

namespace Esp32AntiIdle;

internal sealed class MainForm : Form
{
    private readonly ComboBox ports = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 };
    private readonly Button refresh = new() { Text = "刷新串口", AutoSize = true };
    private readonly Button connect = new() { Text = "连接", AutoSize = true };
    private readonly Button start = new() { Text = "开始", AutoSize = true, Enabled = false };
    private readonly Button stop = new() { Text = "停止", AutoSize = true, Enabled = false };
    private readonly NumericUpDown minSeconds = new() { Minimum = 5, Maximum = 3600, Value = 30, Width = 80 };
    private readonly NumericUpDown maxSeconds = new() { Minimum = 5, Maximum = 3600, Value = 60, Width = 80 };
    private readonly CheckBox movement = new() { Text = "随机前后移动（W / S）", AutoSize = true, Checked = true };
    private readonly NumericUpDown duration = new() { Minimum = 50, Maximum = 1500, Increment = 50, Value = 400, Width = 80 };
    private readonly CheckBox mouse = new() { Text = "随机移动鼠标并点击左键", AutoSize = true, Checked = true };
    private readonly NumericUpDown macroInterval = new() { Minimum = 0.2m, Maximum = 60, DecimalPlaces = 1, Increment = 0.1m, Value = 2, Width = 70 };
    private readonly ComboBox qCount = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 65 };
    private readonly Label macroStatus = new() { Text = "F4 宏：未启用", AutoSize = true, Padding = new Padding(0, 7, 0, 0) };
    private readonly Label status = new() { Text = "未连接", AutoSize = true };
    private readonly TextBox log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill };
    private HidClient? client;
    private CancellationTokenSource? runCancellation;
    private Task? runTask;
    private CancellationTokenSource? macroCancellation;
    private Task? macroTask;
    private bool hotkeyRegistered;
    private bool busy, closing;
    private static readonly JsonSerializerOptions SettingsJsonOptions = new() { WriteIndented = true };
    private const int HotkeyId = 1;
    private const int WmHotkey = 0x0312;

    public MainForm()
    {
        Text = "ESP32 防掉线小工具";
        ClientSize = new Size(650, 500);
        MinimumSize = new Size(650, 500);
        StartPosition = FormStartPosition.CenterScreen;
        FlowLayoutPanel options = new() { Dock = DockStyle.Top, Height = 260, Padding = new Padding(12), FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
        FlowLayoutPanel connection = Row();
        connection.Controls.AddRange([new Label { Text = "ESP32 串口", AutoSize = true, Padding = new Padding(0, 7, 0, 0) }, ports, refresh, connect]);
        FlowLayoutPanel interval = Row();
        interval.Controls.AddRange([new Label { Text = "随机间隔（秒）", AutoSize = true, Padding = new Padding(0, 7, 0, 0) }, minSeconds, new Label { Text = "至", AutoSize = true, Padding = new Padding(0, 7, 0, 0) }, maxSeconds]);
        FlowLayoutPanel moveRow = Row();
        moveRow.Controls.AddRange([movement, new Label { Text = "每次毫秒", AutoSize = true, Padding = new Padding(0, 7, 0, 0) }, duration]);
        FlowLayoutPanel actions = Row();
        actions.Controls.AddRange([start, stop, status]);
        qCount.Items.AddRange(["2", "3", "随机 2 或 3"]);
        qCount.Width = 100;
        qCount.SelectedIndex = 2;
        FlowLayoutPanel macroRow = Row();
        macroRow.Controls.AddRange([new Label { Text = "F4 宏：Q 次数", AutoSize = true, Padding = new Padding(0, 7, 0, 0) }, qCount,
            new Label { Text = "间隔（秒）", AutoSize = true, Padding = new Padding(0, 7, 0, 0) }, macroInterval, macroStatus]);
        options.Controls.AddRange([connection, interval, moveRow, mouse, actions, macroRow]);
        Controls.Add(log);
        Controls.Add(options);
        refresh.Click += (_, _) => RefreshPorts();
        connect.Click += async (_, _) => await ToggleConnectionAsync();
        start.Click += (_, _) => StartRun();
        stop.Click += async (_, _) => await StopRunAsync();
        FormClosing += OnClosing;
        Shown += (_, _) =>
        {
            hotkeyRegistered = RegisterHotKey(Handle, HotkeyId, 0x4000, 0x73);
            Log(hotkeyRegistered ? "全局热键 F4 已注册。" : "无法注册 F4，可能被其他程序占用；宏不可用。");
        };
        RefreshPorts();
        LoadSettings();
        Log("仅在魔兽世界窗口处于前台时执行；鼠标只点击左键。请先选择安全位置。");
    }

    private static FlowLayoutPanel Row() => new() { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 4) };
    private void Log(string message) => log.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
    private void RefreshPorts()
    {
        string? selected = ports.SelectedItem as string;
        ports.Items.Clear();
        ports.Items.AddRange(HidPortDiscovery.GetPortNames());
        if (selected is not null && ports.Items.Contains(selected)) ports.SelectedItem = selected;
        else if (ports.Items.Count > 0) ports.SelectedIndex = 0;
    }

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Esp32AntiIdle", "settings.json");

    private sealed class Settings
    {
        public string? Port { get; set; }
        public int MinSeconds { get; set; } = 30;
        public int MaxSeconds { get; set; } = 60;
        public bool Movement { get; set; } = true;
        public int Duration { get; set; } = 400;
        public bool Mouse { get; set; } = true;
        public int QCountIndex { get; set; } = 2;
        public decimal MacroInterval { get; set; } = 2;
    }

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            Settings? settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath));
            if (settings is null) throw new JsonException("配置为空");
            if (settings.MinSeconds < 5 || settings.MaxSeconds > 3600 || settings.MinSeconds > settings.MaxSeconds ||
                settings.Duration < 50 || settings.Duration > 1500 || settings.QCountIndex < 0 || settings.QCountIndex > 2 ||
                settings.MacroInterval < 0.2m || settings.MacroInterval > 60)
                throw new JsonException("配置值超出允许范围");
            minSeconds.Value = settings.MinSeconds;
            maxSeconds.Value = settings.MaxSeconds;
            movement.Checked = settings.Movement;
            duration.Value = settings.Duration;
            mouse.Checked = settings.Mouse;
            qCount.SelectedIndex = settings.QCountIndex;
            macroInterval.Value = settings.MacroInterval;
            if (settings.Port is not null && ports.Items.Contains(settings.Port)) ports.SelectedItem = settings.Port;
            Log("已恢复上次保存的设置。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log($"读取设置失败，使用默认值：{ex.Message}");
        }
    }

    private void SaveSettings()
    {
        try
        {
            Settings settings = new()
            {
                Port = ports.SelectedItem as string,
                MinSeconds = (int)minSeconds.Value, MaxSeconds = (int)maxSeconds.Value,
                Movement = movement.Checked, Duration = (int)duration.Value, Mouse = mouse.Checked,
                QCountIndex = qCount.SelectedIndex, MacroInterval = macroInterval.Value
            };
            string path = SettingsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, SettingsJsonOptions));
            File.Move(temporary, path, true);
            Log("设置已保存。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"设置保存失败：{ex.Message}");
        }
    }

    private void UpdateControls()
    {
        bool connected = client?.IsConnected == true;
        bool running = runTask is not null;
        bool macroRunning = macroTask is not null;
        ports.Enabled = refresh.Enabled = !busy && !connected && !running && !macroRunning;
        connect.Enabled = !busy && !running && !macroRunning;
        connect.Text = connected ? "断开" : "连接";
        start.Enabled = !busy && connected && !running && !macroRunning;
        stop.Enabled = !busy && running;
        minSeconds.Enabled = maxSeconds.Enabled = movement.Enabled = duration.Enabled = mouse.Enabled = !running && !busy;
        qCount.Enabled = macroInterval.Enabled = !macroRunning && !busy;
        macroStatus.Text = macroRunning ? "F4 宏：已启用" : "F4 宏：未启用";
        status.Text = running ? "运行中" : connected ? "已连接" : "未连接";
    }

    private async Task ToggleConnectionAsync()
    {
        if (busy) return;
        busy = true; UpdateControls();
        try
        {
            if (client is not null) await DisconnectAsync();
            else
            {
                if (ports.SelectedItem is not string port) { Log("请选择 ESP32 的 CDC 串口。"); return; }
                HidClient opened = new(port, IsWowForeground);
                client = opened;
                opened.ConnectionLost += OnConnectionLost;
                await opened.ProbeAsync();
                Log($"已连接 {port}。");
            }
        }
        catch (Exception ex)
        {
            Log($"连接失败：{ex.Message}");
            await DisconnectAsync();
        }
        finally { busy = false; UpdateControls(); }
    }

    private void OnConnectionLost(Exception ex)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(async () => { Log($"连接中断：{ex.Message}"); await StopRunAsync(); await StopMacroAsync(); await DisconnectAsync(); UpdateControls(); }); }
        catch (InvalidOperationException) { }
    }

    private void StartRun()
    {
        if (client is null || runTask is not null) return;
        int min = (int)minSeconds.Value, max = (int)maxSeconds.Value;
        if (min > max) { Log("最小间隔不能大于最大间隔。"); return; }
        SaveSettings();
        bool allowMovement = movement.Checked;
        bool allowMouse = mouse.Checked;
        int moveDuration = (int)duration.Value;
        runCancellation = new CancellationTokenSource();
        runTask = RunAsync(client, min, max, allowMovement, allowMouse, moveDuration, runCancellation.Token);
        UpdateControls();
        Log("已开始。切换到魔兽世界窗口后执行；失去前台焦点时暂停。");
        _ = ObserveRunAsync(runTask);
    }

    private async Task ObserveRunAsync(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log($"运行停止：{ex.Message}"); }
        finally
        {
            if (ReferenceEquals(runTask, task))
            {
                runTask = null;
                runCancellation?.Dispose(); runCancellation = null;
                UpdateControls();
                Log("已停止；已尝试释放按键。");
            }
        }
    }

    private async Task StopRunAsync()
    {
        Task? task = runTask;
        runCancellation?.Cancel();
        if (task is not null) { try { await task; } catch (Exception) { } }
    }

    private async Task RunAsync(HidClient hid, int min, int max, bool allowMovement, bool allowMouse, int moveDuration, CancellationToken token)
    {
        bool wasForeground = false;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!IsWowForeground())
                {
                    if (wasForeground) { Log("游戏已失去焦点，暂停动作。"); wasForeground = false; }
                    await Task.Delay(250, token);
                    continue;
                }
                if (!wasForeground) { Log("检测到游戏前台，等待下一次动作。"); wasForeground = true; }
                int delay = Random.Shared.Next(min, max + 1);
                for (int elapsed = 0; elapsed < delay * 1000; elapsed += 250)
                {
                    await Task.Delay(Math.Min(250, delay * 1000 - elapsed), token);
                    if (!IsWowForeground()) break;
                }
                if (!IsWowForeground()) continue;
                try
                {
                    int action = Random.Shared.Next(1 + (allowMovement ? 1 : 0) + (allowMouse ? 1 : 0));
                    if (allowMovement && action == 1)
                    {
                        await HoldWhileForegroundAsync(hid, 'W', moveDuration, token);
                        await Task.Delay(150, token);
                        await HoldWhileForegroundAsync(hid, 'S', moveDuration, token);
                        Log($"短按前后各 {moveDuration} 毫秒。");
                    }
                    else if (allowMouse && action == (allowMovement ? 2 : 1))
                    {
                        int x = Random.Shared.Next(-30, 31), y = Random.Shared.Next(-20, 21);
                        await hid.MoveRelativeAsync(x, y, token: token);
                        if (!IsWowForeground()) throw new OperationCanceledException();
                        try
                        {
                            await hid.MouseButtonAsync(1, true, token);
                            await Task.Delay(Random.Shared.Next(50, 101), token);
                        }
                        finally { await hid.MouseButtonAsync(1, false, CancellationToken.None); }
                        Log($"鼠标相对移动 ({x}, {y}) 并点击左键。");
                    }
                    else
                    {
                        await HoldWhileForegroundAsync(hid, 0x20, Random.Shared.Next(60, 121), token);
                        Log("跳跃。");
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && !IsWowForeground()) { }
            }
        }
        finally
        {
            try { await hid.ReleaseAllAsync(); }
            catch (Exception ex) { Log($"释放按键失败：{ex.Message}。请检查设备连接。"); }
        }
    }

    private static async Task HoldWhileForegroundAsync(HidClient hid, int key, int milliseconds, CancellationToken token)
    {
        if (!IsWowForeground()) throw new OperationCanceledException();
        // An unconfirmed key-down can still have reached the device; always send a release.
        try
        {
            await hid.KeyDownAsync(key, token);
            for (int elapsed = 0; elapsed < milliseconds; elapsed += 25)
            {
                await Task.Delay(Math.Min(25, milliseconds - elapsed), token);
                if (!IsWowForeground()) break;
            }
        }
        finally { await hid.KeyUpAsync(key, CancellationToken.None); }
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == WmHotkey && message.WParam.ToInt32() == HotkeyId)
        {
            if (macroTask is not null) _ = StopMacroAsync();
            else if (!IsWowForeground()) Log("请先将魔兽世界切到前台，再按 F4 启动宏。");
            else if (client?.IsConnected != true || busy) Log("请先连接 ESP32。");
            else if (runTask is not null) Log("请先停止防掉线动作，再启动 F4 宏。");
            else StartMacro();
        }
        base.WndProc(ref message);
    }

    private void StartMacro()
    {
        if (client is null || macroTask is not null) return;
        SaveSettings();
        int count = qCount.SelectedIndex == 2 ? 0 : qCount.SelectedIndex + 2;
        int intervalMs = (int)(macroInterval.Value * 1000);
        macroCancellation = new CancellationTokenSource();
        macroTask = RunMacroAsync(client, count, intervalMs, macroCancellation.Token);
        UpdateControls();
        Log("F4 宏已启用；再次按 F4 停止。失焦时暂停并在回到游戏后重新开始一轮。");
        _ = ObserveMacroAsync(macroTask);
    }

    private async Task ObserveMacroAsync(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log($"F4 宏运行失败：{ex.Message}"); }
        finally
        {
            if (ReferenceEquals(macroTask, task))
            {
                macroTask = null;
                macroCancellation?.Dispose(); macroCancellation = null;
                UpdateControls();
                Log("F4 宏已停止；已尝试释放按键。");
            }
        }
    }

    private async Task StopMacroAsync()
    {
        Task? task = macroTask;
        macroCancellation?.Cancel();
        if (task is not null) { try { await task; } catch (Exception) { } }
    }

    private async Task RunMacroAsync(HidClient hid, int count, int intervalMs, CancellationToken token)
    {
        try
        {
            while (true)
            {
                while (!IsWowForeground()) await Task.Delay(100, token);
                int qTotal = count == 0 ? Random.Shared.Next(2, 4) : count;
                bool interrupted = false;
                for (int index = 0; index <= qTotal; index++)
                {
                    if (!IsWowForeground()) { interrupted = true; break; }
                    int key = index == qTotal ? 'X' : 'Q';
                    try { await HoldWhileForegroundAsync(hid, key, 60, token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && !IsWowForeground()) { interrupted = true; break; }
                    Log($"F4 宏：{(char)key}");
                    // Count the interval between key-down events, including the key hold.
                    for (int elapsed = 60; elapsed < intervalMs; elapsed += 100)
                    {
                        await Task.Delay(Math.Min(100, intervalMs - elapsed), token);
                        if (!IsWowForeground()) { interrupted = true; break; }
                    }
                    if (interrupted) break;
                }
            }
        }
        finally
        {
            try { await hid.ReleaseAllAsync(); }
            catch (Exception ex) { Log($"宏释放按键失败：{ex.Message}。请检查设备连接。"); }
        }
    }

    private async Task DisconnectAsync()
    {
        HidClient? old = client; client = null;
        if (old is null) return;
        old.ConnectionLost -= OnConnectionLost;
        try { await old.ReleaseAllAsync(); } catch (Exception ex) { Log($"释放按键失败：{ex.Message}"); }
        try { await old.DisposeAsync(); } catch (Exception ex) { Log($"关闭串口失败：{ex.Message}"); }
        Log("已断开。");
    }

    private async void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (closing) return;
        e.Cancel = true; closing = true; Enabled = false;
        if (hotkeyRegistered) { UnregisterHotKey(Handle, HotkeyId); hotkeyRegistered = false; }
        await StopRunAsync();
        await StopMacroAsync();
        await DisconnectAsync();
        Close();
    }

    private static bool IsWowForeground()
    {
        IntPtr window = GetForegroundWindow();
        if (window == IntPtr.Zero) return false;
        if (GetWindowThreadProcessId(window, out uint id) == 0 || id == 0) return false;
        try
        {
            using Process process = Process.GetProcessById((int)id);
            string name = process.ProcessName;
            return name.Equals("Wow", StringComparison.OrdinalIgnoreCase) || name.Equals("WowClassic", StringComparison.OrdinalIgnoreCase) || name.Equals("WowClassicT", StringComparison.OrdinalIgnoreCase) || name.Equals("Wow-64", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnregisterHotKey(IntPtr window, int id);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}




