using System;
using System.Globalization;
using System.Threading;

namespace RigolWaveStream
{
    /// <summary>
    /// Connects to the scope over WinUSB/USBTMC, polls :WAV:DATA? continuously and
    /// publishes waveform frames to the FrameStore. No VISA runtime is required.
    /// </summary>
    public sealed class ScopeCollector
    {
        private const int MetadataIntervalSeconds = 2;
        private const int ReconnectDelayMs = 3000;

        private readonly FrameStore _store;
        private readonly WaveRenderer _renderer;
        private readonly double _targetFps;
        private readonly ManualResetEventSlim _stop = new ManualResetEventSlim(false);
        private readonly ManualResetEventSlim _resumeEvent = new ManualResetEventSlim(false);
        private readonly object _pauseLock = new object();

        private Thread _thread;
        private bool _pauseRequested;
        private ScopeLink _link;
        private Metadata _metadata = new Metadata();
        private long _metadataDueAt;
        private long _sequence;
        private DateTime _previousFrameUtc;
        private double _fps;
        private string _model = "Rigol";
        private string _serial = "";
        private string _lastLoggedError;

        public ScopeCollector(FrameStore store, WaveRenderer renderer, double targetFps)
        {
            _store = store;
            _renderer = renderer;
            _targetFps = Math.Max(1.0, Math.Min(240.0, targetFps));
        }

        public void Start()
        {
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "RigolWaveStream collector"
            };
            _thread.Start();
        }

        public void Stop()
        {
            _stop.Set();
            _resumeEvent.Set();
            if (_thread != null)
            {
                _thread.Join(3000);
            }
        }

        /// <summary>
        /// Toggles the paused/released state. Returns true when a pause was requested.
        /// The actual remote release happens on the collector thread before it waits.
        /// </summary>
        public bool TogglePaused()
        {
            lock (_pauseLock)
            {
                _pauseRequested = !_pauseRequested;
                if (_pauseRequested)
                {
                    _resumeEvent.Reset();
                }
                else
                {
                    _resumeEvent.Set();
                }
                return _pauseRequested;
            }
        }

        public bool PauseRequested
        {
            get
            {
                lock (_pauseLock)
                {
                    return _pauseRequested;
                }
            }
        }

        private void Run()
        {
            try
            {
                while (!_stop.IsSet)
                {
                    if (PauseRequested)
                    {
                        EnterPausedMode();
                        WaitHandle.WaitAny(new WaitHandle[] { _resumeEvent.WaitHandle, _stop.WaitHandle });
                        if (_stop.IsSet)
                        {
                            break;
                        }
                        LeavePausedMode();
                        continue;
                    }

                    try
                    {
                        if (_link == null)
                        {
                            Connect();
                            _lastLoggedError = null;
                        }

                        long cycleStart = System.Diagnostics.Stopwatch.GetTimestamp();

                        if (System.Diagnostics.Stopwatch.GetTimestamp() >= _metadataDueAt)
                        {
                            UpdateMetadata();
                        }

                        byte[] ch1 = _metadata.Ch1Enabled ? ReadWave(1) : null;
                        byte[] ch2 = _metadata.Ch2Enabled ? ReadWave(2) : null;

                        DateTime now = DateTime.UtcNow;
                        if (_previousFrameUtc != default(DateTime))
                        {
                            double seconds = (now - _previousFrameUtc).TotalSeconds;
                            if (seconds > 0.0001)
                            {
                                double instant = 1.0 / seconds;
                                _fps = _fps <= 0 ? instant : (_fps * 0.9 + instant * 0.1);
                            }
                        }
                        _previousFrameUtc = now;

                        WaveFrame frame = BuildFrame(ch1, ch2, now);
                        byte[] jpeg = null;
                        try
                        {
                            jpeg = _renderer.Render(frame);
                        }
                        catch (Exception renderError)
                        {
                            Log("render error: " + Describe(renderError));
                        }

                        _store.Update(frame, jpeg);

                        double targetPeriodMs = 1000.0 / _targetFps;
                        double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - cycleStart) * 1000.0
                                           / System.Diagnostics.Stopwatch.Frequency;
                        int sleepMs = (int)Math.Floor(targetPeriodMs - elapsedMs);
                        if (sleepMs > 0)
                        {
                            _stop.Wait(sleepMs);
                        }
                    }
                    catch (Exception ex)
                    {
                        HandleCommunicationError(ex);
                    }
                }
            }
            finally
            {
                ReleaseLinkAndReturnLocal();
            }
        }

        private void EnterPausedMode()
        {
            if (_link != null)
            {
                try
                {
                    _link.Write(":KEY:LOCK DISable");
                    _link.Write(":KEY:FORCe");
                    Log("paused; front panel released");
                }
                catch (Exception ex)
                {
                    Log("cannot release front panel: " + Describe(ex));
                    HandleCommunicationError(ex);
                }
            }
            else
            {
                Log("paused");
            }

            WaveFrame source = _store.SnapshotFrame();
            WaveFrame pausedFrame = CopyFrame(source, true);
            try
            {
                _store.Update(pausedFrame, _renderer.Render(pausedFrame));
            }
            catch
            {
                _store.Update(pausedFrame, null);
            }

            _previousFrameUtc = default(DateTime);
            _fps = 0;
        }

        private void LeavePausedMode()
        {
            try
            {
                if (_link == null)
                {
                    Connect();
                    _lastLoggedError = null;
                }
                else
                {
                    _link.Write(":RUN");
                    _metadataDueAt = 0;
                }

                _previousFrameUtc = default(DateTime);
                _fps = 0;
                Log("resumed");
            }
            catch (Exception ex)
            {
                HandleCommunicationError(ex);
            }
        }

        private WaveFrame CopyFrame(WaveFrame source, bool paused)
        {
            return new WaveFrame
            {
                Sequence = ++_sequence,
                TimestampUtc = DateTime.UtcNow,
                Connected = source != null && source.Connected,
                Paused = paused,
                Model = source != null ? source.Model : _model,
                Serial = source != null ? source.Serial : _serial,
                Error = source != null ? source.Error : null,
                Points = source != null ? source.Points : 0,
                Fps = 0,
                TimebaseSecPerDiv = source != null ? source.TimebaseSecPerDiv : _metadata.TimebaseSecPerDiv,
                SampleRate = source != null ? source.SampleRate : _metadata.SampleRate,
                Ch1 = source != null ? source.Ch1 : null,
                Ch2 = source != null ? source.Ch2 : null
            };
        }

        private void ReleaseLinkAndReturnLocal()
        {
            ScopeLink link = _link;
            _link = null;
            if (link == null)
            {
                return;
            }

            try
            {
                link.Write(":KEY:LOCK DISable");
                link.Write(":KEY:FORCe");
            }
            catch
            {
            }

            try
            {
                link.Dispose();
            }
            catch
            {
            }
        }

        private void Connect()
        {
            var link = new ScopeLink();
            try
            {
                link.Open();
                string idn = link.QueryText("*IDN?");
                ParseIdentity(idn);

                // Make the instrument live, unlock the front panel and leave Rmt.
                link.Write(":RUN");
                link.Write(":KEY:LOCK DISable");
                link.Write(":KEY:FORCe");

                _link = link;
                UpdateMetadata();
                _previousFrameUtc = default(DateTime);
                _fps = 0;

                Log("connected: " + _model + " SN " + _serial + " (" + idn + ")");
            }
            catch
            {
                link.Dispose();
                throw;
            }
        }

        private void UpdateMetadata()
        {
            var metadata = new Metadata
            {
                Ch1Enabled = QueryBool(":CHAN1:DISP?"),
                Ch2Enabled = QueryBool(":CHAN2:DISP?"),
                Ch1VoltsPerDiv = QueryDouble(":CHAN1:SCAL?", _metadata.Ch1VoltsPerDiv),
                Ch1OffsetVolts = QueryDouble(":CHAN1:OFFS?", _metadata.Ch1OffsetVolts),
                Ch1Probe = QueryDouble(":CHAN1:PROB?", _metadata.Ch1Probe),
                Ch2VoltsPerDiv = QueryDouble(":CHAN2:SCAL?", _metadata.Ch2VoltsPerDiv),
                Ch2OffsetVolts = QueryDouble(":CHAN2:OFFS?", _metadata.Ch2OffsetVolts),
                Ch2Probe = QueryDouble(":CHAN2:PROB?", _metadata.Ch2Probe),
                TimebaseSecPerDiv = QueryDouble(":TIM:SCAL?", _metadata.TimebaseSecPerDiv),
                SampleRate = QueryDouble(":ACQ:SAMP?", _metadata.SampleRate)
            };

            _metadata = metadata;
            _metadataDueAt = System.Diagnostics.Stopwatch.GetTimestamp()
                             + System.Diagnostics.Stopwatch.Frequency * MetadataIntervalSeconds;
        }

        private WaveFrame BuildFrame(byte[] ch1, byte[] ch2, DateTime now)
        {
            return new WaveFrame
            {
                Sequence = ++_sequence,
                TimestampUtc = now,
                Connected = true,
                Paused = false,
                Model = _model,
                Serial = _serial,
                Error = null,
                Points = ch1 != null && ch1.Length > 0 ? ch1.Length : (ch2 != null ? ch2.Length : 0),
                Fps = _fps,
                TimebaseSecPerDiv = _metadata.TimebaseSecPerDiv,
                SampleRate = _metadata.SampleRate,
                Ch1 = BuildChannel(_metadata.Ch1Enabled, _metadata.Ch1VoltsPerDiv,
                    _metadata.Ch1OffsetVolts, _metadata.Ch1Probe, ch1),
                Ch2 = BuildChannel(_metadata.Ch2Enabled, _metadata.Ch2VoltsPerDiv,
                    _metadata.Ch2OffsetVolts, _metadata.Ch2Probe, ch2)
            };
        }

        private static WaveChannel BuildChannel(bool enabled, double voltsPerDiv, double offsetVolts,
            double probe, byte[] raw)
        {
            return new WaveChannel
            {
                Enabled = enabled,
                VoltsPerDiv = voltsPerDiv,
                OffsetVolts = offsetVolts,
                Probe = probe,
                Raw = enabled ? raw : null
            };
        }

        private void HandleCommunicationError(Exception ex)
        {
            string message = Describe(ex);
            ScopeLink link = _link;
            _link = null;
            if (link != null)
            {
                try { link.Dispose(); } catch { }
            }

            _previousFrameUtc = default(DateTime);
            _fps = 0;

            if (!string.Equals(message, _lastLoggedError, StringComparison.Ordinal))
            {
                Log("communication error: " + message);
                _lastLoggedError = message;
            }

            WaveFrame offline = FrameStore.Offline(message, ++_sequence, _model, _serial);
            try
            {
                _store.Update(offline, _renderer.Render(offline));
            }
            catch
            {
                _store.Update(offline, null);
            }

            _stop.Wait(ReconnectDelayMs);
        }

        private byte[] ReadWave(int channel)
        {
            byte[] payload = _link.QueryWaveform(channel);
            if (payload == null || payload.Length == 0)
            {
                throw new InvalidOperationException("CH" + channel + " returned no waveform data.");
            }
            return payload;
        }

        private double QueryDouble(string command, double fallback)
        {
            string response = _link.QueryText(command);
            if (double.TryParse(response, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            {
                return value;
            }
            Log("cannot parse " + command + " response '" + response + "'");
            return fallback;
        }

        private bool QueryBool(string command)
        {
            string response = _link.QueryText(command);
            return response == "1" || response.Equals("ON", StringComparison.OrdinalIgnoreCase)
                   || response.Equals("TRUE", StringComparison.OrdinalIgnoreCase);
        }

        private void ParseIdentity(string idn)
        {
            string[] parts = idn.Split(',');
            if (parts.Length >= 3)
            {
                _model = parts[1].Trim();
                _serial = parts[2].Trim();
            }
            else
            {
                _model = string.IsNullOrEmpty(idn) ? "Rigol" : idn.Trim();
                _serial = "";
            }
        }

        private static string Describe(Exception ex)
        {
            string message = "";
            for (Exception current = ex; current != null; current = current.InnerException)
            {
                if (message.Length > 0)
                {
                    message += " -> ";
                }
                message += current.Message;
            }
            return message;
        }

        private static void Log(string message)
        {
            lock (typeof(ScopeCollector))
            {
                Console.WriteLine("[{0:HH:mm:ss}] {1}", DateTime.Now, message);
            }
        }

        private sealed class Metadata
        {
            public bool Ch1Enabled = true;
            public bool Ch2Enabled = true;
            public double Ch1VoltsPerDiv;
            public double Ch1OffsetVolts;
            public double Ch1Probe = 1;
            public double Ch2VoltsPerDiv;
            public double Ch2OffsetVolts;
            public double Ch2Probe = 1;
            public double TimebaseSecPerDiv;
            public double SampleRate;
        }
    }
}
