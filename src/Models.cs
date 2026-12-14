using System;

namespace RigolWaveStream
{
    /// <summary>
    /// One channel of a waveform frame. Raw values are the 8-bit vertical codes
    /// returned by :WAV:DATA? on DS1000E/DS1000D series instruments.
    /// </summary>
    public sealed class WaveChannel
    {
        public bool Enabled { get; set; }
        public double VoltsPerDiv { get; set; }
        public double OffsetVolts { get; set; }
        public double Probe { get; set; }
        public byte[] Raw { get; set; }
    }

    public sealed class WaveFrame
    {
        public long Sequence { get; set; }
        public DateTime TimestampUtc { get; set; }
        public bool Connected { get; set; }
        public bool Paused { get; set; }
        public string Model { get; set; }
        public string Serial { get; set; }
        public string Error { get; set; }
        public int Points { get; set; }
        public double Fps { get; set; }
        public double TimebaseSecPerDiv { get; set; }
        public double SampleRate { get; set; }
        public WaveChannel Ch1 { get; set; }
        public WaveChannel Ch2 { get; set; }
    }

    /// <summary>
    /// Holds the latest waveform frame and the latest rendered JPEG. Writers replace
    /// references under a lock; readers only read immutable objects.
    /// </summary>
    public sealed class FrameStore
    {
        private readonly object _gate = new object();
        private WaveFrame _frame;
        private byte[] _jpeg;
        private long _renderSequence;

        public FrameStore()
        {
            _frame = Offline("Not connected", 0, null, null);
        }

        public void Update(WaveFrame frame, byte[] jpeg)
        {
            lock (_gate)
            {
                _frame = frame;
                if (jpeg != null)
                {
                    _jpeg = jpeg;
                    _renderSequence++;
                }
            }
        }

        public WaveFrame SnapshotFrame()
        {
            lock (_gate)
            {
                return _frame;
            }
        }

        public byte[] SnapshotJpeg(out long sequence)
        {
            lock (_gate)
            {
                sequence = _renderSequence;
                return _jpeg;
            }
        }

        public static WaveFrame Offline(string error, long sequence, string model, string serial)
        {
            return new WaveFrame
            {
                Sequence = sequence,
                TimestampUtc = DateTime.UtcNow,
                Connected = false,
                Model = model ?? "Rigol",
                Serial = serial ?? "",
                Error = error,
                Points = 0,
                Fps = 0,
                TimebaseSecPerDiv = 0,
                SampleRate = 0,
                Ch1 = new WaveChannel { Enabled = false, Raw = null },
                Ch2 = new WaveChannel { Enabled = false, Raw = null }
            };
        }
    }
}
