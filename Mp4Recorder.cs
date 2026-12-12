using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Diagnostics;
using System.IO;

namespace PlayableRecorder;

internal sealed class Mp4Recorder : IDisposable
{
    private readonly object _frameLock = new();
    private readonly object _audioLock = new();
    private readonly Queue<SharedVideoFrame> _pendingVideoFrames = new();
    private readonly string _outputPath;
    private readonly string _workingDirectory;
    private readonly string _rawVideoPath;
    private readonly string _audioPath;
    private readonly int _fps;
    private readonly int _width;
    private readonly int _height;
    private readonly int _frameByteCount;
    private readonly FileStream _videoStream;
    private readonly WasapiRecorder _audioCapture;
    private readonly WaveFileWriter _audioWriter;
    private readonly TaskCompletionSource _audioStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _videoTask;
    private long _recordingStartTimestamp;
    private long _audioFramesWritten;
    private int _targetVideoFrames = -1;
    private bool _receivedAudio;
    private bool _stopped;

    private Mp4Recorder(
        string outputPath, string workingDirectory, int fps, int width, int height,
        WasapiRecorder audioCapture, WaveFileWriter audioWriter, FileStream videoStream)
    {
        _outputPath = outputPath;
        _workingDirectory = workingDirectory;
        _rawVideoPath = Path.Combine(workingDirectory, "video.bgra");
        _audioPath = Path.Combine(workingDirectory, "audio.wav");
        _fps = fps;
        _width = width;
        _height = height;
        _frameByteCount = checked(width * height * 4);
        _audioCapture = audioCapture;
        _audioWriter = audioWriter;
        _videoStream = videoStream;
    }

    public static async Task<Mp4Recorder> CreateAsync(uint browserProcessId, int fps, SharedVideoFrame firstFrame)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            throw new PlatformNotSupportedException("HTML audio process-loopback capture requires Windows 10 version 2004 or later.");

        const int width = CefHtmlSurface.Width;
        const int height = CefHtmlSurface.Height;
        var frameByteCount = checked(width * height * 4);
        if (firstFrame.Length < frameByteCount)
            throw new ArgumentException("The initial browser frame is smaller than the 1080×1920 capture surface.", nameof(firstFrame));

        var workDir = Path.Combine(Path.GetTempPath(), "PlayableRecorder", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var rawPath = Path.Combine(workDir, "video.bgra");
        var audioPath = Path.Combine(workDir, "audio.wav");
        var videoStream = new FileStream(rawPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        var audioCapture = await new WasapiRecorderBuilder()
            .WithProcessLoopback(browserProcessId, ProcessLoopbackMode.IncludeTargetProcessTree)
            .BuildAsync();
        var audioWriter = new WaveFileWriter(audioPath, audioCapture.WaveFormat);
        var outputPath = Path.Combine(workDir, "recording.mp4");
        var recorder = new Mp4Recorder(outputPath, workDir, fps, width, height,
            audioCapture, audioWriter, videoStream);
        try
        {
            audioCapture.DataAvailable += (buffer, flags, _, qpcPosition) => recorder.OnAudioDataAvailable(buffer, flags, qpcPosition);
            audioCapture.RecordingStopped += (_, args) =>
            {
                if (args.Exception is not null) recorder._audioStopped.TrySetException(args.Exception);
                else recorder._audioStopped.TrySetResult();
            };
            recorder.SubmitFrame(firstFrame.AddReference());
            recorder._recordingStartTimestamp = Stopwatch.GetTimestamp();
            audioCapture.StartRecording();
            recorder._videoTask = Task.Run(() => recorder.WriteVideoFramesAsync(recorder._recordingStartTimestamp));
            return recorder;
        }
        catch
        {
            recorder.Dispose();
            throw;
        }
    }

    public void SubmitFrame(SharedVideoFrame frame)
    {
        lock (_frameLock)
        {
            if (_stopped)
            {
                frame.Dispose();
                return;
            }
            if (_pendingVideoFrames.Count == 2)
                _pendingVideoFrames.Dequeue().Dispose();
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
        if (_videoTask is not null) await _videoTask;
        await _audioCapture.DisposeAsync();
        PadAudioToDuration(durationSeconds);
        _audioWriter.Dispose();
        await _videoStream.FlushAsync();
        _videoStream.Dispose();

        var ffmpeg = FindFfmpeg();
        var duration = durationSeconds.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
        var args = $"-y -hide_banner -loglevel error -f rawvideo -pixel_format bgra -video_size {_width}x{_height} -framerate {_fps} -i \"{_rawVideoPath}\" -i \"{_audioPath}\" -af apad -t {duration} -c:v h264_mf -rate_control quality -scenario archive -quality 100 -pix_fmt yuv420p -c:a aac -b:a 192k -movflags +faststart \"{_outputPath}\"";
        var startInfo = new ProcessStartInfo(ffmpeg, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("FFmpeg could not be started.");
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"MP4 encoding failed.\n{errors}");
        return _outputPath;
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
                    await _videoStream.WriteAsync(lastFrame.Buffer.AsMemory(0, _frameByteCount));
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
        lock (_audioLock)
        {
            if (!_receivedAudio)
            {
                _receivedAudio = true;
                var sampleFrames = data.Length / _audioCapture.WaveFormat.BlockAlign;
                var packetDuration = sampleFrames / (double)_audioCapture.WaveFormat.SampleRate;
                var estimatedPacketStart = qpcPosition > 0
                    ? (long)(qpcPosition * Stopwatch.Frequency / 10_000_000d)
                    : Stopwatch.GetTimestamp() - (long)(packetDuration * Stopwatch.Frequency);
                var initialGap = Math.Max(0, estimatedPacketStart - _recordingStartTimestamp);
                var leadingSilenceFrames = (long)Math.Round(initialGap * (double)_audioCapture.WaveFormat.SampleRate / Stopwatch.Frequency);
                WriteSilenceFrames(leadingSilenceFrames);
            }
            if ((flags & AudioClientBufferFlags.Silent) != 0)
                WriteSilenceFrames(data.Length / _audioCapture.WaveFormat.BlockAlign);
            else
            {
                _audioWriter.Write(data);
                _audioFramesWritten += data.Length / _audioCapture.WaveFormat.BlockAlign;
            }
        }
    }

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

    public void Dispose()
    {
        try { _audioCapture.StopRecording(); } catch { }
        try { _audioCapture.Dispose(); } catch { }
        try { _audioWriter.Dispose(); } catch { }
        try { _videoStream.Dispose(); } catch { }
        lock (_frameLock)
            while (_pendingVideoFrames.Count > 0)
                _pendingVideoFrames.Dequeue().Dispose();
    }
}
