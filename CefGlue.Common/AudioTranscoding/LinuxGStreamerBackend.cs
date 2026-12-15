#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Xilium.CefGlue.Common.AudioTranscoding
{
    /// <summary>
    /// Linux OS-native audio transcoding backend powered by system GStreamer (<c>gst-launch-1.0</c>).
    /// Prefers lossless Ogg/FLAC (preserving native sample rate and channel count without resampling),
    /// falling back to Ogg/Opus or MP3 if <c>flacenc</c> is absent.
    /// </summary>
    internal sealed class LinuxGStreamerBackend : IAudioTranscodeBackend
    {
        public const string BackendId = "linux-gstreamer";

        private enum OutputFormat
        {
            None,
            OggFlac,
            OggOpus,
            Mp3
        }

        private readonly HlsAudioStreamReader _hlsReader;
        private readonly object _probeLock = new();
        private bool _probed;
        private OutputFormat _detectedFormat = OutputFormat.None;

        public LinuxGStreamerBackend(HlsAudioStreamReader? hlsReader = null)
        {
            _hlsReader = hlsReader ?? new HlsAudioStreamReader();
        }

        public string Id => BackendId;
        public AudioBackendPlatform Platform => AudioBackendPlatform.Linux;

        public string OutputContentType
        {
            get
            {
                EnsureProbed();
                return _detectedFormat == OutputFormat.Mp3 ? "audio/mpeg" : "audio/ogg";
            }
        }

        public bool IsAvailable()
        {
            if (!OperatingSystem.IsLinux())
            {
                return false;
            }

            EnsureProbed();
            return _detectedFormat != OutputFormat.None;
        }

        public bool CanHandle(AudioTranscodeRequest request) => AudioTranscodeProcessHelper.CanHandleHttpAudio(request);

        public async Task StreamAsync(AudioTranscodeRequest request, Stream output, CancellationToken cancellationToken)
        {
            EnsureProbed();
            if (_detectedFormat == OutputFormat.None)
            {
                throw new InvalidOperationException("GStreamer AAC transcoding plugins are not available on this system.");
            }

            var psi = new ProcessStartInfo
            {
                FileName = "gst-launch-1.0",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            psi.ArgumentList.Add("-q");
            psi.ArgumentList.Add("fdsrc");
            psi.ArgumentList.Add("fd=0");
            psi.ArgumentList.Add("!");
            psi.ArgumentList.Add("aacparse");
            psi.ArgumentList.Add("!");
            psi.ArgumentList.Add("avdec_aac");
            psi.ArgumentList.Add("!");
            psi.ArgumentList.Add("audioconvert");
            psi.ArgumentList.Add("!");

            if (_detectedFormat == OutputFormat.OggFlac)
            {
                psi.ArgumentList.Add("flacenc");
                psi.ArgumentList.Add("quality=0");
                psi.ArgumentList.Add("!");
                psi.ArgumentList.Add("oggmux");
                psi.ArgumentList.Add("max-delay=100000000");
                psi.ArgumentList.Add("max-page-delay=100000000");
            }
            else if (_detectedFormat == OutputFormat.OggOpus)
            {
                psi.ArgumentList.Add("audioresample");
                psi.ArgumentList.Add("!");
                psi.ArgumentList.Add("opusenc");
                psi.ArgumentList.Add("bitrate=128000");
                psi.ArgumentList.Add("!");
                psi.ArgumentList.Add("oggmux");
                psi.ArgumentList.Add("max-delay=100000000");
                psi.ArgumentList.Add("max-page-delay=100000000");
            }
            else
            {
                psi.ArgumentList.Add("audioresample");
                psi.ArgumentList.Add("!");
                psi.ArgumentList.Add("lamemp3enc");
                psi.ArgumentList.Add("target=bitrate");
                psi.ArgumentList.Add("bitrate=192");
            }

            psi.ArgumentList.Add("!");
            psi.ArgumentList.Add("fdsink");
            psi.ArgumentList.Add("fd=1");

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start gst-launch-1.0 process.");

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var cancelRegistration = linkedCts.Token.Register(() => AudioTranscodeProcessHelper.TryKillProcess(process));

            var stderrTask = AudioTranscodeProcessHelper.DrainStderrAsync(process.StandardError);
            var stdoutTask = AudioTranscodeProcessHelper.PumpStdoutAsync(process.StandardOutput.BaseStream, output, linkedCts.Token);
            var stdinTask = PumpStdinAsync(request, process.StandardInput.BaseStream, linkedCts.Token);

            try
            {
                var firstCompleted = await Task.WhenAny(stdoutTask, stdinTask).ConfigureAwait(false);
                if (firstCompleted == stdoutTask)
                {
                    linkedCts.Cancel();
                }

                await Task.WhenAll(IgnoreCancellationAsync(stdinTask), IgnoreCancellationAsync(stdoutTask)).ConfigureAwait(false);

                if (stdoutTask.IsFaulted && !cancellationToken.IsCancellationRequested)
                {
                    await stdoutTask.ConfigureAwait(false);
                }
            }
            finally
            {
                AudioTranscodeProcessHelper.TryKillProcess(process);
                try { await stderrTask.ConfigureAwait(false); } catch { }
            }
        }

        private async Task PumpStdinAsync(AudioTranscodeRequest request, Stream stdin, CancellationToken ct)
        {
            try
            {
                await _hlsReader.StreamAudioBytesAsync(
                    request,
                    async (chunk, token) =>
                    {
                        await stdin.WriteAsync(chunk, token).ConfigureAwait(false);
                        await stdin.FlushAsync(token).ConfigureAwait(false);
                    },
                    ct).ConfigureAwait(false);
            }
            finally
            {
                try { stdin.Close(); } catch { }
            }
        }

        private static async Task IgnoreCancellationAsync(Task task)
        {
            try { await task.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }

        private void EnsureProbed()
        {
            lock (_probeLock)
            {
                if (_probed)
                {
                    return;
                }

                _probed = true;
                if (!OperatingSystem.IsLinux() ||
                    AudioTranscodeProcessHelper.FindExecutableInPath("gst-launch-1.0") == null ||
                    AudioTranscodeProcessHelper.FindExecutableInPath("gst-inspect-1.0") == null)
                {
                    _detectedFormat = OutputFormat.None;
                    return;
                }

                if (!HasGstElement("fdsrc") ||
                    !HasGstElement("aacparse") ||
                    !HasGstElement("avdec_aac") ||
                    !HasGstElement("audioconvert") ||
                    !HasGstElement("fdsink"))
                {
                    _detectedFormat = OutputFormat.None;
                    return;
                }

                if (HasGstElement("flacenc") && HasGstElement("oggmux"))
                {
                    _detectedFormat = OutputFormat.OggFlac;
                }
                else if (HasGstElement("audioresample") && HasGstElement("opusenc") && HasGstElement("oggmux"))
                {
                    _detectedFormat = OutputFormat.OggOpus;
                }
                else if (HasGstElement("audioresample") && HasGstElement("lamemp3enc"))
                {
                    _detectedFormat = OutputFormat.Mp3;
                }
            }
        }

        private static bool HasGstElement(string elementName)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "gst-inspect-1.0",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("--exists");
                psi.ArgumentList.Add(elementName);

                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    return false;
                }

                if (!proc.WaitForExit(3000))
                {
                    AudioTranscodeProcessHelper.TryKillProcess(proc);
                    return false;
                }

                return proc.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }
    }
}
