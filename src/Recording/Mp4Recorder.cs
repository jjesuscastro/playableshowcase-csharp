using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Diagnostics;
using System.IO;
using System.Threading.Channels;

namespace PlayableRecorder;

internal sealed class Mp4Recorder : IDisposable
{
    private const int DefaultEncoderQuality = 85;
    private static readonly SemaphoreSlim HardwareEncoderProbeLock = new(1, 1);
    private static bool? _hardwareEncodingAvailable;
    private static string _hardwareEncodingDiagnostic = "Hardware encoder has not been probed.";
    private readonly object _frameLock = new();
    private readonly object _audioLock = new();
    private readonly Queue<SharedVideoFrame> _pendingVideoFrames = new();
    private readonly Channel<AudioPacket> _audioPackets = Channel.CreateUnbounded<AudioPacket>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false
    });
    private readonly string _outputPath;
    private readonly string _workingDirectory;
    private readonly string _encodedVideoPath;
    private readonly string _audioPath;
    private readonly int _fps;
    private readonly int _width;
    private readonly int _height;
    private readonly int _frameByteCount;
    private readonly Process _videoEncoder;
    private readonly Task<string> _videoEncoderErrors;
    public bool UsesHardwareEncoding { get; }
    public int EncoderQuality { get; }
    private readonly WasapiRecorder _audioCapture;
    private readonly WaveFileWriter _audioWriter;
    private readonly TaskCompletionSource _audioStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _videoTask;
    private Task? _audioTask;
    private long _recordingStartTimestamp;
    private long _audioFramesWritten;
    private int _targetVideoFrames = -1;
    private bool _stopped;
    private long _submittedFrames;
    private long _replacedFrames;
    private long _encodedFrames;
    private long _encoderWriteTicks;

    public TimeSpan Elapsed => TimeSpan.FromSeconds(
        (Stopwatch.GetTimestamp() - _recordingStartTimestamp) / (double)Stopwatch.Frequency);

    public string PerformanceSummary
    {
        get
        {
            var ticks = Interlocked.Read(ref _encoderWriteTicks);
            return $"Recorder submitted={Interlocked.Read(ref _submittedFrames)}, queue-replaced={Interlocked.Read(ref _replacedFrames)}, frames-fed={Interlocked.Read(ref _encodedFrames)}, encoder-pipe-write wait={ticks * 1000d / Stopwatch.Frequency:F1} ms";
        }
    }

    private Mp4Recorder(
        string outputPath, string workingDirectory, int fps, int width, int height,
        WasapiRecorder audioCapture, WaveFileWriter audioWriter, Process videoEncoder,
        bool usesHardwareEncoding, int encoderQuality)
    {
        _outputPath = outputPath;
        _workingDirectory = workingDirectory;
        _encodedVideoPath = Path.Combine(workingDirectory, "video.h264");
        _audioPath = Path.Combine(workingDirectory, "audio.wav");
        _fps = fps;
        _width = width;
        _height = height;
        _frameByteCount = checked(width * height * 4);
        _audioCapture = audioCapture;
        _audioWriter = audioWriter;
        _videoEncoder = videoEncoder;
        _videoEncoderErrors = videoEncoder.StandardError.ReadToEndAsync();
        UsesHardwareEncoding = usesHardwareEncoding;
        EncoderQuality = encoderQuality;
    }

    public static async Task<Mp4Recorder> CreateAsync(
        uint browserProcessId, int fps, SharedVideoFrame firstFrame)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            throw new PlatformNotSupportedException("HTML audio process-loopback capture requires Windows 10 version 2004 or later.");

        const int width = CefHtmlSurface.Width;
        const int height = CefHtmlSurface.Height;
        var frameByteCount = checked(width * height * 4);
        if (firstFrame.Length < frameByteCount)
            throw new ArgumentException("The initial browser frame is smaller than the 1080×1920 capture surface.", nameof(firstFrame));

        const int encoderQuality = DefaultEncoderQuality;
        var workDir = Path.Combine(Path.GetTempPath(), "PlayableRecorder", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var audioPath = Path.Combine(workDir, "audio.wav");
        var outputPath = Path.Combine(workDir, "recording.mp4");
        var encodedVideoPath = Path.Combine(workDir, "video.h264");
        var useHardwareEncoding = await PreferHardwareEncodingAsync(fps, width, height,
            encoderQuality, firstFrame);
        Process videoEncoder;
        try
        {
            videoEncoder = StartVideoEncoder(encodedVideoPath, fps, width, height,
                encoderQuality, useHardwareEncoding);
        }
        catch when (useHardwareEncoding)
        {
            useHardwareEncoding = false;
            _hardwareEncodingAvailable = false;
            videoEncoder = StartVideoEncoder(encodedVideoPath, fps, width, height,
                encoderQuality, hardwareEncoding: false);
        }
        WasapiRecorder? audioCapture = null;
        WaveFileWriter? audioWriter = null;
        Mp4Recorder? recorder = null;
        try
        {
            audioCapture = await new WasapiRecorderBuilder()
                .WithProcessLoopback(browserProcessId, ProcessLoopbackMode.IncludeTargetProcessTree)
                .BuildAsync();
            audioWriter = new WaveFileWriter(audioPath, audioCapture.WaveFormat);
            var activeRecorder = recorder = new Mp4Recorder(outputPath, workDir, fps, width, height,
                audioCapture, audioWriter, videoEncoder, useHardwareEncoding, encoderQuality);
            audioCapture.DataAvailable += (buffer, flags, _, qpcPosition) => activeRecorder.OnAudioDataAvailable(buffer, flags, qpcPosition);
            audioCapture.RecordingStopped += (_, args) =>
            {
                if (args.Exception is not null) activeRecorder._audioStopped.TrySetException(args.Exception);
                else activeRecorder._audioStopped.TrySetResult();
            };
            activeRecorder.SubmitFrame(firstFrame.AddReference());
            activeRecorder._recordingStartTimestamp = Stopwatch.GetTimestamp();
            audioCapture.StartRecording();
            activeRecorder._audioTask = Task.Run(activeRecorder.WriteAudioPacketsAsync);
            activeRecorder._videoTask = Task.Run(() => activeRecorder.WriteVideoFramesAsync(activeRecorder._recordingStartTimestamp));
            return activeRecorder;
        }
        catch
        {
            if (recorder is not null) recorder.Dispose();
            else
            {
                try { audioCapture?.StopRecording(); } catch { }
                try { audioCapture?.Dispose(); } catch { }
                try { audioWriter?.Dispose(); } catch { }
                try { videoEncoder.Kill(entireProcessTree: true); } catch { }
                videoEncoder.Dispose();
            }
            throw;
        }
    }

    public void SubmitFrame(SharedVideoFrame frame)
    {
        Interlocked.Increment(ref _submittedFrames);
        lock (_frameLock)
        {
            if (_stopped)
            {
                frame.Dispose();
                return;
            }
            if (_pendingVideoFrames.Count == 2)
            {
                _pendingVideoFrames.Dequeue().Dispose();
                Interlocked.Increment(ref _replacedFrames);
            }
            _pendingVideoFrames.Enqueue(frame);
        }
    }

    public async Task<string> StopAsync()
    {
        if (_stopped) return _outputPath;
        var stopTimestamp = Stopwatch.GetTimestamp();
        var durationSeconds = (stopTimestamp - _recordingStartTimestamp) / (double)Stopwatch.Frequency;
        var targetVideoFrames = (int)Math.Ceiling(durationSeconds * _fps);
        lock (_frameLock)
        {
            _stopped = true;
            Interlocked.Exchange(ref _targetVideoFrames, targetVideoFrames);
        }

        _audioCapture.StopRecording();
        await _audioStopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _audioPackets.Writer.TryComplete();
        if (_audioTask is not null) await _audioTask;
        if (_videoTask is not null) await _videoTask;
        await _audioCapture.DisposeAsync();
        PadAudioToDuration(durationSeconds);
        _audioWriter.Dispose();
        await _videoEncoder.StandardInput.BaseStream.FlushAsync();
        _videoEncoder.StandardInput.Close();
        await _videoEncoder.WaitForExitAsync();
        var encoderErrors = await _videoEncoderErrors;
        var encoderExitCode = _videoEncoder.ExitCode;
        _videoEncoder.Dispose();
        if (encoderExitCode != 0)
            throw new InvalidOperationException($"H.264 encoding failed.\n{encoderErrors}");

        var ffmpeg = FindFfmpeg();
        var duration = durationSeconds.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
        var startInfo = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        foreach (var argument in new[]
        {
            "-y", "-hide_banner", "-loglevel", "error", "-r", _fps.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-i", _encodedVideoPath, "-i", _audioPath, "-af", "apad", "-t", duration,
            "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", _outputPath
        }) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("FFmpeg could not be started.");
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"MP4 encoding failed.\n{errors}");
        return _outputPath;
    }

    public async Task CancelAsync()
    {
        lock (_frameLock)
        {
            _stopped = true;
            Interlocked.Exchange(ref _targetVideoFrames, 0);
        }

        try { _audioCapture.StopRecording(); } catch { }
        try { _videoEncoder.Kill(entireProcessTree: true); } catch { }
        try { await _audioStopped.Task.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        _audioPackets.Writer.TryComplete();
        try { if (_audioTask is not null) await _audioTask; } catch { }
        try { if (_videoTask is not null) await _videoTask; } catch { }
        try { await _audioCapture.DisposeAsync(); } catch { }
        try { _audioWriter.Dispose(); } catch { }
        try { await _videoEncoder.WaitForExitAsync(); } catch { }
        try { await _videoEncoderErrors; } catch { }
        _videoEncoder.Dispose();
    }

    public void CleanupTemporaryFiles()
    {
        try { Directory.Delete(_workingDirectory, recursive: true); } catch { }
    }

    private async Task WriteVideoFramesAsync(long startTimestamp)
    {
        var frameIndex = 0;
        SharedVideoFrame? lastFrame = null;
        try
        {
            while (true)
            {
                var target = Volatile.Read(ref _targetVideoFrames);
                if (target >= 0 && frameIndex >= target) return;
                var dueTimestamp = startTimestamp + (long)Math.Round(frameIndex * (double)Stopwatch.Frequency / _fps);
                await DelayUntilAsync(dueTimestamp);
                target = Volatile.Read(ref _targetVideoFrames);
                if (target >= 0 && frameIndex >= target) return;

                SharedVideoFrame? newestFrame = null;
                lock (_frameLock)
                {
                    while (_pendingVideoFrames.Count > 0)
                    {
                        newestFrame?.Dispose();
                        newestFrame = _pendingVideoFrames.Dequeue();
                    }
                }
                if (newestFrame is not null)
                {
                    lastFrame?.Dispose();
                    lastFrame = newestFrame;
                }
                if (lastFrame is not null)
                {
                    var writeStarted = Stopwatch.GetTimestamp();
                    await _videoEncoder.StandardInput.BaseStream.WriteAsync(lastFrame.Buffer.AsMemory(0, _frameByteCount));
                    Interlocked.Add(ref _encoderWriteTicks, Stopwatch.GetTimestamp() - writeStarted);
                    Interlocked.Increment(ref _encodedFrames);
                }
                frameIndex++;
            }
        }
        finally
        {
            lastFrame?.Dispose();
            lock (_frameLock)
                while (_pendingVideoFrames.Count > 0)
                    _pendingVideoFrames.Dequeue().Dispose();
        }
    }

    private static async Task DelayUntilAsync(long dueTimestamp)
    {
        while (true)
        {
            var remainingTicks = dueTimestamp - Stopwatch.GetTimestamp();
            if (remainingTicks <= 0) return;
            var remaining = TimeSpan.FromSeconds(remainingTicks / (double)Stopwatch.Frequency);
            await Task.Delay(remaining > TimeSpan.FromMilliseconds(2) ? remaining - TimeSpan.FromMilliseconds(1) : remaining);
        }
    }

    private void OnAudioDataAvailable(ReadOnlySpan<byte> data, AudioClientBufferFlags flags, long qpcPosition)
    {
        if (data.IsEmpty) return;
        try
        {
            _audioPackets.Writer.TryWrite(new AudioPacket(data.ToArray(), flags, qpcPosition));
        }
        catch
        {
            // Never block or throw through WASAPI's real-time capture callback.
        }
    }

    private async Task WriteAudioPacketsAsync()
    {
        await foreach (var packet in _audioPackets.Reader.ReadAllAsync())
            WriteAudioPacket(packet.Data, packet.Flags, packet.QpcPosition);
    }

    private void WriteAudioPacket(byte[] data, AudioClientBufferFlags flags, long qpcPosition)
    {
        lock (_audioLock)
        {
            var format = _audioCapture.WaveFormat;
            var blockAlign = format.BlockAlign;
            var packetFrames = data.Length / blockAlign;
            var packetDurationTicks = (long)Math.Round(packetFrames * (double)Stopwatch.Frequency / format.SampleRate);
            var packetStartTimestamp = qpcPosition > 0
                ? (long)Math.Round(qpcPosition * (double)Stopwatch.Frequency / 10_000_000d)
                : Stopwatch.GetTimestamp() - packetDurationTicks;
            var packetStartFrame = (long)Math.Round((packetStartTimestamp - _recordingStartTimestamp) *
                (double)format.SampleRate / Stopwatch.Frequency);

            if (packetStartFrame > _audioFramesWritten)
                WriteSilenceFrames(packetStartFrame - _audioFramesWritten);

            var overlapFrames = Math.Max(0, _audioFramesWritten - packetStartFrame);
            if (overlapFrames >= packetFrames) return;

            var framesToWrite = packetFrames - overlapFrames;
            if ((flags & AudioClientBufferFlags.Silent) != 0)
                WriteSilenceFrames(framesToWrite);
            else
            {
                var byteOffset = checked((int)(overlapFrames * blockAlign));
                var byteCount = checked((int)(framesToWrite * blockAlign));
                _audioWriter.Write(data, byteOffset, byteCount);
                _audioFramesWritten += framesToWrite;
            }
        }
    }

    private sealed record AudioPacket(byte[] Data, AudioClientBufferFlags Flags, long QpcPosition);

    private void PadAudioToDuration(double durationSeconds)
    {
        var targetFrames = (long)Math.Round(durationSeconds * _audioCapture.WaveFormat.SampleRate);
        lock (_audioLock)
            WriteSilenceFrames(Math.Max(0, targetFrames - _audioFramesWritten));
    }

    private void WriteSilenceFrames(long frameCount)
    {
        if (frameCount <= 0) return;
        var bytesRemaining = frameCount * _audioCapture.WaveFormat.BlockAlign;
        var silence = new byte[64 * 1024];
        while (bytesRemaining > 0)
        {
            var bytesToWrite = (int)Math.Min(bytesRemaining, silence.Length);
            bytesToWrite -= bytesToWrite % _audioCapture.WaveFormat.BlockAlign;
            _audioWriter.Write(silence, 0, bytesToWrite);
            _audioFramesWritten += bytesToWrite / _audioCapture.WaveFormat.BlockAlign;
            bytesRemaining -= bytesToWrite;
        }
    }

    private static string FindFfmpeg()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "ffmpeg", "bin", "ffmpeg.exe"),
            Path.Combine(AppContext.BaseDirectory, "ffmpeg", "win-x64", "ffmpeg.exe"),
            Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe"),
            Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"),
        };
        return candidates.FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("FFmpeg is missing from the application folder. Rebuild the project to restore its bundled encoder.");
    }

    private static async Task<bool> PreferHardwareEncodingAsync(
        int fps, int width, int height, int quality, SharedVideoFrame sampleFrame)
    {
        if (_hardwareEncodingAvailable.HasValue) return _hardwareEncodingAvailable.Value;

        await HardwareEncoderProbeLock.WaitAsync();
        Process? probe = null;
        Task<string>? probeErrors = null;
        try
        {
            if (_hardwareEncodingAvailable.HasValue) return _hardwareEncodingAvailable.Value;

            probe = StartVideoEncoder("NUL", fps, width, height, quality, hardwareEncoding: true, probeOnly: true);
            probeErrors = probe.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await probe.StandardInput.BaseStream.WriteAsync(
                sampleFrame.Buffer.AsMemory(0, checked(width * height * 4)), timeout.Token);
            probe.StandardInput.Close();
            await probe.WaitForExitAsync(timeout.Token);
            _hardwareEncodingAvailable = probe.ExitCode == 0;
            var errors = await probeErrors;
            _hardwareEncodingDiagnostic = _hardwareEncodingAvailable.Value
                ? "h264_mf hardware probe succeeded (NV12 output)."
                : $"h264_mf hardware probe exited {probe.ExitCode}: {errors}";
            LogHardwareEncodingDiagnostic(_hardwareEncodingDiagnostic);
        }
        catch (Exception ex)
        {
            _hardwareEncodingAvailable = false;
            _hardwareEncodingDiagnostic = $"h264_mf hardware probe failed: {ex.Message}";
            try
            {
                if (probe is { HasExited: false }) probe.Kill(entireProcessTree: true);
                if (probe is not null) await probe.WaitForExitAsync();
            }
            catch { }
            if (probeErrors is not null)
            {
                try
                {
                    var errors = await probeErrors;
                    if (!string.IsNullOrWhiteSpace(errors)) _hardwareEncodingDiagnostic += Environment.NewLine + errors;
                }
                catch { }
            }
            LogHardwareEncodingDiagnostic(_hardwareEncodingDiagnostic);
        }
        finally
        {
            probe?.Dispose();
            HardwareEncoderProbeLock.Release();
        }

        return _hardwareEncodingAvailable ?? false;
    }

    private static Process StartVideoEncoder(
        string encodedPath, int fps, int width, int height, int quality,
        bool hardwareEncoding, bool probeOnly = false)
    {
        var startInfo = new ProcessStartInfo(FindFfmpeg())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        var arguments = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error", "-f", "rawvideo", "-pixel_format", "bgra",
            "-video_size", $"{width}x{height}", "-framerate", fps.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-i", "pipe:0"
        };
        if (probeOnly) arguments.AddRange(["-frames:v", "1"]);
        arguments.AddRange([
            "-an", "-c:v", "h264_mf", "-hw_encoding", hardwareEncoding ? "1" : "0",
            "-rate_control", "quality", "-scenario", "archive", "-quality",
            quality.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-pix_fmt", "nv12", "-f", "h264", encodedPath
        ]);
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        return Process.Start(startInfo) ?? throw new InvalidOperationException("FFmpeg video encoder could not be started.");
    }

    private static void LogHardwareEncodingDiagnostic(string message)
    {
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlayableRecorder");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "encoder.log"), $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch { }
    }

    public void Dispose()
    {
        _audioPackets.Writer.TryComplete();
        try { _audioCapture.StopRecording(); } catch { }
        try { _audioCapture.Dispose(); } catch { }
        try { _audioWriter.Dispose(); } catch { }
        try { _videoEncoder.StandardInput.Close(); } catch { }
        try { if (!_videoEncoder.HasExited) _videoEncoder.Kill(entireProcessTree: true); } catch { }
        try { _videoEncoder.Dispose(); } catch { }
        lock (_frameLock)
            while (_pendingVideoFrames.Count > 0)
                _pendingVideoFrames.Dequeue().Dispose();
    }
}
