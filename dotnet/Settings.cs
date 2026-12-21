using System;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace TaskbarVolumeControl
{
    internal sealed class Settings
    {
        private const string RunRegistryKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AppRegistryValueName = "TaskbarVolumeControl";

        public float VolumeStep { get; set; } = 0.02f; // 2%
        public int ThrottleMs { get; set; } = 0; // Kept for backward compatibility; MTA coalescing handles burst speed natively
        public bool ShowDebugOutput { get; set; } = false;
        public bool ShowOSD { get; set; } = true;
        public bool UnmuteOnScrollUp { get; set; } = true;
        public bool ControlMasterOnEmptyTaskbar { get; set; } = false;
        public bool StartWithWindows { get; set; } = false;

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
                    if (settings != null)
                    {
                        settings.VolumeStep = Math.Clamp(settings.VolumeStep, 0.01f, 0.25f);
                        settings.StartWithWindows = IsStartupEnabledInRegistry();
                        return settings;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to load settings: {ex.Message}");
            }

            var defaults = new Settings
            {
                StartWithWindows = IsStartupEnabledInRegistry()
            };
            return defaults;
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
            return (int)Math.Round(VolumeStep * 100);
        }

        public void SetVolumeStepPercent(int percent)
        {
            VolumeStep = Math.Clamp(percent, 1, 20) / 100f;
        }

        public static bool IsStartupEnabledInRegistry()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, writable: false);
                return key?.GetValue(AppRegistryValueName) is string val && !string.IsNullOrWhiteSpace(val);
            }
            catch
            {
                return false;
            }
        }

        public bool SetStartupWithWindows(bool enable)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, writable: true);
                if (key == null) return false;

                if (enable)
                {
                    string? exePath = Environment.ProcessPath;
                    if (string.IsNullOrWhiteSpace(exePath)) return false;
                    key.SetValue(AppRegistryValueName, $"\"{exePath}\"");
                }
                else
                {
                    key.DeleteValue(AppRegistryValueName, throwOnMissingValue: false);
                }

                StartWithWindows = enable;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
