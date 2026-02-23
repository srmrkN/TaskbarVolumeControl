using System;
using System.Collections.Generic;
using System.Diagnostics;
using NAudio.CoreAudioApi;

namespace TaskbarVolumeControl
{
    class VolumeController : IDisposable
    {
        private readonly MMDeviceEnumerator _deviceEnumerator;
        private readonly Dictionary<int, DateTime> _lastAdjustment;
        private Settings _settings;
        private VolumeOSD? _osd;

        public VolumeController(Settings settings)
        {
            _deviceEnumerator = new MMDeviceEnumerator();
            _lastAdjustment = new Dictionary<int, DateTime>();
            _settings = settings;
        }

        public void SetOSD(VolumeOSD osd)
        {
            _osd = osd;
        }

        public void UpdateSettings(Settings settings)
        {
            _settings = settings;
        }

        public void AdjustVolume(int processId, bool increase)
        {
            if (_settings.ShowDebugOutput)
            {
                Console.WriteLine($"  [VOLUME] Adjusting PID={processId}, increase={increase}");
            }

            // Throttle rapid adjustments
            if (_lastAdjustment.TryGetValue(processId, out DateTime lastTime))
            {
                if ((DateTime.Now - lastTime).TotalMilliseconds < _settings.ThrottleMs)
                {
                    if (_settings.ShowDebugOutput)
                        Console.WriteLine("  [VOLUME] Throttled");
                    return;
                }
            }
            _lastAdjustment[processId] = DateTime.Now;

            try
            {
                var device = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                var sessionManager = device.AudioSessionManager;
                var sessions = sessionManager.Sessions;

                if (_settings.ShowDebugOutput)
                {
                    Console.WriteLine($"  [VOLUME] Found {sessions.Count} audio sessions");
                }

                bool found = false;
                for (int i = 0; i < sessions.Count; i++)
                {
                    var session = sessions[i];
                    var sessionProcessId = session.GetProcessID;
                    
                    if (sessionProcessId == processId)
                    {
                        var volume = session.SimpleAudioVolume;
                        float currentVolume = volume.Volume;
                        float newVolume = increase 
                            ? Math.Min(1.0f, currentVolume + _settings.VolumeStep)
                            : Math.Max(0.0f, currentVolume - _settings.VolumeStep);
                        
                        volume.Volume = newVolume;
                        
                        // Get process name for OSD
                        string processName = "Unknown";
                        try
                        {
                            var process = Process.GetProcessById(processId);
                            processName = process.ProcessName;
                        }
                        catch { }

                        // Show OSD
                        _osd?.ShowVolume(processName, newVolume, volume.Mute);
                        
                        if (_settings.ShowDebugOutput)
                        {
                            Console.WriteLine($"  [VOLUME] SUCCESS: {currentVolume:P0} -> {newVolume:P0}");
                        }
                        
                        found = true;
                        break;
                    }
                }

                if (!found && _settings.ShowDebugOutput)
                {
                    Console.WriteLine($"  [VOLUME] No audio session for PID {processId}");
                }
            }
            catch (Exception ex)
            {
                if (_settings.ShowDebugOutput)
                {
                    Console.WriteLine($"  [VOLUME] ERROR: {ex.Message}");
                }
            }
        }

        public void Dispose()
        {
            _deviceEnumerator?.Dispose();
        }
    }
}
