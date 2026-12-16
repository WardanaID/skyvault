using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinRT;

namespace SkyVault.App.Services;

public sealed partial class HoverPreviewService
{
    private sealed unsafe class D3D11OffscreenSurface : IDisposable
    {
        private static readonly Guid IID_IDXGISurface = new("cafcb56c-6ac3-4889-bf47-9e23bbd260ec");

        private readonly int _width;
        private readonly int _height;
        private IntPtr _device;
        private IntPtr _context;
        private IntPtr _gpuTex;
        private IntPtr _stagingTex;
        public IDirect3DSurface WinRtSurface { get; }

        private D3D11OffscreenSurface(
            int width,
            int height,
            IntPtr device,
            IntPtr context,
            IntPtr gpuTex,
            IntPtr stagingTex,
            IDirect3DSurface winRtSurface)
        {
            _width = width;
            _height = height;
            _device = device;
            _context = context;
            _gpuTex = gpuTex;
            _stagingTex = stagingTex;
            WinRtSurface = winRtSurface;
        }

        public static D3D11OffscreenSurface? TryCreate(int width, int height)
        {
            IntPtr device = IntPtr.Zero, context = IntPtr.Zero, gpuTex = IntPtr.Zero, stagingTex = IntPtr.Zero, dxgiSurf = IntPtr.Zero, inspectable = IntPtr.Zero;
            try
            {
                int hr = D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0x20u, IntPtr.Zero, 0, 7, out device, out _, out context);
                if (hr < 0)
                {
                    hr = D3D11CreateDevice(IntPtr.Zero, 5, IntPtr.Zero, 0x20u, IntPtr.Zero, 0, 7, out device, out _, out context);
                }
                if (hr < 0 || device == IntPtr.Zero) return null;

                var gpuDesc = new D3D11_TEXTURE2D_DESC
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = 87, // DXGI_FORMAT_B8G8R8A8_UNORM
                    SampleDescCount = 1,
                    SampleDescQuality = 0,
                    Usage = 0,
                    BindFlags = 0x08u | 0x20u,
                    CPUAccessFlags = 0,
                    MiscFlags = 0
                };

                var stagingDesc = gpuDesc;
                stagingDesc.Usage = 3;
                stagingDesc.BindFlags = 0;
                stagingDesc.CPUAccessFlags = 0x20000u;

                var devVtbl = *(IntPtr**)device;
                var createTex2D = (delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, IntPtr, IntPtr*, int>)devVtbl[5];

                if (createTex2D(device, &gpuDesc, IntPtr.Zero, &gpuTex) < 0) return null;
                if (createTex2D(device, &stagingDesc, IntPtr.Zero, &stagingTex) < 0) return null;

                Guid iidSurf = IID_IDXGISurface;
                if (Marshal.QueryInterface(gpuTex, in iidSurf, out dxgiSurf) < 0) return null;

                if (CreateDirect3D11SurfaceFromDXGISurface(dxgiSurf, out inspectable) < 0 || inspectable == IntPtr.Zero)
                {
                    return null;
                }

                var winRtSurf = MarshalInterface<IDirect3DSurface>.FromAbi(inspectable);
                Marshal.Release(inspectable);
                inspectable = IntPtr.Zero;
                Marshal.Release(dxgiSurf);
                dxgiSurf = IntPtr.Zero;

                return new D3D11OffscreenSurface(width, height, device, context, gpuTex, stagingTex, winRtSurf);
            }
            catch
            {
                if (inspectable != IntPtr.Zero) Marshal.Release(inspectable);
                if (dxgiSurf != IntPtr.Zero) Marshal.Release(dxgiSurf);
                if (stagingTex != IntPtr.Zero) Marshal.Release(stagingTex);
                if (gpuTex != IntPtr.Zero) Marshal.Release(gpuTex);
                if (context != IntPtr.Zero) Marshal.Release(context);
                if (device != IntPtr.Zero) Marshal.Release(device);
                return null;
            }
        }

        public SoftwareBitmap? ReadBackToSoftwareBitmap()
        {
            if (_context == IntPtr.Zero || _gpuTex == IntPtr.Zero || _stagingTex == IntPtr.Zero) return null;

            var ctxVtbl = *(IntPtr**)_context;
            var copyResource = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)ctxVtbl[47];
            var map = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)ctxVtbl[14];
            var unmap = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)ctxVtbl[15];

            copyResource(_context, _stagingTex, _gpuTex);

            D3D11_MAPPED_SUBRESOURCE mapped = default;
            if (map(_context, _stagingTex, 0, 1, 0, &mapped) < 0 || mapped.pData == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                int rowBytes = _width * 4;
                byte[] pixels = new byte[rowBytes * _height];
                byte* srcBase = (byte*)mapped.pData;

                for (int y = 0; y < _height; y++)
                {
                    Marshal.Copy((IntPtr)(srcBase + (y * mapped.RowPitch)), pixels, y * rowBytes, rowBytes);
                }

                return SoftwareBitmap.CreateCopyFromBuffer(
                    pixels.AsBuffer(),
                    BitmapPixelFormat.Bgra8,
                    _width,
                    _height,
                    BitmapAlphaMode.Ignore);
            }
            finally
            {
                unmap(_context, _stagingTex, 0);
            }
        }

        public void Dispose()
        {
            try { WinRtSurface.Dispose(); } catch { }
            if (_stagingTex != IntPtr.Zero) { Marshal.Release(_stagingTex); _stagingTex = IntPtr.Zero; }
            if (_gpuTex != IntPtr.Zero) { Marshal.Release(_gpuTex); _gpuTex = IntPtr.Zero; }
            if (_context != IntPtr.Zero) { Marshal.Release(_context); _context = IntPtr.Zero; }
            if (_device != IntPtr.Zero) { Marshal.Release(_device); _device = IntPtr.Zero; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_TEXTURE2D_DESC
        {
            public uint Width;
            public uint Height;
            public uint MipLevels;
            public uint ArraySize;
            public uint Format;
            public uint SampleDescCount;
            public uint SampleDescQuality;
            public uint Usage;
            public uint BindFlags;
            public uint CPUAccessFlags;
            public uint MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_MAPPED_SUBRESOURCE
        {
            public IntPtr pData;
            public uint RowPitch;
            public uint DepthPitch;
        }

        [DllImport("d3d11.dll", ExactSpelling = true)]
        private static extern int D3D11CreateDevice(
            IntPtr pAdapter,
            int driverType,
            IntPtr software,
            uint flags,
            IntPtr pFeatureLevels,
            uint featureLevels,
            uint sdkVersion,
            out IntPtr ppDevice,
            out uint pFeatureLevel,
            out IntPtr ppImmediateContext);

        [DllImport("d3d11.dll", ExactSpelling = true)]
        private static extern int CreateDirect3D11SurfaceFromDXGISurface(
            IntPtr dxgiSurface,
            out IntPtr graphicsSurface);
    }
}
