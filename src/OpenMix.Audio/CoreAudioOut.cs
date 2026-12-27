using System.Runtime.InteropServices;

namespace OpenMix.Audio;

/// <summary>CoreAudio output for macOS: the default-output AudioUnit pulls float32 stereo frames from
/// <see cref="MixEngine.Read"/> on its own realtime thread. Replaces NAudio's WaveOutEvent (Playback.cs), which is
/// Windows-only; the rest of OpenMix.Audio is shared.</summary>
internal sealed class CoreAudioOut : IDisposable
{
    const string AudioToolbox = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";

    [StructLayout(LayoutKind.Sequential)]
    struct AudioComponentDescription { public uint Type, SubType, Manufacturer, Flags, FlagsMask; }

    [StructLayout(LayoutKind.Sequential)]
    struct AudioStreamBasicDescription
    {
        public double SampleRate;
        public uint FormatID, FormatFlags, BytesPerPacket, FramesPerPacket, BytesPerFrame, ChannelsPerFrame, BitsPerChannel, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct AURenderCallbackStruct { public IntPtr InputProc, InputProcRefCon; }

    // C layout: UInt32 mNumberBuffers; AudioBuffer mBuffers[1] — AudioBuffer { UInt32 mNumberChannels; UInt32 mDataByteSize; void *mData; }
    [StructLayout(LayoutKind.Sequential)]
    struct AudioBufferList { public uint NumberBuffers; public AudioBuffer Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    struct AudioBuffer { public uint NumberChannels, DataByteSize; public IntPtr Data; }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int AURenderCallback(IntPtr inRefCon, IntPtr ioActionFlags, IntPtr inTimeStamp, uint inBusNumber, uint inNumberFrames, IntPtr ioData);

    [DllImport(AudioToolbox)] static extern IntPtr AudioComponentFindNext(IntPtr inComponent, ref AudioComponentDescription inDesc);
    [DllImport(AudioToolbox)] static extern int AudioComponentInstanceNew(IntPtr inComponent, out IntPtr outInstance);
    [DllImport(AudioToolbox)] static extern int AudioUnitSetProperty(IntPtr inUnit, uint inID, uint inScope, uint inElement, ref AudioStreamBasicDescription inData, uint inDataSize);
    [DllImport(AudioToolbox)] static extern int AudioUnitSetProperty(IntPtr inUnit, uint inID, uint inScope, uint inElement, ref AURenderCallbackStruct inData, uint inDataSize);
    [DllImport(AudioToolbox)] static extern int AudioUnitInitialize(IntPtr inUnit);
    [DllImport(AudioToolbox)] static extern int AudioOutputUnitStart(IntPtr inUnit);
    [DllImport(AudioToolbox)] static extern int AudioOutputUnitStop(IntPtr inUnit);
    [DllImport(AudioToolbox)] static extern int AudioUnitUninitialize(IntPtr inUnit);
    [DllImport(AudioToolbox)] static extern int AudioComponentInstanceDispose(IntPtr inUnit);

    const uint kAudioUnitType_Output = 0x61756F75;           // 'auou'
    const uint kAudioUnitSubType_DefaultOutput = 0x64656620; // 'def '
    const uint kAudioUnitManufacturer_Apple = 0x6170706C;    // 'appl'
    const uint kAudioUnitScope_Input = 1;
    const uint kAudioUnitProperty_SetRenderCallback = 23;
    const uint kAudioUnitProperty_StreamFormat = 8;
    const uint kAudioFormatLinearPCM = 0x6C70636D;           // 'lpcm'
    const uint kAudioFormatFlagIsFloat = 1, kAudioFormatFlagIsPacked = 8;
    const int MaxFrames = 8192;                              // well above CoreAudio's default 4096-frame slice

    readonly MixEngine _mix;
    readonly float[] _scratch = new float[MaxFrames * 2];
    readonly AURenderCallback _callback;                     // kept alive for the native function pointer
    IntPtr _unit;
    bool _running;

    public bool Mute { get; set; }

    public CoreAudioOut(MixEngine mix)
    {
        _mix = mix;
        _callback = Render;

        var desc = new AudioComponentDescription { Type = kAudioUnitType_Output, SubType = kAudioUnitSubType_DefaultOutput, Manufacturer = kAudioUnitManufacturer_Apple };
        IntPtr comp = AudioComponentFindNext(IntPtr.Zero, ref desc);
        if (comp == IntPtr.Zero) throw new InvalidOperationException("no default audio output unit");
        Check(AudioComponentInstanceNew(comp, out _unit), "AudioComponentInstanceNew");
        try
        {
            // Client format: interleaved float32 stereo at MixEngine's rate; the unit converts to the device's format.
            var fmt = new AudioStreamBasicDescription
            {
                SampleRate = mix.SampleRate, FormatID = kAudioFormatLinearPCM, FormatFlags = kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked,
                BytesPerPacket = 8, FramesPerPacket = 1, BytesPerFrame = 8, ChannelsPerFrame = 2, BitsPerChannel = 32,
            };
            Check(AudioUnitSetProperty(_unit, kAudioUnitProperty_StreamFormat, kAudioUnitScope_Input, 0, ref fmt, (uint)Marshal.SizeOf<AudioStreamBasicDescription>()), "stream format");
            var cb = new AURenderCallbackStruct { InputProc = Marshal.GetFunctionPointerForDelegate(_callback) };
            Check(AudioUnitSetProperty(_unit, kAudioUnitProperty_SetRenderCallback, kAudioUnitScope_Input, 0, ref cb, (uint)Marshal.SizeOf<AURenderCallbackStruct>()), "render callback");
            Check(AudioUnitInitialize(_unit), "AudioUnitInitialize");
        }
        catch { AudioComponentInstanceDispose(_unit); _unit = IntPtr.Zero; throw; }
    }

    public void Start()
    {
        if (_unit != IntPtr.Zero && !_running) { Check(AudioOutputUnitStart(_unit), "AudioOutputUnitStart"); _running = true; }
    }

    public void Stop()
    {
        if (_unit != IntPtr.Zero && _running) { AudioOutputUnitStop(_unit); _running = false; }
    }

    // Real-time thread: fill the unit's buffer (interleaved L,R floats) from the mix.
    int Render(IntPtr inRefCon, IntPtr ioActionFlags, IntPtr inTimeStamp, uint inBusNumber, uint inNumberFrames, IntPtr ioData)
    {
        IntPtr data = IntPtr.Zero;
        int total = 0, done = 0;
        try
        {
            var abl = Marshal.PtrToStructure<AudioBufferList>(ioData);   // one interleaved buffer
            if (abl.NumberBuffers == 0 || abl.Buffer.Data == IntPtr.Zero) return 0;
            data = abl.Buffer.Data;
            total = (int)Math.Min((long)inNumberFrames * 2, abl.Buffer.DataByteSize / sizeof(float)) & ~1;
            // Pull in scratch-sized chunks, so any slice size is filled completely (no stale tail).
            while (done < total)
            {
                int n = Math.Min(total - done, _scratch.Length);
                _mix.Read(_scratch, 0, n);            // endless stream
                if (Mute) Array.Clear(_scratch, 0, n);
                Marshal.Copy(_scratch, 0, data + done * sizeof(float), n);
                done += n;
            }
        }
        catch
        {
            // Never throw across the native callback boundary; silence whatever wasn't filled rather than leaving
            // stale audio in the device buffer.
            try
            {
                Array.Clear(_scratch);
                while (data != IntPtr.Zero && done < total)
                {
                    int n = Math.Min(total - done, _scratch.Length);
                    Marshal.Copy(_scratch, 0, data + done * sizeof(float), n);
                    done += n;
                }
            }
            catch { /* nothing more we can do on the audio thread */ }
        }
        return 0;
    }

    static void Check(int status, string what)
    {
        if (status != 0) throw new InvalidOperationException($"{what} failed (OSStatus {status})");
    }

    public void Dispose()
    {
        if (_unit == IntPtr.Zero) return;
        try { Stop(); } catch { }
        try { AudioUnitUninitialize(_unit); } catch { }
        try { AudioComponentInstanceDispose(_unit); } catch { }
        _unit = IntPtr.Zero;
    }
}
