#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using System.Threading.Tasks;

namespace Xilium.CefGlue.Common.AudioTranscoding
{
    /// <summary>
    /// Windows OS-native audio transcoding backend powered by Windows Media Foundation
    /// (<c>mfplat.dll</c> + <c>mfreadwrite.dll</c> <c>IMFSourceReader</c>).
    /// Decodes ADTS AAC segments from <see cref="HlsAudioStreamReader"/> into lossless 16-bit PCM
    /// preserving the source's native sample rate and channel count, and streams them as
    /// <c>audio/wav</c> with zero external NuGet dependencies.
    /// Gracefully reports <see cref="IsAvailable"/> = <c>false</c> on non-Windows OSes or Windows N without Media Feature Pack.
    /// </summary>
    internal sealed class WindowsMediaFoundationBackend : IAudioTranscodeBackend
    {
        public const string BackendId = "windows-mf";

        private const int FallbackSampleRate = 48000;
        private const short FallbackChannels = 2;
        private const short TargetBitsPerSample = 16;

        private readonly HlsAudioStreamReader _hlsReader;
        private readonly object _probeLock = new();
        private bool _probed;
        private bool _available;

        public WindowsMediaFoundationBackend(HlsAudioStreamReader? hlsReader = null)
        {
            _hlsReader = hlsReader ?? new HlsAudioStreamReader();
        }

        public string Id => BackendId;

        public AudioBackendPlatform Platform => AudioBackendPlatform.Windows;

        public string OutputContentType => "audio/wav";

        public bool IsAvailable()
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            lock (_probeLock)
            {
                if (_probed)
                {
                    return _available;
                }

                _probed = true;
                _available = ProbeMediaFoundationAacDecoder();
                return _available;
            }
        }

        public bool CanHandle(AudioTranscodeRequest request) => AudioTranscodeProcessHelper.CanHandleHttpAudio(request);

        public async Task StreamAsync(
            AudioTranscodeRequest request,
            Stream output,
            CancellationToken cancellationToken)
        {
            if (!IsAvailable())
            {
                throw new InvalidOperationException("Windows Media Foundation AAC decoder is not available on this machine.");
            }

            var headerWritten = false;
            var lockedSampleRate = 0;
            short lockedChannels = 0;
            await _hlsReader.StreamAudioBytesAsync(
                request,
                async (segmentBytes, ct) =>
                {
                    var decoded = DecodeAdtsSegmentToPcm(
                        segmentBytes.ToArray(),
                        lockedSampleRate > 0 ? lockedSampleRate : null,
                        lockedChannels > 0 ? lockedChannels : null);
                    if (decoded.PcmBytes.Length == 0)
                    {
                        return;
                    }

                    if (!headerWritten)
                    {
                        lockedSampleRate = decoded.SampleRate;
                        lockedChannels = decoded.Channels;
                        var wavHeader = BuildStreamingWavHeader(lockedSampleRate, lockedChannels, TargetBitsPerSample);
                        await output.WriteAsync(wavHeader, ct).ConfigureAwait(false);
                        headerWritten = true;
                    }

                    await output.WriteAsync(decoded.PcmBytes, ct).ConfigureAwait(false);
                    await output.FlushAsync(ct).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Builds a standard 44-byte RIFF/WAVE header configured for unbounded live PCM streaming.
        /// </summary>
        internal static byte[] BuildStreamingWavHeader(int sampleRate, short channels, short bitsPerSample)
        {
            var header = new byte[44];
            var blockAlign = (short)(channels * (bitsPerSample / 8));
            var byteRate = sampleRate * blockAlign;

            // "RIFF" + streaming unknown size (0xFFFFFFFF) + "WAVE"
            header[0] = (byte)'R';
            header[1] = (byte)'I';
            header[2] = (byte)'F';
            header[3] = (byte)'F';
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), 0xFFFFFFFFu);
            header[8] = (byte)'W';
            header[9] = (byte)'A';
            header[10] = (byte)'V';
            header[11] = (byte)'E';

            // "fmt " subchunk (16 bytes, PCM = 1)
            header[12] = (byte)'f';
            header[13] = (byte)'m';
            header[14] = (byte)'t';
            header[15] = (byte)' ';
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), 16u);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(20, 2), 1); // PCM
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(22, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28, 4), (uint)byteRate);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(32, 2), (ushort)blockAlign);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(34, 2), (ushort)bitsPerSample);

            // "data" subchunk + streaming unknown size (0xFFFFFFFF)
            header[36] = (byte)'d';
            header[37] = (byte)'a';
            header[38] = (byte)'t';
            header[39] = (byte)'a';
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40, 4), 0xFFFFFFFFu);

            return header;
        }

        private static bool ProbeMediaFoundationAacDecoder()
        {
            var mfStarted = false;
            try
            {
                var hr = NativeMethods.MFStartup(NativeMethods.MF_VERSION, NativeMethods.MFSTARTUP_NOSOCKET);
                if (hr < 0)
                {
                    return false;
                }
                mfStarted = true;

                var inputType = new NativeMethods.MFT_REGISTER_TYPE_INFO
                {
                    guidMajorType = NativeMethods.MFMediaType_Audio,
                    guidSubtype = NativeMethods.MFAudioFormat_AAC
                };

                hr = NativeMethods.MFTEnumEx(
                    NativeMethods.MFT_CATEGORY_AUDIO_DECODER,
                    NativeMethods.MFT_ENUM_FLAG_SYNCMFT | NativeMethods.MFT_ENUM_FLAG_LOCALMFT | NativeMethods.MFT_ENUM_FLAG_SORTANDFILTER,
                    ref inputType,
                    IntPtr.Zero,
                    out var activatesPtr,
                    out var count);

                if (hr < 0 || count == 0 || activatesPtr == IntPtr.Zero)
                {
                    return false;
                }

                try
                {
                    for (var i = 0; i < count; i++)
                    {
                        var itemPtr = Marshal.ReadIntPtr(activatesPtr, i * IntPtr.Size);
                        if (itemPtr != IntPtr.Zero)
                        {
                            Marshal.Release(itemPtr);
                        }
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(activatesPtr);
                }

                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (mfStarted)
                {
                    try { NativeMethods.MFShutdown(); } catch { }
                }
            }
        }

        private readonly record struct DecodedPcmSegment(byte[] PcmBytes, int SampleRate, short Channels);

        private static DecodedPcmSegment DecodeAdtsSegmentToPcm(
            byte[] adtsBytes,
            int? fixedSampleRate,
            short? fixedChannels)
        {
            var empty = new DecodedPcmSegment(Array.Empty<byte>(), fixedSampleRate ?? FallbackSampleRate, fixedChannels ?? FallbackChannels);
            if (adtsBytes == null || adtsBytes.Length == 0 || !OperatingSystem.IsWindows())
            {
                return empty;
            }

            var mfStarted = false;
            var hGlobal = IntPtr.Zero;
            IStream? comStream = null;
            NativeMethods.IMFByteStream? mfByteStream = null;
            NativeMethods.IMFSourceReader? reader = null;
            NativeMethods.IMFMediaType? nativeType = null;
            NativeMethods.IMFMediaType? pcmType = null;
            NativeMethods.IMFMediaType? actualType = null;

            try
            {
                var hr = NativeMethods.MFStartup(NativeMethods.MF_VERSION, NativeMethods.MFSTARTUP_NOSOCKET);
                if (hr < 0)
                {
                    return empty;
                }
                mfStarted = true;

                hGlobal = Marshal.AllocHGlobal(adtsBytes.Length);
                Marshal.Copy(adtsBytes, 0, hGlobal, adtsBytes.Length);

                hr = NativeMethods.CreateStreamOnHGlobal(hGlobal, true, out comStream);
                if (hr < 0 || comStream == null)
                {
                    Marshal.FreeHGlobal(hGlobal);
                    hGlobal = IntPtr.Zero;
                    return empty;
                }
                // Ownership of hGlobal transferred to comStream (fDeleteOnRelease = true).
                hGlobal = IntPtr.Zero;

                hr = NativeMethods.MFCreateMFByteStreamOnStream(comStream, out mfByteStream);
                if (hr < 0 || mfByteStream == null)
                {
                    return empty;
                }

                // Inform Media Foundation's byte-stream handler resolver that the in-memory buffer is ADTS AAC.
                if (mfByteStream is NativeMethods.IMFAttributes byteStreamAttributes)
                {
                    byteStreamAttributes.SetString(NativeMethods.MF_BYTESTREAM_CONTENT_TYPE, "audio/aac");
                }

                hr = NativeMethods.MFCreateSourceReaderFromByteStream(mfByteStream, IntPtr.Zero, out reader);
                if (hr < 0 || reader == null)
                {
                    return empty;
                }

                // Preserve native sample rate and channel count on the first segment, and keep subsequent
                // segments consistent with the already-emitted WAV header.
                var sampleRate = fixedSampleRate ?? FallbackSampleRate;
                var channels = fixedChannels ?? FallbackChannels;
                if (!fixedSampleRate.HasValue || !fixedChannels.HasValue)
                {
                    if (reader.GetNativeMediaType(NativeMethods.MF_SOURCE_READER_FIRST_AUDIO_STREAM, 0, out nativeType) >= 0 &&
                        nativeType != null)
                    {
                        if (!fixedSampleRate.HasValue &&
                            nativeType.GetUINT32(NativeMethods.MF_MT_AUDIO_SAMPLES_PER_SECOND, out var nativeRate) >= 0 &&
                            nativeRate > 0)
                        {
                            sampleRate = (int)nativeRate;
                        }

                        if (!fixedChannels.HasValue &&
                            nativeType.GetUINT32(NativeMethods.MF_MT_AUDIO_NUM_CHANNELS, out var nativeCh) >= 0 &&
                            nativeCh is >= 1 and <= 8)
                        {
                            channels = (short)nativeCh;
                        }
                    }
                }

                hr = NativeMethods.MFCreateMediaType(out pcmType);
                if (hr < 0 || pcmType == null)
                {
                    return empty;
                }

                pcmType.SetGUID(NativeMethods.MF_MT_MAJOR_TYPE, NativeMethods.MFMediaType_Audio);
                pcmType.SetGUID(NativeMethods.MF_MT_SUBTYPE, NativeMethods.MFAudioFormat_PCM);
                pcmType.SetUINT32(NativeMethods.MF_MT_AUDIO_NUM_CHANNELS, (uint)channels);
                pcmType.SetUINT32(NativeMethods.MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)sampleRate);
                pcmType.SetUINT32(NativeMethods.MF_MT_AUDIO_BITS_PER_SAMPLE, (uint)TargetBitsPerSample);
                pcmType.SetUINT32(NativeMethods.MF_MT_AUDIO_BLOCK_ALIGNMENT, (uint)(channels * (TargetBitsPerSample / 8)));
                pcmType.SetUINT32(NativeMethods.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (uint)(sampleRate * channels * (TargetBitsPerSample / 8)));

                hr = reader.SetCurrentMediaType(NativeMethods.MF_SOURCE_READER_FIRST_AUDIO_STREAM, IntPtr.Zero, pcmType);
                if (hr < 0)
                {
                    return empty;
                }

                // Read back the negotiated current media type in case HE-AAC SBR doubled the native rate.
                if (!fixedSampleRate.HasValue &&
                    reader.GetCurrentMediaType(NativeMethods.MF_SOURCE_READER_FIRST_AUDIO_STREAM, out actualType) >= 0 &&
                    actualType != null)
                {
                    if (actualType.GetUINT32(NativeMethods.MF_MT_AUDIO_SAMPLES_PER_SECOND, out var actualRate) >= 0 && actualRate > 0)
                    {
                        sampleRate = (int)actualRate;
                    }
                    if (actualType.GetUINT32(NativeMethods.MF_MT_AUDIO_NUM_CHANNELS, out var actualCh) >= 0 && actualCh is >= 1 and <= 8)
                    {
                        channels = (short)actualCh;
                    }
                }

                using var pcmOutput = new MemoryStream(adtsBytes.Length * 4);
                while (true)
                {
                    hr = reader.ReadSample(
                        NativeMethods.MF_SOURCE_READER_FIRST_AUDIO_STREAM,
                        0,
                        out _,
                        out var flags,
                        out _,
                        out var sample);

                    if (hr < 0)
                    {
                        break;
                    }

                    if (sample != null)
                    {
                        NativeMethods.IMFMediaBuffer? mediaBuffer = null;
                        try
                        {
                            if (sample.ConvertToContiguousBuffer(out mediaBuffer) >= 0 && mediaBuffer != null)
                            {
                                if (mediaBuffer.Lock(out var dataPtr, out _, out var currentLength) >= 0 && currentLength > 0)
                                {
                                    try
                                    {
                                        var chunk = new byte[currentLength];
                                        Marshal.Copy(dataPtr, chunk, 0, (int)currentLength);
                                        pcmOutput.Write(chunk, 0, chunk.Length);
                                    }
                                    finally
                                    {
                                        mediaBuffer.Unlock();
                                    }
                                }
                            }
                        }
                        finally
                        {
                            if (mediaBuffer != null)
                            {
                                Marshal.ReleaseComObject(mediaBuffer);
                            }
                            Marshal.ReleaseComObject(sample);
                        }
                    }

                    if ((flags & NativeMethods.MF_SOURCE_READERF_ENDOFSTREAM) != 0)
                    {
                        break;
                    }
                }

                return new DecodedPcmSegment(pcmOutput.ToArray(), sampleRate, channels);
            }
            catch
            {
                return empty;
            }
            finally
            {
                if (actualType != null) Marshal.ReleaseComObject(actualType);
                if (pcmType != null) Marshal.ReleaseComObject(pcmType);
                if (nativeType != null) Marshal.ReleaseComObject(nativeType);
                if (reader != null) Marshal.ReleaseComObject(reader);
                if (mfByteStream != null) Marshal.ReleaseComObject(mfByteStream);
                if (comStream != null) Marshal.ReleaseComObject(comStream);
                if (hGlobal != IntPtr.Zero) Marshal.FreeHGlobal(hGlobal);
                if (mfStarted)
                {
                    try { NativeMethods.MFShutdown(); } catch { }
                }
            }
        }

        private static class NativeMethods
        {
            public const uint MF_VERSION = 0x00020070;
            public const uint MFSTARTUP_NOSOCKET = 0x1;
            public const uint MF_SOURCE_READER_FIRST_AUDIO_STREAM = 0xFFFFFFFD;
            public const uint MF_SOURCE_READERF_ENDOFSTREAM = 0x00000002;
            public const uint MFT_ENUM_FLAG_SYNCMFT = 0x00000001;
            public const uint MFT_ENUM_FLAG_LOCALMFT = 0x00000008;
            public const uint MFT_ENUM_FLAG_SORTANDFILTER = 0x00000040;

            public static readonly Guid MFT_CATEGORY_AUDIO_DECODER = new("9ea73fb4-ef7a-4559-8d5d-719d8f0426c7");
            public static readonly Guid MFMediaType_Audio = new("73647561-0000-0010-8000-00AA00389B71");
            public static readonly Guid MFAudioFormat_AAC = new("00001610-0000-0010-8000-00AA00389B71");
            public static readonly Guid MFAudioFormat_PCM = new("00000001-0000-0010-8000-00AA00389B71");

            public static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
            public static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
            public static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
            public static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
            public static readonly Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
            public static readonly Guid MF_MT_AUDIO_BLOCK_ALIGNMENT = new("322de230-9eeb-43bd-ab7a-ff412251541d");
            public static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
            public static readonly Guid MF_BYTESTREAM_CONTENT_TYPE = new("fc358289-3cb6-460c-a424-b6681260375a");

            [StructLayout(LayoutKind.Sequential)]
            public struct MFT_REGISTER_TYPE_INFO
            {
                public Guid guidMajorType;
                public Guid guidSubtype;
            }

            [DllImport("mfplat.dll", ExactSpelling = true)]
            public static extern int MFStartup(uint version, uint dwFlags);

            [DllImport("mfplat.dll", ExactSpelling = true)]
            public static extern int MFShutdown();

            [DllImport("mfplat.dll", ExactSpelling = true)]
            public static extern int MFCreateMediaType(out IMFMediaType ppMFType);

            [DllImport("mfplat.dll", ExactSpelling = true)]
            public static extern int MFCreateMFByteStreamOnStream(IStream pStream, out IMFByteStream ppByteStream);

            [DllImport("mfplat.dll", ExactSpelling = true)]
            public static extern int MFTEnumEx(
                Guid guidCategory,
                uint flags,
                ref MFT_REGISTER_TYPE_INFO pInputType,
                IntPtr pOutputType,
                out IntPtr pppMFTActivate,
                out uint pnumMFTActivate);

            [DllImport("mfreadwrite.dll", ExactSpelling = true)]
            public static extern int MFCreateSourceReaderFromByteStream(
                IMFByteStream pByteStream,
                IntPtr pAttributes,
                out IMFSourceReader ppSourceReader);

            [DllImport("ole32.dll", ExactSpelling = true)]
            public static extern int CreateStreamOnHGlobal(IntPtr hGlobal, bool fDeleteOnRelease, out IStream ppstm);

            [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
            public interface IMFAttributes
            {
                [PreserveSig] int GetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pValue);
                [PreserveSig] int GetItemType([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out int pType);
                [PreserveSig] int CompareItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
                [PreserveSig] int Compare(IntPtr pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
                [PreserveSig] int GetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint punValue);
                [PreserveSig] int GetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out ulong punValue);
                [PreserveSig] int GetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out double pfValue);
                [PreserveSig] int GetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out Guid pguidValue);
                [PreserveSig] int GetStringLength([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcchLength);
                [PreserveSig] int GetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
                [PreserveSig] int GetAllocatedString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
                [PreserveSig] int GetBlobSize([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcbBlobSize);
                [PreserveSig] int GetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
                [PreserveSig] int GetAllocatedBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
                [PreserveSig] int GetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv);
                [PreserveSig] int SetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value);
                [PreserveSig] int DeleteItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey);
                [PreserveSig] int DeleteAllItems();
                [PreserveSig] int SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, uint unValue);
                [PreserveSig] int SetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, ulong unValue);
                [PreserveSig] int SetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, double fValue);
                [PreserveSig] int SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidValue);
                [PreserveSig] int SetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            }

            [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("ad4c1b00-4bf7-422f-9175-756693d9130d")]
            public interface IMFByteStream
            {
            }

            [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555")]
            public interface IMFMediaType
            {
                // IMFAttributes vtable slots (0..29) before IMFMediaType methods
                [PreserveSig] int GetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pValue);
                [PreserveSig] int GetItemType([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out int pType);
                [PreserveSig] int CompareItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
                [PreserveSig] int Compare(IntPtr pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
                [PreserveSig] int GetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint punValue);
                [PreserveSig] int GetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out ulong punValue);
                [PreserveSig] int GetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out double pfValue);
                [PreserveSig] int GetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out Guid pguidValue);
                [PreserveSig] int GetStringLength([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcchLength);
                [PreserveSig] int GetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
                [PreserveSig] int GetAllocatedString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
                [PreserveSig] int GetBlobSize([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcbBlobSize);
                [PreserveSig] int GetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
                [PreserveSig] int GetAllocatedBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
                [PreserveSig] int GetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv);
                [PreserveSig] int SetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value);
                [PreserveSig] int DeleteItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey);
                [PreserveSig] int DeleteAllItems();
                [PreserveSig] int SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, uint unValue);
                [PreserveSig] int SetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, ulong unValue);
                [PreserveSig] int SetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, double fValue);
                [PreserveSig] int SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidValue);
            }

            [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("045fa593-8799-42b8-bc8d-8968c6453507")]
            public interface IMFMediaBuffer
            {
                [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
                [PreserveSig] int Unlock();
                [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
                [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
                [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
            }

            [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
            public interface IMFSample
            {
                // IMFAttributes (30 methods)
                [PreserveSig] int GetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pValue);
                [PreserveSig] int GetItemType([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out int pType);
                [PreserveSig] int CompareItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
                [PreserveSig] int Compare(IntPtr pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
                [PreserveSig] int GetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint punValue);
                [PreserveSig] int GetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out ulong punValue);
                [PreserveSig] int GetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out double pfValue);
                [PreserveSig] int GetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out Guid pguidValue);
                [PreserveSig] int GetStringLength([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcchLength);
                [PreserveSig] int GetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
                [PreserveSig] int GetAllocatedString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
                [PreserveSig] int GetBlobSize([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcbBlobSize);
                [PreserveSig] int GetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
                [PreserveSig] int GetAllocatedBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
                [PreserveSig] int GetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv);
                [PreserveSig] int SetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value);
                [PreserveSig] int DeleteItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey);
                [PreserveSig] int DeleteAllItems();
                [PreserveSig] int SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, uint unValue);
                [PreserveSig] int SetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, ulong unValue);
                [PreserveSig] int SetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, double fValue);
                [PreserveSig] int SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidValue);
                [PreserveSig] int SetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
                [PreserveSig] int SetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pBuf, uint cbBufSize);
                [PreserveSig] int SetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
                [PreserveSig] int LockStore();
                [PreserveSig] int UnlockStore();
                [PreserveSig] int GetCount(out uint pcItems);
                [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
                [PreserveSig] int CopyAllItems(IntPtr pDest);

                // IMFSample methods
                [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
                [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
                [PreserveSig] int GetSampleTime(out long phnsSampleTime);
                [PreserveSig] int SetSampleTime(long hnsSampleTime);
                [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
                [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
                [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
                [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
                [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
            }

            [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993")]
            public interface IMFSourceReader
            {
                [PreserveSig] int GetStreamSelection(uint dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] out bool pfSelected);
                [PreserveSig] int SetStreamSelection(uint dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] bool fSelected);
                [PreserveSig] int GetNativeMediaType(uint dwStreamIndex, uint dwMediaTypeIndex, out IMFMediaType ppMediaType);
                [PreserveSig] int GetCurrentMediaType(uint dwStreamIndex, out IMFMediaType ppMediaType);
                [PreserveSig] int SetCurrentMediaType(uint dwStreamIndex, IntPtr pdwReserved, IMFMediaType pMediaType);
                [PreserveSig] int SetCurrentPosition([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidTimeFormat, IntPtr varPosition);
                [PreserveSig] int ReadSample(
                    uint dwStreamIndex,
                    uint dwControlFlags,
                    out uint pdwActualStreamIndex,
                    out uint pdwStreamFlags,
                    out long pllTimestamp,
                    out IMFSample? ppSample);
            }
        }
    }
}
