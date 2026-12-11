using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WeChatCallRecorder;

/// <summary>
/// Records two independent audio tracks in real-time lockstep into a 48kHz 16-bit Stereo WAV:
/// - Left channel:  Local Microphone (You)
/// - Right channel: WeChat Process Loopback (Remote), with fallback to System Render Loopback
/// </summary>
public sealed class DualChannelRecorder : IDisposable
{
    public const int TargetSampleRate = 48000;
    private const int ChunkMs = 20;
    private const int FramesPerChunk = TargetSampleRate * ChunkMs / 1000; // 960 frames

    private readonly string _outputWavPath;
    private readonly uint _targetProcessId;
    private readonly bool _preferProcessLoopback;
    private readonly string? _preferredMicDeviceId;
    private readonly string? _preferredRenderDeviceId;

    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<float[]> _micQueue = new();
    private readonly ConcurrentQueue<float[]> _remoteQueue = new();

    private Thread? _micThread;
    private Thread? _remoteThread;
    private Thread? _mixerThread;

    private long _totalFramesWritten;
    private readonly Stopwatch _stopwatch = new();
    private int _disposed;

    public bool UsedProcessLoopback { get; private set; }
    public bool MicActive { get; private set; }
    public bool RemoteActive { get; private set; }
    public TimeSpan Elapsed => _stopwatch.Elapsed;
    public string OutputWavPath => _outputWavPath;

    public DualChannelRecorder(
        string outputWavPath,
        uint targetProcessId,
        bool preferProcessLoopback,
        string? preferredMicDeviceId = null,
        string? preferredRenderDeviceId = null)
    {
        _outputWavPath = outputWavPath;
        _targetProcessId = targetProcessId;
        _preferProcessLoopback = preferProcessLoopback;
        _preferredMicDeviceId = preferredMicDeviceId;
        _preferredRenderDeviceId = preferredRenderDeviceId;
    }

    public void Start()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_outputWavPath)!);
        _stopwatch.Start();

        _micThread = new Thread(MicCaptureLoop)
        {
            Name = "WASAPI-Mic",
            IsBackground = true
        };
        _micThread.SetApartmentState(ApartmentState.MTA);

        _remoteThread = new Thread(RemoteCaptureLoop)
        {
            Name = "WASAPI-Remote",
            IsBackground = true
        };
        _remoteThread.SetApartmentState(ApartmentState.MTA);

        _mixerThread = new Thread(MixerWriterLoop)
        {
            Name = "WAV-Mixer",
            IsBackground = true
        };

        _micThread.Start();
        _remoteThread.Start();
        _mixerThread.Start();
    }

    public TimeSpan Stop()
    {
        _cts.Cancel();
        _micThread?.Join(TimeSpan.FromSeconds(3));
        _remoteThread?.Join(TimeSpan.FromSeconds(3));
        _mixerThread?.Join(TimeSpan.FromSeconds(5));
        _stopwatch.Stop();
        return TimeSpan.FromSeconds((double)_totalFramesWritten / TargetSampleRate);
    }

    private void MicCaptureLoop()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                RunDeviceCapture(
                    isLoopback: false,
                    preferredDeviceId: _preferredMicDeviceId,
                    queue: _micQueue,
                    onActive: active => MicActive = active,
                    token: token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Logger.Warn($"Mic capture error (retrying in 500ms): {ex.Message}");
                Thread.Sleep(500);
            }
        }
    }

    private void RemoteCaptureLoop()
    {
        var token = _cts.Token;
        bool tryProcessLoopback = _preferProcessLoopback && _targetProcessId != 0;

        while (!token.IsCancellationRequested)
        {
            try
            {
                if (tryProcessLoopback)
                {
                    bool ok = RunProcessLoopbackCapture(_targetProcessId, _remoteQueue, token);
                    if (!ok && !token.IsCancellationRequested)
                    {
                        Logger.Warn($"Process loopback failed for PID {_targetProcessId}; falling back to system render loopback.");
                        tryProcessLoopback = false;
                        continue;
                    }
                }
                else
                {
                    RunDeviceCapture(
                        isLoopback: true,
                        preferredDeviceId: _preferredRenderDeviceId,
                        queue: _remoteQueue,
                        onActive: active => RemoteActive = active,
                        token: token);
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Logger.Warn($"Remote capture error (retrying in 500ms): {ex.Message}");
                if (tryProcessLoopback) tryProcessLoopback = false;
                Thread.Sleep(500);
            }
        }
    }

    private bool RunProcessLoopbackCapture(uint targetPid, ConcurrentQueue<float[]> queue, CancellationToken token)
    {
        var client = WasapiInterop.ActivateProcessLoopback(targetPid, out int hr);
        if (client == null)
        {
            Logger.Warn($"ActivateProcessLoopback(PID={targetPid}) returned 0x{hr:X8}");
            return false;
        }

        try
        {
            var fmt = new WasapiInterop.WAVEFORMATEX
            {
                wFormatTag = WasapiInterop.WAVE_FORMAT_PCM,
                nChannels = 2,
                nSamplesPerSec = TargetSampleRate,
                wBitsPerSample = 16,
                nBlockAlign = 4,
                nAvgBytesPerSec = TargetSampleRate * 4,
                cbSize = 0
            };

            IntPtr fmtPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WasapiInterop.WAVEFORMATEX>());
            try
            {
                Marshal.StructureToPtr(fmt, fmtPtr, false);
                hr = client.Initialize(
                    WasapiInterop.AUDCLNT_SHAREMODE.Shared,
                    WasapiInterop.AUDCLNT_STREAMFLAGS_LOOPBACK,
                    10_000_000, // 1 second buffer
                    0,
                    fmtPtr,
                    IntPtr.Zero);
            }
            finally
            {
                Marshal.FreeHGlobal(fmtPtr);
            }

            if (hr < 0)
            {
                Logger.Warn($"Process loopback IAudioClient.Initialize failed: 0x{hr:X8}");
                return false;
            }

            Guid captureIid = WasapiInterop.IID_IAudioCaptureClient;
            hr = client.GetService(ref captureIid, out object capObj);
            if (hr < 0 || capObj is not WasapiInterop.IAudioCaptureClient capture)
            {
                Logger.Warn($"Process loopback GetService(IAudioCaptureClient) failed: 0x{hr:X8}");
                return false;
            }

            try
            {
                hr = client.Start();
                if (hr < 0)
                {
                    Logger.Warn($"Process loopback Start() failed: 0x{hr:X8}");
                    return false;
                }

                UsedProcessLoopback = true;
                RemoteActive = true;
                Logger.Info($"Process loopback started for PID {targetPid} (48kHz PCM).");

                var fmtInfo = new AudioFormatInfo(TargetSampleRate, 2, 16, IsFloat: false);
                PumpCapturePackets(capture, fmtInfo, queue, token);
                client.Stop();
                return true;
            }
            finally
            {
                RemoteActive = false;
                Marshal.ReleaseComObject(capture);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(client);
        }
    }

    private void RunDeviceCapture(
        bool isLoopback,
        string? preferredDeviceId,
        ConcurrentQueue<float[]> queue,
        Action<bool> onActive,
        CancellationToken token)
    {
        var enumerator = WasapiInterop.CreateDeviceEnumerator();
        WasapiInterop.IMMDevice? device = null;
        try
        {
            var flow = isLoopback ? WasapiInterop.EDataFlow.eRender : WasapiInterop.EDataFlow.eCapture;
            int hr = -1;

            if (!string.IsNullOrWhiteSpace(preferredDeviceId))
            {
                hr = enumerator.GetDevice(preferredDeviceId, out device);
            }
            if (hr < 0 || device == null)
            {
                hr = enumerator.GetDefaultAudioEndpoint(flow, WasapiInterop.ERole.eCommunications, out device);
            }
            if (hr < 0 || device == null)
            {
                hr = enumerator.GetDefaultAudioEndpoint(flow, WasapiInterop.ERole.eConsole, out device);
            }
            if (hr < 0 || device == null)
            {
                Logger.Warn($"No active {(isLoopback ? "render" : "capture")} audio device found (0x{hr:X8}).");
                Thread.Sleep(500);
                return;
            }

            Guid iidClient = WasapiInterop.IID_IAudioClient;
            hr = device.Activate(ref iidClient, WasapiInterop.CLSCTX_ALL, IntPtr.Zero, out object clientObj);
            if (hr < 0 || clientObj is not WasapiInterop.IAudioClient client)
            {
                Logger.Warn($"Device Activate(IAudioClient) failed: 0x{hr:X8}");
                Thread.Sleep(500);
                return;
            }

            try
            {
                hr = client.GetMixFormat(out IntPtr mixFmtPtr);
                if (hr < 0 || mixFmtPtr == IntPtr.Zero)
                {
                    Logger.Warn($"GetMixFormat failed: 0x{hr:X8}");
                    Thread.Sleep(500);
                    return;
                }

                AudioFormatInfo fmtInfo;
                try
                {
                    fmtInfo = ParseWaveFormat(mixFmtPtr);
                    uint flags = isLoopback ? WasapiInterop.AUDCLNT_STREAMFLAGS_LOOPBACK : 0u;
                    hr = client.Initialize(
                        WasapiInterop.AUDCLNT_SHAREMODE.Shared,
                        flags,
                        10_000_000, // 1 second buffer
                        0,
                        mixFmtPtr,
                        IntPtr.Zero);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(mixFmtPtr);
                }

                if (hr < 0)
                {
                    Logger.Warn($"Device IAudioClient.Initialize ({(isLoopback ? "loopback" : "mic")}) failed: 0x{hr:X8}");
                    Thread.Sleep(500);
                    return;
                }

                Guid iidCapture = WasapiInterop.IID_IAudioCaptureClient;
                hr = client.GetService(ref iidCapture, out object capObj);
                if (hr < 0 || capObj is not WasapiInterop.IAudioCaptureClient capture)
                {
                    Logger.Warn($"Device GetService(IAudioCaptureClient) failed: 0x{hr:X8}");
                    Thread.Sleep(500);
                    return;
                }

                try
                {
                    hr = client.Start();
                    if (hr < 0)
                    {
                        Logger.Warn($"Device Start() failed: 0x{hr:X8}");
                        Thread.Sleep(500);
                        return;
                    }

                    onActive(true);
                    Logger.Info($"{(isLoopback ? "System loopback" : "Mic")} capture started: {fmtInfo.SampleRate}Hz, {fmtInfo.Channels}ch, {fmtInfo.BitsPerSample}bit {(fmtInfo.IsFloat ? "float" : "pcm")}");

                    PumpCapturePackets(capture, fmtInfo, queue, token);
                    client.Stop();
                }
                finally
                {
                    onActive(false);
                    Marshal.ReleaseComObject(capture);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(client);
            }
        }
        finally
        {
            if (device != null) Marshal.ReleaseComObject(device);
            Marshal.ReleaseComObject(enumerator);
        }
    }

    private static void PumpCapturePackets(
        WasapiInterop.IAudioCaptureClient capture,
        AudioFormatInfo fmt,
        ConcurrentQueue<float[]> queue,
        CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            int hr = capture.GetNextPacketSize(out uint packetFrames);
            if (hr == WasapiInterop.AUDCLNT_E_DEVICE_INVALIDATED ||
                hr == WasapiInterop.AUDCLNT_E_SERVICE_NOT_RUNNING)
            {
                Logger.Warn($"Audio device invalidated (0x{hr:X8}); reinitializing stream.");
                return;
            }
            if (hr < 0)
            {
                Logger.Warn($"GetNextPacketSize error: 0x{hr:X8}");
                return;
            }

            if (packetFrames == 0)
            {
                Thread.Sleep(8);
                continue;
            }

            while (packetFrames > 0 && !token.IsCancellationRequested)
            {
                hr = capture.GetBuffer(
                    out IntPtr dataPtr,
                    out uint numFrames,
                    out uint flags,
                    out _,
                    out _);

                if (hr == WasapiInterop.AUDCLNT_E_DEVICE_INVALIDATED)
                {
                    Logger.Warn("Audio device invalidated during GetBuffer; reinitializing stream.");
                    return;
                }
                if (hr < 0) break;

                try
                {
                    if (numFrames > 0)
                    {
                        float[] mono;
                        if ((flags & WasapiInterop.AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero)
                        {
                            mono = new float[numFrames];
                        }
                        else
                        {
                            mono = DecodeToMonoFloat(dataPtr, (int)numFrames, fmt);
                        }

                        float[] resampled = fmt.SampleRate == TargetSampleRate
                            ? mono
                            : LinearResample(mono, fmt.SampleRate, TargetSampleRate);

                        // Bound queue latency to ~400ms max so neither side drifts behind
                        while (queue.Count > 25)
                        {
                            queue.TryDequeue(out _);
                        }
                        queue.Enqueue(resampled);
                    }
                }
                finally
                {
                    capture.ReleaseBuffer(numFrames);
                }

                hr = capture.GetNextPacketSize(out packetFrames);
                if (hr < 0) break;
            }
        }
    }

    private void MixerWriterLoop()
    {
        var token = _cts.Token;
        var micReader = new QueueSampleReader(_micQueue);
        var remoteReader = new QueueSampleReader(_remoteQueue);

        float[] leftBuf = new float[FramesPerChunk];
        float[] rightBuf = new float[FramesPerChunk];
        byte[] pcmOut = new byte[FramesPerChunk * 4]; // Stereo 16-bit PCM = 4 bytes/frame

        using var fs = new FileStream(_outputWavPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        WriteWavHeader(fs, TargetSampleRate, channels: 2, bitsPerSample: 16, dataLength: 0);

        long nextTickMs = ChunkMs;

        try
        {
            while (!token.IsCancellationRequested)
            {
                long elapsedMs = _stopwatch.ElapsedMilliseconds;
                if (elapsedMs < nextTickMs)
                {
                    int sleepMs = (int)Math.Min(10, nextTickMs - elapsedMs);
                    if (sleepMs > 0) Thread.Sleep(sleepMs);
                    continue;
                }

                // Catch up chunk-by-chunk to stay strictly synchronized to wall-clock time
                int chunksDue = 0;
                while (_stopwatch.ElapsedMilliseconds >= nextTickMs && chunksDue < 5 && !token.IsCancellationRequested)
                {
                    micReader.ReadInto(leftBuf);
                    remoteReader.ReadInto(rightBuf);

                    for (int i = 0; i < FramesPerChunk; i++)
                    {
                        short l = FloatToInt16(leftBuf[i]);
                        short r = FloatToInt16(rightBuf[i]);
                        int o = i * 4;
                        pcmOut[o] = (byte)(l & 0xFF);
                        pcmOut[o + 1] = (byte)((l >> 8) & 0xFF);
                        pcmOut[o + 2] = (byte)(r & 0xFF);
                        pcmOut[o + 3] = (byte)((r >> 8) & 0xFF);
                    }

                    fs.Write(pcmOut, 0, pcmOut.Length);
                    _totalFramesWritten += FramesPerChunk;
                    nextTickMs += ChunkMs;
                    chunksDue++;
                }

                // If system slept/stalled badly, advance clock to avoid burst noise
                if (_stopwatch.ElapsedMilliseconds - nextTickMs > 500)
                {
                    nextTickMs = _stopwatch.ElapsedMilliseconds;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Error("WAV mixer writer failed", ex);
        }
        finally
        {
            long dataLen = _totalFramesWritten * 4;
            fs.Flush();
            fs.Seek(0, SeekOrigin.Begin);
            WriteWavHeader(fs, TargetSampleRate, channels: 2, bitsPerSample: 16, dataLength: dataLen);
            fs.Flush();
            Logger.Info($"WAV closed: {_outputWavPath} ({_totalFramesWritten} frames, {(double)_totalFramesWritten / TargetSampleRate:F1}s)");
        }
    }

    private sealed class QueueSampleReader
    {
        private readonly ConcurrentQueue<float[]> _queue;
        private float[]? _current;
        private int _offset;

        public QueueSampleReader(ConcurrentQueue<float[]> queue)
        {
            _queue = queue;
        }

        public void ReadInto(float[] dest)
        {
            int filled = 0;
            while (filled < dest.Length)
            {
                if (_current == null || _offset >= _current.Length)
                {
                    if (!_queue.TryDequeue(out _current))
                    {
                        // Fill remaining with silence (critical for loopback DTX/silence!)
                        Array.Clear(dest, filled, dest.Length - filled);
                        return;
                    }
                    _offset = 0;
                }

                int available = _current.Length - _offset;
                int toCopy = Math.Min(available, dest.Length - filled);
                Array.Copy(_current, _offset, dest, filled, toCopy);
                _offset += toCopy;
                filled += toCopy;
            }
        }
    }

    private sealed record AudioFormatInfo(int SampleRate, int Channels, int BitsPerSample, bool IsFloat);

    private static AudioFormatInfo ParseWaveFormat(IntPtr ptr)
    {
        var wfx = Marshal.PtrToStructure<WasapiInterop.WAVEFORMATEX>(ptr);
        bool isFloat = wfx.wFormatTag == WasapiInterop.WAVE_FORMAT_IEEE_FLOAT;
        if (wfx.wFormatTag == WasapiInterop.WAVE_FORMAT_EXTENSIBLE && wfx.cbSize >= 22)
        {
            var ext = Marshal.PtrToStructure<WasapiInterop.WAVEFORMATEXTENSIBLE>(ptr);
            isFloat = ext.SubFormat == WasapiInterop.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
        }
        return new AudioFormatInfo((int)wfx.nSamplesPerSec, wfx.nChannels, wfx.wBitsPerSample, isFloat);
    }

    private static unsafe float[] DecodeToMonoFloat(IntPtr dataPtr, int numFrames, AudioFormatInfo fmt)
    {
        float[] mono = new float[numFrames];
        int ch = Math.Max(1, fmt.Channels);
        float invCh = 1.0f / ch;

        if (fmt.IsFloat && fmt.BitsPerSample == 32)
        {
            float* src = (float*)dataPtr;
            for (int f = 0; f < numFrames; f++)
            {
                float sum = 0f;
                int baseIdx = f * ch;
                for (int c = 0; c < ch; c++) sum += src[baseIdx + c];
                mono[f] = sum * invCh;
            }
        }
        else if (!fmt.IsFloat && fmt.BitsPerSample == 16)
        {
            short* src = (short*)dataPtr;
            for (int f = 0; f < numFrames; f++)
            {
                float sum = 0f;
                int baseIdx = f * ch;
                for (int c = 0; c < ch; c++) sum += src[baseIdx + c] / 32768f;
                mono[f] = sum * invCh;
            }
        }
        else if (!fmt.IsFloat && fmt.BitsPerSample == 32)
        {
            int* src = (int*)dataPtr;
            for (int f = 0; f < numFrames; f++)
            {
                float sum = 0f;
                int baseIdx = f * ch;
                for (int c = 0; c < ch; c++) sum += src[baseIdx + c] / 2147483648f;
                mono[f] = sum * invCh;
            }
        }
        else if (!fmt.IsFloat && fmt.BitsPerSample == 24)
        {
            byte* src = (byte*)dataPtr;
            for (int f = 0; f < numFrames; f++)
            {
                float sum = 0f;
                for (int c = 0; c < ch; c++)
                {
                    int idx = (f * ch + c) * 3;
                    int sample = src[idx] | (src[idx + 1] << 8) | ((sbyte)src[idx + 2] << 16);
                    sum += sample / 8388608f;
                }
                mono[f] = sum * invCh;
            }
        }

        return mono;
    }

    private static float[] LinearResample(float[] input, int srcRate, int dstRate)
    {
        if (input.Length == 0 || srcRate == dstRate) return input;
        double ratio = (double)dstRate / srcRate;
        int outLen = Math.Max(1, (int)Math.Round(input.Length * ratio));
        float[] output = new float[outLen];
        double step = (double)(input.Length - 1) / Math.Max(1, outLen - 1);

        for (int i = 0; i < outLen; i++)
        {
            double pos = i * step;
            int idx = (int)pos;
            float frac = (float)(pos - idx);
            float s0 = input[idx];
            float s1 = idx + 1 < input.Length ? input[idx + 1] : s0;
            output[i] = s0 + (s1 - s0) * frac;
        }
        return output;
    }

    private static short FloatToInt16(float sample)
    {
        if (sample > 1.0f) sample = 1.0f;
        else if (sample < -1.0f) sample = -1.0f;
        return (short)(sample * 32767f);
    }

    private static void WriteWavHeader(Stream stream, int sampleRate, short channels, short bitsPerSample, long dataLength)
    {
        uint clampedData = (uint)Math.Min(uint.MaxValue - 36, Math.Max(0, dataLength));
        using var bw = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        bw.Write("RIFF".ToCharArray());
        bw.Write(clampedData + 36);
        bw.Write("WAVE".ToCharArray());
        bw.Write("fmt ".ToCharArray());
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bitsPerSample / 8));
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write(bitsPerSample);
        bw.Write("data".ToCharArray());
        bw.Write(clampedData);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Stop();
            _cts.Dispose();
        }
    }
}
