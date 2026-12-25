using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace SoundRoute.Services;

/// <summary>Phase 4: state of the built-in capture-board monitor.</summary>
public enum CaptureMonitorState
{
    /// <summary>Not started by the user.</summary>
    Stopped,

    /// <summary>Capturing from the board and playing to the default output.</summary>
    Running,

    /// <summary>Started, but the capture board is not present (yet).
    /// The pipeline starts by itself when the board appears.</summary>
    NoDevice,

    /// <summary>Started, but the pipeline failed; retried on device changes.</summary>
    Error
}

/// <summary>
/// Phase 4: built-in capture-board audio monitor. Replaces the external
/// mono-to-stereo + VB-Cable chain: WASAPI shared-mode capture from the
/// MiraBox board, mono-&gt;stereo conversion in-process, shared-mode
/// playback to the current default render endpoint.
///
/// Safety boundaries (same as the rest of the app):
/// - Shared mode only. The capture device mix format is used as-is and
///   the render stream is opened at the capture sample rate; the
///   Windows audio engine converts to the endpoint format. No endpoint
///   format, default device, or Voicemeeter A-bus is ever touched, so
///   the FiiO K11 path and normal playback are unaffected.
/// - The legacy "CABLE Output" endpoint is deliberately NOT a capture
///   candidate: that is the old mono-to-stereo feed, and monitoring it
///   would double the sound. Its presence with an active session is
///   reported instead (<see cref="IsLegacyPathActive"/>) so the UI can
///   warn about running both paths at once.
/// </summary>
public sealed class CaptureMonitorService : IDisposable
{
    // Name fragments identifying the capture board endpoint. Kept in
    // sync with the "capture" slot matchers in RoutingConfig, minus
    // "CABLE Output" (legacy path, see class summary).
    private static readonly string[] CaptureNameFragments =
        ["MiraBox", "デジタル オーディオ インターフェイス", "Digital Audio Interface"];

    private readonly LocalLogger _logger;
    private readonly object _gate = new();

    private WasapiCapture? _capture;
    private WasapiOut? _output;
    private StereoFloatRingBuffer? _ring;
    private MMDevice? _captureDevice;
    private MMDevice? _renderDevice;
    private string? _captureEndpointId;
    private string? _renderEndpointId;
    private bool _wantRunning;
    private bool _disposed;

    private float _peak;
    private long _lastSignalTicks;

    public CaptureMonitorService(LocalLogger logger)
    {
        _logger = logger;
    }

    /// <summary>Raised (any thread) when state / device names / legacy
    /// detection change. Peak/signal is polled by the view model.</summary>
    public event EventHandler? StateChanged;

    public CaptureMonitorState State { get; private set; } = CaptureMonitorState.Stopped;
    public string? CaptureDeviceName { get; private set; }
    public string? RenderDeviceName { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>True while another process is feeding VB-Cable
    /// ("CABLE Input" has an active session) -- i.e. the old
    /// mono-to-stereo chain is probably still running and the board
    /// sound would be heard twice.</summary>
    public bool IsLegacyPathActive { get; private set; }

    /// <summary>Recent capture peak (0.0 - 1.0), decays in the getter's
    /// caller; here it is simply the last observed peak.</summary>
    public float PeakLevel => Volatile.Read(ref _peak);

    /// <summary>True if non-silent samples arrived within the last
    /// 1.5 seconds.</summary>
    public bool HasSignal =>
        State == CaptureMonitorState.Running &&
        DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastSignalTicks) < TimeSpan.TicksPerSecond * 3 / 2;

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _wantRunning = true;
            RestartPipelineLocked();
        }
        RaiseStateChanged();
    }

    public void Stop()
    {
        lock (_gate)
        {
            _wantRunning = false;
            TeardownPipelineLocked();
            State = CaptureMonitorState.Stopped;
            LastError = null;
            CaptureDeviceName = null;
            RenderDeviceName = null;
            Volatile.Write(ref _peak, 0f);
        }
        RaiseStateChanged();
    }

    /// <summary>
    /// Called on every endpoint change notification. If the monitor is
    /// on, follows the default render device, picks the board up when
    /// it appears, and drops to <see cref="CaptureMonitorState.NoDevice"/>
    /// when it disappears. Also refreshes legacy-path detection.
    /// Cheap when nothing relevant changed (endpoint IDs compared).
    /// </summary>
    public void OnDevicesChanged()
    {
        var changed = false;
        lock (_gate)
        {
            if (_disposed) return;

            var legacy = DetectLegacyPath();
            if (legacy != IsLegacyPathActive)
            {
                IsLegacyPathActive = legacy;
                changed = true;
            }

            if (!_wantRunning)
            {
                if (changed) RaiseStateChanged();
                return;
            }

            var captureId = FindCaptureEndpointId();
            var renderId = FindDefaultRenderEndpointId();
            var pipelineHealthy = State == CaptureMonitorState.Running &&
                                  _capture != null && _output != null;
            if (!pipelineHealthy ||
                !string.Equals(captureId, _captureEndpointId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(renderId, _renderEndpointId, StringComparison.OrdinalIgnoreCase))
            {
                RestartPipelineLocked();
                changed = true;
            }
        }
        if (changed) RaiseStateChanged();
    }

    private void RestartPipelineLocked()
    {
        TeardownPipelineLocked();
        LastError = null;
        Volatile.Write(ref _peak, 0f);
        Interlocked.Exchange(ref _lastSignalTicks, 0);

        MMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = new MMDeviceEnumerator();

            _captureDevice = FindCaptureDevice(enumerator);
            if (_captureDevice == null)
            {
                State = CaptureMonitorState.NoDevice;
                CaptureDeviceName = null;
                RenderDeviceName = null;
                _captureEndpointId = null;
                _renderEndpointId = FindDefaultRenderEndpointId(enumerator);
                _logger.Info("Capture monitor: board not present; waiting for it to appear.");
                return;
            }

            _renderDevice = GetDefaultRenderDevice(enumerator);
            if (_renderDevice == null)
            {
                State = CaptureMonitorState.Error;
                LastError = "既定の出力デバイスがありません";
                _logger.Warn("Capture monitor: no default render endpoint.");
                return;
            }

            _captureEndpointId = _captureDevice.ID;
            _renderEndpointId = _renderDevice.ID;
            CaptureDeviceName = SafeFriendlyName(_captureDevice);
            RenderDeviceName = SafeFriendlyName(_renderDevice);

            _capture = new WasapiCapture(_captureDevice)
            {
                ShareMode = AudioClientShareMode.Shared
            };
            var format = _capture.WaveFormat;
            _ring = new StereoFloatRingBuffer(format.SampleRate);

            _output = new WasapiOut(_renderDevice, AudioClientShareMode.Shared,
                useEventSync: true, latency: 80);
            _output.Init(_ring);
            _output.PlaybackStopped += OnPlaybackStopped;

            _capture.DataAvailable += OnDataAvailable;
            _capture.RecordingStopped += OnRecordingStopped;
            _capture.StartRecording();
            _output.Play();

            State = CaptureMonitorState.Running;
            _logger.Info(
                $"Capture monitor running: '{CaptureDeviceName}' " +
                $"({format.SampleRate} Hz, {format.Channels} ch, {format.BitsPerSample} bit, {format.Encoding}) " +
                $"-> '{RenderDeviceName}' (shared mode, format untouched).");
        }
        catch (Exception ex)
        {
            State = CaptureMonitorState.Error;
            LastError = ex.Message;
            _logger.Error("Capture monitor failed to start.", ex);
            TeardownPipelineLocked();
        }
        finally
        {
            try { enumerator?.Dispose(); } catch { /* best effort */ }
        }
    }

    private void TeardownPipelineLocked()
    {
        if (_capture != null)
        {
            _capture.DataAvailable -= OnDataAvailable;
            _capture.RecordingStopped -= OnRecordingStopped;
            try { _capture.StopRecording(); } catch { /* already stopped */ }
            try { _capture.Dispose(); } catch { /* best effort */ }
            _capture = null;
        }
        if (_output != null)
        {
            _output.PlaybackStopped -= OnPlaybackStopped;
            try { _output.Stop(); } catch { /* already stopped */ }
            try { _output.Dispose(); } catch { /* best effort */ }
            _output = null;
        }
        _ring = null;
        try { _captureDevice?.Dispose(); } catch { /* best effort */ }
        try { _renderDevice?.Dispose(); } catch { /* best effort */ }
        _captureDevice = null;
        _renderDevice = null;
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        var capture = _capture;
        var ring = _ring;
        if (capture == null || ring == null || e.BytesRecorded == 0) return;

        try
        {
            var peak = ring.WriteConverted(e.Buffer, e.BytesRecorded, capture.WaveFormat);
            Volatile.Write(ref _peak, peak);
            if (peak > 0.001f)
                Interlocked.Exchange(ref _lastSignalTicks, DateTime.UtcNow.Ticks);
        }
        catch (Exception ex)
        {
            _logger.Warn($"Capture monitor sample conversion failed: {ex.Message}");
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception == null) return;
        lock (_gate)
        {
            if (!_wantRunning || _disposed) return;
            State = CaptureMonitorState.Error;
            LastError = e.Exception.Message;
            _logger.Error("Capture monitor recording stopped with error.", e.Exception);
        }
        RaiseStateChanged();
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception == null) return;
        lock (_gate)
        {
            if (!_wantRunning || _disposed) return;
            State = CaptureMonitorState.Error;
            LastError = e.Exception.Message;
            _logger.Error("Capture monitor playback stopped with error.", e.Exception);
        }
        RaiseStateChanged();
    }

    // ---- endpoint lookup -------------------------------------------------

    private static MMDevice? FindCaptureDevice(MMDeviceEnumerator enumerator)
    {
        MMDevice? fallback = null;
        var collection = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
        foreach (var device in collection)
        {
            var name = SafeFriendlyName(device);
            var isBoard = CaptureNameFragments.Any(f =>
                name.Contains(f, StringComparison.OrdinalIgnoreCase));
            if (!isBoard)
            {
                device.Dispose();
                continue;
            }
            // Prefer an explicit MiraBox match over the generic
            // "digital audio interface" name another device could share.
            if (name.Contains("MiraBox", StringComparison.OrdinalIgnoreCase))
            {
                fallback?.Dispose();
                return device;
            }
            fallback ??= device;
            if (!ReferenceEquals(fallback, device)) device.Dispose();
        }
        return fallback;
    }

    private static MMDevice? GetDefaultRenderDevice(MMDeviceEnumerator enumerator)
    {
        try { return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); }
        catch { /* fall through to Console */ }
        try { return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console); }
        catch { return null; }
    }

    private string? FindCaptureEndpointId()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = FindCaptureDevice(enumerator);
            return device?.ID;
        }
        catch { return null; }
    }

    private string? FindDefaultRenderEndpointId()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return FindDefaultRenderEndpointId(enumerator);
        }
        catch { return null; }
    }

    private static string? FindDefaultRenderEndpointId(MMDeviceEnumerator enumerator)
    {
        using var device = GetDefaultRenderDevice(enumerator);
        return device?.ID;
    }

    /// <summary>Legacy chain detection: an active session from another
    /// process on the VB-Cable render endpoint ("CABLE Input") means
    /// mono-to-stereo (or similar) is feeding the cable right now.</summary>
    private bool DetectLegacyPath()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var collection = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            var ownPid = (uint)Environment.ProcessId;
            foreach (var device in collection)
            {
                try
                {
                    var name = SafeFriendlyName(device);
                    if (!name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var sessions = device.AudioSessionManager.Sessions;
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        var session = sessions[i];
                        if (session.State == AudioSessionState.AudioSessionStateActive &&
                            session.GetProcessID != ownPid && session.GetProcessID != 0)
                            return true;
                    }
                }
                catch { /* per-device best effort */ }
                finally
                {
                    try { device.Dispose(); } catch { /* best effort */ }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"Legacy capture path detection failed: {ex.Message}");
        }
        return false;
    }

    private static string SafeFriendlyName(MMDevice device)
    {
        try { return device.FriendlyName; }
        catch { return "(unknown)"; }
    }

    private void RaiseStateChanged()
    {
        try { StateChanged?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { _logger.Warn($"Capture monitor StateChanged handler failed: {ex.Message}"); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _wantRunning = false;
            TeardownPipelineLocked();
            State = CaptureMonitorState.Stopped;
        }
    }

    /// <summary>
    /// Lock-protected byte ring exposed to WasapiOut as stereo IEEE
    /// float at the capture sample rate. Capture samples of any
    /// channel count / bit depth are converted on write (mono is
    /// duplicated to both channels -- the MS2109 presents its audio
    /// as mono); underruns read as silence.
    ///
    /// Clock drift between the board and the render endpoint is
    /// absorbed coarsely: if more than ~400 ms accumulates, the oldest
    /// audio is dropped back to ~150 ms. That bounds latency without
    /// resampling; the drop is a rare, short skip rather than ever
    /// growing delay.
    /// </summary>
    private sealed class StereoFloatRingBuffer : IWaveProvider
    {
        private readonly object _lock = new();
        private readonly byte[] _buffer;
        private readonly int _maxBufferedBytes;
        private readonly int _trimToBytes;
        private int _head; // read position
        private int _count;

        public StereoFloatRingBuffer(int sampleRate)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);
            var bytesPerSecond = WaveFormat.AverageBytesPerSecond;
            _buffer = new byte[bytesPerSecond]; // 1 s ring
            _maxBufferedBytes = bytesPerSecond * 400 / 1000;
            _trimToBytes = bytesPerSecond * 150 / 1000;
        }

        public WaveFormat WaveFormat { get; }

        /// <summary>Converts one capture buffer to stereo float and
        /// queues it. Returns the peak level of the buffer.</summary>
        public float WriteConverted(byte[] source, int bytesRecorded, WaveFormat sourceFormat)
        {
            var channels = Math.Max(1, sourceFormat.Channels);
            var bytesPerSample = Math.Max(1, sourceFormat.BitsPerSample / 8);
            var frameBytes = channels * bytesPerSample;
            var frames = bytesRecorded / frameBytes;
            if (frames == 0) return 0f;

            var converted = new byte[frames * 8]; // stereo float32
            var peak = 0f;
            for (var frame = 0; frame < frames; frame++)
            {
                var offset = frame * frameBytes;
                var left = ReadSample(source, offset, sourceFormat);
                var right = channels >= 2
                    ? ReadSample(source, offset + bytesPerSample, sourceFormat)
                    : left; // mono -> both channels
                peak = Math.Max(peak, Math.Max(Math.Abs(left), Math.Abs(right)));
                BitConverter.TryWriteBytes(converted.AsSpan(frame * 8, 4), left);
                BitConverter.TryWriteBytes(converted.AsSpan(frame * 8 + 4, 4), right);
            }

            lock (_lock)
            {
                // Drift control: drop the oldest audio when too much
                // has accumulated (capture clock faster than render).
                if (_count + converted.Length > _maxBufferedBytes)
                {
                    var drop = _count + converted.Length - _trimToBytes;
                    drop = Math.Min(drop, _count);
                    drop -= drop % 8; // keep frame alignment
                    _head = (_head + drop) % _buffer.Length;
                    _count -= drop;
                }

                var writePos = (_head + _count) % _buffer.Length;
                var first = Math.Min(converted.Length, _buffer.Length - writePos);
                Array.Copy(converted, 0, _buffer, writePos, first);
                if (first < converted.Length)
                    Array.Copy(converted, first, _buffer, 0, converted.Length - first);
                _count = Math.Min(_buffer.Length, _count + converted.Length);
            }
            return peak;
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            lock (_lock)
            {
                var available = Math.Min(count, _count);
                var first = Math.Min(available, _buffer.Length - _head);
                Array.Copy(_buffer, _head, buffer, offset, first);
                if (first < available)
                    Array.Copy(_buffer, 0, buffer, offset + first, available - first);
                _head = (_head + available) % _buffer.Length;
                _count -= available;
                if (available < count)
                    Array.Clear(buffer, offset + available, count - available); // silence
                return count;
            }
        }

        private static float ReadSample(byte[] source, int offset, WaveFormat format)
        {
            // WASAPI mix formats are IEEE float (possibly wrapped in
            // WAVE_FORMAT_EXTENSIBLE); 32-bit is treated as float.
            return format.BitsPerSample switch
            {
                32 => BitConverter.ToSingle(source, offset),
                16 => BitConverter.ToInt16(source, offset) / 32768f,
                24 => ((source[offset] | (source[offset + 1] << 8) |
                        ((sbyte)source[offset + 2] << 16)) / 8388608f),
                8 => (source[offset] - 128) / 128f,
                _ => 0f
            };
        }
    }
}
