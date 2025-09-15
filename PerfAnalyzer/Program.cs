// Program.cs
// .NET 6/7/8 Console App
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

class Program
{
    // P/Invoke for IO counters
    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetProcessIoCounters(IntPtr hProcess, out IO_COUNTERS counters);

    static string LogFile = "performance_log.txt";

    static async Task<int> Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
            Log($"PerfAnalyzer started at {DateTime.Now:O}");
            if (args.Length == 0)
            {
                PrintUsage();
                return 1;
            }

            var exePath = args[0];
            var exeArgs = args.Length > 1 ? string.Join(' ', args, 1, args.Length - 1) : "";

            if (!File.Exists(exePath))
            {
                ConsoleWriteError($"Файл не найден: {exePath}");
                return 2;
            }

            Console.WriteLine("=== Анализ производительности приложения ===");
            Console.WriteLine($"Целевое приложение: {exePath} {exeArgs}");
            Log($"Target: {exePath} {exeArgs}");

            var result = await AnalyzeProcessAsync(exePath, exeArgs);
            await InteractiveSessionAsync(result);
            return 0;
        }
        catch (Exception ex)
        {
            ConsoleWriteError($"Ошибка: {ex.Message}");
            Log($"Exception: {ex}");
            return -1;
        }
    }

    static void PrintUsage()
    {
        Console.WriteLine("Использование:");
        Console.WriteLine("  dotnet run -- <path-to-exe> [args...]");
        Console.WriteLine();
        Console.WriteLine("Примечание: если целевое приложение умеет логировать внутренние методы, используйте строки в stdout/stderr формата:");
        Console.WriteLine("  [PERF] START:MethodName");
        Console.WriteLine("  [PERF] END:MethodName");
        Console.WriteLine("или");
        Console.WriteLine("  [PERF] METHOD:MethodName:123  (где 123 — время в миллисекундах)");
        Console.WriteLine();
    }

    static void ConsoleWriteError(string text)
    {
        var old = Console.ForegroundColor;
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine(text);
        Console.ForegroundColor = old;
    }

    static void ConsoleWriteWarn(string text)
    {
        var old = Console.ForegroundColor;
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine(text);
        Console.ForegroundColor = old;
    }

    static void Log(string s)
    {
        try
        {
            File.AppendAllText(LogFile, $"[{DateTime.Now:O}] {s}{Environment.NewLine}");
        }
        catch { /* best-effort logging */ }
    }

    class Sample
    {
        public DateTime Time;
        public TimeSpan TotalProcTime; // process total CPU time at sample
        public long WorkingSet;
        public IO_COUNTERS Io;
    }

    class MethodTiming
    {
        public string Name;
        public TimeSpan Duration;
        public int Count = 1;
    }

    class AnalysisResult
    {
        public TimeSpan WallTime;
        public double AvgCpuPercent;
        public long PeakMemory;
        public ulong IoReadOpsDelta;
        public ulong IoWriteOpsDelta;
        public List<MethodTiming> Methods = new();
        public List<(TimeSpan Start, TimeSpan Length, double CpuPercent, long AvgMemory)> HotSegments = new();
        public string RawReport;
    }

    static async Task<AnalysisResult> AnalyzeProcessAsync(string exePath, string exeArgs)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            Arguments = exeArgs,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };

        var samples = new List<Sample>();
        var parsedMethods = new Dictionary<string, List<TimeSpan>>();
        var methodStack = new Dictionary<string, Stack<DateTime>>();

        proc.OutputDataReceived += (s, e) =>
        {
            if (e.Data == null) return;
            Console.WriteLine(e.Data);
            Log($"[target stdout] {e.Data}");
            ParsePerfLogLine(e.Data, parsedMethods, methodStack);
        };
        proc.ErrorDataReceived += (s, e) =>
        {
            if (e.Data == null) return;
            ConsoleWriteWarn(e.Data);
            Log($"[target stderr] {e.Data}");
            ParsePerfLogLine(e.Data, parsedMethods, methodStack);
        };

        DateTime startWall;
        var sw = new Stopwatch();

        try
        {
            startWall = DateTime.UtcNow;
            proc.Start();
        }
        catch (Exception ex)
        {
            ConsoleWriteError($"Не удалось запустить процесс: {ex.Message}");
            Log($"Start failed: {ex}");
            throw;
        }

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        sw.Start();

        // initial IO counters if available
        IO_COUNTERS initialIo = new IO_COUNTERS();
        try
        {
            if (!GetProcessIoCounters(proc.Handle, out initialIo))
            {
                // may fail if insufficient privileges
                initialIo = default;
            }
        }
        catch { initialIo = default; }

        // sampling loop
        TimeSpan lastTotalProc = TimeSpan.Zero;
        DateTime lastSampleTime = DateTime.UtcNow;
        int processorCount = Environment.ProcessorCount;

        while (!proc.HasExited)
        {
            await Task.Delay(200); // sample every 200 ms
            try
            {
                var timeNow = DateTime.UtcNow;
                var totalProcTime = proc.TotalProcessorTime;
                var ws = proc.WorkingSet64;

                IO_COUNTERS io = new IO_COUNTERS();
                try
                {
                    GetProcessIoCounters(proc.Handle, out io);
                }
                catch { io = default; }

                samples.Add(new Sample
                {
                    Time = timeNow,
                    TotalProcTime = totalProcTime,
                    WorkingSet = ws,
                    Io = io
                });

                lastTotalProc = totalProcTime;
                lastSampleTime = timeNow;
            }
            catch (Exception ex)
            {
                Log($"Sampling exception: {ex}");
            }
        }

        sw.Stop();
        var endWall = DateTime.UtcNow;
        var wallTime = endWall - startWall;

        // final sample
        try
        {
            var totalProcTime = proc.TotalProcessorTime;
            var ws = proc.WorkingSet64;
            IO_COUNTERS io = new IO_COUNTERS();
            try { GetProcessIoCounters(proc.Handle, out io); } catch { io = default; }
            samples.Add(new Sample { Time = DateTime.UtcNow, TotalProcTime = totalProcTime, WorkingSet = ws, Io = io });
        }
        catch { }

        // Analyze samples
        var result = new AnalysisResult();
        result.WallTime = wallTime;

        // CPU average
        double avgCpu = 0;
        int cpuSamples = 0;
        for (int i = 1; i < samples.Count; i++)
        {
            var prev = samples[i - 1];
            var cur = samples[i];
            var deltaProc = cur.TotalProcTime - prev.TotalProcTime;
            var deltaWallMs = (cur.Time - prev.Time).TotalMilliseconds;
            if (deltaWallMs <= 0) continue;
            var cpuPct = (deltaProc.TotalMilliseconds / (deltaWallMs * processorCount)) * 100.0;
            avgCpu += cpuPct;
            cpuSamples++;
        }
        result.AvgCpuPercent = cpuSamples > 0 ? avgCpu / cpuSamples : 0.0;

        // Peak memory
        long peak = 0;
        foreach (var s in samples) if (s.WorkingSet > peak) peak = s.WorkingSet;
        result.PeakMemory = peak;

        // IO deltas
        if (samples.Count >= 2)
        {
            var first = samples[0].Io;
            var last = samples[^1].Io;
            result.IoReadOpsDelta = last.ReadOperationCount - first.ReadOperationCount;
            result.IoWriteOpsDelta = last.WriteOperationCount - first.WriteOperationCount;
        }

        // Methods from parsed logs
        foreach (var kv in parsedMethods)
        {
            var name = kv.Key;
            var durations = kv.Value;
            var sum = TimeSpan.Zero;
            foreach (var t in durations) sum += t;
            var mt = new MethodTiming { Name = name, Duration = sum, Count = durations.Count };
            result.Methods.Add(mt);
        }

        // If no method logs, try to identify hot time segments by sampling
        if (result.Methods.Count == 0)
        {
            // aggregate samples into consecutive segments and find top segments by cpu
            // We'll compute cpu per-sample and then find contiguous high-cpu stretches
            var perSampleCpu = new List<double>();
            var perSampleTime = new List<DateTime>();
            var perSampleMem = new List<long>();
            for (int i = 1; i < samples.Count; i++)
            {
                var prev = samples[i - 1];
                var cur = samples[i];
                var dProc = cur.TotalProcTime - prev.TotalProcTime;
                var dWall = (cur.Time - prev.Time).TotalMilliseconds;
                if (dWall <= 0) continue;
                var cpuPct = (dProc.TotalMilliseconds / (dWall * processorCount)) * 100.0;
                perSampleCpu.Add(cpuPct);
                perSampleTime.Add(prev.Time);
                perSampleMem.Add(prev.WorkingSet);
            }

            // sliding window segments (e.g., 1s windows)
            int windowSamples = Math.Max(1, (int)(1000 / 200)); // sample=200ms
            var segments = new List<(int startIdx, double avgCpu, long avgMem, TimeSpan length)>();
            for (int i = 0; i < perSampleCpu.Count; i += windowSamples)
            {
                int j = Math.Min(perSampleCpu.Count - 1, i + windowSamples - 1);
                double sumCpu = 0; long sumMem = 0; int cnt = 0;
                for (int k = i; k <= j && k < perSampleCpu.Count; k++)
                {
                    sumCpu += perSampleCpu[k];
                    sumMem += perSampleMem[k];
                    cnt++;
                }
                if (cnt == 0) continue;
                segments.Add((i, sumCpu / cnt, sumMem / cnt, TimeSpan.FromMilliseconds(cnt * 200)));
            }

            // pick top 3 by avgCpu
            segments.Sort((a, b) => b.avgCpu.CompareTo(a.avgCpu));
            int take = Math.Min(3, segments.Count);
            for (int idx = 0; idx < take; idx++)
            {
                var seg = segments[idx];
                var startTime = perSampleTime[seg.startIdx];
                var offset = startTime - startWall;
                result.HotSegments.Add((offset, seg.length, seg.avgCpu, seg.avgMem));
            }
        }
        else
        {
            // if methods known, also create hot segments from methods
            foreach (var m in result.Methods)
            {
                result.HotSegments.Add((TimeSpan.Zero, m.Duration, (m.Duration.TotalMilliseconds / wallTime.TotalMilliseconds) * 100.0, 0));
            }
        }

        // Build raw report
        var sb = new StringBuilder();
        sb.AppendLine("=== Анализ производительности приложения ===");
        sb.AppendLine($"Общее время выполнения: {result.WallTime.TotalSeconds:F3} сек");
        sb.AppendLine($"Средняя загрузка CPU: {result.AvgCpuPercent:F1}%");
        sb.AppendLine($"Пиковое использование RAM: {FormatBytes(result.PeakMemory)}");
        sb.AppendLine($"Операции чтения (delta): {result.IoReadOpsDelta}");
        sb.AppendLine($"Операции записи (delta): {result.IoWriteOpsDelta}");

        sb.AppendLine();
        sb.AppendLine("Найденные узкие места:");
        if (result.Methods.Count > 0)
        {
            int i = 1;
            result.Methods.Sort((a, b) => b.Duration.CompareTo(a.Duration));
            foreach (var m in result.Methods)
            {
                sb.AppendLine($"{i}. Метод '{m.Name}': {m.Duration.TotalSeconds:F3} сек (вызовов: {m.Count})");
                i++;
            }
        }
        else if (result.HotSegments.Count > 0)
        {
            int i = 1;
            foreach (var s in result.HotSegments)
            {
                sb.AppendLine($"{i}. Сегмент с высоким CPU: старт в {s.Start.TotalSeconds:F2}s, длина {s.Length.TotalSeconds:F2}s, CPU ~{s.CpuPercent:F1}%, средняя RAM {FormatBytes(s.AvgMemory)}");
                i++;
            }
        }
        else
        {
            sb.AppendLine("Явных узких мест по методам/логам не обнаружено (попробуйте встроить PERF-логи в целевое приложение).");
        }

        sb.AppendLine();
        sb.AppendLine("Рекомендации:");
        // heuristics
        if (result.AvgCpuPercent > 60)
            sb.AppendLine("- Высокая нагрузка CPU: попробуйте профилировать алгоритмы, уменьшить сложность (O(n^2) -> O(n log n)), использовать параллелизм/Task, избегать дорогостоящих аллокаций в горячих циклах.");
        else
            sb.AppendLine("- CPU в норме. Если есть локальные высокие сегменты — оптимизируйте соответствующие участки.");

        if (result.IoReadOpsDelta + result.IoWriteOpsDelta > 1000)
            sb.AppendLine("- Много операций ввода-вывода: используйте буферизацию, батчи, асинхронный ввод/вывод, уменьшите частоту fsync/Flush calls.");
        else
            sb.AppendLine("- IO операций не чрезмерно много по суммарному счёту.");

        if (result.PeakMemory > 200 * 1024 * 1024)
            sb.AppendLine("- Память высока (>200MB): рассмотрите стриминг данных вместо полной загрузки в память, повторное использование буферов, Object Pooling.");
        else
            sb.AppendLine("- Потребление памяти в приемлемых пределах.");

        sb.AppendLine();
        sb.AppendLine("Прогнозируемое улучшение (эвристика):");
        if (result.Methods.Count > 0)
        {
            foreach (var m in result.Methods)
            {
                // naive heuristic: optimizing a hotspot yields 30-50% improvement proportional to its share
                double share = m.Duration.TotalMilliseconds / Math.Max(1, result.WallTime.TotalMilliseconds);
                double gain = Math.Min(0.6, 0.45 * share / 0.25 + 0.05); // heuristic
                sb.AppendLine($"- Оптимизация метода '{m.Name}': ~{gain * 100:F0}% уменьшение полного времени (эвристика).");
            }
        }
        else
        {
            if (result.HotSegments.Count > 0)
                sb.AppendLine("- Оптимизация горячих сегментов: возможно до 20-40% в зависимости от типа оптимизации.");
            else
                sb.AppendLine("- Нет очевидных целей для крупной оптимизации.");
        }

        var report = sb.ToString();
        Console.WriteLine();
        Console.WriteLine(report);
        Log("Analysis complete.");
        result.RawReport = report;

        // Save default report
        try
        {
            File.WriteAllText("performance_report.txt", report, Encoding.UTF8);
            Console.WriteLine($"Отчет сохранен в файл: performance_report.txt");
            Log("Saved performance_report.txt");
        }
        catch (Exception ex)
        {
            ConsoleWriteWarn($"Не удалось сохранить отчет: {ex.Message}");
            Log($"Save report failed: {ex}");
        }

        return result;
    }

    static void ParsePerfLogLine(string line, Dictionary<string, List<TimeSpan>> parsedMethods, Dictionary<string, Stack<DateTime>> methodStack)
    {
        // Accept several formats:
        // [PERF] START:MethodName
        // [PERF] END:MethodName
        // [PERF] METHOD:MethodName:123   (ms)
        // [PERF] METHOD:MethodName:0.123 (seconds)
        try
        {
            if (!line.Contains("[PERF]")) return;
            var content = line.Substring(line.IndexOf("[PERF]") + "[PERF]".Length).Trim();

            var m1 = Regex.Match(content, @"^START:(.+)$");
            if (m1.Success)
            {
                var name = m1.Groups[1].Value.Trim();
                if (!methodStack.ContainsKey(name)) methodStack[name] = new Stack<DateTime>();
                methodStack[name].Push(DateTime.UtcNow);
                return;
            }
            var m2 = Regex.Match(content, @"^END:(.+)$");
            if (m2.Success)
            {
                var name = m2.Groups[1].Value.Trim();
                if (methodStack.ContainsKey(name) && methodStack[name].Count > 0)
                {
                    var start = methodStack[name].Pop();
                    var dur = DateTime.UtcNow - start;
                    if (!parsedMethods.ContainsKey(name)) parsedMethods[name] = new List<TimeSpan>();
                    parsedMethods[name].Add(dur);
                }
                return;
            }
            var m3 = Regex.Match(content, @"^METHOD:(.+?):([\d\.]+)$");
            if (m3.Success)
            {
                var name = m3.Groups[1].Value.Trim();
                var val = m3.Groups[2].Value;
                double num = double.Parse(val.Replace(',', '.'));
                TimeSpan dur;
                if (num > 1000) // assume ms
                    dur = TimeSpan.FromMilliseconds(num);
                else
                    dur = TimeSpan.FromMilliseconds(num); // by default ms
                if (!parsedMethods.ContainsKey(name)) parsedMethods[name] = new List<TimeSpan>();
                parsedMethods[name].Add(dur);
                return;
            }
        }
        catch (Exception ex)
        {
            Log($"ParsePerfLogLine failed: {ex}");
        }
    }

    static string FormatBytes(long b)
    {
        if (b < 1024) return b + " B";
        double kb = b / 1024.0;
        if (kb < 1024) return $"{kb:F1} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:F1} MB";
        return $"{mb / 1024.0:F1} GB";
    }

    static async Task InteractiveSessionAsync(AnalysisResult result)
    {
        while (true)
        {
            Console.WriteLine();
            Console.WriteLine("Интерактивный режим — выберите действие:");
            Console.WriteLine("  1) Показать краткий отчет");
            Console.WriteLine("  2) Показать найденные узкие места подробно");
            Console.WriteLine("  3) Сохранить отчет в файл");
            Console.WriteLine("  4) Экспорт логов (performance_log.txt)");
            Console.WriteLine("  0) Выйти");
            Console.Write("> ");
            var key = Console.ReadLine()?.Trim();
            if (key == "1")
            {
                Console.WriteLine(result.RawReport);
            }
            else if (key == "2")
            {
                if (result.Methods.Count > 0)
                {
                    int i = 1;
                    foreach (var m in result.Methods)
                    {
                        Console.WriteLine($"[{i}] Метод: {m.Name}");
                        Console.WriteLine($"    Общее время: {m.Duration.TotalSeconds:F3}s");
                        Console.WriteLine($"    Кол-во вызовов: {m.Count}");
                        Console.WriteLine("    Рекомендации:");
                        Console.WriteLine($"      - Проверьте алгоритмическую сложность в '{m.Name}'.");
                        Console.WriteLine($"      - Кэширование результатов, уменьшение аллокаций, использование Span/ArrayPool, параллелизация (если безопасно).");
                        i++;
                    }
                }
                else if (result.HotSegments.Count > 0)
                {
                    int i = 1;
                    foreach (var s in result.HotSegments)
                    {
                        Console.WriteLine($"[{i}] Сегмент: старт {s.Start.TotalSeconds:F2}s длина {s.Length.TotalSeconds:F2}s");
                        Console.WriteLine($"    CPU ~{s.CpuPercent:F1}%  Avg RAM {FormatBytes(s.AvgMemory)}");
                        Console.WriteLine("    Рекомендации:");
                        Console.WriteLine("      - Если это IO-heavy: батчи, буферизация, async IO.");
                        Console.WriteLine("      - Если CPU-heavy: алгоритмическая оптимизация, уменьшение аллокаций в горячем цикле.");
                        i++;
                    }
                }
                else
                {
                    Console.WriteLine("Деталей не обнаружено. Попробуйте встроить PERF-логи в целевое приложение.");
                }
            }
            else if (key == "3")
            {
                Console.Write("Введите имя файла (Enter = performance_report.txt): ");
                var fname = Console.ReadLine();
                if (string.IsNullOrWhiteSpace(fname)) fname = "performance_report.txt";
                try
                {
                    File.WriteAllText(fname, result.RawReport, Encoding.UTF8);
                    Console.WriteLine($"Отчет сохранён в {fname}");
                    Log($"Report saved by user to {fname}");
                }
                catch (Exception ex)
                {
                    ConsoleWriteError($"Не удалось сохранить файл: {ex.Message}");
                }
            }
            else if (key == "4")
            {
                Console.WriteLine("Логи инструмента (performance_log.txt):");
                try
                {
                    var txt = File.ReadAllText(LogFile);
                    Console.WriteLine(txt);
                }
                catch (Exception ex)
                {
                    ConsoleWriteError($"Не удалось прочитать логи: {ex.Message}");
                }
            }
            else if (key == "0" || key?.ToLowerInvariant() == "q")
            {
                Console.WriteLine("Выход.");
                break;
            }
            else
            {
                ConsoleWriteWarn("Неизвестная команда.");
            }
        }
    }
}
