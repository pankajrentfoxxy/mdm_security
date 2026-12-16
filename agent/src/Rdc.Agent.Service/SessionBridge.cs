using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using Rdc.Agent.Core;

namespace Rdc.Agent.Service;

/// <summary>
/// Local channel to RdcSessionHost in the user's session: a named pipe (not a network port) that only SYSTEM, the service account
/// and interactive users can open; network logons are denied. The client's Windows session comes from the OS
/// (GetNamedPipeClientSessionId), never from the message. If no host is connected for the console session, one is started there.
/// </summary>
internal sealed partial class SessionBridge(AgentSettings settings, ILogger<SessionBridge> log) : BackgroundService
{
    public const string PipeName = "rdc-session-host";
    private const int WarningSeconds = 60;
    private sealed record Host(NamedPipeServerStream Pipe, StreamWriter Writer, SemaphoreSlim WriteGate);
    private readonly ConcurrentDictionary<uint, Host> _hosts = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly SemaphoreSlim _uiGate = new(1, 1);
    private readonly System.Threading.Channels.Channel<(Guid CommandId, DateTimeOffset At)> _dismissed =
        System.Threading.Channels.Channel.CreateUnbounded<(Guid, DateTimeOffset)>();

    /// <summary>The user closed a notice window; CommandWorker reports these, signed, to the backend.</summary>
    public System.Threading.Channels.ChannelReader<(Guid CommandId, DateTimeOffset At)> Dismissed => _dismissed.Reader;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var pipe = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, Security());
            try
            {
                await pipe.WaitForConnectionAsync(ct);
                if (!GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var session)) throw new Win32Exception();
                var host = new Host(pipe, new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true }, new SemaphoreSlim(1, 1));
                if (_hosts.TryRemove(session, out var old)) await old.Pipe.DisposeAsync();
                _hosts[session] = host;
                LogHostConnected(log, session);
                _ = ReadLoopAsync(session, host, ct);
            }
            catch (OperationCanceledException)
            {
                await pipe.DisposeAsync();
                throw;
            }
            catch (Exception e) when (e is IOException or Win32Exception)
            {
                await pipe.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Every line from the host is either the answer to a request (matched by command_id) or a dismissal report.
    /// A host can only answer for commands the service actually sent it; anything else is ignored.
    /// </summary>
    private async Task ReadLoopAsync(uint session, Host host, CancellationToken ct)
    {
        try
        {
            using var reader = new StreamReader(host.Pipe, leaveOpen: true);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                JsonObject? msg;
                try { msg = JsonNode.Parse(line) as JsonObject; }
                catch (System.Text.Json.JsonException) { continue; }
                if (msg is null || !Guid.TryParse(msg["command_id"]?.GetValue<string>(), out var id)) continue;
                if (msg["op"]?.GetValue<string>() == "dismissed")
                {
                    if (_shownNotices.TryRemove(id, out _)) _dismissed.Writer.TryWrite((id, DateTimeOffset.UtcNow));
                }
                else if (_pending.TryRemove(id, out var tcs)) tcs.TrySetResult(msg);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            if (_hosts.TryGetValue(session, out var current) && current == host) _hosts.TryRemove(session, out _);
        }
    }

    private readonly ConcurrentDictionary<Guid, byte> _shownNotices = new();

    private PipeSecurity Security()
    {
        var s = new PipeSecurity();
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        s.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return s;
    }

    /// <summary>Sends one request to the console session's host and waits for its answer. Null code = no host / no answer.</summary>
    private async Task<(JsonObject? Answer, string? Error)> AskAsync(Guid commandId, JsonObject request, TimeSpan timeout, CancellationToken ct)
    {
        var session = WTSGetActiveConsoleSessionId();
        if (session == 0xFFFFFFFF || !UserLoggedOn(session)) return (null, "user_not_logged_on");
        if (!_hosts.TryGetValue(session, out var host) || !host.Pipe.IsConnected)
        {
            StartHost(session);
            var until = DateTime.UtcNow.AddSeconds(15);
            while ((!_hosts.TryGetValue(session, out host) || !host.Pipe.IsConnected) && DateTime.UtcNow < until) await Task.Delay(250, ct);
            if (host is not { Pipe.IsConnected: true }) return (null, "notice_ui_unavailable");
        }
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[commandId] = tcs;
        try
        {
            await host.WriteGate.WaitAsync(ct);
            try { await host.Writer.WriteLineAsync(request.ToJsonString().AsMemory(), ct); }
            finally { host.WriteGate.Release(); }
            return (await tcs.Task.WaitAsync(timeout, ct), null);
        }
        catch (Exception e) when (e is IOException or TimeoutException or ObjectDisposedException)
        {
            _hosts.TryRemove(session, out _);
            return (null, "notice_ui_unavailable");
        }
        finally { _pending.TryRemove(commandId, out _); }
    }

    /// <summary>Warn the console user for 60 s, then lock. Codes: docs/api/failure-codes.md.</summary>
    public async Task<ExecutionResult> LockAsync(Guid commandId, CancellationToken ct, int warningSeconds = WarningSeconds, string? message = null)
    {
        await _uiGate.WaitAsync(ct);
        try
        {
            var (answer, error) = await AskAsync(commandId, new JsonObject
            {
                ["op"] = "lock", ["command_id"] = commandId.ToString(), ["warning_seconds"] = warningSeconds, ["message"] = message,
            }, TimeSpan.FromSeconds(warningSeconds + 30), ct);
            if (error is not null) return ExecutionResult.Fail(error);
            return answer!["result_code"]?.GetValue<string>() switch
            {
                "ok" => ExecutionResult.Ok,
                "session_already_locked" => ExecutionResult.Fail("session_already_locked"),
                _ => ExecutionResult.Fail("internal_error", "LockWorkStation failed"),
            };
        }
        finally { _uiGate.Release(); }
    }

    /// <summary>
    /// Shows the server-approved text in the branded RentFoxxy window. Succeeds once the window is on screen (shown_at);
    /// the user closing it is reported later through <see cref="Dismissed"/>.
    /// </summary>
    public async Task<ExecutionResult> ShowNoticeAsync(Guid commandId, string text, string supportContact, string? vendorName, CancellationToken ct)
    {
        await _uiGate.WaitAsync(ct);
        try
        {
            _shownNotices[commandId] = 0;
            var (answer, error) = await AskAsync(commandId, new JsonObject
            {
                ["op"] = "notice", ["command_id"] = commandId.ToString(), ["text"] = text, ["support_contact"] = supportContact, ["vendor_name"] = vendorName,
            }, TimeSpan.FromSeconds(30), ct);
            if (error is not null || answer!["result_code"]?.GetValue<string>() != "ok")
            {
                _shownNotices.TryRemove(commandId, out _);
                return ExecutionResult.Fail(error ?? "notice_ui_unavailable");
            }
            return ExecutionResult.Ok with { ShownAt = DateTimeOffset.UtcNow };
        }
        finally { _uiGate.Release(); }
    }

    /// <summary>Puts the Lost mode banner on the console user's screen, or takes it away (null). Asked again before every position.</summary>
    public async Task<BannerState> LostBannerAsync(string? text, CancellationToken ct)
    {
        await _uiGate.WaitAsync(ct);
        try
        {
            var id = Guid.NewGuid();
            var (answer, error) = await AskAsync(id, new JsonObject { ["op"] = "lost_banner", ["command_id"] = id.ToString(), ["text"] = text }, TimeSpan.FromSeconds(30), ct);
            return error == "user_not_logged_on" ? BannerState.NobodySignedIn
                : answer?["result_code"]?.GetValue<string>() == "ok" ? BannerState.Shown : BannerState.Failed;
        }
        finally { _uiGate.Release(); }
    }

    private void StartHost(uint session)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "RdcSessionHost.exe");
        if (!settings.MachineScope)
        {
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false }); // dev: we already are the console user
            return;
        }
        if (!WTSQueryUserToken(session, out var userToken)) { LogLaunchFailed(log, Marshal.GetLastPInvokeError()); return; }
        using (userToken)
        {
            var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>(), lpDesktop = "winsta0\\default" };
            if (!CreateEnvironmentBlock(out var env, userToken, false)) env = IntPtr.Zero;
            try
            {
                const uint CREATE_UNICODE_ENVIRONMENT = 0x400;
                if (!CreateProcessAsUserW(userToken, exe, null, IntPtr.Zero, IntPtr.Zero, false, CREATE_UNICODE_ENVIRONMENT, env,
                        AppContext.BaseDirectory, ref si, out var pi))
                {
                    LogLaunchFailed(log, Marshal.GetLastPInvokeError());
                    return;
                }
                CloseHandle(pi.hProcess);
                CloseHandle(pi.hThread);
            }
            finally { if (env != IntPtr.Zero) DestroyEnvironmentBlock(env); }
        }
    }

    private static bool UserLoggedOn(uint session)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, session, 5 /* WTSUserName */, out var buf, out _)) return false;
        try { return !string.IsNullOrEmpty(Marshal.PtrToStringUni(buf)); }
        finally { WTSFreeMemory(buf); }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Session host connected from Windows session {Session}")]
    private static partial void LogHostConnected(ILogger l, uint session);
    [LoggerMessage(Level = LogLevel.Error, Message = "Could not start the session host (Win32 error {Error})")]
    private static partial void LogLaunchFailed(ILogger l, int error);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool WTSQueryUserToken(uint sessionId, out SafeAccessTokenHandle token);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("userenv.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, SafeAccessTokenHandle token, bool inherit);

    [DllImport("userenv.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, string application, string? commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint creationFlags, IntPtr environment, string currentDirectory, ref STARTUPINFOW startupInfo,
        out PROCESS_INFORMATION processInformation);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CloseHandle(IntPtr handle);
}
