using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace RigolWaveStream
{
    /// <summary>
    /// Tiny loopback-only HTTP server. It exposes a browser view, an MJPEG stream,
    /// and a JSON snapshot of the latest waveform frame for PC-side parsing.
    /// </summary>
    public sealed class HttpServer
    {
        private const string HtmlPage = """
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Rigol Waveform Stream</title>
<style>
  html { height: 100%; }
  body { margin: 0; height: 100vh; height: 100dvh; display: flex; flex-direction: column; overflow: hidden; background: #080a0c; color: #dce6e2; font-family: Consolas, "Microsoft YaHei", monospace; }
  #bar { flex: 0 0 auto; display: flex; flex-wrap: wrap; gap: 4px 18px; align-items: baseline; padding: 6px 14px; background: #111518; border-bottom: 1px solid #26302d; }
  #bar b { color: #ffd84a; }
  #status { color: #8fb3a8; font-size: 13px; }
  #pause { margin-left: auto; cursor: pointer; font: inherit; font-size: 13px; color: #dce6e2; background: #18201d; border: 1px solid #3a4a44; border-radius: 4px; padding: 3px 12px; white-space: nowrap; }
  #pause:hover { border-color: #74c7ff; }
  #pause.paused { background: #ffd84a; color: #111; border-color: #ffd84a; font-weight: bold; }
  a { color: #74c7ff; text-decoration: none; font-size: 13px; }
  a:hover { text-decoration: underline; }
  #stage { flex: 1 1 auto; min-height: 0; display: flex; align-items: center; justify-content: center; padding: 0 8px 8px; box-sizing: border-box; }
  #view { display: block; width: auto; height: auto; max-width: 100%; max-height: 100%; background: #080a0c; }
</style>
</head>
<body>
<div id="bar">
  <b>Rigol Waveform Stream</b>
  <span id="status">connecting...</span>
  <a href="/frame.json" target="_blank">frame.json</a>
  <a href="/status.json" target="_blank">status.json</a>
  <button id="pause" type="button" title="空格键切换">暂停 / 释放面板</button>
</div>
<main id="stage">
  <img id="view" src="/stream.mjpeg" alt="live waveform stream">
</main>
<script>
const pauseButton = document.getElementById('pause');
const statusEl = document.getElementById('status');
let paused = false;
let busy = false;

function applyPaused(value) {
  paused = !!value;
  pauseButton.textContent = paused ? '恢复采集' : '暂停 / 释放面板';
  pauseButton.classList.toggle('paused', paused);
  pauseButton.setAttribute('aria-pressed', paused ? 'true' : 'false');
}

async function refreshStatus() {
  try {
    const response = await fetch('/status.json', { cache: 'no-store' });
    const s = await response.json();
    const effectivePaused = s.paused || s.pause_requested;
    applyPaused(effectivePaused);
    if (effectivePaused) {
      statusEl.style.color = '#ffd84a';
      statusEl.textContent = '已暂停 · 前面板已释放（空格恢复）';
    } else if (!s.connected) {
      statusEl.style.color = '#ff8a8a';
      statusEl.textContent = 'OFFLINE ' + (s.error || '');
    } else {
      statusEl.style.color = '#8fb3a8';
      statusEl.textContent = s.model + ' · ' + s.points + ' pts · ' + s.fps.toFixed(1) + ' fps · seq ' + s.sequence;
    }
  } catch (e) {
    statusEl.style.color = '#ff8a8a';
    statusEl.textContent = 'server unavailable';
  }
}

async function togglePause() {
  if (busy) return;
  busy = true;
  try {
    const response = await fetch('/api/toggle', { method: 'POST' });
    if (!response.ok) throw new Error('HTTP ' + response.status);
    const result = await response.json();
    applyPaused(result.paused);
    await refreshStatus();
  } catch (e) {
    statusEl.style.color = '#ff8a8a';
    statusEl.textContent = '控制失败: ' + e.message;
  } finally {
    busy = false;
  }
}

pauseButton.addEventListener('click', function () {
  togglePause();
  pauseButton.blur();
});
document.addEventListener('keydown', function (event) {
  if (event.code === 'Space' && !event.repeat && document.activeElement !== pauseButton) {
    event.preventDefault();
    togglePause();
  }
});
(async function poll() {
  await refreshStatus();
  setTimeout(poll, 500);
})();
</script>
</body>
</html>
""";

        private readonly int _port;
        private readonly FrameStore _store;
        private readonly ScopeCollector _collector;
        private readonly object _logGate = new object();
        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _running;

        public HttpServer(int port, FrameStore store, ScopeCollector collector)
        {
            _port = port;
            _store = store;
            _collector = collector;
        }

        public void Start()
        {
            _listener = new TcpListener(IPAddress.Loopback, _port);
            _listener.Start();
            _running = true;
            _acceptThread = new Thread(AcceptLoop)
            {
                IsBackground = true,
                Name = "RigolWaveStream HTTP"
            };
            _acceptThread.Start();
        }

        public void Stop()
        {
            _running = false;
            try { _listener?.Stop(); } catch { }
            if (_acceptThread != null)
            {
                try { _acceptThread.Join(1000); } catch { }
            }
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                TcpClient client = null;
                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch (SocketException)
                {
                    if (!_running) break;
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (InvalidOperationException)
                {
                    break;
                }

                ThreadPool.QueueUserWorkItem(HandleClient, client);
            }
        }

        private void HandleClient(object state)
        {
            var client = (TcpClient)state;
            try
            {
                using (client)
                {
                    client.NoDelay = true;
                    client.ReceiveTimeout = 5000;
                    client.SendTimeout = 10000;

                    using (NetworkStream stream = client.GetStream())
                    {
                        var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                        string requestLine = reader.ReadLine();
                        if (string.IsNullOrEmpty(requestLine))
                        {
                            return;
                        }

                        string header;
                        do
                        {
                            header = reader.ReadLine();
                        }
                        while (!string.IsNullOrEmpty(header));

                        string[] parts = requestLine.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length < 2)
                        {
                            SendText(stream, 400, "Bad Request", "text/plain; charset=utf-8", "bad request");
                            return;
                        }

                        string method = parts[0].ToUpperInvariant();
                        string path = parts[1];
                        int queryIndex = path.IndexOf('?');
                        if (queryIndex >= 0)
                        {
                            path = path.Substring(0, queryIndex);
                        }

                        if (method == "POST" && path == "/api/toggle")
                        {
                            bool paused = _collector.TogglePaused();
                            SendBytes(stream, 200, "OK", "application/json; charset=utf-8",
                                Encoding.UTF8.GetBytes("{\"paused\":" + (paused ? "true" : "false") + "}"));
                            return;
                        }

                        if (method != "GET")
                        {
                            SendText(stream, 405, "Method Not Allowed", "text/plain; charset=utf-8", "GET or POST /api/toggle only");
                            return;
                        }

                        switch (path)
                        {
                            case "/":
                            case "/index.html":
                                SendText(stream, 200, "OK", "text/html; charset=utf-8", HtmlPage);
                                break;
                            case "/stream.mjpeg":
                                SendMjpeg(stream);
                                break;
                            case "/frame.jpg":
                            {
                                byte[] still = _store.SnapshotJpeg(out _);
                                if (still == null)
                                {
                                    SendText(stream, 503, "Service Unavailable", "text/plain; charset=utf-8", "no frame yet");
                                }
                                else
                                {
                                    SendBytes(stream, 200, "OK", "image/jpeg", still);
                                }
                                break;
                            }
                            case "/frame.json":
                                SendBytes(stream, 200, "OK", "application/json; charset=utf-8",
                                    Encoding.UTF8.GetBytes(BuildFrameJson(_store.SnapshotFrame())));
                                break;
                            case "/status.json":
                                SendBytes(stream, 200, "OK", "application/json; charset=utf-8",
                                    Encoding.UTF8.GetBytes(BuildStatusJson(_store.SnapshotFrame(), _collector.PauseRequested)));
                                break;
                            case "/favicon.ico":
                                SendEmpty(stream, 204, "No Content");
                                break;
                            default:
                                SendText(stream, 404, "Not Found", "text/plain; charset=utf-8", "not found");
                                break;
                        }
                    }
                }
            }
            catch (IOException)
            {
                // MJPEG clients close the connection by disconnecting; this is expected.
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                Log("HTTP error: " + ex.Message);
            }
        }

        private void SendMjpeg(NetworkStream stream)
        {
            const string boundary = "frame";
            string header = "HTTP/1.1 200 OK\r\n" +
                            "Content-Type: multipart/x-mixed-replace; boundary=" + boundary + "\r\n" +
                            "Cache-Control: no-cache, no-store, must-revalidate\r\n" +
                            "Pragma: no-cache\r\n" +
                            "Access-Control-Allow-Origin: *\r\n" +
                            "Connection: close\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            stream.Write(headerBytes, 0, headerBytes.Length);
            stream.Flush();

            long lastSequence = -1;
            while (_running)
            {
                byte[] jpeg = _store.SnapshotJpeg(out long sequence);
                if (jpeg == null)
                {
                    Thread.Sleep(50);
                    continue;
                }
                if (sequence == lastSequence)
                {
                    Thread.Sleep(5);
                    continue;
                }

                string partHeader = "--" + boundary + "\r\n" +
                                    "Content-Type: image/jpeg\r\n" +
                                    "Content-Length: " + jpeg.Length + "\r\n\r\n";
                byte[] partBytes = Encoding.ASCII.GetBytes(partHeader);
                stream.Write(partBytes, 0, partBytes.Length);
                stream.Write(jpeg, 0, jpeg.Length);
                byte[] trailer = Encoding.ASCII.GetBytes("\r\n");
                stream.Write(trailer, 0, trailer.Length);
                stream.Flush();
                lastSequence = sequence;
            }
        }

        private static void SendText(NetworkStream stream, int status, string reason, string contentType, string text)
        {
            SendBytes(stream, status, reason, contentType, Encoding.UTF8.GetBytes(text));
        }

        private static void SendEmpty(NetworkStream stream, int status, string reason)
        {
            string header = "HTTP/1.1 " + status + " " + reason + "\r\n" +
                            "Content-Length: 0\r\n" +
                            "Connection: close\r\n\r\n";
            byte[] bytes = Encoding.ASCII.GetBytes(header);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }

        private static void SendBytes(NetworkStream stream, int status, string reason, string contentType, byte[] body)
        {
            string header = "HTTP/1.1 " + status + " " + reason + "\r\n" +
                            "Content-Type: " + contentType + "\r\n" +
                            "Content-Length: " + body.Length + "\r\n" +
                            "Cache-Control: no-cache, no-store, must-revalidate\r\n" +
                            "Pragma: no-cache\r\n" +
                            "Access-Control-Allow-Origin: *\r\n" +
                            "Connection: close\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            stream.Write(headerBytes, 0, headerBytes.Length);
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        private static string BuildStatusJson(WaveFrame frame, bool pauseRequested)
        {
            var sb = new StringBuilder(512);
            sb.Append('{');
            AppendNumber(sb, "sequence", frame.Sequence, false);
            AppendBool(sb, "connected", frame.Connected);
            AppendBool(sb, "paused", frame.Paused);
            AppendBool(sb, "pause_requested", pauseRequested);
            AppendString(sb, "model", frame.Model);
            AppendString(sb, "serial", frame.Serial);
            AppendNullableString(sb, "error", frame.Error);
            AppendNumber(sb, "points", frame.Points, true);
            AppendNumber(sb, "fps", frame.Fps, true);
            AppendNumber(sb, "sample_rate_sa_s", frame.SampleRate, true);
            AppendNumber(sb, "timebase_s_per_div", frame.TimebaseSecPerDiv, true);
            AppendBool(sb, "ch1_enabled", frame.Ch1 != null && frame.Ch1.Enabled);
            AppendBool(sb, "ch2_enabled", frame.Ch2 != null && frame.Ch2.Enabled);
            AppendNumber(sb, "ch1_volts_per_div", frame.Ch1 != null ? frame.Ch1.VoltsPerDiv : 0, true);
            AppendNumber(sb, "ch2_volts_per_div", frame.Ch2 != null ? frame.Ch2.VoltsPerDiv : 0, true);
            sb.Append('}');
            return sb.ToString();
        }

        private static string BuildFrameJson(WaveFrame frame)
        {
            var sb = new StringBuilder(32768);
            sb.Append('{');
            AppendNumber(sb, "sequence", frame.Sequence, false);
            AppendString(sb, "timestamp_utc", frame.TimestampUtc.ToString("o", CultureInfo.InvariantCulture));
            AppendBool(sb, "connected", frame.Connected);
            AppendBool(sb, "paused", frame.Paused);
            AppendString(sb, "model", frame.Model);
            AppendString(sb, "serial", frame.Serial);
            AppendNullableString(sb, "error", frame.Error);
            AppendNumber(sb, "points", frame.Points, true);
            AppendNumber(sb, "fps", frame.Fps, true);
            AppendNumber(sb, "sample_rate_sa_s", frame.SampleRate, true);
            AppendNumber(sb, "timebase_s_per_div", frame.TimebaseSecPerDiv, true);
            AppendNumber(sb, "zero_code", 125, true);
            AppendNumber(sb, "codes_per_div", 25, true);

            double secondsPerPoint = 0;
            if (frame.Points > 0 && frame.TimebaseSecPerDiv > 0)
            {
                secondsPerPoint = frame.TimebaseSecPerDiv * 12.0 / frame.Points;
            }
            AppendNumber(sb, "seconds_per_point", secondsPerPoint, true);
            sb.Append(",\"channels\":[");
            AppendChannel(sb, 1, frame.Ch1);
            sb.Append(',');
            AppendChannel(sb, 2, frame.Ch2);
            sb.Append("]}");
            return sb.ToString();
        }

        private static void AppendChannel(StringBuilder sb, int channelNumber, WaveChannel channel)
        {
            bool enabled = channel != null && channel.Enabled;
            sb.Append('{');
            AppendNumber(sb, "channel", channelNumber, false);
            AppendBool(sb, "enabled", enabled);
            AppendNumber(sb, "volts_per_div", channel != null ? channel.VoltsPerDiv : 0, true);
            AppendNumber(sb, "offset_v", channel != null ? channel.OffsetVolts : 0, true);
            AppendNumber(sb, "probe", channel != null ? channel.Probe : 0, true);
            sb.Append(",\"raw\":");
            byte[] raw = enabled && channel != null ? channel.Raw : null;
            if (raw == null)
            {
                sb.Append("null");
            }
            else
            {
                sb.Append('[');
                for (int i = 0; i < raw.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(raw[i]);
                }
                sb.Append(']');
            }

            sb.Append(",\"volts\":");
            if (raw == null)
            {
                sb.Append("null");
            }
            else
            {
                double voltsPerDiv = channel.VoltsPerDiv;
                double offset = channel.OffsetVolts;
                sb.Append('[');
                for (int i = 0; i < raw.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    double volts = (125.0 - raw[i]) * (voltsPerDiv / 25.0) - offset;
                    sb.Append(JsonDouble(volts));
                }
                sb.Append(']');
            }
            sb.Append('}');
        }

        private static void AppendNumber(StringBuilder sb, string name, double value, bool commaPrefix)
        {
            if (commaPrefix) sb.Append(',');
            sb.Append('"').Append(name).Append("\":").Append(JsonDouble(value));
        }

        private static void AppendBool(StringBuilder sb, string name, bool value)
        {
            sb.Append(",\"").Append(name).Append("\":").Append(value ? "true" : "false");
        }

        private static void AppendString(StringBuilder sb, string name, string value)
        {
            sb.Append(",\"").Append(name).Append("\":").Append(JsonString(value));
        }

        private static void AppendNullableString(StringBuilder sb, string name, string value)
        {
            sb.Append(",\"").Append(name).Append("\":");
            if (value == null)
            {
                sb.Append("null");
            }
            else
            {
                sb.Append(JsonString(value));
            }
        }

        private static string JsonDouble(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return "0";
            }
            return value.ToString("R", CultureInfo.InvariantCulture);
        }

        private static string JsonString(string value)
        {
            if (value == null)
            {
                return "null";
            }
            var sb = new StringBuilder(value.Length + 2);
            sb.Append('"');
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 32)
                        {
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        private static void Log(string message)
        {
            Console.WriteLine("[{0:HH:mm:ss}] {1}", DateTime.Now, message);
        }
    }
}
