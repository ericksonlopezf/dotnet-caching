// Copyright © Erickson Lopez. MIT License.
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using EricksonLopez.Caching.Showcase.Levels;

namespace EricksonLopez.Caching.Showcase;

public static class Program
{
    private static readonly ILevel[] Levels =
    [
        new Level00_Conceptual(),
        new Level01_QuickStart(),
        new Level02_Configuration(),
        new Level03_RealWorldUseCases(),
        new Level04_AdvancedIntegration(),
        new Level05_Processing(),
        new Level06_ErrorHandling(),
        new Level07_Scalability(),
        new Level08_Customization(),
        new Level09_DependencyInjection(),
        new Level10_EnterpriseArchitecture(),
        new Level11_ComprehensiveApiCoverage()
    ];

    public static async Task<int> Main(string[] args)
    {
        var runAll = args.Any(a => string.Equals(a, "--all", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(a, "-a", StringComparison.OrdinalIgnoreCase));

        if (runAll || Console.IsInputRedirected)
        {
            return await RunAllLevelsAsync();
        }

        return await RunInteractiveLoopAsync();
    }

    private static async Task<int> RunAllLevelsAsync()
    {
        PrintBanner();
        Console.WriteLine("\n[AUTOMATED MODE] Running all levels sequentially...\n");

        var sw = Stopwatch.StartNew();
        try
        {
            foreach (var level in Levels)
            {
                Console.WriteLine($"\n==================================================");
                Console.WriteLine($"  Executing Level {level.LevelNumber:D2}: {level.Title}");
                Console.WriteLine($"==================================================");
                await level.RunAsync();
            }

            sw.Stop();
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"\n[SUCCESS] All levels executed successfully in {sw.ElapsedMilliseconds} ms.");
            Console.ResetColor();
            return 0;
        }
        catch (Exception ex)
        {
            sw.Stop();
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine($"\n[FAILURE] Unhandled exception during level execution: {ex}");
            Console.ResetColor();
            return 1;
        }
    }

    private static async Task<int> RunInteractiveLoopAsync()
    {
        while (true)
        {
            PrintMenu();
            Console.Write("Select an option: ");
            var input = Console.ReadLine()?.Trim();

            if (input is null || string.Equals(input, "q", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Exiting Showcase.");
                return 0;
            }

            if (input.Length == 0)
            {
                continue;
            }

            if (string.Equals(input, "a", StringComparison.OrdinalIgnoreCase))
            {
                await RunAllLevelsAsync();
                if (Console.IsInputRedirected) return 0;
                Console.WriteLine("\nPress Enter to return to menu...");
                if (Console.ReadLine() is null) return 0;
                continue;
            }

            if (int.TryParse(input, out var levelNum))
            {
                var level = Levels.FirstOrDefault(l => l.LevelNumber == levelNum);
                if (level != null)
                {
                    try
                    {
                        Console.WriteLine($"\n==================================================");
                        Console.WriteLine($"  Executing Level {level.LevelNumber:D2}: {level.Title}");
                        Console.WriteLine($"==================================================");
                        await level.RunAsync();
                    }
                    catch (Exception ex)
                    {
                        Console.ForegroundColor = ConsoleColor.Red;
                        Console.WriteLine($"\n[ERROR] Level {levelNum} failed: {ex.Message}");
                        Console.ResetColor();
                    }

                    if (Console.IsInputRedirected) return 0;
                    Console.WriteLine("\nPress Enter to return to menu...");
                    if (Console.ReadLine() is null) return 0;
                    continue;
                }
            }

            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"Unknown option '{input}'. Please try again.");
            Console.ResetColor();
        }
    }

    private static void PrintMenu()
    {
        try
        {
            if (!Console.IsOutputRedirected)
            {
                Console.Clear();
            }
        }
        catch
        {
            // Ignore console clear errors in redirected environments
        }

        PrintBanner();
        Console.WriteLine();
        Console.WriteLine("Available Levels:");
        foreach (var level in Levels)
        {
            Console.WriteLine($"  [{level.LevelNumber,2}] Level {level.LevelNumber:D2}: {level.Title}");
        }
        Console.WriteLine();
        Console.WriteLine("  [ A] Run All Levels Sequentially");
        Console.WriteLine("  [ Q] Quit");
        Console.WriteLine();
    }

    private static void PrintBanner()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("================================================================================");
        Console.WriteLine("        EricksonLopez.Caching — Progressive Reference Showcase                   ");
        Console.WriteLine("        Levels 00-11 | 100% Public API Coverage | Invariant-Enforced            ");
        Console.WriteLine("================================================================================");
        Console.ResetColor();
    }
}
