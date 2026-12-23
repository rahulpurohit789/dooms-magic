using System.Runtime.InteropServices;
using CoreAudio = NAudio.CoreAudioApi;

namespace DoomsMagic;

sealed partial class PlaybackTools
{
    static partial void Platform(ref Func<CancellationToken, Task<AudioAttributionReading?>>? measure) =>
        measure = token => Task.Run(() => AudioSessionMeters.Read(), token);

    /// Measures who is making sound right now and updates the audio channels. False when there is no audio output.
    public bool RefreshAudioAttribution()
    {
        if (AudioSessionMeters.Read() is not { } reading) return false;
        ApplyAudioReading(reading, Environment.ProcessId);
        return true;
    }
}

/// Reads the Windows audio sessions: which process is sounding, how loud, and whether it is muted.
static class AudioSessionMeters
{
    /// A snapshot of the default output and microphone, or nothing when this computer has no audio output.
    /// A few quick samples are combined, so a gap between two notes is not mistaken for silence.
    public static AudioAttributionReading? Read(int samples = 3)
    {
        try
        {
            using var enumerator = new CoreAudio.MMDeviceEnumerator();
            if (!enumerator.HasDefaultAudioEndpoint(CoreAudio.DataFlow.Render, CoreAudio.Role.Multimedia)) return null;
            using var output = enumerator.GetDefaultAudioEndpoint(CoreAudio.DataFlow.Render, CoreAudio.Role.Multimedia);
            var manager = output.AudioSessionManager;
            manager.RefreshSessions();
            var sessions = manager.Sessions;
            var found = new List<AudioSessionSample>();
            double outputPeak = 0;
            for (int round = 0; round < Math.Max(1, samples); round++)
            {
                if (round > 0) Thread.Sleep(15);
                outputPeak = Math.Max(outputPeak, output.AudioMeterInformation.MasterPeakValue);
                for (int index = 0; index < sessions.Count; index++)
                {
                    var session = sessions[index];
                    double peak = session.AudioMeterInformation.MasterPeakValue;
                    if (round > 0 && index < found.Count)
                    {
                        found[index] = found[index] with { Peak = Math.Max(found[index].Peak, peak) };
                        continue;
                    }
                    int process = (int)session.GetProcessID;
                    found.Add(new AudioSessionSample(ProcessName(process), process, peak,
                        session.SimpleAudioVolume.Mute, session.IsSystemSoundsSession));
                }
            }
            return new AudioAttributionReading(found, output.AudioEndpointVolume.Mute, outputPeak, MicrophoneActive(enumerator));
        }
        // Any failure to reach the audio service means the same thing here: nothing can be measured.
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    /// Mutes or unmutes every session of one process in the Windows mixer.
    public static void Mute(int process, bool muted)
    {
        try
        {
            using var enumerator = new CoreAudio.MMDeviceEnumerator();
            if (!enumerator.HasDefaultAudioEndpoint(CoreAudio.DataFlow.Render, CoreAudio.Role.Multimedia))
                throw new UserIssue("No audio output is available to mute or unmute.");
            using var output = enumerator.GetDefaultAudioEndpoint(CoreAudio.DataFlow.Render, CoreAudio.Role.Multimedia);
            var manager = output.AudioSessionManager;
            manager.RefreshSessions();
            var sessions = manager.Sessions;
            for (int index = 0; index < sessions.Count; index++)
                if ((int)sessions[index].GetProcessID == process) sessions[index].SimpleAudioVolume.Mute = muted;
        }
        catch (Exception e) when (e is COMException or InvalidCastException)
        {
            throw new UserIssue("Windows did not allow that player to be muted or unmuted.", e);
        }
    }

    static bool MicrophoneActive(CoreAudio.MMDeviceEnumerator enumerator)
    {
        try
        {
            if (!enumerator.HasDefaultAudioEndpoint(CoreAudio.DataFlow.Capture, CoreAudio.Role.Communications)) return false;
            using var input = enumerator.GetDefaultAudioEndpoint(CoreAudio.DataFlow.Capture, CoreAudio.Role.Communications);
            var manager = input.AudioSessionManager;
            manager.RefreshSessions();
            var sessions = manager.Sessions;
            for (int index = 0; index < sessions.Count; index++)
                if (sessions[index].State == CoreAudio.Interfaces.AudioSessionState.AudioSessionStateActive) return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        return false;
    }

    static string ProcessName(int process)
    {
        if (process == 0) return "System";
        try
        {
            using var running = Process.GetProcessById(process);
            return running.ProcessName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return "Process " + process; }
    }
}

sealed partial class SystemMediaPlayer
{
    /// A player for whatever app is playing on this computer. Run its commands on the input lane, because
    /// it presses the system media keys.
    public static SystemMediaPlayer Connect() => new(
        token => Task.Run(() => AudioSessionMeters.Read(), token),
        key =>
        {
            byte code = key switch { MediaKey.Stop => 0xB2, MediaKey.NextTrack => 0xB0, MediaKey.PreviousTrack => 0xB1, _ => 0xB3 };
            LiveDesktopDriver.PressMediaKey(code);
        },
        Environment.ProcessId,
        process =>
        {
            try
            {
                using var running = Process.GetProcessById(process);
                return running.MainWindowTitle;
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
        },
        AudioSessionMeters.Mute);

    [DllImport("user32")] static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);
}
