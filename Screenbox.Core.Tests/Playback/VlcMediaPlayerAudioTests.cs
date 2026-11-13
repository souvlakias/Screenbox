using LibVLCSharp.Shared;
using Screenbox.Core.MediaSources;
using Screenbox.Core.Playback;
using Screenbox.Core.Tests.Helpers;
using Windows.Media.Playback;

namespace Screenbox.Core.Tests.Playback;

/// <summary>
/// Tests that play real audio through LibVLC and <see cref="VlcMediaPlayer"/>, and verify the audible
/// level using the Windows audio session peak meter of this process.
/// </summary>
/// <remarks>
/// <para>
/// These tests need the native LibVLC binaries, an audio output device, and package identity
/// (the UWP LibVLC build loads itself and its plugins with <c>LoadPackagedLibrary</c>). They skip
/// themselves otherwise. Run them with <c>scripts/Invoke-AudioTests.ps1</c>, which builds the test
/// project with LibVLC, registers its output folder as a loose package (requires Developer Mode) and
/// runs this class. They play audible tones.
/// </para>
/// </remarks>
[NotInParallel(nameof(VlcMediaPlayerAudioTests))]
public class VlcMediaPlayerAudioTests
{
    private const double ToneAmplitude = 0.25;
    private const double ToneFrequency = 440;
    private const double Tolerance = 0.15;
    private static readonly TimeSpan PlayingTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MeasureDuration = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// Regression test for issue #621: above 100%, the auto-advanced item plays quieter than the
    /// first one even though the reported volume is unchanged.
    /// </summary>
    /// <remarks>
    /// With the <c>winstore</c> audio output, volume above 100% is applied as a software gain
    /// (volume³) on top of a session volume capped at 1. The 100% case is a control without gain.
    /// </remarks>
    [Test]
    [Arguments(120)]
    [Arguments(100)]
    public async Task Volume_AfterAutoAdvance_KeepsAudibleLevel(int volumePercent)
    {
        Skip.Unless(File.Exists(Path.Combine(AppContext.BaseDirectory, "libvlc.dll")),
            "LibVLC native binaries are not in the test output. Run scripts/Invoke-AudioTests.ps1.");
        Skip.Unless(PackageIdentity.IsPackaged,
            "The UWP LibVLC build requires package identity. Run scripts/Invoke-AudioTests.ps1.");
        Skip.Unless(AudioSessionPeakMeter.HasActiveRenderEndpoint(),
            "No active audio output device.");

        string workDir = Path.Combine(Path.GetTempPath(), nameof(VlcMediaPlayerAudioTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        try
        {
            Uri firstUri = new(WriteToneWav(Path.Combine(workDir, "first.wav"), TimeSpan.FromSeconds(4)));
            Uri secondUri = new(WriteToneWav(Path.Combine(workDir, "second.wav"), TimeSpan.FromSeconds(5)));

            LibVLCSharp.Shared.Core.Initialize();
            using LibVLC libVlc = new("--aout=winstore", "--no-video", "--no-osd");
            using VlcPlaybackItem firstItem = new(new UriMediaSource(firstUri), new Media(libVlc, firstUri));
            using VlcPlaybackItem secondItem = new(new UriMediaSource(secondUri), new Media(libVlc, secondUri));
            VlcMediaPlayer player = new(libVlc);

            TaskCompletionSource firstPlaying = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource secondPlaying = new(TaskCreationOptions.RunContinuationsAsynchronously);
            player.PlaybackStateChanged += (sender, args) =>
            {
                if (args.NewValue != MediaPlaybackState.Playing) return;
                if (ReferenceEquals(sender.PlaybackItem, firstItem)) firstPlaying.TrySetResult();
                else if (ReferenceEquals(sender.PlaybackItem, secondItem)) secondPlaying.TrySetResult();
            };

            // Auto-advance like the play queue does: switch to the next item when the current one ends,
            // without touching the volume. Leave LibVLC's native event thread before calling back into it.
            player.MediaEnded += (sender, args) =>
            {
                if (!ReferenceEquals(sender.PlaybackItem, firstItem)) return;
                _ = Task.Run(() =>
                {
                    try
                    {
                        sender.PlaybackItem = secondItem;
                        sender.Play();
                    }
                    catch (Exception e)
                    {
                        secondPlaying.TrySetException(e);
                    }
                });
            };

            try
            {
                player.PlaybackItem = firstItem;
                player.Play();
                await firstPlaying.Task.WaitAsync(PlayingTimeout);

                // Give the audio stream time to start before setting the volume, as a user would.
                await Task.Delay(800);
                player.Volume = volumePercent / 100d;
                await Task.Delay(500);
                PeakMeasurement first = await MeasureAsync();

                await secondPlaying.Task.WaitAsync(PlayingTimeout);
                await Task.Delay(1000);
                PeakMeasurement second = await MeasureAsync();

                double expectedPeak = ToneAmplitude * Math.Max(1, Math.Pow(volumePercent / 100d, 3));
                await Assert.That(first.SessionCount).IsGreaterThan(0)
                    .Because("the meter must find this process's audio session while the tone plays");
                await Assert.That(first.MedianPeak / expectedPeak).IsBetween(1 - Tolerance, 1 + Tolerance)
                    .Because($"the first item should play at {volumePercent}% (expected peak {expectedPeak:F3}, measured {first.MedianPeak:F3})");
                await Assert.That(second.SessionCount).IsGreaterThan(0)
                    .Because("the meter must find this process's audio session while the auto-advanced item plays");
                await Assert.That(second.MedianPeak / first.MedianPeak).IsBetween(1 - Tolerance, 1 + Tolerance)
                    .Because($"the auto-advanced item should keep the {volumePercent}% level (first peak {first.MedianPeak:F3}, second peak {second.MedianPeak:F3})");
            }
            finally
            {
                player.Close();
            }
        }
        finally
        {
            try
            {
                Directory.Delete(workDir, recursive: true);
            }
            catch (IOException)
            {
                // LibVLC may still hold the files briefly; they are in the temp folder either way.
            }
        }
    }

    private static Task<PeakMeasurement> MeasureAsync() =>
        Task.Run(() => AudioSessionPeakMeter.Measure(Environment.ProcessId, MeasureDuration));

    /// <summary>
    /// Writes a 48 kHz, 16-bit stereo PCM WAV file containing a constant sine tone with short fades,
    /// so that the peak level is known and stable.
    /// </summary>
    /// <returns>The path of the written file.</returns>
    private static string WriteToneWav(string path, TimeSpan duration)
    {
        const int sampleRate = 48000;
        const short channels = 2;
        const short bitsPerSample = 16;
        const short blockAlign = channels * bitsPerSample / 8;

        int frames = (int)(duration.TotalSeconds * sampleRate);
        int dataBytes = frames * blockAlign;
        int fadeFrames = sampleRate / 50;

        using FileStream stream = File.Create(path);
        using BinaryWriter writer = new(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * blockAlign);
        writer.Write(blockAlign);
        writer.Write(bitsPerSample);
        writer.Write("data"u8);
        writer.Write(dataBytes);

        for (int i = 0; i < frames; i++)
        {
            double envelope = Math.Min(1.0, Math.Min(i, frames - 1 - i) / (double)fadeFrames);
            short sample = (short)Math.Round(Math.Sin(2 * Math.PI * ToneFrequency * i / sampleRate) * ToneAmplitude * envelope * short.MaxValue);
            writer.Write(sample);
            writer.Write(sample);
        }

        return path;
    }
}
