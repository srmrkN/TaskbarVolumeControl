using System;
using System.IO;
using System.Text.Json;

namespace TaskbarVolumeControl
{
    class Settings
    {
        public float VolumeStep { get; set; } = 0.02f; // 2%
        public int ThrottleMs { get; set; } = 50;
        public bool ShowDebugOutput { get; set; } = false;

        private static readonly string SettingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "TaskbarVolumeControl",
            "settings.json"
        );

        public static Settings Load()
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    string json = File.ReadAllText(SettingsPath);
                    var settings = JsonSerializer.Deserialize<Settings>(json);
                    return settings ?? new Settings();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to load settings: {ex.Message}");
            }

            return new Settings();
        }

        public void Save()
        {
            try
            {
                string directory = Path.GetDirectoryName(SettingsPath)!;
                if (!Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var options = new JsonSerializerOptions { WriteIndented = true };
                string json = JsonSerializer.Serialize(this, options);
                File.WriteAllText(SettingsPath, json);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to save settings: {ex.Message}");
            }
        }

        public int GetVolumeStepPercent()
        {
            return (int)(VolumeStep * 100);
        }

        public void SetVolumeStepPercent(int percent)
        {
            VolumeStep = Math.Clamp(percent, 1, 20) / 100f;
        }
    }
}
