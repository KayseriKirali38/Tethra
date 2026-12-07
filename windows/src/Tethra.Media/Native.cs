using System.Runtime.InteropServices;

namespace Tethra.Media;

/// <summary>Raw GUIDs and COM helpers. Kept explicit instead of relying on wrapper naming.</summary>
internal static unsafe class Native
{
    // Media types
    public static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    public static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
    public static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");

    // Attributes
    public static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    public static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    public static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    public static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    public static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    public static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    public static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    public static readonly Guid MF_MT_MPEG2_PROFILE = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    public static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    public static readonly Guid MF_LOW_LATENCY = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid MF_SA_D3D11_AWARE = new("206b4fc8-fcf9-4c51-afe3-9764369e33a0");
    public static readonly Guid MFSampleExtension_CleanPoint = new("9cdf01d8-a0f0-43ba-b077-eaa06cbd728a");

    // Codec API properties
    public static readonly Guid CODECAPI_AVEncMPVGOPSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    public static readonly Guid CODECAPI_AVEncVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
    public static readonly Guid CODECAPI_AVEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid CODECAPI_AVEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    public static readonly Guid CODECAPI_AVEncMPVDefaultBPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    public static readonly Guid CODECAPI_AVLowLatencyMode = MF_LOW_LATENCY;

    // Transforms
    public static readonly Guid CLSID_MSH264DecoderMFT = new("62CE7E72-4C71-4d20-B15D-452831A87D9D");
    public static readonly Guid CLSID_MSH264EncoderMFT = new("6ca50344-051a-4ded-9779-a43305165e35");

    public static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    public static readonly Guid IID_IMFTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    public static readonly Guid IID_ICodecAPI = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    public static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    // HRESULTs
    public const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B5);
    public const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    public const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);

    public const int MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x100;
    public const int MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES = 0x200;

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid clsid, IntPtr outer, uint ctx, in Guid iid, out IntPtr obj);

    /// <summary>Creates an in-proc COM object and returns an owned pointer to the requested interface.</summary>
    public static IntPtr CreateInstance(Guid clsid, Guid iid)
    {
        const uint CLSCTX_INPROC_SERVER = 1;
        Marshal.ThrowExceptionForHR(CoCreateInstance(clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, iid, out var p));
        return p;
    }

    // VARIANT layout on x64/ARM64: vt (2) + 3 reserved WORDs + 16-byte union = 24 bytes.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Variant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public ulong U64;
        [FieldOffset(8)] public uint U32;
        [FieldOffset(8)] public short Bool;
    }

    private const ushort VT_BOOL = 11, VT_UI4 = 19, VT_UI8 = 21;

    /// <summary>ICodecAPI::SetValue on a transform. Returns the HRESULT (failure is not fatal for optional knobs).</summary>
    public static int CodecApiSet(IntPtr unknown, Guid property, uint value) =>
        CodecApiSetVariant(unknown, property, new Variant { Vt = VT_UI4, U32 = value });

    public static int CodecApiSet(IntPtr unknown, Guid property, bool value) =>
        CodecApiSetVariant(unknown, property, new Variant { Vt = VT_BOOL, Bool = value ? (short)-1 : (short)0 });

    public static int CodecApiSet(IntPtr unknown, Guid property, ulong value) =>
        CodecApiSetVariant(unknown, property, new Variant { Vt = VT_UI8, U64 = value });

    private static int CodecApiSetVariant(IntPtr unknown, Guid property, Variant v)
    {
        var iid = IID_ICodecAPI;
        var hr = Marshal.QueryInterface(unknown, in iid, out var codecApi);
        if (hr < 0) return hr;
        try
        {
            // ICodecAPI vtable: IUnknown(0..2), IsSupported 3, IsModifiable 4, GetParameterRange 5,
            // GetParameterValues 6, GetDefaultValue 7, GetValue 8, SetValue 9.
            var vtbl = *(IntPtr**)codecApi;
            var setValue = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, Variant*, int>)vtbl[9];
            return setValue(codecApi, &property, &v);
        }
        finally
        {
            Marshal.Release(codecApi);
        }
    }

    /// <summary>Splits an Annex B buffer into NAL units (start codes removed).</summary>
    public static IEnumerable<(int Offset, int Length, int Type)> EnumerateNals(byte[] data)
    {
        int i = 0, n = data.Length, start = -1;
        while (i + 3 <= n)
        {
            var sc = data[i] == 0 && data[i + 1] == 0 && (data[i + 2] == 1 || (i + 4 <= n && data[i + 2] == 0 && data[i + 3] == 1));
            if (sc)
            {
                var scLen = data[i + 2] == 1 ? 3 : 4;
                if (start >= 0) yield return (start, TrimEnd(data, start, i) - start, data[start] & 0x1F);
                i += scLen;
                start = i;
            }
            else i++;
        }
        if (start >= 0 && start < n) yield return (start, n - start, data[start] & 0x1F);
    }

    private static int TrimEnd(byte[] d, int start, int end)
    {
        while (end > start && d[end - 1] == 0) end--; // trailing zero bytes belong to the next start code
        return end;
    }
}
