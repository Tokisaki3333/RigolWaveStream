using System;
using System.Globalization;
using System.Threading;

namespace RigolWaveStream
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            int port = 8765;
            int width = 960;
            int height = 600;
            double fps = 30.0;

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--port":
                        if (i + 1 >= args.Length || !int.TryParse(args[++i], out port))
                        {
                            Console.WriteLine("invalid --port value");
                            return 2;
                        }
                        break;
                    case "--width":
                        if (i + 1 >= args.Length || !int.TryParse(args[++i], out width))
                        {
                            Console.WriteLine("invalid --width value");
                            return 2;
                        }
                        break;
                    case "--height":
                        if (i + 1 >= args.Length || !int.TryParse(args[++i], out height))
                        {
                            Console.WriteLine("invalid --height value");
                            return 2;
                        }
                        break;
                    case "--fps":
                        if (i + 1 >= args.Length ||
                            !double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out fps))
                        {
                            Console.WriteLine("invalid --fps value");
                            return 2;
                        }
                        break;
                    case "--help":
                    case "-h":
                        PrintUsage();
                        return 0;
                    default:
                        Console.WriteLine("unknown argument: " + args[i]);
                        PrintUsage();
                        return 2;
                }
            }

            if (port < 1 || port > 65535)
            {
                Console.WriteLine("port out of range");
                return 2;
            }
            width = Math.Max(480, Math.Min(3840, width));
            height = Math.Max(300, Math.Min(2160, height));
            fps = Math.Max(1.0, Math.Min(120.0, fps));

            var store = new FrameStore();
            var renderer = new WaveRenderer(width, height, port);
            var collector = new ScopeCollector(store, renderer, fps);
            var server = new HttpServer(port, store, collector);
            try
            {
                server.Start();
            }
            catch (Exception ex)
            {
                Console.WriteLine("failed to start HTTP server on 127.0.0.1:" + port + ": " + ex.Message);
                return 1;
            }

            collector.Start();

            Console.WriteLine("RigolWaveStream is running.");
            Console.WriteLine("Browser:    http://127.0.0.1:{0}/", port);
            Console.WriteLine("MJPEG:      http://127.0.0.1:{0}/stream.mjpeg", port);
            Console.WriteLine("Frame JSON: http://127.0.0.1:{0}/frame.json", port);
            Console.WriteLine("Status:     http://127.0.0.1:{0}/status.json", port);
            Console.WriteLine("Keep the oscilloscope connected and running. Close PulseMirror/other USB clients while this runs.");
            Console.WriteLine("Press Ctrl+C to stop.");

            var exit = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (sender, e) =>
            {
                e.Cancel = true;
                exit.Set();
            };
            AppDomain.CurrentDomain.ProcessExit += (sender, e) => exit.Set();

            exit.Wait();

            Console.WriteLine("Stopping...");
            collector.Stop();
            server.Stop();
            return 0;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("RigolWaveStream - DS1000E waveform stream over WinUSB/USBTMC");
            Console.WriteLine("Usage: RigolWaveStream.exe [--port 8765] [--width 960] [--height 600] [--fps 30]");
        }
    }
}
