using LegionGo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace CommonTweaks.LegionInputProbe
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            var outputDirectory = AppDomain.CurrentDomain.BaseDirectory;
            var logPath = Path.Combine(outputDirectory, $"legion-input-probe-{DateTime.Now:yyyyMMdd-HHmmss}.log");

            try
            {
                using var writer = new StreamWriter(logPath, append: false, encoding: Encoding.UTF8) { AutoFlush = true };
                WriteLine(writer, "CommonTweaks Legion Input Probe");
                WriteLine(writer, $"Started: {DateTime.Now:O}");
                WriteLine(writer, "Press the Legion Space, Quick Menu, Show Desktop, and App Switching buttons one at a time.");
                WriteLine(writer, "Press Q in this console to stop.");
                WriteLine(writer, string.Empty);

                using var controller = new LegionGoController();
                if (!controller.Connect())
                {
                    WriteLine(writer, "Failed to connect to a Legion controller HID interface.");
                    WriteLine(writer, "Make sure the controllers are attached and rerun this probe on the Legion Go 2.");
                    return 1;
                }

                WriteLine(writer, $"Connected: {controller.DeviceInfo ?? "Unknown device"}");
                WriteLine(writer, string.Empty);

                byte[] lastReport = null;
                var seenReports = new Dictionary<string, int>(StringComparer.Ordinal);

                while (true)
                {
                    if (Console.KeyAvailable)
                    {
                        var key = Console.ReadKey(intercept: true);
                        if (key.Key == ConsoleKey.Q)
                        {
                            WriteLine(writer, "Stopping probe on user request.");
                            break;
                        }
                    }

                    var report = controller.ReadResponse(250);
                    if (report == null || report.Length == 0)
                    {
                        continue;
                    }

                    var hex = LegionGoController.FormatHex(report, report.Length);
                    if (lastReport != null && report.SequenceEqual(lastReport))
                    {
                        continue;
                    }

                    var diff = DescribeDiff(lastReport, report);
                    var reportKey = BitConverter.ToString(report);
                    seenReports.TryGetValue(reportKey, out var count);
                    seenReports[reportKey] = count + 1;

                    WriteLine(writer, $"[{DateTime.Now:HH:mm:ss.fff}] Report ({report.Length} bytes, seen {seenReports[reportKey]}x)");
                    WriteLine(writer, $"  Hex: {hex}");
                    if (!string.IsNullOrEmpty(diff))
                    {
                        WriteLine(writer, $"  Diff: {diff}");
                    }

                    lastReport = report.ToArray();
                }

                WriteLine(writer, string.Empty);
                WriteLine(writer, $"Finished: {DateTime.Now:O}");
                WriteLine(writer, $"Log saved to: {logPath}");
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Probe failed: {ex}");
                return 2;
            }
        }

        private static void WriteLine(StreamWriter writer, string line)
        {
            Console.WriteLine(line);
            writer.WriteLine(line);
        }

        private static string DescribeDiff(byte[] previous, byte[] current)
        {
            if (current == null || current.Length == 0)
            {
                return string.Empty;
            }

            if (previous == null || previous.Length == 0)
            {
                return "first report";
            }

            var parts = new List<string>();
            var maxLength = Math.Max(previous.Length, current.Length);
            for (var i = 0; i < maxLength; i++)
            {
                var oldValue = i < previous.Length ? previous[i] : (byte)0;
                var newValue = i < current.Length ? current[i] : (byte)0;
                if (oldValue == newValue)
                {
                    continue;
                }

                parts.Add($"[{i}] {oldValue:X2}->{newValue:X2}");
            }

            return parts.Count > 0 ? string.Join(", ", parts) : "no byte changes";
        }
    }
}
