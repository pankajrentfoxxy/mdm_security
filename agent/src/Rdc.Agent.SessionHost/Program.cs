using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace Rdc.Agent.SessionHost;

/// <summary>
/// Runs in the interactive user session (started by the service on demand, see SessionBridge). Connects to the service's
/// named pipe, and on a lock request shows a 60-second warning, then calls LockWorkStation() — the normal Windows lock;
/// the user unlocks with their own credentials as usual. It collects nothing and has no network access of its own.
/// </summary>
internal static partial class Program
{
    public const string PipeName = "rdc-session-host";
    private static volatile bool _locked;

    [STAThread]
    private static int Main()
    {
        using var single = new Mutex(true, @"Local\RdcSessionHost", out var first);
        if (!first) return 0;
        ApplicationConfiguration.Initialize();
        SystemEvents.SessionSwitch += (_, e) =>
        {
            if (e.Reason == SessionSwitchReason.SessionLock) _locked = true;
            else if (e.Reason == SessionSwitchReason.SessionUnlock) _locked = false;
        };
        var ui = new Form { ShowInTaskbar = false, WindowState = FormWindowState.Minimized, Visible = false };
        _ = ui.Handle; // creates the UI thread's window so pipe work can marshal onto it
        var sync = SynchronizationContext.Current!;
        _ = Task.Run(() => PipeLoopAsync(sync));
        Application.Run();
        return 0;
    }

    private static async Task PipeLoopAsync(SynchronizationContext ui)
    {
        while (true)
        {
            try
            {
                await using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(10_000);
                using var reader = new StreamReader(pipe);
                await using var writer = new StreamWriter(pipe) { AutoFlush = true };
                while (await reader.ReadLineAsync() is { } line)
                {
                    var req = JsonNode.Parse(line)!.AsObject();
                    if (req["op"]?.GetValue<string>() != "lock") continue;
                    var code = _locked ? "session_already_locked" : await WarnThenLockAsync(ui, req["warning_seconds"]?.GetValue<int>() ?? 60);
                    await writer.WriteLineAsync(new JsonObject { ["command_id"] = req["command_id"]?.GetValue<string>(), ["result_code"] = code }.ToJsonString());
                }
            }
            catch (Exception e) when (e is IOException or TimeoutException or JsonException or UnauthorizedAccessException) { }
            await Task.Delay(TimeSpan.FromSeconds(10));
        }
    }

    private static Task<string> WarnThenLockAsync(SynchronizationContext ui, int seconds)
    {
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Post(_ =>
        {
            var form = new LockWarning(seconds);
            form.FormClosed += (_, _) => done.TrySetResult(LockWorkStation() ? "ok" : "internal_error");
            form.Show();
            form.Activate();
        }, null);
        return done.Task;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LockWorkStation();
}

/// <summary>The 60-second warning. Neutral wording (spec "Safety UX"); the lock happens when the countdown ends or on "Lock now".</summary>
internal sealed class LockWarning : Form
{
    public const string Message = "Your administrator has requested this device be locked. Save your work.";
    private int _remaining;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };

    public LockWarning(int seconds)
    {
        _remaining = seconds;
        Text = "RentFoxxy Device Control";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ControlBox = false;
        TopMost = true;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(20);
        Font = new Font("Segoe UI", 11f);
        AccessibleName = Message;

        var message = new Label { Text = Message, AutoSize = true, MaximumSize = new Size(440, 0) };
        var countdown = new Label { AutoSize = true, Margin = new Padding(0, 12, 0, 12) };
        var lockNow = new Button { Text = "Lock now", AutoSize = true };
        lockNow.Click += (_, _) => Close();
        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true };
        layout.Controls.AddRange([message, countdown, lockNow]);
        Controls.Add(layout);
        AcceptButton = lockNow;

        void Tick()
        {
            countdown.Text = $"This device will lock in {_remaining} seconds. Unlock it afterwards as usual.";
            if (_remaining-- <= 0) Close();
        }
        _timer.Tick += (_, _) => Tick();
        Tick();
        _timer.Start();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Dispose();
        base.OnFormClosed(e);
    }
}
