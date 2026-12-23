using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuickTranslate.Benchmarks;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args is ["parity"])
        {
            OcrParity.RunAsync(FindRepoRoot()).GetAwaiter().GetResult();
            return 0;
        }

        string mode = "run";
        if (args.Length > 0)
        {
            mode = args[0].ToLowerInvariant() switch
            {
                "run" => "run",
                "fast" => "fast",
                _ => "run"
            };
        }

        bool fastMode = mode == "fast";
        string repoRoot = FindRepoRoot();
        string resultsDir = Path.Combine(repoRoot, "docs", "benchmark-results");
        Directory.CreateDirectory(resultsDir);

        Console.WriteLine($"=== QuickTranslate Benchmarks ===");
        Console.WriteLine($"Mode: {mode} (fast={fastMode})");
        Console.WriteLine($"Repo: {repoRoot}");
        Console.WriteLine($"Results: {resultsDir}");
        Console.WriteLine();

        var overallSw = Stopwatch.StartNew();

        Console.WriteLine("[1/4] Collecting environment info...");
        var env = EnvReport.Collect(repoRoot);
        Console.WriteLine($"  Commit: {env.AppCommit}");
        Console.WriteLine($"  CPU: {env.Cpu}");
        Console.WriteLine($"  Memory: {env.MemoryGB} GB");
        Console.WriteLine($"  DPI: {env.Dpi}, Resolution: {env.Resolution}");
        Console.WriteLine();

        Console.WriteLine("[2/4] Running benchmarks...");
        var runner = new BenchmarksRunner(fastMode, repoRoot);
        var metrics = runner.RunAll();

        Console.WriteLine($"  {metrics.Count} metric groups collected:");
        foreach (var m in metrics)
        {
            Console.WriteLine($"    - {m.Name}: P50={FormatNumber(m.P50, m.Unit)}, P95={FormatNumber(m.P95, m.Unit)} (N={FormatSampleCount(m)})");
        }
        Console.WriteLine();

        Console.WriteLine("[3/4] Writing output files...");
        var report = new BenchmarkReport
        {
            Env = env,
            Metrics = metrics,
            Mode = mode,
            DurationMs = overallSw.ElapsedMilliseconds
        };

        string timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        string safeCommit = string.IsNullOrEmpty(env.AppCommit) || env.AppCommit == "unknown"
            ? "unknown"
            : env.AppCommit;
        string baseName = $"{safeCommit}-{timestamp}";

        string mdPath = Path.Combine(resultsDir, $"{baseName}.md");
        string jsonPath = Path.Combine(resultsDir, $"{baseName}.json");

        WriteMarkdown(mdPath, report);
        WriteJson(jsonPath, report);

        Console.WriteLine($"  Markdown: {mdPath}");
        Console.WriteLine($"  JSON:     {jsonPath}");
        Console.WriteLine();

        overallSw.Stop();
        Console.WriteLine($"[4/4] Done. Total duration: {overallSw.ElapsedMilliseconds}ms");
        Console.WriteLine("Exit code: 0");
        return 0;
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir, "QuickTranslate.sln")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return Directory.GetCurrentDirectory();
    }

    private static string FormatNumber(double? value, string unit = "")
    {
        if (value is not double v)
            return "N/A";
        if (Math.Abs(v) >= 1000)
            return v.ToString("F0") + unit;
        if (Math.Abs(v) >= 100)
            return v.ToString("F1") + unit;
        if (Math.Abs(v) >= 1)
            return v.ToString("F2") + unit;
        return v.ToString("F4") + unit;
    }

    private static string FormatSampleCount(BenchmarkMetric metric) =>
        metric.AttemptCount is int attempts ? $"{metric.SampleCount}/{attempts}" : $"{metric.SampleCount}";

    private static void WriteMarkdown(string path, BenchmarkReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# QuickTranslate Performance Benchmark Report");
        sb.AppendLine();
        sb.AppendLine($"_Generated: {DateTimeOffset.FromUnixTimeMilliseconds(report.Env.When):yyyy-MM-dd HH:mm:ss UTC}_");
        sb.AppendLine($"_Mode: **{report.Mode}** | Total duration: {report.DurationMs}ms_");
        sb.AppendLine();

        sb.AppendLine("## Environment Metadata");
        sb.AppendLine();
        sb.AppendLine("| Field | Value |");
        sb.AppendLine("|---|---|");
        sb.AppendLine($"| AppCommit | `{report.Env.AppCommit}` |");
        sb.AppendLine($"| ModelVersion | `{report.Env.ModelVersion}` |");
        sb.AppendLine($"| Cpu | {report.Env.Cpu} |");
        sb.AppendLine($"| MemoryGB | {report.Env.MemoryGB} |");
        sb.AppendLine($"| OSVersion | {report.Env.OSVersion} |");
        sb.AppendLine($"| Dpi | {report.Env.Dpi} |");
        sb.AppendLine($"| Resolution | {report.Env.Resolution} |");
        sb.AppendLine($"| NetworkRegion | {report.Env.NetworkRegion} |");
        sb.AppendLine($"| When (unix ms) | {report.Env.When} |");
        sb.AppendLine();

        sb.AppendLine("## Metrics (P50 / P95)");
        sb.AppendLine();
        sb.AppendLine("| Metric | Unit | P50 | P95 | Samples / attempts | Notes |");
        sb.AppendLine("|---|---|---:|---:|---:|---|");
        foreach (var m in report.Metrics)
        {
            sb.AppendLine($"| {m.Name} | {m.Unit} | {FormatNumber(m.P50)} | {FormatNumber(m.P95)} | {FormatSampleCount(m)} | {m.Notes} |");
        }
        sb.AppendLine();

        sb.AppendLine("## Notes");
        sb.AppendLine();
        sb.AppendLine("- 预览和最终选框分别统计。最终选框包含真实本地 OCR 与选择逻辑，使用内存合成画面，不采集桌面");
        sb.AppendLine("- 样本数小于尝试数表示存在超时、识别失败或选框未命中鼠标。百分位只统计成功样本，全失败显示 N/A");
        sb.AppendLine("- 翻译使用模拟结果，TTFT 不适用。取消指标使用模拟 OCR");
        sb.AppendLine("- P50/P95 使用最近秩法计算");
        sb.AppendLine("- Idle 指标：采样期间无用户活动，进程工作集与 CPU 占比（Nproc 归一化）");

        File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
    }

    private static void WriteJson(string path, BenchmarkReport report)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var json = JsonSerializer.Serialize(report, options);
        File.WriteAllText(path, json, Encoding.UTF8);
    }
}
