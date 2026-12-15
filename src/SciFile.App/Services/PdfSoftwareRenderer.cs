using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using WinRT;

namespace SciFile.App.Services;

/// <summary>Renders a Windows PDF page on a D3D11 WARP surface and copies the pixels into a frozen WPF bitmap.</summary>
internal static class PdfSoftwareRenderer
{
    private const int DriverTypeWarp = 5;
    private const uint BgraSupport = 0x20;
    private const uint SdkVersion = 7;
    private const int Bgra8Unorm = 87;
    private const uint BindRenderTarget = 0x20;
    private const int UsageStaging = 3;
    private const uint CpuAccessRead = 0x20000;
    private const int MapRead = 1;
    private const int MaxDimension = 4096;
    private const int CreateTexture2DSlot = 5;
    private const int RenderPageToSurfaceSlot = 3;
    private const int CopyResourceSlot = 47;
    private const int MapSlot = 14;
    private const int UnmapSlot = 15;

    private static readonly Guid DxgiDeviceId = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid DxgiSurfaceId = new("cafcb56c-6ac3-4889-bf47-9e23bbd260ec");
    private static readonly SemaphoreSlim RenderSlot = new(1, 1);

    public static async Task<BitmapSource> RenderAsync(PdfPage page, int maximumWidth, CancellationToken cancellationToken)
    {
        await RenderSlot.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return Render(page, maximumWidth, cancellationToken); }
        finally { RenderSlot.Release(); }
    }

    private static BitmapSource Render(PdfPage page, int maximumWidth, CancellationToken cancellationToken)
    {
        var size = page.Size;
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0)
            throw new InvalidOperationException("PDF 页面大小无效。");

        double scale = Math.Min(Math.Clamp(maximumWidth, 1, MaxDimension) / size.Width, MaxDimension / size.Height);
        int width = Math.Clamp((int)Math.Round(size.Width * scale), 1, MaxDimension);
        int height = Math.Clamp((int)Math.Round(size.Height * scale), 1, MaxDimension);
        var texture = new TextureDescription
        {
            Width = width, Height = height, MipLevels = 1, ArraySize = 1, Format = Bgra8Unorm,
            SampleCount = 1, BindFlags = BindRenderTarget,
        };
        nint device = 0, context = 0, dxgiDevice = 0, renderer = 0, target = 0, surface = 0, staging = 0, pageAbi = 0;

        try
        {
            // WPF's SoftwareOnly setting does not control the device used by Windows.Data.Pdf.
            Check(D3D11CreateDevice(0, DriverTypeWarp, 0, BgraSupport, 0, 0, SdkVersion, out device, out _, out context));
            Check(Marshal.QueryInterface(device, DxgiDeviceId, out dxgiDevice));
            Check(PdfCreateRenderer(dxgiDevice, out renderer));
            var createTexture = Method<CreateTexture2D>(device, CreateTexture2DSlot);
            Check(createTexture(device, in texture, 0, out target));
            Check(Marshal.QueryInterface(target, DxgiSurfaceId, out surface));

            pageAbi = MarshalInspectable<PdfPage>.FromManaged(page);
            var parameters = new RenderParameters { Width = width, Height = height, Red = 1, Green = 1, Blue = 1, Alpha = 1 };
            cancellationToken.ThrowIfCancellationRequested();
            Check(Method<RenderPageToSurface>(renderer, RenderPageToSurfaceSlot)(renderer, pageAbi, surface, default, in parameters));
            cancellationToken.ThrowIfCancellationRequested();

            texture.Usage = UsageStaging;
            texture.BindFlags = 0;
            texture.CpuAccessFlags = CpuAccessRead;
            Check(createTexture(device, in texture, 0, out staging));
            Method<CopyResource>(context, CopyResourceSlot)(context, staging, target);
            int stride = checked(width * 4);
            byte[] pixels = new byte[checked(stride * height)];
            var unmap = Method<UnmapResource>(context, UnmapSlot);
            Check(Method<MapResource>(context, MapSlot)(context, staging, 0, MapRead, 0, out MappedResource mapped));
            try
            {
                for (int y = 0; y < height; y++)
                    Marshal.Copy(mapped.Data + y * mapped.RowPitch, pixels, y * stride, stride);
            }
            finally { unmap(context, staging, 0); }

            cancellationToken.ThrowIfCancellationRequested();
            BitmapSource bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, stride);
            bitmap.Freeze();
            return bitmap;
        }
        finally
        {
            Release(pageAbi, staging, surface, target, renderer, dxgiDevice, context, device);
        }
    }

    private static void Check(int hresult) => Marshal.ThrowExceptionForHR(hresult);

    private static void Release(params nint[] references)
    {
        foreach (nint reference in references)
            if (reference != 0) Marshal.Release(reference);
    }

    // Slot numbers are zero-based indices in the corresponding Windows SDK COM vtables.
    private static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(nint adapter, int driverType, nint software, uint flags,
        nint featureLevels, uint featureLevelCount, uint sdkVersion, out nint device, out int featureLevel, out nint context);

    [DllImport("Windows.Data.Pdf.dll", ExactSpelling = true)]
    private static extern int PdfCreateRenderer(nint dxgiDevice, out nint renderer);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateTexture2D(nint device, in TextureDescription description, nint initialData, out nint texture);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RenderPageToSurface(nint renderer, nint page, nint surface, NativePoint offset, in RenderParameters parameters);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CopyResource(nint context, nint destination, nint source);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int MapResource(nint context, nint resource, uint subresource, int mapType, uint flags, out MappedResource mapped);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void UnmapResource(nint context, nint resource, uint subresource);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TextureDescription
    {
        public int Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage;
        public uint BindFlags, CpuAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RenderParameters
    {
        public float Left, Top, Right, Bottom;
        public int Width, Height;
        public float Red, Green, Blue, Alpha;
        public byte IgnoreHighContrast;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MappedResource
    {
        public nint Data;
        public int RowPitch, DepthPitch;
    }
}
