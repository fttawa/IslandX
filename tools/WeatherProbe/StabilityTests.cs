using System.IO;
using IslandX.Core;
using IslandX.Providers;

namespace WeatherProbe;

internal static class StabilityTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 稳定性基础回归自检（AtomicFile / AppConfig / Diag.WriteCrash / MediaSessionProvider）===");
        var pass = 0;
        var fail = 0;

        void RunCase(string name, Func<(bool Ok, string Detail)> body)
        {
            try
            {
                var (ok, detail) = body();
                if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
                else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
            }
            catch (Exception ex)
            {
                fail++;
                Console.WriteLine($"  ✗ {name} —— 抛出异常 {ex.GetType().Name}: {ex.Message}");
            }
        }

        RunCase("1. AtomicFile 原子写 JSON + AppConfig 损坏备份 .corrupt 与 Normalize 边界钳制", () =>
        {
            var tmpDir = Path.Combine(Path.GetTempPath(), $"islandx-pr1-cfg-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            try
            {
                var cfgPath = Path.Combine(tmpDir, "config.json");
                var cfg = new AppConfig
                {
                    Latitude = 999,
                    Longitude = -500,
                    LyricTranslation = (LyricTranslationMode)99,
                    DotMode = true,
                };
                cfg.SaveToFile(cfgPath);
                var reloaded = AppConfig.LoadFromFile(cfgPath);
                var normalizedOk = reloaded.Latitude is null
                    && reloaded.Longitude is null
                    && reloaded.LyricTranslation == LyricTranslationMode.Both
                    && reloaded.DotMode;

                File.WriteAllText(cfgPath, "{ broken json");
                var fallback = AppConfig.LoadFromFile(cfgPath);
                var hasCorruptBackup = Directory.GetFiles(tmpDir, "config.json*.corrupt").Length == 1;
                var noLeftoverTmp = Directory.GetFiles(tmpDir, "*.tmp").Length == 0;

                return (normalizedOk && !fallback.DotMode && hasCorruptBackup && noLeftoverTmp,
                    $"norm={normalizedOk}, corrupt={hasCorruptBackup}, noTmp={noLeftoverTmp}");
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        });

        RunCase("2. Diag.WriteCrash 落盘与超过 256KB 自动轮转 .1", () =>
        {
            var tmpDir = Path.Combine(Path.GetTempPath(), $"islandx-pr1-crash-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            try
            {
                var logPath = Path.Combine(tmpDir, "crash.log");
                File.WriteAllText(logPath, new string('X', 260 * 1024));
                Diag.WriteCrash("UnitTest", new InvalidOperationException("boom"), logPath);

                var rotated = File.Exists(logPath + ".1");
                var freshContent = File.ReadAllText(logPath);
                var containsStage = freshContent.Contains("UnitTest", StringComparison.Ordinal)
                    && freshContent.Contains("boom", StringComparison.Ordinal);

                return (rotated && containsStage, $"rotated={rotated}, contains={containsStage}");
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        });

        RunCase("3. MediaSessionProvider 停止后调用 StartAsync 立即安全退出", () =>
        {
            var provider = new MediaSessionProvider();
            provider.Stop();

            var startTask = provider.StartAsync();
            var completedQuickly = startTask.Wait(TimeSpan.FromSeconds(3));
            return (completedQuickly && startTask.IsCompletedSuccessfully, $"completed={completedQuickly}, status={startTask.Status}");
        });

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }
}
