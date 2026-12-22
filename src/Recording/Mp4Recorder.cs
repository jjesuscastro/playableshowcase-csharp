using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Diagnostics;
using System.IO;
using System.Threading.Channels;

namespace PlayableRecorder;

internal sealed class Mp4Recorder : IDisposable
{
    private const int DefaultEncoderQuality = 85;
    private static readonly TimeSpan EncoderNoProgressTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan MuxNoProgressTimeout = TimeSpan.FromMinutes(2);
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
        LogEncoderDiagnostic($"Recording encoder started with mode={(useHardwareEncoding ? "hardware" : "software")}, pixel format=yuv420p, fps={fps}.");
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

        var encoderStalled = false;
        string? encoderProblem = null;
        if (_videoTask is not null)
        {
            try
            {
                await WaitForTaskProgressAsync(_videoTask, () => Interlocked.Read(ref _encodedFrames),
                    EncoderNoProgressTimeout, "video frame feed");
            }
            catch (TimeoutException)
            {
                encoderStalled = true;
                encoderProblem = "Video frame feed stalled or exceeded its duration-based safety limit.";
                LogEncoderDiagnostic(encoderProblem);
                TryKillVideoEncoder();
                try { await _videoTask; } catch { }
            }
            catch (Exception ex)
            {
                encoderProblem = $"Video frame feed failed: {ex.Message}";
                LogEncoderDiagnostic(encoderProblem);
                TryKillVideoEncoder();
                try { await _videoTask; } catch { }
            }
        }
        await _audioCapture.DisposeAsync();
        PadAudioToDuration(durationSeconds);
        _audioWriter.Dispose();

        if (!encoderStalled && !_videoEncoder.HasExited)
        {
            try
            {
                _videoEncoder.StandardInput.BaseStream.Close();
                await WaitForProcessProgressAsync(_videoEncoder, _encodedVideoPath,
                    EncoderNoProgressTimeout, "H.264 encoder finalization");
            }
            catch (TimeoutException)
            {
                encoderStalled = true;
                encoderProblem = "H.264 encoder finalization stalled or exceeded its duration-based safety limit.";
                LogEncoderDiagnostic(encoderProblem);
                TryKillVideoEncoder();
            }
            catch (Exception ex)
            {
                encoderProblem ??= $"Could not close H.264 encoder input: {ex.Message}";
                LogEncoderDiagnostic(encoderProblem);
                TryKillVideoEncoder();
            }
        }
        if (_videoEncoder.HasExited is false)
        {
            TryKillVideoEncoder();
            try { await _videoEncoder.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
        }
        string encoderErrors;
        try { encoderErrors = await _videoEncoderErrors.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (TimeoutException) { encoderErrors = "Encoder diagnostics stream did not close after process shutdown."; }
        var encoderExitCode = _videoEncoder.HasExited ? _videoEncoder.ExitCode : -1;
        _videoEncoder.Dispose();
        if (encoderExitCode != 0)
        {
            var exitFailure = $"H.264 encoder exited with code {encoderExitCode}: {encoderErrors}";
            encoderProblem = string.IsNullOrWhiteSpace(encoderProblem)
                ? exitFailure
                : $"{encoderProblem}{Environment.NewLine}{exitFailure}";
            LogEncoderDiagnostic(encoderProblem);
        }

        var encodedVideoLength = GetFileLength(_encodedVideoPath);
        if (encodedVideoLength <= 0)
        {
            var failureDetails = encoderProblem ?? "The H.264 encoder exited without writing video data.";
            var message = $"The video encoder produced no H.264 data, so MP4 recovery is not possible.\n{failureDetails}\n{PerformanceSummary}";
            LogEncoderDiagnostic(message);
            throw new InvalidOperationException(message);
        }

        var ffmpeg = FindFfmpeg();
        var duration = durationSeconds.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
        if (encoderStalled || encoderExitCode != 0 || encoderProblem is not null)
        {
            LogEncoderDiagnostic("Attempting software H.264/yuv420p recovery from the encoded video stream.");
            await RunMuxAsync(ffmpeg, duration, durationSeconds, softwareYuv420pRecovery: true);
            return _outputPath;
        }

        try
        {
            await RunMuxAsync(ffmpeg, duration, durationSeconds, softwareYuv420pRecovery: false);
        }
        catch (Exception ex)
        {
            LogEncoderDiagnostic($"Standard MP4 mux failed: {ex.Message}");
            if (!File.Exists(_encodedVideoPath) || new FileInfo(_encodedVideoPath).Length == 0) throw;
            LogEncoderDiagnostic("Retrying MP4 finalization with software H.264/yuv420p encoding.");
            await RunMuxAsync(ffmpeg, duration, durationSeconds, softwareYuv420pRecovery: true);
        }
        return _outputPath;
    }

    private async Task RunMuxAsync(string ffmpeg, string duration, double durationSeconds,
        bool softwareYuv420pRecovery)
    {
        if (!File.Exists(_encodedVideoPath) || new FileInfo(_encodedVideoPath).Length == 0)
            throw new InvalidOperationException("No encoded video data is available to finalize the MP4.");

        var startInfo = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        var arguments = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };
        if (softwareYuv420pRecovery) arguments.AddRange(["-fflags", "+discardcorrupt"]);
        arguments.AddRange([
            "-r", _fps.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-i", _encodedVideoPath, "-i", _audioPath, "-af", "apad", "-t", duration
        ]);
        if (softwareYuv420pRecovery)
        {
            arguments.AddRange([
                "-c:v", "h264_mf", "-hw_encoding", "0", "-rate_control", "quality", "-scenario", "archive",
                "-quality", EncoderQuality.ToString(System.Globalization.CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p"
            ]);
        }
        else
        {
            arguments.AddRange(["-c:v", "copy"]);
        }
        arguments.AddRange(["-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", _outputPath]);
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        try { if (File.Exists(_outputPath)) File.Delete(_outputPath); } catch { }
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("FFmpeg could not be started.");
        var errorsTask = process.StandardError.ReadToEndAsync();
        try
        {
            await WaitForProcessProgressAsync(process, _outputPath, MuxNoProgressTimeout,
                softwareYuv420pRecovery ? "software MP4 recovery" : "MP4 mux");
        }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            var errorsOnTimeout = await errorsTask;
            throw new TimeoutException($"FFmpeg {(softwareYuv420pRecovery ? "software recovery" : "MP4 mux")} stopped producing output and using CPU for {MuxNoProgressTimeout.TotalMinutes:0.#} minutes while finalizing a {durationSeconds:0}-second recording. {errorsOnTimeout}");
        }
        var errors = await errorsTask;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"FFmpeg {(softwareYuv420pRecovery ? "software recovery" : "MP4 mux")} failed with exit code {process.ExitCode}.\n{errors}");
        LogEncoderDiagnostic(softwareYuv420pRecovery ? "Software H.264/yuv420p recovery completed." : "MP4 mux completed.");
    }

    private static async Task WaitForTaskProgressAsync(Task task, Func<long> readProgress,
        TimeSpan noProgressTimeout, string stage)
    {
        var lastProgressAt = Stopwatch.GetTimestamp();
        var previousProgress = readProgress();
        while (!task.IsCompleted)
        {
            try { await task.WaitAsync(TimeSpan.FromMilliseconds(250)); }
            catch (TimeoutException) { }
            var now = Stopwatch.GetTimestamp();
            var progress = readProgress();
            if (progress != previousProgress)
            {
                previousProgress = progress;
                lastProgressAt = now;
            }
            if (now - lastProgressAt >= noProgressTimeout.TotalSeconds * Stopwatch.Frequency)
                throw new TimeoutException($"{stage} made no progress for {noProgressTimeout.TotalSeconds:0} seconds.");
        }
        await task;
    }

    private static async Task WaitForProcessProgressAsync(Process process, string progressPath,
        TimeSpan noProgressTimeout, string stage)
    {
        var lastProgressAt = Stopwatch.GetTimestamp();
        var previousLength = GetFileLength(progressPath);
        var previousCpuTime = process.TotalProcessorTime;
        while (!process.HasExited)
        {
            await Task.Delay(500);
            if (process.HasExited) break;
            var now = Stopwatch.GetTimestamp();
            var length = GetFileLength(progressPath);
            var cpuTime = process.TotalProcessorTime;
            if (length != previousLength || cpuTime > previousCpuTime)
            {
                previousLength = length;
                previousCpuTime = cpuTime;
                lastProgressAt = now;
            }
            if (now - lastProgressAt >= noProgressTimeout.TotalSeconds * Stopwatch.Frequency)
                throw new TimeoutException($"{stage} stopped producing output and using CPU for {noProgressTimeout.TotalSeconds:0} seconds.");
        }
        await process.WaitForExitAsync();
    }

    private static long GetFileLength(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : -1; }
        catch { return -1; }
    }

    private void TryKillVideoEncoder()
    {
        try { if (!_videoEncoder.HasExited) _videoEncoder.Kill(entireProcessTree: true); } catch { }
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
                ? "h264_mf hardware probe succeeded (yuv420p output)."
                : $"h264_mf hardware probe exited {probe.ExitCode}: {errors}";
            LogEncoderDiagnostic(_hardwareEncodingDiagnostic);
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
            LogEncoderDiagnostic(_hardwareEncodingDiagnostic);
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
            "-pix_fmt", "yuv420p", "-f", "h264", encodedPath
        ]);
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        return Process.Start(startInfo) ?? throw new InvalidOperationException("FFmpeg video encoder could not be started.");
    }

    private static void LogEncoderDiagnostic(string message)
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
