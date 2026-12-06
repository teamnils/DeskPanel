using NAudio.CoreAudioApi;

namespace DeckAgent.Core.Actions;

public static class Audio
{
    public static void SetVolume(int percent)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        device.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(percent, 0, 100) / 100f;
        device.AudioEndpointVolume.Mute = false;
    }

    public static int GetVolume()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        return (int)Math.Round(device.AudioEndpointVolume.MasterVolumeLevelScalar * 100);
    }

    public static bool IsMuted()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        return device.AudioEndpointVolume.Mute;
    }

    /* Microphones. An empty id means the Windows default device ("Standardgerät"), which is what
       Windows shows and most programs record from. It can differ from the communications default. */

    /// <returns>id and name of the active capture devices.</returns>
    public static IReadOnlyList<(string Id, string Name)> Microphones()
    {
        using var enumerator = new MMDeviceEnumerator();
        return enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
            .Select(d => { using (d) return (d.ID, d.FriendlyName); }).ToList();
    }

    /// <returns>null if that microphone is not there.</returns>
    private static MMDevice? Microphone(MMDeviceEnumerator enumerator, string? id)
    {
        if (string.IsNullOrEmpty(id))
            return enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Console)
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console) : null;
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            if (device.ID == id) return device;
            device.Dispose();
        }
        return null;
    }

    /// <returns>null when the microphone is not there.</returns>
    public static bool? IsMicMuted(string? id = null)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = Microphone(enumerator, id);
        return device?.AudioEndpointVolume.Mute;
    }

    public static bool ToggleMicMute(string? id = null)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = Microphone(enumerator, id)
            ?? throw new InvalidOperationException(string.IsNullOrEmpty(id) ? Lang.T("Kein Mikrofon gefunden.") : Lang.T("Das gewählte Mikrofon ist nicht angeschlossen."));
        var muted = !device.AudioEndpointVolume.Mute;
        device.AudioEndpointVolume.Mute = muted;
        return muted;
    }
}
