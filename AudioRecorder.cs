using System;
using System.Diagnostics;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace KeepSessionAlive
{
    /// <summary>
    /// Audio-only recorder: captures the default microphone and the default
    /// output device (WASAPI loopback, i.e. line-out / speakers / Teams) and
    /// mixes both into a single 16-bit stereo WAV file, mirroring how the
    /// video recorder mixes them into one audio track.
    /// </summary>
    public sealed class AudioRecorder : IDisposable
    {
        private const int SampleRate = 48000;
        private const int Channels   = 2;
        private const int PumpMs     = 10;   // mixer pacing interval

        private static readonly WaveFormat MixFormat =
            WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels);

        private CaptureSource _mic;
        private CaptureSource _system;
        private WaveFileWriter _writer;
        private Thread _pump;
        private volatile bool _stopRequested;

        /// <summary>Raised on the recorder thread after the file has been finalized.</summary>
        public event EventHandler Completed;

        /// <summary>Raised on the recorder thread if writing the file fails.</summary>
        public event EventHandler<Exception> Failed;

        public bool IsRecording => _pump != null;

        public void Start(string outputPath)
        {
            if (IsRecording) throw new InvalidOperationException("Already recording.");

            _writer = new WaveFileWriter(outputPath, new WaveFormat(SampleRate, 16, Channels));
            try
            {
                _mic    = new CaptureSource(new WasapiCapture());
                _system = new CaptureSource(new WasapiLoopbackCapture());

                var mixer = new MixingSampleProvider(MixFormat);
                mixer.AddMixerInput(_mic.Samples);
                mixer.AddMixerInput(_system.Samples);

                _stopRequested = false;
                _mic.Start();
                _system.Start();

                _pump = new Thread(() => Pump(mixer)) { IsBackground = true, Name = "AudioRecorder" };
                _pump.Start();
            }
            catch
            {
                DisposeCaptures();
                _writer.Dispose();
                _writer = null;
                throw;
            }
        }

        public void Stop()
        {
            if (!IsRecording) return;

            // Stop capture first so no more samples arrive, then let the pump
            // drain its mixer, finalize the WAV header and exit.
            _mic.Stop();
            _system.Stop();
            _stopRequested = true;
            _pump.Join();
            _pump = null;
            DisposeCaptures();
        }

        private void Pump(MixingSampleProvider mixer)
        {
            // Both inputs are wrapped in ReadFully buffers, so the mixer always
            // yields a full block (silence when a source is quiet). Pacing the
            // loop against the wall clock keeps the file at real-time speed.
            int framesPerBlock = SampleRate * PumpMs / 1000;
            var block = new float[framesPerBlock * Channels];
            var clock = Stopwatch.StartNew();
            long samplesWritten = 0;
            bool failed = false;

            try
            {
                while (!_stopRequested)
                {
                    int read = mixer.Read(block, 0, block.Length);
                    _writer.WriteSamples(block, 0, read);
                    samplesWritten += read;

                    double targetMs = samplesWritten * 1000.0 / (SampleRate * Channels);
                    int wait = (int)(targetMs - clock.Elapsed.TotalMilliseconds);
                    if (wait > 0) Thread.Sleep(wait);
                }
            }
            catch (Exception ex)
            {
                failed = true;
                Failed?.Invoke(this, ex);
            }
            finally
            {
                _writer.Dispose();
                _writer = null;
            }

            if (!failed) Completed?.Invoke(this, EventArgs.Empty);
        }

        private void DisposeCaptures()
        {
            _mic?.Dispose();
            _system?.Dispose();
            _mic = null;
            _system = null;
        }

        public void Dispose()
        {
            Stop();
        }

        /// <summary>
        /// One WASAPI capture device feeding a buffer, exposed as a float
        /// stereo provider at <see cref="SampleRate"/> so it can be mixed.
        /// </summary>
        private sealed class CaptureSource : IDisposable
        {
            private readonly WasapiCapture _capture;

            public ISampleProvider Samples { get; }

            public CaptureSource(WasapiCapture capture)
            {
                _capture = capture;

                var buffer = new BufferedWaveProvider(capture.WaveFormat)
                {
                    BufferDuration        = TimeSpan.FromSeconds(2),
                    DiscardOnBufferOverflow = true,
                };
                _capture.DataAvailable += (s, e) => buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);

                Samples = ToMixFormat(buffer.ToSampleProvider());
            }

            public void Start() => _capture.StartRecording();

            public void Stop() => _capture.StopRecording();

            public void Dispose() => _capture.Dispose();

            private static ISampleProvider ToMixFormat(ISampleProvider source)
            {
                ISampleProvider sp = source;

                if (sp.WaveFormat.Channels == 1)
                    sp = new MonoToStereoSampleProvider(sp);
                else if (sp.WaveFormat.Channels != Channels)
                    throw new NotSupportedException(
                        $"Unsupported audio device channel count: {sp.WaveFormat.Channels}");

                if (sp.WaveFormat.SampleRate != SampleRate)
                    sp = new WdlResamplingSampleProvider(sp, SampleRate);

                return sp;
            }
        }
    }
}
