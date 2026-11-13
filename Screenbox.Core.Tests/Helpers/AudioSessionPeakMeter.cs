using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Screenbox.Core.Tests.Helpers;

/// <summary>
/// Result of sampling the audio session peak meter of a process.
/// </summary>
/// <param name="MedianPeak">Median of the sampled peak values, as a linear amplitude between 0 and 1.</param>
/// <param name="SessionCount">Number of audio sessions found for the process across all active render endpoints.</param>
internal readonly record struct PeakMeasurement(double MedianPeak, int SessionCount);

/// <summary>
/// Reads the per-process audio session peak meter, the same meter shown in the Windows Volume Mixer,
/// through Core Audio (<c>IMMDeviceEnumerator</c> → <c>IAudioSessionManager2</c> → <c>IAudioMeterInformation</c>).
/// </summary>
/// <remarks>
/// The test project disables runtime marshalling, so COM is called through raw vtable function pointers
/// instead of <c>[ComImport]</c> interfaces. Slot numbers follow the interface declarations in
/// <c>mmdeviceapi.h</c>, <c>audiopolicy.h</c> and <c>endpointvolume.h</c>.
/// </remarks>
internal static unsafe partial class AudioSessionPeakMeter
{
    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IidIAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly Guid IidIAudioSessionControl2 = new("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D");
    private static readonly Guid IidIAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");

    private const uint ClsctxAll = 0x17;
    private const uint CoinitMultithreaded = 0x0;
    private const int ERender = 0;
    private const uint DeviceStateActive = 0x1;

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(void* reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(Guid* clsid, void* outer, uint clsContext, Guid* iid, void** instance);

    /// <summary>
    /// Returns whether at least one active audio render endpoint exists.
    /// </summary>
    public static bool HasActiveRenderEndpoint()
    {
        int hrInit = CoInitializeEx(null, CoinitMultithreaded);
        try
        {
            void* enumerator = CreateDeviceEnumerator();
            if (enumerator is null) return false;
            try
            {
                void* collection = null;
                if (EnumAudioEndpoints(enumerator, &collection) < 0) return false;
                try
                {
                    uint count = 0;
                    return GetDeviceCount(collection, &count) >= 0 && count > 0;
                }
                finally
                {
                    Release(collection);
                }
            }
            finally
            {
                Release(enumerator);
            }
        }
        finally
        {
            if (hrInit >= 0) CoUninitialize();
        }
    }

    /// <summary>
    /// Samples the peak meter of every audio session owned by <paramref name="processId"/> about every
    /// 10 ms for <paramref name="duration"/>. The median of the per-sample maxima is robust against
    /// short gaps such as buffering at the start of a stream.
    /// </summary>
    /// <remarks>Blocks the calling thread; call it from a thread-pool thread.</remarks>
    public static PeakMeasurement Measure(int processId, TimeSpan duration)
    {
        int hrInit = CoInitializeEx(null, CoinitMultithreaded);
        try
        {
            List<nint> meters = OpenSessionMeters((uint)processId);
            try
            {
                if (meters.Count == 0)
                {
                    return new PeakMeasurement(0, 0);
                }

                List<double> samples = new();
                Stopwatch stopwatch = Stopwatch.StartNew();
                while (stopwatch.Elapsed < duration)
                {
                    float max = 0;
                    foreach (nint meter in meters)
                    {
                        float value = 0;
                        if (GetPeakValue((void*)meter, &value) >= 0 && value > max)
                        {
                            max = value;
                        }
                    }

                    samples.Add(max);
                    Thread.Sleep(10);
                }

                samples.Sort();
                return new PeakMeasurement(samples[samples.Count / 2], meters.Count);
            }
            finally
            {
                foreach (nint meter in meters)
                {
                    Release((void*)meter);
                }
            }
        }
        finally
        {
            if (hrInit >= 0) CoUninitialize();
        }
    }

    private static List<nint> OpenSessionMeters(uint processId)
    {
        List<nint> meters = new();
        void* enumerator = CreateDeviceEnumerator();
        if (enumerator is null) return meters;
        try
        {
            void* collection = null;
            if (EnumAudioEndpoints(enumerator, &collection) < 0) return meters;
            try
            {
                uint deviceCount = 0;
                if (GetDeviceCount(collection, &deviceCount) < 0) return meters;
                for (uint i = 0; i < deviceCount; i++)
                {
                    void* device = null;
                    if (GetDevice(collection, i, &device) < 0) continue;
                    try
                    {
                        CollectSessionMeters(device, processId, meters);
                    }
                    finally
                    {
                        Release(device);
                    }
                }
            }
            finally
            {
                Release(collection);
            }
        }
        finally
        {
            Release(enumerator);
        }

        return meters;
    }

    private static void CollectSessionMeters(void* device, uint processId, List<nint> meters)
    {
        Guid iidManager = IidIAudioSessionManager2;
        void* manager = null;
        if (ActivateDevice(device, &iidManager, &manager) < 0) return;
        try
        {
            void* sessions = null;
            if (GetSessionEnumerator(manager, &sessions) < 0) return;
            try
            {
                int sessionCount = 0;
                if (GetSessionCount(sessions, &sessionCount) < 0) return;
                for (int i = 0; i < sessionCount; i++)
                {
                    void* control = null;
                    if (GetSession(sessions, i, &control) < 0) continue;
                    try
                    {
                        if (GetSessionProcessId(control) != processId) continue;

                        Guid iidMeter = IidIAudioMeterInformation;
                        void* meter = null;
                        if (QueryInterface(control, &iidMeter, &meter) >= 0 && meter is not null)
                        {
                            meters.Add((nint)meter);
                        }
                    }
                    finally
                    {
                        Release(control);
                    }
                }
            }
            finally
            {
                Release(sessions);
            }
        }
        finally
        {
            Release(manager);
        }
    }

    private static uint? GetSessionProcessId(void* control)
    {
        Guid iidControl2 = IidIAudioSessionControl2;
        void* control2 = null;
        if (QueryInterface(control, &iidControl2, &control2) < 0) return null;
        try
        {
            // Only S_OK identifies a single process; AUDCLNT_S_NO_SINGLE_PROCESS is a success code for shared sessions.
            uint pid = 0;
            int hr = ((delegate* unmanaged[Stdcall]<void*, uint*, int>)VTable(control2)[14])(control2, &pid);
            return hr == 0 ? pid : null;
        }
        finally
        {
            Release(control2);
        }
    }

    private static void* CreateDeviceEnumerator()
    {
        Guid clsid = ClsidMMDeviceEnumerator;
        Guid iid = IidIMMDeviceEnumerator;
        void* enumerator = null;
        return CoCreateInstance(&clsid, null, ClsctxAll, &iid, &enumerator) >= 0 ? enumerator : null;
    }

    private static void** VTable(void* comObject) => *(void***)comObject;

    // IUnknown::QueryInterface (slot 0), ::Release (slot 2)
    private static int QueryInterface(void* obj, Guid* iid, void** result) =>
        ((delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)VTable(obj)[0])(obj, iid, result);

    private static void Release(void* obj)
    {
        if (obj is null) return;
        ((delegate* unmanaged[Stdcall]<void*, uint>)VTable(obj)[2])(obj);
    }

    // IMMDeviceEnumerator::EnumAudioEndpoints (slot 3)
    private static int EnumAudioEndpoints(void* enumerator, void** collection) =>
        ((delegate* unmanaged[Stdcall]<void*, int, uint, void**, int>)VTable(enumerator)[3])(
            enumerator, ERender, DeviceStateActive, collection);

    // IMMDeviceCollection::GetCount (slot 3), ::Item (slot 4)
    private static int GetDeviceCount(void* collection, uint* count) =>
        ((delegate* unmanaged[Stdcall]<void*, uint*, int>)VTable(collection)[3])(collection, count);

    private static int GetDevice(void* collection, uint index, void** device) =>
        ((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)VTable(collection)[4])(collection, index, device);

    // IMMDevice::Activate (slot 3)
    private static int ActivateDevice(void* device, Guid* iid, void** result) =>
        ((delegate* unmanaged[Stdcall]<void*, Guid*, uint, void*, void**, int>)VTable(device)[3])(
            device, iid, ClsctxAll, null, result);

    // IAudioSessionManager2::GetSessionEnumerator (slot 5)
    private static int GetSessionEnumerator(void* manager, void** sessions) =>
        ((delegate* unmanaged[Stdcall]<void*, void**, int>)VTable(manager)[5])(manager, sessions);

    // IAudioSessionEnumerator::GetCount (slot 3), ::GetSession (slot 4)
    private static int GetSessionCount(void* sessions, int* count) =>
        ((delegate* unmanaged[Stdcall]<void*, int*, int>)VTable(sessions)[3])(sessions, count);

    private static int GetSession(void* sessions, int index, void** control) =>
        ((delegate* unmanaged[Stdcall]<void*, int, void**, int>)VTable(sessions)[4])(sessions, index, control);

    // IAudioMeterInformation::GetPeakValue (slot 3)
    private static int GetPeakValue(void* meter, float* peak) =>
        ((delegate* unmanaged[Stdcall]<void*, float*, int>)VTable(meter)[3])(meter, peak);
}
