namespace OpenMix.Audio;

// macOS: streams a MixEngine to the default output device via CoreAudio (CoreAudioOut.cs).
// The Windows build uses NAudio's WaveOutEvent instead (Playback.cs); the rest of OpenMix.Audio is shared.
public sealed class MixPlayer : IDisposable
{
    readonly MixEngine _mix;
    CoreAudioOut? _out;
    public MixPlayer(MixEngine mix) => _mix = mix;

    public void Start()
    {
        _out = new CoreAudioOut(_mix);
        if (Environment.GetEnvironmentVariable("DM_MUTE") == "1") _out.Mute = true;   // test instances: render but stay silent
        _out.Start();
    }
    public void Stop() { _out?.Stop(); }
    public void Dispose() { _out?.Dispose(); _out = null; }
}
