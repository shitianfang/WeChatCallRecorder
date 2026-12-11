using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace WeChatCallRecorder;

public sealed record RecordingJob(
    string WavPath,
    string AppDisplayName,
    string SessionTitle,
    DateTime StartedAt,
    TimeSpan Duration);

public sealed record PostProcessResult(
    string FinalAudioPath,
    string? TranscriptPath,
    bool Transcribed,
    string? ErrorMessage);

public sealed class PostProcessor : IDisposable
{
    private readonly AppConfig _config;
    private readonly BlockingCollection<RecordingJob> _queue = new();
    private readonly Thread _worker;
    private readonly Action<bool> _onBusyChanged;
    private readonly Action<PostProcessResult> _onCompleted;

    public PostProcessor(
        AppConfig config,
        Action<bool> onBusyChanged,
        Action<PostProcessResult> onCompleted)
    {
        _config = config;
        _onBusyChanged = onBusyChanged;
        _onCompleted = onCompleted;

        _worker = new Thread(WorkerLoop)
        {
            Name = "PostProcessor",
            IsBackground = true
        };
        _worker.Start();
    }

    public void Enqueue(RecordingJob job)
    {
        if (!_queue.IsAddingCompleted)
        {
            _queue.Add(job);
        }
    }

    private void WorkerLoop()
    {
        foreach (var job in _queue.GetConsumingEnumerable())
        {
            _onBusyChanged(true);
            try
            {
                var result = ProcessJob(job);
                _onCompleted(result);
            }
            catch (Exception ex)
            {
                Logger.Error($"Post-processing failed for {job.WavPath}", ex);
                _onCompleted(new PostProcessResult(job.WavPath, null, false, ex.Message));
            }
            finally
            {
                _onBusyChanged(false);
            }
        }
    }

    private PostProcessResult ProcessJob(RecordingJob job)
    {
        string finalAudioPath = job.WavPath;
        string? transcriptPath = null;
        bool transcribed = false;
        string? errMsg = null;

        bool willConvert = _config.ConvertToM4a && IsCommandAvailable("ffmpeg");
        string expectedAudioFilename = willConvert
            ? Path.ChangeExtension(Path.GetFileName(job.WavPath), ".m4a")
            : Path.GetFileName(job.WavPath);

        // 1. Run local ASR transcription on lossless stereo WAV (Left=我, Right=对方/参会者)
        if (_config.AutoTranscribe)
        {
            string? scriptPath = ResolveTranscriberScript();
            if (scriptPath == null)
            {
                errMsg = "未找到 transcriber.py 转录脚本";
                Logger.Warn(errMsg);
            }
            else
            {
                string outMd = Path.ChangeExtension(job.WavPath, ".md");
                var (ok, output) = RunTranscriber(scriptPath, job, outMd, expectedAudioFilename);
                if (ok && File.Exists(outMd))
                {
                    transcribed = true;
                    transcriptPath = outMd;
                    Logger.Info($"Transcript created: {outMd}");
                }
                else
                {
                    errMsg = string.IsNullOrWhiteSpace(output) ? "转录脚本执行失败" : output;
                    Logger.Warn($"Transcription failed: {errMsg}");
                }
            }
        }

        // 2. Compress WAV -> Stereo M4A via FFmpeg
        if (willConvert)
        {
            string m4aPath = Path.ChangeExtension(job.WavPath, ".m4a");
            if (RunFfmpegConvert(job.WavPath, m4aPath))
            {
                finalAudioPath = m4aPath;
                if (!_config.KeepWavAfterConvert)
                {
                    try
                    {
                        File.Delete(job.WavPath);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"Could not delete raw WAV {job.WavPath}: {ex.Message}");
                    }
                }
            }
            else
            {
                Logger.Warn($"FFmpeg conversion failed; keeping WAV: {job.WavPath}");
            }
        }

        return new PostProcessResult(finalAudioPath, transcriptPath, transcribed, errMsg);
    }

    private (bool ok, string output) RunTranscriber(
        string scriptPath,
        RecordingJob job,
        string outMdPath,
        string audioLinkFilename)
    {
        var psi = new ProcessStartInfo
        {
            FileName = string.IsNullOrWhiteSpace(_config.PythonExecutable) ? "python" : _config.PythonExecutable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(scriptPath)!
        };

        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add(job.WavPath);
        psi.ArgumentList.Add("--output");
        psi.ArgumentList.Add(outMdPath);
        psi.ArgumentList.Add("--app");
        psi.ArgumentList.Add(job.AppDisplayName);
        psi.ArgumentList.Add("--contact");
        psi.ArgumentList.Add(job.SessionTitle);
        psi.ArgumentList.Add("--started-at");
        psi.ArgumentList.Add(job.StartedAt.ToString("yyyy-MM-dd HH:mm:ss"));
        psi.ArgumentList.Add("--audio-link");
        psi.ArgumentList.Add(audioLinkFilename);

        psi.Environment["PYTHONIOENCODING"] = "utf-8";

        Logger.Info($"Starting local transcriber: {psi.FileName} {scriptPath} \"{job.WavPath}\"");

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null) return (false, "无法启动 Python 进程");

            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) stderr.AppendLine(e.Data); };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            if (!proc.WaitForExit((int)TimeSpan.FromMinutes(30).TotalMilliseconds))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (false, "转录超时");
            }

            string outStr = stdout.ToString().Trim();
            string errStr = stderr.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(outStr)) Logger.Info($"[ASR stdout] {outStr}");
            if (!string.IsNullOrWhiteSpace(errStr)) Logger.Warn($"[ASR stderr] {errStr}");

            return (proc.ExitCode == 0, proc.ExitCode == 0 ? outStr : (string.IsNullOrWhiteSpace(errStr) ? outStr : errStr));
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static bool RunFfmpegConvert(string wavPath, string m4aPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(wavPath);
            psi.ArgumentList.Add("-c:a");
            psi.ArgumentList.Add("aac");
            psi.ArgumentList.Add("-b:a");
            psi.ArgumentList.Add("128k");
            psi.ArgumentList.Add(m4aPath);

            using var proc = Process.Start(psi);
            if (proc == null) return false;
            proc.StandardError.ReadToEnd();
            proc.WaitForExit(180_000);
            return proc.ExitCode == 0 && File.Exists(m4aPath) && new FileInfo(m4aPath).Length > 0;
        }
        catch (Exception ex)
        {
            Logger.Warn($"FFmpeg convert exception: {ex.Message}");
            return false;
        }
    }

    private static string? ResolveTranscriberScript()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 5 && dir != null; i++)
        {
            string candidate = Path.Combine(dir.FullName, "transcriber.py");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return null;
    }

    private static bool IsCommandAvailable(string cmd)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = cmd,
                Arguments = "-version",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return false;
            p.WaitForExit(3000);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _worker.Join(TimeSpan.FromSeconds(2));
        _queue.Dispose();
    }
}
