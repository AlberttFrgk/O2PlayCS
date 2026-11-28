using System;
using System.IO;

namespace O2Play
{
    public class LaunchArguments
    {
        public bool IsStop { get; set; }
        public bool IsPlay { get; set; }
        public int Measure { get; set; }
        public string? FilePath { get; set; }
        public OjnDifficulty? Difficulty { get; set; }
    }

    // Parses legacy o2play flags (-P, -N[measure], -S, -EX/-NX/-HX).
    public static class CommandLineParser
    {
        public static LaunchArguments Parse(string[] args)
        {
            var result = new LaunchArguments();

            for (int i = 0; i < args.Length; i++)
            {
                string raw = StripSurroundingQuotes(args[i].Trim());
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    ApplyArgument(result, raw);
                }
            }

            return result;
        }

        private static string StripSurroundingQuotes(string raw)
        {
            if (raw.StartsWith('"') && raw.EndsWith('"') && raw.Length >= 2)
            {
                return raw.Substring(1, raw.Length - 2).Trim();
            }
            return raw;
        }

        private static void ApplyArgument(LaunchArguments result, string raw)
        {
            if (raw.Equals("-S", StringComparison.OrdinalIgnoreCase))
            {
                result.IsStop = true;
            }
            else if (raw.Equals("-P", StringComparison.OrdinalIgnoreCase))
            {
                result.IsPlay = true;
            }
            else if (raw.StartsWith("-N", StringComparison.OrdinalIgnoreCase) && raw.Length > 2)
            {
                if (int.TryParse(raw.Substring(2), out int measure))
                {
                    result.Measure = Math.Max(0, measure);
                }
            }
            else if (TryParseDifficultyFlag(raw, out OjnDifficulty difficulty))
            {
                result.Difficulty = difficulty;
            }
            else if (!raw.StartsWith('-') && IsSupportedChartPath(raw))
            {
                TrySetChartFilePath(result, raw);
            }
        }

        private static bool TryParseDifficultyFlag(string raw, out OjnDifficulty difficulty)
        {
            if (raw.Equals("-EX", StringComparison.OrdinalIgnoreCase) || raw.Equals("-D0", StringComparison.OrdinalIgnoreCase))
            {
                difficulty = OjnDifficulty.EX;
                return true;
            }
            if (raw.Equals("-NX", StringComparison.OrdinalIgnoreCase) || raw.Equals("-D1", StringComparison.OrdinalIgnoreCase))
            {
                difficulty = OjnDifficulty.NX;
                return true;
            }
            if (raw.Equals("-HX", StringComparison.OrdinalIgnoreCase) || raw.Equals("-D2", StringComparison.OrdinalIgnoreCase))
            {
                difficulty = OjnDifficulty.HX;
                return true;
            }
            difficulty = default;
            return false;
        }

        private static void TrySetChartFilePath(LaunchArguments result, string raw)
        {
            try
            {
                string full = Path.GetFullPath(raw);
                if (File.Exists(full))
                {
                    result.FilePath = full;
                }
            }
            catch (Exception)
            {
                // Ignore invalid path characters or inaccessible filesystem paths supplied via CLI args.
            }
        }

        private static bool IsSupportedChartPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0) return false;
            if (path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                path.StartsWith(@"//./", StringComparison.Ordinal) ||
                path.StartsWith(@"//?/", StringComparison.Ordinal))
            {
                return false;
            }

            string ext = Path.GetExtension(path);
            return ext.Equals(".bms", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".bme", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".bml", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".ojn", StringComparison.OrdinalIgnoreCase);
        }
    }
}
