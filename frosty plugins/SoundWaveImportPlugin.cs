// SoundWaveImportPlugin.cs
// Frosty Editor 1.0.6.3 - direct SoundWaveAsset audio replacement helper.
//
// Supports:
//   * 16-bit PCM WAV (.wav) -> Frostbite Pcm16Big stream
//   * raw Frostbite EALayer3 (.ealayer3) passthrough
//   * VO WAV -> 48 kbps MP3 -> EALayer3 via dandev-el3.exe
//
// The plugin replaces ONE RuntimeVariation in the selected SoundWaveAsset,
// updates the referenced chunk, disables seek-table data for the replaced
// variation, updates chunk size/segment offsets, and links the modified chunk.
//
// C# 5 / .NET Framework compatible. No NAudio or third-party DLL required.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

using Frosty.Core;
using Frosty.Core.Attributes;
using Frosty.Core.Controls;
using FrostySdk.Ebx;
using FrostySdk.Managers;

using SoundWaveImportPlugin;

[assembly: PluginDisplayName("SoundWave Import Tools")]
[assembly: PluginAuthor("Custom")]
[assembly: PluginVersion("1.0.0.0")]
[assembly: RegisterMenuExtension(typeof(SoundImportMenuExtension))]
[assembly: RegisterMenuExtension(typeof(SoundExportChunkMenuExtension))]
[assembly: RegisterDataExplorerContextMenu(typeof(SoundImportContextMenu))]
[assembly: RegisterDataExplorerContextMenu(typeof(SoundExportChunkContextMenu))]
[assembly: RegisterMenuExtension(typeof(SoundImportAllVariationsMenuExtension))]
[assembly: RegisterDataExplorerContextMenu(typeof(SoundImportAllVariationsContextMenu))]
[assembly: RegisterMenuExtension(typeof(SoundImportEaLayer3VoMenuExtension))]
[assembly: RegisterDataExplorerContextMenu(typeof(SoundImportEaLayer3VoContextMenu))]

namespace SoundWaveImportPlugin
{
    internal static class Reflect
    {
        public static object Get(object obj, string name)
        {
            if (obj == null) throw new ArgumentNullException("obj");

            Type t = obj.GetType();
            PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (p != null) return p.GetValue(obj, null);

            FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.Instance);
            if (f != null) return f.GetValue(obj);

            throw new MissingMemberException(t.FullName, name);
        }

        public static bool TryGet(object obj, string name, out object value)
        {
            value = null;
            if (obj == null) return false;

            Type t = obj.GetType();
            PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (p != null)
            {
                value = p.GetValue(obj, null);
                return true;
            }

            FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.Instance);
            if (f != null)
            {
                value = f.GetValue(obj);
                return true;
            }

            return false;
        }

        public static void Set(object obj, string name, object value)
        {
            if (obj == null) throw new ArgumentNullException("obj");

            Type t = obj.GetType();
            PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (p != null && p.CanWrite)
            {
                p.SetValue(obj, ConvertValue(value, p.PropertyType), null);
                return;
            }

            FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.Instance);
            if (f != null)
            {
                f.SetValue(obj, ConvertValue(value, f.FieldType));
                return;
            }

            throw new MissingMemberException(t.FullName, name);
        }

        public static int Int(object obj, string name)
        {
            object v = Get(obj, name);
            return Convert.ToInt32(v);
        }

        public static uint UInt(object obj, string name)
        {
            object v = Get(obj, name);
            return Convert.ToUInt32(v);
        }

        private static object ConvertValue(object value, Type target)
        {
            if (value == null) return null;
            if (target.IsInstanceOfType(value)) return value;
            if (target.IsEnum) return Enum.ToObject(target, value);
            return Convert.ChangeType(value, target);
        }
    }

    internal sealed class WavPcm16
    {
        public int Channels;
        public int SampleRate;
        public byte[] Data;

        public static WavPcm16 Read(string file)
        {
            byte[] b = File.ReadAllBytes(file);
            if (b.Length < 44)
                throw new InvalidDataException("The WAV file is too small.");

            if (Ascii(b, 0, 4) != "RIFF" || Ascii(b, 8, 4) != "WAVE")
                throw new InvalidDataException("The selected file is not a RIFF/WAVE file.");

            int pos = 12;
            int formatTag = -1;
            int channels = 0;
            int sampleRate = 0;
            int bits = 0;
            byte[] pcm = null;

            while (pos + 8 <= b.Length)
            {
                string id = Ascii(b, pos, 4);
                int size = ReadLE32(b, pos + 4);
                int dataPos = pos + 8;
                if (size < 0 || dataPos + size > b.Length)
                    break;

                if (id == "fmt ")
                {
                    if (size < 16)
                        throw new InvalidDataException("Invalid WAV fmt chunk.");

                    formatTag = ReadLE16(b, dataPos);
                    channels = ReadLE16(b, dataPos + 2);
                    sampleRate = ReadLE32(b, dataPos + 4);
                    bits = ReadLE16(b, dataPos + 14);

                    // WAVE_FORMAT_EXTENSIBLE can still contain PCM16.
                    if (formatTag == 0xFFFE && size >= 40)
                    {
                        int subFormatTag = ReadLE16(b, dataPos + 24);
                        if (subFormatTag == 1)
                            formatTag = 1;
                    }
                }
                else if (id == "data")
                {
                    pcm = new byte[size];
                    Buffer.BlockCopy(b, dataPos, pcm, 0, size);
                }

                pos = dataPos + size + (size & 1);
            }

            if (formatTag != 1)
                throw new InvalidDataException(
                    "WAV must be uncompressed PCM. Convert it to PCM s16le first.");

            if (bits != 16)
                throw new InvalidDataException(
                    "WAV must be 16-bit PCM. Convert it to PCM s16le first.");

            if (channels != 1 && channels != 2)
                throw new InvalidDataException(
                    "Only mono or stereo WAV files are supported.");

            if (sampleRate <= 0 || sampleRate > 65535)
                throw new InvalidDataException("Unsupported WAV sample rate.");

            if (pcm == null || pcm.Length == 0)
                throw new InvalidDataException("WAV contains no audio data.");

            // VO-safe behaviour: preserve the WAV's original channel count.
            // Battlefront II VO SoundWaveAssets are commonly mono (ChannelCount = 1).
            // Forcing mono input to stereo while leaving the EBX ChannelCount at 1
            // creates a stream/header mismatch and can crash when the VO is played.


            int frameBytes = channels * 2;
            int trimmed = pcm.Length - (pcm.Length % frameBytes);
            if (trimmed != pcm.Length)
            {
                byte[] tmp = new byte[trimmed];
                Buffer.BlockCopy(pcm, 0, tmp, 0, trimmed);
                pcm = tmp;
            }

            WavPcm16 w = new WavPcm16();
            w.Channels = channels;
            w.SampleRate = sampleRate;
            w.Data = pcm;
            return w;
        }

        private static string Ascii(byte[] b, int p, int n)
        {
            return System.Text.Encoding.ASCII.GetString(b, p, n);
        }

        private static int ReadLE16(byte[] b, int p)
        {
            return b[p] | (b[p + 1] << 8);
        }

        private static int ReadLE32(byte[] b, int p)
        {
            return b[p]
                | (b[p + 1] << 8)
                | (b[p + 2] << 16)
                | (b[p + 3] << 24);
        }
    }

    internal static class BigSound
    {
        // Produces Frostbite codec 0x12 (Pcm16Big).
        public static byte[] FromPcm16Wav(WavPcm16 wav)
        {
            MemoryStream ms = new MemoryStream();
            BinaryWriter w = new BinaryWriter(ms);

            WriteBE32(w, 0x4800000cU);
            w.Write((byte)0x12); // Pcm16Big
            w.Write((byte)((wav.Channels - 1) << 2));
            WriteBE16(w, (ushort)wav.SampleRate);

            long totalSamplesPos = ms.Position;
            WriteBE32(w, 0x40000000U);

            int frameBytes = wav.Channels * 2;
            int maxFramesPerBlock = 0x2600;
            int src = 0;
            int totalSamplesPerChannel = 0;

            while (src < wav.Data.Length)
            {
                int framesRemaining = (wav.Data.Length - src) / frameBytes;
                if (framesRemaining <= 0) break;

                int frames = Math.Min(maxFramesPerBlock, framesRemaining);

                // Frostbite stores sample count in 24 bits in this stream format.
                if (totalSamplesPerChannel + frames > 0x00ffffff)
                    frames = 0x00ffffff - totalSamplesPerChannel;

                if (frames <= 0)
                    break;

                int bytes = frames * frameBytes;

                WriteBE32(w, ((uint)(bytes + 8)) | 0x44000000U);
                WriteBE32(w, (uint)frames);

                // Input WAV PCM is little-endian signed 16-bit;
                // Pcm16Big payload is big-endian.
                int end = src + bytes;
                for (int p = src; p < end; p += 2)
                {
                    w.Write(wav.Data[p + 1]);
                    w.Write(wav.Data[p]);
                }

                src += bytes;
                totalSamplesPerChannel += frames;
            }

            WriteBE32(w, 0x45000004U);

            long endPos = ms.Position;
            ms.Position = totalSamplesPos;
            WriteBE32(w, ((uint)totalSamplesPerChannel) | 0x40000000U);
            ms.Position = endPos;

            w.Flush();
            return ms.ToArray();
        }

        private static void WriteBE16(BinaryWriter w, ushort v)
        {
            w.Write((byte)((v >> 8) & 0xff));
            w.Write((byte)(v & 0xff));
        }

        private static void WriteBE32(BinaryWriter w, uint v)
        {
            w.Write((byte)((v >> 24) & 0xff));
            w.Write((byte)((v >> 16) & 0xff));
            w.Write((byte)((v >> 8) & 0xff));
            w.Write((byte)(v & 0xff));
        }
    }

    internal sealed class VariationInfo
    {
        public int Index;
        public int ChunkIndex;
        public int FirstSegment;
        public int SegmentCount;

        public override string ToString()
        {
            return String.Format(
                "Variation {0}   |   Chunk {1}   |   First segment {2}   |   Segments {3}",
                Index, ChunkIndex, FirstSegment, SegmentCount);
        }
    }

    internal sealed class VariationPicker : Window
    {
        private readonly ComboBox combo;
        private bool accepted;

        public int SelectedIndex
        {
            get
            {
                VariationInfo v = combo.SelectedItem as VariationInfo;
                return v == null ? 0 : v.Index;
            }
        }

        public bool Accepted { get { return accepted; } }

        public VariationPicker(List<VariationInfo> items)
        {
            Title = "Choose Sound Variation";
            Width = 620;
            Height = 180;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;

            try { Owner = Application.Current.MainWindow; } catch { }

            Grid g = new Grid();
            g.Margin = new Thickness(12);
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            TextBlock t = new TextBlock();
            t.Text = "Choose the RuntimeVariation to replace:";
            t.Margin = new Thickness(0, 0, 0, 8);
            Grid.SetRow(t, 0);
            g.Children.Add(t);

            combo = new ComboBox();
            combo.ItemsSource = items;
            combo.SelectedIndex = 0;
            combo.MinWidth = 560;
            Grid.SetRow(combo, 1);
            g.Children.Add(combo);

            StackPanel buttons = new StackPanel();
            buttons.Orientation = Orientation.Horizontal;
            buttons.HorizontalAlignment = HorizontalAlignment.Right;
            buttons.Margin = new Thickness(0, 12, 0, 0);

            Button ok = new Button();
            ok.Content = "Import into this variation";
            ok.Width = 165;
            ok.Height = 26;
            ok.Click += delegate
            {
                accepted = true;
                DialogResult = true;
                Close();
            };

            Button cancel = new Button();
            cancel.Content = "Cancel";
            cancel.Width = 80;
            cancel.Height = 26;
            cancel.Margin = new Thickness(8, 0, 0, 0);
            cancel.IsCancel = true;

            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            Grid.SetRow(buttons, 2);
            g.Children.Add(buttons);

            Content = g;
        }
    }

    internal static class SoundImport
    {
        public static ImageSource ImportIcon
        {
            get
            {
                try
                {
                    return new ImageSourceConverter().ConvertFromString(
                        "pack://application:,,,/FrostyEditor;component/Images/Import.png") as ImageSource;
                }
                catch { return null; }
            }
        }

        public static ImageSource ExportIcon
        {
            get
            {
                try
                {
                    return new ImageSourceConverter().ConvertFromString(
                        "pack://application:,,,/FrostyEditor;component/Images/Export.png") as ImageSource;
                }
                catch { return null; }
            }
        }

        public static void ImportSelected()
        {
            EbxAssetEntry entry;
            object asset;
            object root;

            if (!GetSelectedSoundWave(out entry, out asset, out root))
                return;

            IList variations = Reflect.Get(root, "RuntimeVariations") as IList;
            IList chunks = Reflect.Get(root, "Chunks") as IList;
            IList segments = Reflect.Get(root, "Segments") as IList;

            if (variations == null || chunks == null || segments == null)
            {
                MessageBox.Show(
                    "This SoundWaveAsset does not expose RuntimeVariations/Chunks/Segments.",
                    "SoundWave Import",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            if (variations.Count == 0)
            {
                MessageBox.Show("This SoundWaveAsset has no RuntimeVariations.",
                    "SoundWave Import");
                return;
            }

            int variationIndex = PickVariation(variations);
            if (variationIndex < 0)
                return;

            Microsoft.Win32.OpenFileDialog d = new Microsoft.Win32.OpenFileDialog();
            d.Title = "Import Replacement Sound";
            d.Filter =
                "Supported audio (*.wav;*.ealayer3)|*.wav;*.ealayer3|" +
                "16-bit PCM WAV (*.wav)|*.wav|" +
                "Raw EALayer3 (*.ealayer3)|*.ealayer3|" +
                "All files (*.*)|*.*";
            d.Multiselect = false;

            if (d.ShowDialog() != true)
                return;

            try
            {
                byte[] replacement;
                string ext = Path.GetExtension(d.FileName).ToLowerInvariant();

                if (ext == ".wav")
                {
                    WavPcm16 wav = WavPcm16.Read(d.FileName);

                    if (wav.SampleRate != 48000)
                    {
                        MessageBoxResult r = MessageBox.Show(
                            "This WAV is " + wav.SampleRate +
                            " Hz. Battlefront II music assets are normally 48000 Hz.\n\n" +
                            "Import anyway?",
                            "SoundWave Import",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Warning);

                        if (r != MessageBoxResult.Yes)
                            return;
                    }

                    int assetChannels = SafeInt(root, "ChannelCount");
                    if (assetChannels > 0 && assetChannels != wav.Channels)
                        throw new InvalidDataException(
                            "Channel mismatch. SoundWaveAsset ChannelCount is " +
                            assetChannels + " but the WAV has " + wav.Channels +
                            " channel(s). Use a matching WAV.");

                    replacement = BigSound.FromPcm16Wav(wav);
                }
                else if (ext == ".ealayer3")
                {
                    replacement = File.ReadAllBytes(d.FileName);
                    if (replacement.Length == 0)
                        throw new InvalidDataException("The EALayer3 file is empty.");
                }
                else
                {
                    throw new InvalidDataException(
                        "Use a 16-bit PCM WAV or raw .ealayer3 file.");
                }

                double replacementSegmentLength = -1.0;
                if (ext == ".wav")
                {
                    WavPcm16 lengthWav = WavPcm16.Read(d.FileName);
                    int frameBytesForLength = lengthWav.Channels * 2;
                    int framesForLength = lengthWav.Data.Length / frameBytesForLength;
                    replacementSegmentLength =
                        (double)framesForLength / (double)lengthWav.SampleRate;
                }

                ReplaceVariation(
                    entry, asset, root, variationIndex, replacement,
                    replacementSegmentLength);

                MessageBox.Show(
                    "Sound imported successfully.\n\n" +
                    "Variation: " + variationIndex + "\n" +
                    "Replacement stream size: " + replacement.Length + " bytes\n\n" +
                    "Close and reopen the SoundWaveAsset tab to refresh the waveform.",
                    "SoundWave Import",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Import failed:\n\n" + ex.Message,
                    "SoundWave Import",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        public static void ImportSelectedEaLayer3Vo()
        {
            EbxAssetEntry entry;
            object asset;
            object root;

            if (!GetSelectedSoundWave(out entry, out asset, out root))
                return;

            IList variations = Reflect.Get(root, "RuntimeVariations") as IList;
            IList chunks = Reflect.Get(root, "Chunks") as IList;
            IList segments = Reflect.Get(root, "Segments") as IList;

            if (variations == null || chunks == null || segments == null ||
                variations.Count == 0)
            {
                MessageBox.Show(
                    "This SoundWaveAsset does not expose usable RuntimeVariations/Chunks/Segments.",
                    "SoundWave VO EALayer3 Import",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            int variationIndex = PickVariation(variations);
            if (variationIndex < 0)
                return;

            Microsoft.Win32.OpenFileDialog d = new Microsoft.Win32.OpenFileDialog();
            d.Title = "Import VO WAV/MP3 as EALayer3";
            d.Filter =
                "Audio files (*.wav;*.mp3)|*.wav;*.mp3|" +
                "PCM WAV (*.wav)|*.wav|" +
                "MP3 (*.mp3)|*.mp3|" +
                "All files (*.*)|*.*";
            d.Multiselect = false;

            if (d.ShowDialog() != true)
                return;

            string tempChunk = null;
            string tempMp3 = null;

            try
            {
                string sourceExt = Path.GetExtension(d.FileName).ToLowerInvariant();
                string inputForDandev = d.FileName;
                int assetChannels = SafeInt(root, "ChannelCount");

                // Proven BF2 voice workflow:
                // WAV -> 48 kHz / matching channels / 48 kbps CBR MP3 -> dandev-el3.
                if (sourceExt == ".wav")
                {
                    WavPcm16 wav = WavPcm16.Read(d.FileName);

                    if (wav.SampleRate != 48000)
                        throw new InvalidDataException(
                            "VO EALayer3 import requires a 48000 Hz WAV.");

                    if (assetChannels > 0 && assetChannels != wav.Channels)
                        throw new InvalidDataException(
                            "Channel mismatch. SoundWaveAsset ChannelCount is " +
                            assetChannels + " but the WAV has " + wav.Channels +
                            " channel(s). Use a matching WAV.");

                    string ffmpeg = FindExternalTool("ffmpeg.exe");
                    if (ffmpeg == null)
                        throw new FileNotFoundException(
                            "Could not find ffmpeg.exe.\n\n" +
                            "For WAV input, put ffmpeg.exe beside FrostyEditor.exe " +
                            "or on your Windows PATH.\n\n" +
                            "Alternatively, convert the WAV yourself to a 48 kHz, " +
                            "48 kbps CBR mono MP3 and select that MP3 instead.");

                    tempMp3 = Path.Combine(
                        Path.GetTempPath(),
                        "frosty_vo_" + Guid.NewGuid().ToString("N") + ".mp3");

                    string ffOut;
                    string ffErr;

                    int targetChannels =
                        (assetChannels > 0) ? assetChannels : wav.Channels;

                    int ffExit = RunExternalTool(
                        ffmpeg,
                        "-y -hide_banner -loglevel error -i " +
                        QuoteArgument(d.FileName) +
                        " -ar 48000 -ac " + targetChannels +
                        " -c:a libmp3lame -b:a 48k " +
                        QuoteArgument(tempMp3),
                        out ffOut,
                        out ffErr);

                    if (ffExit != 0 || !File.Exists(tempMp3))
                        throw new InvalidDataException(
                            "FFmpeg could not create the temporary VO MP3.\n\n" +
                            ffErr);

                    inputForDandev = tempMp3;
                }
                else if (sourceExt == ".mp3")
                {
                    inputForDandev = d.FileName;
                }
                else
                {
                    throw new InvalidDataException(
                        "Select either a 48 kHz WAV or an MP3.");
                }

                string encoder = FindExternalTool("dandev-el3.exe");
                if (encoder == null)
                    throw new FileNotFoundException(
                        "Could not find dandev-el3.exe.\n\n" +
                        "Put dandev-el3.exe and libmpg123-0.dll beside " +
                        "FrostyEditor.exe, or put dandev-el3.exe on PATH.");

                tempChunk = Path.Combine(
                    Path.GetTempPath(),
                    "frosty_vo_" + Guid.NewGuid().ToString("N") + ".chunk");

                string stdout;
                string stderr;

                int exitCode = RunExternalTool(
                    encoder,
                    QuoteArgument(inputForDandev) +
                    " -o " + QuoteArgument(tempChunk),
                    out stdout,
                    out stderr);

                if (!string.IsNullOrWhiteSpace(stdout))
                    App.Logger.Log(
                        "[VO EALayer3] " +
                        stdout.Replace("\r", " ").Replace("\n", " | "));

                if (!string.IsNullOrWhiteSpace(stderr))
                    App.Logger.Log(
                        "[VO EALayer3 stderr] " +
                        stderr.Replace("\r", " ").Replace("\n", " | "));

                if (exitCode != 0)
                    throw new InvalidDataException(
                        "dandev-el3.exe failed with exit code " +
                        exitCode + ".\n\n" + stderr);

                if (!File.Exists(tempChunk))
                    throw new FileNotFoundException(
                        "dandev-el3.exe did not create the output chunk.");

                byte[] replacement = File.ReadAllBytes(tempChunk);

                if (replacement.Length == 0)
                    throw new InvalidDataException(
                        "dandev-el3.exe created an empty output chunk.");

                // BF2 EALayer3 SPS stream begins:
                // 48 00 00 0C 16 ...
                if (replacement.Length < 9 ||
                    replacement[0] != 0x48 ||
                    replacement[1] != 0x00 ||
                    replacement[2] != 0x00 ||
                    replacement[3] != 0x0C ||
                    replacement[4] != 0x16)
                {
                    string head = BitConverter.ToString(
                        replacement, 0,
                        Math.Min(16, replacement.Length));

                    throw new InvalidDataException(
                        "dandev-el3 did not create the expected BF2 EALayer3 stream.\n\n" +
                        "Expected header: 48-00-00-0C-16...\n" +
                        "Actual first bytes: " + head + "\n\n" +
                        "Use MP3 input; 48 kHz, mono and 48 kbps CBR is the " +
                        "safe Death Trooper voice baseline.");
                }

                double segmentLength =
                    ParseToolDouble(stdout, "SegmentLength:");

                if (segmentLength <= 0.0)
                {
                    if (sourceExt == ".wav")
                    {
                        WavPcm16 lengthWav = WavPcm16.Read(d.FileName);
                        int frameBytes = lengthWav.Channels * 2;
                        int frames = lengthWav.Data.Length / frameBytes;
                        segmentLength =
                            (double)frames / (double)lengthWav.SampleRate;
                    }
                    else
                    {
                        throw new InvalidDataException(
                            "dandev-el3 did not report SegmentLength. " +
                            "Use the WAV as input so the plugin can calculate it.");
                    }
                }

                uint reportedChunkSize =
                    ParseToolUInt(stdout, "ChunkSize:");

                if (reportedChunkSize > 0 &&
                    reportedChunkSize != replacement.Length)
                {
                    App.Logger.Log(
                        "[VO EALayer3] Encoder reported ChunkSize {0}, " +
                        "actual file is {1} bytes. Using actual file size.",
                        reportedChunkSize, replacement.Length);
                }

                ReplaceVariation(
                    entry, asset, root, variationIndex,
                    replacement, segmentLength);

                MessageBox.Show(
                    "VO imported as EALayer3 successfully.\n\n" +
                    "Variation: " + variationIndex + "\n" +
                    "Encoded stream size: " + replacement.Length + " bytes\n" +
                    "SegmentLength: " +
                    segmentLength.ToString(
                        "0.000000",
                        CultureInfo.InvariantCulture) + " s\n\n" +
                    "Close and reopen the SoundWaveAsset tab. " +
                    "The replaced track should show EaLayer3Pcm.",
                    "SoundWave VO EALayer3 Import",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "VO EALayer3 import failed:\n\n" + ex.Message,
                    "SoundWave VO EALayer3 Import",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                if (tempChunk != null)
                {
                    try { File.Delete(tempChunk); } catch { }
                }

                if (tempMp3 != null)
                {
                    try { File.Delete(tempMp3); } catch { }
                }
            }
        }

        private static string FindExternalTool(string fileName)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string local = Path.Combine(baseDir, fileName);
            if (File.Exists(local))
                return local;

            string path = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(path))
            {
                string[] dirs = path.Split(Path.PathSeparator);
                for (int i = 0; i < dirs.Length; i++)
                {
                    string dir = dirs[i];
                    if (string.IsNullOrWhiteSpace(dir))
                        continue;

                    try
                    {
                        string candidate = Path.Combine(dir.Trim(), fileName);
                        if (File.Exists(candidate))
                            return candidate;
                    }
                    catch { }
                }
            }

            return null;
        }

        private static string QuoteArgument(string value)
        {
            if (value == null)
                return "\"\"";

            // Keep ordinary Windows backslashes unchanged.
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        private static int RunExternalTool(
            string executable, string arguments,
            out string stdout, out string stderr)
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = executable;
            psi.Arguments = arguments;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;

            using (Process p = new Process())
            {
                p.StartInfo = psi;
                p.Start();

                stdout = p.StandardOutput.ReadToEnd();
                stderr = p.StandardError.ReadToEnd();

                p.WaitForExit();
                return p.ExitCode;
            }
        }

        private static double ParseToolDouble(string output, string prefix)
        {
            if (string.IsNullOrEmpty(output))
                return -1.0;

            string[] lines = output.Split(
                new char[] { '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries);

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                string value = line.Substring(prefix.Length).Trim();
                double parsed;
                if (double.TryParse(
                    value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out parsed))
                    return parsed;
            }

            return -1.0;
        }

        private static uint ParseToolUInt(string output, string prefix)
        {
            if (string.IsNullOrEmpty(output))
                return 0;

            string[] lines = output.Split(
                new char[] { '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries);

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                string value = line.Substring(prefix.Length).Trim();
                uint parsed;
                if (uint.TryParse(
                    value,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out parsed))
                    return parsed;
            }

            return 0;
        }

        public static void ImportAllVariations()
        {
            EbxAssetEntry entry;
            object asset;
            object root;

            if (!GetSelectedSoundWave(out entry, out asset, out root))
                return;

            IList variations = Reflect.Get(root, "RuntimeVariations") as IList;
            IList chunks = Reflect.Get(root, "Chunks") as IList;
            IList segments = Reflect.Get(root, "Segments") as IList;

            if (variations == null || chunks == null || segments == null ||
                variations.Count == 0)
            {
                MessageBox.Show(
                    "This SoundWaveAsset does not expose usable RuntimeVariations/Chunks/Segments.",
                    "SoundWave VO-safe Import",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            Microsoft.Win32.OpenFileDialog d = new Microsoft.Win32.OpenFileDialog();
            d.Title = "Import ONE WAV into ALL RuntimeVariations (VO-safe)";
            d.Filter = "16-bit PCM WAV (*.wav)|*.wav|All files (*.*)|*.*";
            d.Multiselect = false;

            if (d.ShowDialog() != true)
                return;

            try
            {
                WavPcm16 wav = WavPcm16.Read(d.FileName);

                if (wav.SampleRate != 48000)
                    throw new InvalidDataException(
                        "VO-safe import requires a 48000 Hz WAV.");

                int assetChannels = SafeInt(root, "ChannelCount");
                if (assetChannels > 0 && assetChannels != wav.Channels)
                    throw new InvalidDataException(
                        "Channel mismatch. SoundWaveAsset ChannelCount is " +
                        assetChannels + " but the WAV has " + wav.Channels +
                        " channel(s). Use a matching WAV.");

                byte[] replacement = BigSound.FromPcm16Wav(wav);

                int frameBytes = wav.Channels * 2;
                int frames = wav.Data.Length / frameBytes;
                double segmentLength = (double)frames / (double)wav.SampleRate;

                ReplaceAllVariations(
                    entry, asset, root, replacement, segmentLength);

                MessageBox.Show(
                    "VO-safe import completed.\n\n" +
                    "RuntimeVariations replaced: " + variations.Count + "\n" +
                    "Channels preserved: " + wav.Channels + "\n" +
                    "Sample rate: " + wav.SampleRate + " Hz\n" +
                    "Segment length: " + segmentLength.ToString("0.000000") + " s\n" +
                    "Replacement stream size per variation: " +
                    replacement.Length + " bytes\n\n" +
                    "Save the project, close/reopen the SoundWaveAsset, then export XML " +
                    "and verify that each variation has a different SamplesOffset.",
                    "SoundWave VO-safe Import",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "VO-safe import failed:\n\n" + ex.Message,
                    "SoundWave VO-safe Import",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        public static void ExportSelectedChunk()
        {
            EbxAssetEntry entry;
            object asset;
            object root;

            if (!GetSelectedSoundWave(out entry, out asset, out root))
                return;

            IList variations = Reflect.Get(root, "RuntimeVariations") as IList;
            IList chunks = Reflect.Get(root, "Chunks") as IList;

            if (variations == null || chunks == null || variations.Count == 0)
                return;

            int variationIndex = PickVariation(variations);
            if (variationIndex < 0) return;

            object variation = variations[variationIndex];
            int chunkIndex = Reflect.Int(variation, "ChunkIndex");
            if (chunkIndex < 0 || chunkIndex >= chunks.Count)
                throw new InvalidDataException("Variation points at an invalid chunk.");

            object soundChunk = chunks[chunkIndex];
            Guid chunkId = ParseGuid(Reflect.Get(soundChunk, "ChunkId"));
            ChunkAssetEntry chunkEntry = App.AssetManager.GetChunkEntry(chunkId);
            if (chunkEntry == null)
                throw new InvalidDataException("Frosty could not find the referenced chunk.");

            Microsoft.Win32.SaveFileDialog d = new Microsoft.Win32.SaveFileDialog();
            d.Title = "Export Raw Sound Chunk";
            d.Filter = "Binary files (*.bin)|*.bin|All files (*.*)|*.*";
            d.FileName = entry.Filename + "_chunk" + chunkIndex + ".bin";

            if (d.ShowDialog() != true) return;

            using (Stream input = App.AssetManager.GetChunk(chunkEntry))
            using (FileStream output = new FileStream(
                d.FileName, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
            }

            MessageBox.Show("Raw chunk exported.", "SoundWave Import");
        }

        private static bool GetSelectedSoundWave(
            out EbxAssetEntry entry, out object asset, out object root)
        {
            entry = App.SelectedAsset as EbxAssetEntry;
            asset = null;
            root = null;

            if (entry == null)
            {
                MessageBox.Show(
                    "Select a SoundWaveAsset first.",
                    "SoundWave Import",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return false;
            }

            try
            {
                asset = App.AssetManager.GetEbx(entry);
                if (asset == null)
                    throw new InvalidDataException("Frosty could not load the selected EBX.");

                PropertyInfo p = asset.GetType().GetProperty(
                    "RootObject", BindingFlags.Public | BindingFlags.Instance);

                if (p == null)
                    throw new MissingMemberException("EbxAsset.RootObject");

                root = p.GetValue(asset, null);
                if (root == null)
                    throw new InvalidDataException("The selected EBX has no root object.");

                string type = root.GetType().Name;
                if (type.IndexOf("SoundWaveAsset", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    MessageBox.Show(
                        "Selected asset type: " + type + "\n\n" +
                        "This importer works on SoundWaveAsset files, not SoundPatchAsset files.\n" +
                        "Open the SoundWaveAsset referenced by the music patch and run the importer there.",
                        "SoundWave Import",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Could not inspect selected asset:\n\n" + ex.Message,
                    "SoundWave Import",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return false;
            }
        }

        private static int PickVariation(IList variations)
        {
            List<VariationInfo> info = new List<VariationInfo>();

            for (int i = 0; i < variations.Count; i++)
            {
                object v = variations[i];
                VariationInfo vi = new VariationInfo();
                vi.Index = i;
                vi.ChunkIndex = SafeInt(v, "ChunkIndex");
                vi.FirstSegment = SafeInt(v, "FirstSegmentIndex");
                vi.SegmentCount = SafeInt(v, "SegmentCount");
                info.Add(vi);
            }

            if (info.Count == 1)
                return 0;

            VariationPicker picker = new VariationPicker(info);
            bool? result = picker.ShowDialog();
            if (result != true || !picker.Accepted)
                return -1;

            return picker.SelectedIndex;
        }

        private static int SafeInt(object obj, string name)
        {
            try { return Reflect.Int(obj, name); }
            catch { return -1; }
        }

        private static void ReplaceVariation(
            EbxAssetEntry entry, object asset, object root,
            int variationIndex, byte[] replacement,
            double replacementSegmentLength)
        {
            IList variations = (IList)Reflect.Get(root, "RuntimeVariations");
            IList chunks = (IList)Reflect.Get(root, "Chunks");
            IList segments = (IList)Reflect.Get(root, "Segments");

            object variation = variations[variationIndex];

            int chunkIndex = Reflect.Int(variation, "ChunkIndex");
            int firstSegment = Reflect.Int(variation, "FirstSegmentIndex");
            int segmentCount = Reflect.Int(variation, "SegmentCount");

            if (chunkIndex < 0 || chunkIndex >= chunks.Count)
                throw new InvalidDataException("RuntimeVariation has an invalid ChunkIndex.");

            if (firstSegment < 0 || firstSegment >= segments.Count)
                throw new InvalidDataException("RuntimeVariation has an invalid FirstSegmentIndex.");

            if (segmentCount <= 0)
                throw new InvalidDataException("RuntimeVariation has no segments.");

            object soundDataChunk = chunks[chunkIndex];
            Guid chunkId = ParseGuid(Reflect.Get(soundDataChunk, "ChunkId"));
            ChunkAssetEntry chunkEntry = App.AssetManager.GetChunkEntry(chunkId);
            if (chunkEntry == null)
                throw new InvalidDataException(
                    "Frosty could not find sound chunk " + chunkId + ".");

            byte[] oldChunk;
            using (Stream s = App.AssetManager.GetChunk(chunkEntry))
            using (MemoryStream ms = new MemoryStream())
            {
                s.CopyTo(ms);
                oldChunk = ms.ToArray();
            }

            uint startU = Reflect.UInt(segments[firstSegment], "SamplesOffset");
            int start = checked((int)startU);

            if (start < 0 || start > oldChunk.Length)
                throw new InvalidDataException("Invalid segment SamplesOffset.");

            int end = FindEndOffset(
                variations, segments, chunkIndex,
                firstSegment, segmentCount, start, oldChunk.Length);

            if (end < start || end > oldChunk.Length)
                throw new InvalidDataException("Could not determine the old segment range.");

            int oldLength = end - start;
            int sizeDiff = replacement.Length - oldLength;

            byte[] newChunk = new byte[oldChunk.Length + sizeDiff];

            if (start > 0)
                Buffer.BlockCopy(oldChunk, 0, newChunk, 0, start);

            Buffer.BlockCopy(replacement, 0, newChunk, start, replacement.Length);

            int tailLength = oldChunk.Length - end;
            if (tailLength > 0)
                Buffer.BlockCopy(
                    oldChunk, end,
                    newChunk, start + replacement.Length,
                    tailLength);

            // Adjust SamplesOffset for every segment in THIS SAME CHUNK after
            // the replaced byte range. Offsets belonging to other chunks are
            // intentionally left untouched.
            AdjustFollowingOffsets(
                variations, segments, chunkIndex, end, sizeDiff);

            // Match Frosty's stock importer behaviour for replacement data.
            try { Reflect.Set(root, "Seekable", false); } catch { }

            object firstSegObj = segments[firstSegment];
            Reflect.Set(firstSegObj, "SamplesOffset", (uint)start);
            try { Reflect.Set(firstSegObj, "SeekTableOffset", UInt32.MaxValue); } catch { }

            if (replacementSegmentLength > 0.0)
            {
                try { Reflect.Set(firstSegObj, "SegmentLength", replacementSegmentLength); }
                catch { Reflect.Set(firstSegObj, "SegmentLength", (float)replacementSegmentLength); }
            }

            Reflect.Set(variation, "SegmentCount", (byte)1);
            try { Reflect.Set(variation, "FirstLoopSegmentIndex", (byte)0); } catch { }
            try { Reflect.Set(variation, "LastLoopSegmentIndex", (byte)0); } catch { }

            App.AssetManager.ModifyChunk(chunkEntry.Id, newChunk);
            Reflect.Set(soundDataChunk, "ChunkSize", (uint)newChunk.Length);

            // Explicitly commit EBX property changes.
            CommitEbx(entry.Name, asset);

            try { entry.LinkAsset(chunkEntry); } catch { }
            try { App.EditorWindow.DataExplorer.RefreshItems(); } catch { }

            App.Logger.Log(
                "[SoundWave Import] {0}: variation {1}, chunk {2}, {3} -> {4} bytes",
                entry.Name, variationIndex, chunkIndex, oldLength, replacement.Length);
        }

        private sealed class VariationRange
        {
            public int VariationIndex;
            public int ChunkIndex;
            public int FirstSegment;
            public int SegmentCount;
            public int Start;
            public int End;
        }

        private static void ReplaceAllVariations(
            EbxAssetEntry entry, object asset, object root,
            byte[] replacement, double replacementSegmentLength)
        {
            IList variations = (IList)Reflect.Get(root, "RuntimeVariations");
            IList chunks = (IList)Reflect.Get(root, "Chunks");
            IList segments = (IList)Reflect.Get(root, "Segments");

            for (int chunkIndex = 0; chunkIndex < chunks.Count; chunkIndex++)
            {
                List<VariationRange> ranges = new List<VariationRange>();

                for (int vi = 0; vi < variations.Count; vi++)
                {
                    object variation = variations[vi];
                    if (Reflect.Int(variation, "ChunkIndex") != chunkIndex)
                        continue;

                    int fs = Reflect.Int(variation, "FirstSegmentIndex");
                    int sc = Reflect.Int(variation, "SegmentCount");

                    if (fs < 0 || fs >= segments.Count || sc <= 0)
                        throw new InvalidDataException(
                            "Invalid variation/segment metadata while rebuilding VO chunk.");

                    int start = checked((int)Reflect.UInt(
                        segments[fs], "SamplesOffset"));

                    VariationRange vr = new VariationRange();
                    vr.VariationIndex = vi;
                    vr.ChunkIndex = chunkIndex;
                    vr.FirstSegment = fs;
                    vr.SegmentCount = sc;
                    vr.Start = start;
                    ranges.Add(vr);
                }

                if (ranges.Count == 0)
                    continue;

                object soundDataChunk = chunks[chunkIndex];
                Guid chunkId = ParseGuid(Reflect.Get(soundDataChunk, "ChunkId"));
                ChunkAssetEntry chunkEntry = App.AssetManager.GetChunkEntry(chunkId);

                if (chunkEntry == null)
                    throw new InvalidDataException(
                        "Frosty could not find sound chunk " + chunkId + ".");

                byte[] oldChunk;
                using (Stream input = App.AssetManager.GetChunk(chunkEntry))
                using (MemoryStream oldMs = new MemoryStream())
                {
                    input.CopyTo(oldMs);
                    oldChunk = oldMs.ToArray();
                }

                ranges.Sort(delegate(VariationRange a, VariationRange b)
                {
                    return a.Start.CompareTo(b.Start);
                });

                for (int i = 0; i < ranges.Count; i++)
                {
                    int nextStart = (i + 1 < ranges.Count)
                        ? ranges[i + 1].Start
                        : oldChunk.Length;

                    if (ranges[i].Start < 0 ||
                        ranges[i].Start > oldChunk.Length ||
                        nextStart < ranges[i].Start ||
                        nextStart > oldChunk.Length)
                        throw new InvalidDataException(
                            "Invalid SamplesOffset ordering in the original sound chunk.");

                    ranges[i].End = nextStart;
                }

                using (MemoryStream rebuilt = new MemoryStream())
                {
                    int cursor = 0;

                    for (int i = 0; i < ranges.Count; i++)
                    {
                        VariationRange vr = ranges[i];

                        if (vr.Start > cursor)
                            rebuilt.Write(oldChunk, cursor, vr.Start - cursor);

                        uint newStart = checked((uint)rebuilt.Position);
                        rebuilt.Write(replacement, 0, replacement.Length);

                        object variation = variations[vr.VariationIndex];
                        object firstSegObj = segments[vr.FirstSegment];

                        Reflect.Set(firstSegObj, "SamplesOffset", newStart);
                        try { Reflect.Set(firstSegObj, "SeekTableOffset", UInt32.MaxValue); }
                        catch { }

                        try
                        {
                            Reflect.Set(
                                firstSegObj, "SegmentLength",
                                replacementSegmentLength);
                        }
                        catch
                        {
                            Reflect.Set(
                                firstSegObj, "SegmentLength",
                                (float)replacementSegmentLength);
                        }

                        Reflect.Set(variation, "SegmentCount", (byte)1);
                        try { Reflect.Set(variation, "FirstLoopSegmentIndex", (byte)0); }
                        catch { }
                        try { Reflect.Set(variation, "LastLoopSegmentIndex", (byte)0); }
                        catch { }

                        cursor = vr.End;
                    }

                    if (cursor < oldChunk.Length)
                        rebuilt.Write(oldChunk, cursor, oldChunk.Length - cursor);

                    byte[] newChunk = rebuilt.ToArray();

                    App.AssetManager.ModifyChunk(chunkEntry.Id, newChunk);
                    Reflect.Set(soundDataChunk, "ChunkSize", (uint)newChunk.Length);
                    try { entry.LinkAsset(chunkEntry); } catch { }

                    App.Logger.Log(
                        "[SoundWave VO-safe Import] {0}: chunk {1}, {2} variations, {3} -> {4} bytes",
                        entry.Name, chunkIndex, ranges.Count,
                        oldChunk.Length, newChunk.Length);
                }
            }

            try { Reflect.Set(root, "Seekable", false); } catch { }

            CommitEbx(entry.Name, asset);
            try { App.EditorWindow.DataExplorer.RefreshItems(); } catch { }
        }

        private static int FindEndOffset(
            IList variations, IList segments, int chunkIndex,
            int firstSegment, int segmentCount, int start, int chunkLength)
        {
            // First preference: the segment immediately following this variation
            // if it has a meaningful offset and belongs to the same chunk.
            int after = firstSegment + segmentCount;

            int best = chunkLength;

            for (int vi = 0; vi < variations.Count; vi++)
            {
                object v = variations[vi];
                if (SafeInt(v, "ChunkIndex") != chunkIndex)
                    continue;

                int fs = SafeInt(v, "FirstSegmentIndex");
                int sc = SafeInt(v, "SegmentCount");
                if (fs < 0 || sc <= 0)
                    continue;

                for (int j = 0; j < sc; j++)
                {
                    int si = fs + j;
                    if (si < 0 || si >= segments.Count)
                        continue;

                    uint offU;
                    try { offU = Reflect.UInt(segments[si], "SamplesOffset"); }
                    catch { continue; }

                    int off = checked((int)offU);
                    if (off > start && off < best)
                        best = off;
                }
            }

            // If no later segment in the same chunk exists, selected variation
            // runs to the end of the chunk.
            return best;
        }

        private static void AdjustFollowingOffsets(
            IList variations, IList segments, int chunkIndex,
            int oldEndOffset, int sizeDiff)
        {
            if (sizeDiff == 0) return;

            HashSet<int> touched = new HashSet<int>();

            for (int vi = 0; vi < variations.Count; vi++)
            {
                object v = variations[vi];
                if (SafeInt(v, "ChunkIndex") != chunkIndex)
                    continue;

                int fs = SafeInt(v, "FirstSegmentIndex");
                int sc = SafeInt(v, "SegmentCount");

                if (fs < 0 || sc <= 0)
                    continue;

                for (int j = 0; j < sc; j++)
                {
                    int si = fs + j;
                    if (si < 0 || si >= segments.Count || touched.Contains(si))
                        continue;

                    touched.Add(si);
                    object seg = segments[si];

                    uint oldOff;
                    try { oldOff = Reflect.UInt(seg, "SamplesOffset"); }
                    catch { continue; }

                    if (oldOff >= oldEndOffset)
                    {
                        long n = (long)oldOff + sizeDiff;
                        if (n < 0 || n > UInt32.MaxValue)
                            throw new InvalidDataException(
                                "Segment offset overflow while resizing sound chunk.");

                        Reflect.Set(seg, "SamplesOffset", (uint)n);
                    }
                }
            }
        }

        private static void CommitEbx(string name, object asset)
        {
            if (asset == null)
                throw new ArgumentNullException("asset");

            object manager = App.AssetManager;
            MethodInfo best = null;

            foreach (MethodInfo m in manager.GetType().GetMethods(
                BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != "ModifyEbx")
                    continue;

                ParameterInfo[] p = m.GetParameters();
                if (p.Length != 2)
                    continue;

                if (p[0].ParameterType != typeof(string))
                    continue;

                if (!p[1].ParameterType.IsInstanceOfType(asset))
                    continue;

                best = m;
                break;
            }

            if (best == null)
                throw new MissingMethodException(
                    "Could not find a compatible AssetManager.ModifyEbx overload.");

            best.Invoke(manager, new object[] { name, asset });
        }

        private static Guid ParseGuid(object v)
        {
            if (v is Guid) return (Guid)v;

            Guid g;
            if (v != null && Guid.TryParse(v.ToString(), out g))
                return g;

            throw new InvalidDataException("Could not read the sound ChunkId GUID.");
        }
    }

    public class SoundImportMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string SubLevelMenuName { get { return "SoundWave Tools"; } }
        public override string MenuItemName
        {
            get { return "Import WAV / EALayer3 into Selected SoundWave..."; }
        }
        public override ImageSource Icon { get { return SoundImport.ImportIcon; } }
        public override RelayCommand MenuItemClicked
        {
            get { return new RelayCommand(delegate(object o) { SoundImport.ImportSelected(); }); }
        }
    }

    public class SoundExportChunkMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string SubLevelMenuName { get { return "SoundWave Tools"; } }
        public override string MenuItemName { get { return "Export Selected Sound Chunk..."; } }
        public override ImageSource Icon { get { return SoundImport.ExportIcon; } }
        public override RelayCommand MenuItemClicked
        {
            get { return new RelayCommand(delegate(object o) { SoundImport.ExportSelectedChunk(); }); }
        }
    }

    public class SoundImportContextMenu : DataExplorerContextMenuExtension
    {
        public override string ContextItemName
        {
            get { return "SoundWave: Import WAV / EALayer3..."; }
        }
        public override ImageSource Icon { get { return SoundImport.ImportIcon; } }
        public override RelayCommand ContextItemClicked
        {
            get { return new RelayCommand(delegate(object o) { SoundImport.ImportSelected(); }); }
        }
    }

    public class SoundExportChunkContextMenu : DataExplorerContextMenuExtension
    {
        public override string ContextItemName { get { return "SoundWave: Export Raw Chunk..."; } }
        public override ImageSource Icon { get { return SoundImport.ExportIcon; } }
        public override RelayCommand ContextItemClicked
        {
            get { return new RelayCommand(delegate(object o) { SoundImport.ExportSelectedChunk(); }); }
        }
    }
    public class SoundImportAllVariationsMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string SubLevelMenuName { get { return "SoundWave Tools"; } }
        public override string MenuItemName
        {
            get { return "VO-safe: Import WAV into ALL RuntimeVariations..."; }
        }
        public override ImageSource Icon { get { return SoundImport.ImportIcon; } }
        public override RelayCommand MenuItemClicked
        {
            get
            {
                return new RelayCommand(
                    delegate(object o) { SoundImport.ImportAllVariations(); });
            }
        }
    }

    public class SoundImportAllVariationsContextMenu
        : DataExplorerContextMenuExtension
    {
        public override string ContextItemName
        {
            get { return "SoundWave VO-safe: Import WAV into ALL variations..."; }
        }
        public override ImageSource Icon { get { return SoundImport.ImportIcon; } }
        public override RelayCommand ContextItemClicked
        {
            get
            {
                return new RelayCommand(
                    delegate(object o) { SoundImport.ImportAllVariations(); });
            }
        }
    }

    public class SoundImportEaLayer3VoMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string SubLevelMenuName { get { return "SoundWave Tools"; } }
        public override string MenuItemName
        {
            get { return "VO: Import WAV/MP3 as EALayer3..."; }
        }
        public override ImageSource Icon { get { return SoundImport.ImportIcon; } }
        public override RelayCommand MenuItemClicked
        {
            get
            {
                return new RelayCommand(
                    delegate(object o) { SoundImport.ImportSelectedEaLayer3Vo(); });
            }
        }
    }

    public class SoundImportEaLayer3VoContextMenu
        : DataExplorerContextMenuExtension
    {
        public override string ContextItemName
        {
            get { return "SoundWave VO: Import WAV/MP3 as EALayer3..."; }
        }
        public override ImageSource Icon { get { return SoundImport.ImportIcon; } }
        public override RelayCommand ContextItemClicked
        {
            get
            {
                return new RelayCommand(
                    delegate(object o) { SoundImport.ImportSelectedEaLayer3Vo(); });
            }
        }
    }

}
