using System;
using System.IO;

namespace RevitMCP.Updater
{
    internal static class UpdateLog
    {
        public static void Write(string rootDirectory, string message)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(rootDirectory))
                    return;

                string dir = Path.Combine(rootDirectory, "logs");
                Directory.CreateDirectory(dir);
                string line = $"{DateTime.UtcNow:O} {message}{Environment.NewLine}";
                File.AppendAllText(Path.Combine(dir, "updater.log"), line);
            }
            catch
            {
                // Logging must never break the updater.
            }
        }
    }
}
