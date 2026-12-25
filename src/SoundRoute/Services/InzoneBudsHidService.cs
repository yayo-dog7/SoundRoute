using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SoundRoute.Services;

/// <summary>Phase 5.2: buds presence as reported by the dongle itself.</summary>
public enum InzoneBudsPresenceState
{
    /// <summary>No trustworthy answer yet (open failure, I/O error, ...).
    /// Never treated as an in/out edge.</summary>
    Unknown,

    /// <summary>At least one bud reports a battery percent != 0xFF.</summary>
    OutOfCase,

    /// <summary>Both buds report 0xFF, or the dongle accepted the query
    /// but did not answer (its behaviour with both buds in the case).</summary>
    InCase,

    /// <summary>No VID_054C/PID_0EC2 HID interface is present.</summary>
    DongleMissing,

    /// <summary>The HID collection exists but could not be opened
    /// (typically INZONE Hub holding it). Shown in the footer.</summary>
    AccessDenied
}

/// <summary>One HID battery-query result. Percent values are the raw
/// bytes from the reply (0xFF = in case), null when no reply.</summary>
public sealed record InzoneBudsHidResult(
    InzoneBudsPresenceState State,
    byte? LeftPercent,
    byte? RightPercent,
    byte? CasePercent,
    string Detail)
{
    public static InzoneBudsHidResult Unknown(string detail) =>
        new(InzoneBudsPresenceState.Unknown, null, null, null, detail);
}

/// <summary>
/// Phase 5.2: INZONE Buds presence detection via the dongle HID battery
/// query — the method the existing tools use. Endpoint state cannot do
/// this: on the real PC the Game endpoint stays Active and the Chat
/// endpoints stay Disabled whether the buds are in the case or not
/// (verified 2026-12-25).
///
/// Protocol (public sources, see README_phase5_2.md): dongle
/// VID_054C/PID_0EC2, vendor HID collection usage page 0xFF04, report
/// 0x02 (64 bytes). Battery GET = Sony HCI event 0x04, type 0x01,
/// addr 0x41, transaction id + byte-sum checksum. Reply payload is
/// [status][percent] for left bud, right bud, then case; percent 0xFF
/// means that bud is in the case, and with both buds in the case the
/// dongle does not answer at all.
///
/// The collection is opened share-read/write so INZONE Hub can keep
/// using it; if the open still fails the state is AccessDenied and the
/// caller shows that instead of guessing. Polling runs on a background
/// task; the in-case query waits out its reply timeout there, never on
/// the UI thread.
/// </summary>
public sealed class InzoneBudsHidService : IDisposable
{
    private const ushort VendorId = 0x054C;
    private const ushort ProductId = 0x0EC2;
    private const ushort VendorUsagePage = 0xFF04;
    private const int ReportLength = 64;
    private const int ReplyTimeoutMs = 1200;

    private readonly LocalLogger _logger;
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private FileStream? _stream;
    private string? _streamPath;
    private int _inputReportLength = ReportLength;
    private int _outputReportLength = ReportLength;
    private ushort _tid = 1;
    private string _lastCandidateSignature = string.Empty;
    private bool _disposed;

    public InzoneBudsHidService(LocalLogger logger)
    {
        _logger = logger;
    }

    /// <summary>Latest query result (Unknown until the first poll).</summary>
    public InzoneBudsHidResult Latest { get; private set; } =
        InzoneBudsHidResult.Unknown("not polled yet");

    /// <summary>Raised on the polling thread when the result signature
    /// (state / percents / detail) changes.</summary>
    public event EventHandler<InzoneBudsHidResult>? Changed;

    public void Start()
    {
        lock (_lock)
        {
            if (_disposed || _loop is { IsCompleted: false })
                return;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _loop = Task.Run(() => PollLoopAsync(token), token);
            _logger.Info("INZONE HID presence polling started.");
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? loop;
        lock (_lock)
        {
            cts = _cts;
            loop = _loop;
            _cts = null;
            _loop = null;
        }
        try { cts?.Cancel(); } catch { /* best effort */ }
        // Wait briefly so a Stop -> Start (settings toggle) cannot
        // leave two loops querying the dongle, or none. Reads/writes
        // observe the token, so this normally returns at once.
        try { loop?.Wait(TimeSpan.FromSeconds(2)); }
        catch { /* best effort */ }
        cts?.Dispose();
        CloseStream();
    }

    private async Task PollLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            InzoneBudsHidResult result;
            try
            {
                result = await QueryOnceAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                result = InzoneBudsHidResult.Unknown($"poll failed: {ex.Message}");
            }

            if (result != Latest)
            {
                Latest = result;
                _logger.Info(
                    $"INZONE HID: state={result.State} " +
                    $"L={FormatPercent(result.LeftPercent)} " +
                    $"R={FormatPercent(result.RightPercent)} " +
                    $"case={FormatPercent(result.CasePercent)} ({result.Detail})");
                try { Changed?.Invoke(this, result); }
                catch { /* subscriber errors must not kill polling */ }
            }

            // In-case queries already waited out the reply timeout;
            // missing/denied dongles retry slowly to avoid log spam
            // and needless contention with INZONE Hub.
            var delayMs = result.State switch
            {
                InzoneBudsPresenceState.OutOfCase => 1500,
                InzoneBudsPresenceState.InCase => 800,
                _ => 3000
            };
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static string FormatPercent(byte? percent) =>
        percent == null ? "-" : percent == 0xFF ? "FF" : $"{percent}%";

    private async Task<InzoneBudsHidResult> QueryOnceAsync(CancellationToken token)
    {
        var paths = EnumerateDongleHidPaths();
        if (paths.Count == 0)
        {
            CloseStream();
            return new InzoneBudsHidResult(
                InzoneBudsPresenceState.DongleMissing, null, null, null,
                "no VID_054C/PID_0EC2 HID interface");
        }

        if (_stream == null || _streamPath == null ||
            !paths.Contains(_streamPath, StringComparer.OrdinalIgnoreCase))
        {
            CloseStream();
            var openError = TryOpenVendorCollection(paths);
            if (openError != null)
                return openError;
        }

        var stream = _stream!;
        var tid = NextTid();
        var request = BuildBatteryGetRequest(tid, _outputReportLength);
        try
        {
            HidD_FlushQueue(stream.SafeFileHandle);
            using (var writeCts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                writeCts.CancelAfter(500);
                await stream.WriteAsync(request, writeCts.Token).ConfigureAwait(false);
                await stream.FlushAsync(writeCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            CloseStream();
            return InzoneBudsHidResult.Unknown($"HID write failed: {ex.Message}");
        }

        // Read until the matching battery reply or the timeout. With
        // both buds in the case the dongle simply never answers.
        var deadline = DateTime.UtcNow.AddMilliseconds(ReplyTimeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            if (remaining <= 0)
                break;
            var buffer = new byte[_inputReportLength];
            int read;
            try
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                readCts.CancelAfter(remaining);
                read = await stream.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                break; // reply timeout -> no answer
            }
            catch (Exception ex)
            {
                CloseStream();
                return InzoneBudsHidResult.Unknown($"HID read failed: {ex.Message}");
            }

            if (read <= 0)
            {
                CloseStream();
                return InzoneBudsHidResult.Unknown("HID read returned 0 bytes");
            }
            if (TryParseBatteryReply(buffer, read, tid, out var payload))
            {
                var left = payload[1];
                var right = payload[3];
                var casePercent = payload[5];
                var present = left != 0xFF || right != 0xFF;
                return new InzoneBudsHidResult(
                    present
                        ? InzoneBudsPresenceState.OutOfCase
                        : InzoneBudsPresenceState.InCase,
                    left, right, casePercent,
                    present ? "battery reply: bud out of case"
                            : "battery reply: both buds in case");
            }
            // Unrelated report (dongle notification etc.): keep reading
            // until the deadline.
        }

        return new InzoneBudsHidResult(
            InzoneBudsPresenceState.InCase, null, null, null,
            "no reply (both buds in case)");
    }

    private ushort NextTid()
    {
        // tid 1 is used by the dongle's own notifications.
        _tid = (ushort)(_tid + 1);
        if (_tid <= 1)
            _tid = 2;
        return _tid;
    }

    private static byte[] BuildBatteryGetRequest(ushort tid, int reportLength)
    {
        var req = new byte[Math.Max(ReportLength, reportLength)];
        req[0] = 0x02;          // HID report id
        req[1] = 12;            // HCI packet byte count (no payload)
        req[2] = 0x01;          // HCI command
        req[3] = 0x00;
        req[4] = 0xFC;          // vendor opcode 0xFC00
        req[5] = 8;             // 8 + payload length
        req[6] = 0x96;
        req[7] = 0xC3;
        req[8] = 0x41;          // addr: PC -> headset
        req[9] = 0x04;          // event: battery info
        req[10] = 0x01;         // type: GET
        req[11] = (byte)tid;
        req[12] = (byte)(tid >> 8);
        var sum = 0;
        for (var i = 6; i <= 12; i++)
            sum += req[i];
        req[13] = (byte)sum;    // checksum over [96 C3 .. tid hi]
        return req;
    }

    private static bool TryParseBatteryReply(
        byte[] buffer, int read, ushort tid, out byte[] payload)
    {
        payload = [];
        if (read < 15 || buffer[0] != 0x02)
            return false;
        int len = buffer[1];    // HCI packet byte count
        if (len < 12 || len > 62 || read < len + 2)
            return false;
        // HCI event packet: [04][FF][len][00][96 C3][addr][event]
        // [type][tid lo][tid hi][payload][sum]; in the HID report it
        // starts at offset 2, so payload starts at offset 13 and the
        // checksum byte is at offset len + 1.
        if (buffer[2] != 0x04 || buffer[3] != 0xFF || buffer[5] != 0x00 ||
            buffer[6] != 0x96 || buffer[7] != 0xC3)
            return false;
        if ((buffer[8] >> 4) != 0x1)
            return false;       // must be addressed to the PC
        var sum = 0;
        for (var i = 5; i <= len; i++)
            sum += buffer[i];
        if ((byte)sum != buffer[len + 1])
            return false;
        if (buffer[9] != 0x04)  // battery info event
            return false;
        if (buffer[10] != 0x10 && buffer[10] != 0xA0)
            return false;       // RET reply / active notification
        var replyTid = (ushort)(buffer[11] | (buffer[12] << 8));
        if (replyTid != tid)
            return false;
        var payloadLength = len + 1 - 13;
        if (payloadLength < 6)
            return false;       // need left/right/case [status][percent]
        payload = buffer[13..(13 + payloadLength)];
        return true;
    }

    /// <summary>Open the vendor collection (usage page 0xFF04) among the
    /// dongle's HID interfaces. Returns null on success, otherwise the
    /// result to report (access denied / unknown).</summary>
    private InzoneBudsHidResult? TryOpenVendorCollection(IReadOnlyList<string> paths)
    {
        var diagnostics = new List<string>();
        var lastError = 0;
        foreach (var path in paths)
        {
            var handle = CreateFileW(
                path,
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                FileFlagOverlapped,
                IntPtr.Zero);
            if (handle.IsInvalid)
            {
                lastError = Marshal.GetLastWin32Error();
                diagnostics.Add($"open failed win32={lastError}");
                handle.Dispose();
                continue;
            }

            try
            {
                var attributes = new HiddAttributes { Size = Marshal.SizeOf<HiddAttributes>() };
                if (!HidD_GetAttributes(handle, ref attributes) ||
                    attributes.VendorId != VendorId ||
                    attributes.ProductId != ProductId)
                {
                    diagnostics.Add(
                        $"attrs VID={attributes.VendorId:X4} PID={attributes.ProductId:X4}");
                    handle.Dispose();
                    continue;
                }
                if (!HidD_GetPreparsedData(handle, out var preparsed) ||
                    preparsed == IntPtr.Zero)
                {
                    diagnostics.Add("no preparsed data");
                    handle.Dispose();
                    continue;
                }
                try
                {
                    var caps = new HidpCaps();
                    if (HidP_GetCaps(preparsed, ref caps) < 0)
                    {
                        diagnostics.Add("HidP_GetCaps failed");
                        handle.Dispose();
                        continue;
                    }
                    diagnostics.Add(
                        $"page={caps.UsagePage:X4} usage={caps.Usage:X4} " +
                        $"in={caps.InputReportByteLength} out={caps.OutputReportByteLength}");
                    if (caps.UsagePage != VendorUsagePage ||
                        caps.OutputReportByteLength < ReportLength ||
                        caps.InputReportByteLength < 15)
                    {
                        handle.Dispose();
                        continue;
                    }
                    _inputReportLength = Math.Max(ReportLength, (int)caps.InputReportByteLength);
                    _outputReportLength = Math.Max(ReportLength, (int)caps.OutputReportByteLength);
                    _stream = new FileStream(
                        handle, FileAccess.ReadWrite,
                        Math.Max(_inputReportLength, _outputReportLength),
                        isAsync: true);
                    _streamPath = path;
                    _logger.Info(
                        $"INZONE HID vendor collection opened: page=FF04 " +
                        $"in={_inputReportLength} out={_outputReportLength}");
                    return null;
                }
                finally
                {
                    HidD_FreePreparsedData(preparsed);
                }
            }
            catch (Exception ex)
            {
                diagnostics.Add($"open exception: {ex.Message}");
                handle.Dispose();
            }
        }

        var signature = string.Join("; ", diagnostics);
        if (signature != _lastCandidateSignature)
        {
            _lastCandidateSignature = signature;
            _logger.Warn($"INZONE HID: no usable vendor collection. {signature}");
        }
        // ERROR_ACCESS_DENIED / ERROR_SHARING_VIOLATION: another app
        // (INZONE Hub) holds the collection. Say so; never guess.
        if (lastError is 5 or 32)
        {
            return new InzoneBudsHidResult(
                InzoneBudsPresenceState.AccessDenied, null, null, null,
                $"HID open denied (win32={lastError}); INZONE Hub may hold it");
        }
        return InzoneBudsHidResult.Unknown(
            $"no usable FF04 collection ({signature})");
    }

    private void CloseStream()
    {
        try { _stream?.Dispose(); } catch { /* best effort */ }
        _stream = null;
        _streamPath = null;
    }

    /// <summary>Present HID interface paths for VID_054C/PID_0EC2 via
    /// cfgmgr32 (same API the Phase 5.1 PnP diagnostic uses).</summary>
    private List<string> EnumerateDongleHidPaths()
    {
        var paths = new List<string>();
        try
        {
            HidD_GetHidGuid(out var hidGuid);
            const uint presentOnly = 0; // CM_GET_DEVICE_INTERFACE_LIST_PRESENT
            if (CM_Get_Device_Interface_List_SizeW(
                    out var size, ref hidGuid, null, presentOnly) != 0 || size == 0)
                return paths;
            var buffer = new char[size];
            if (CM_Get_Device_Interface_ListW(
                    ref hidGuid, null, buffer, size, presentOnly) != 0)
                return paths;
            foreach (var path in new string(buffer)
                         .Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (path.Contains("vid_054c", StringComparison.OrdinalIgnoreCase) &&
                    path.Contains("pid_0ec2", StringComparison.OrdinalIgnoreCase))
                    paths.Add(path);
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"INZONE HID enumeration failed: {ex.Message}");
        }
        return paths;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        Stop();
    }

    // ---- Win32 / HID P/Invoke ----------------------------------------

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileFlagOverlapped = 0x40000000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [StructLayout(LayoutKind.Sequential)]
    private struct HiddAttributes
    {
        public int Size;
        public ushort VendorId;
        public ushort ProductId;
        public ushort VersionNumber;
    }

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_GetAttributes(
        SafeFileHandle handle, ref HiddAttributes attributes);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_GetPreparsedData(
        SafeFileHandle handle, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_FlushQueue(SafeFileHandle handle);

    // HIDP_CAPS: Usage/UsagePage, report lengths, then reserved fields
    // and capability counts (total 64 bytes).
    [StructLayout(LayoutKind.Sequential)]
    private struct HidpCaps
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public ushort Reserved4;
        public ushort Reserved5;
        public ushort Reserved6;
        public ushort Reserved7;
        public ushort Reserved8;
        public ushort Reserved9;
        public ushort Reserved10;
        public ushort Reserved11;
        public ushort Reserved12;
        public ushort Reserved13;
        public ushort Reserved14;
        public ushort Reserved15;
        public ushort Reserved16;
        public ushort Reserved17;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsedData, ref HidpCaps caps);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List_SizeW(
        out uint size, ref Guid interfaceClassGuid, string? deviceId, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_ListW(
        ref Guid interfaceClassGuid, string? deviceId,
        char[] buffer, uint bufferLen, uint flags);
}
