using System.Runtime.InteropServices;

namespace MultideviceRemote.Host;

/// <summary>
/// Penangkap layar desktop Windows berbasis Win32 GDI (BitBlt + StretchBlt HALFTONE + DrawIconEx kursor)
/// dan konversi cepat BGRA32 -> planar YUV I420. Dipakai bersama oleh Mode Host normal dan Windows Service agent.
/// </summary>
internal sealed class Win32DesktopCapture : IDisposable
{
    private IntPtr _dstMemDC;
    private IntPtr _dstBitmap;
    private IntPtr _dstOldBitmap;
    private IntPtr _bitsPtr;

    private IntPtr _srcMemDC;
    private IntPtr _srcBitmap;
    private IntPtr _srcOldBitmap;

    private int _allocatedSrcW;
    private int _allocatedSrcH;
    private int _allocatedDstW;
    private int _allocatedDstH;

    private byte[] _bgraBuffer = Array.Empty<byte>();
    private byte[] _prevBgraBuffer = Array.Empty<byte>();
    private byte[] _i420Buffer = Array.Empty<byte>();
    private bool _hasPrevFrame;
    private bool _prevIncludeCursor = true;
    private long _prevFrameTickMs;
    private int _diffPhase;

    public readonly record struct CapturedFrameResult(
        bool Success,
        int Width,
        int Height,
        byte[]? I420Data,
        int I420Length,
        int Win32Error,
        bool Unchanged = false
    );

    public CapturedFrameResult CaptureI420Frame(
        int maxLongEdge,
        bool includeCursor = true,
        bool allowSkipIfUnchanged = false,
        bool forceCapture = false)
    {
        int srcW = GetSystemMetrics(SM_CXSCREEN);
        int srcH = GetSystemMetrics(SM_CYSCREEN);
        if (srcW <= 0 || srcH <= 0)
        {
            return new CapturedFrameResult(false, 0, 0, null, 0, Marshal.GetLastWin32Error());
        }

        ComputeTargetDimensions(srcW, srcH, maxLongEdge, out int targetW, out int targetH);
        bool needsScale = targetW != srcW || targetH != srcH;

        if (srcW != _allocatedSrcW || srcH != _allocatedSrcH ||
            targetW != _allocatedDstW || targetH != _allocatedDstH)
        {
            ReleaseSurfaces();
            if (!CreateCaptureSurfaces(srcW, srcH, targetW, targetH, needsScale))
            {
                return new CapturedFrameResult(false, 0, 0, null, 0, Marshal.GetLastWin32Error());
            }

            _allocatedSrcW = srcW;
            _allocatedSrcH = srcH;
            _allocatedDstW = targetW;
            _allocatedDstH = targetH;

            int bgraLen = targetW * targetH * 4;
            if (_bgraBuffer.Length < bgraLen) _bgraBuffer = new byte[bgraLen];
            if (_prevBgraBuffer.Length < bgraLen) _prevBgraBuffer = new byte[bgraLen];
            int i420LenNeeded = targetW * targetH * 3 / 2;
            if (_i420Buffer.Length < i420LenNeeded) _i420Buffer = new byte[i420LenNeeded];
            _hasPrevFrame = false;
        }

        if (!CaptureScreenToDib(srcW, srcH, targetW, targetH, fastScale: maxLongEdge < 1920, includeCursor, out int capErr))
        {
            return new CapturedFrameResult(false, 0, 0, null, 0, capErr);
        }

        if (_bitsPtr == IntPtr.Zero)
        {
            return new CapturedFrameResult(false, 0, 0, null, 0, 0);
        }

        int frameBgraLen = targetW * targetH * 4;
        Marshal.Copy(_bitsPtr, _bgraBuffer, 0, frameBgraLen);

        long nowMs = Environment.TickCount64;
        if (allowSkipIfUnchanged &&
            !forceCapture &&
            _hasPrevFrame &&
            _prevIncludeCursor == includeCursor &&
            (nowMs - _prevFrameTickMs) < 400L &&
            IsFrameApproximatelyEqual(_bgraBuffer, _prevBgraBuffer, frameBgraLen, ref _diffPhase))
        {
            return new CapturedFrameResult(true, targetW, targetH, null, 0, 0, Unchanged: true);
        }

        Buffer.BlockCopy(_bgraBuffer, 0, _prevBgraBuffer, 0, frameBgraLen);
        _hasPrevFrame = true;
        _prevIncludeCursor = includeCursor;
        _prevFrameTickMs = nowMs;

        ConvertBgraToI420(_bgraBuffer, targetW, targetH, _i420Buffer);

        int i420Len = targetW * targetH * 3 / 2;
        return new CapturedFrameResult(true, targetW, targetH, _i420Buffer, i420Len, 0);
    }

    private static bool IsFrameApproximatelyEqual(byte[] cur, byte[] prev, int byteLen, ref int phase)
    {
        var curU64 = MemoryMarshal.Cast<byte, ulong>(cur.AsSpan(0, byteLen));
        var prevU64 = MemoryMarshal.Cast<byte, ulong>(prev.AsSpan(0, byteLen));
        const int step = 4;
        int start = phase & (step - 1);
        phase++;
        for (int i = start; i < curU64.Length; i += step)
        {
            if (curU64[i] != prevU64[i]) return false;
        }
        return true;
    }

    public void ReleaseSurfaces()
    {
        if (_srcMemDC != IntPtr.Zero && _srcOldBitmap != IntPtr.Zero)
        {
            SelectObject(_srcMemDC, _srcOldBitmap);
            _srcOldBitmap = IntPtr.Zero;
        }
        if (_srcBitmap != IntPtr.Zero)
        {
            DeleteObject(_srcBitmap);
            _srcBitmap = IntPtr.Zero;
        }
        if (_srcMemDC != IntPtr.Zero)
        {
            DeleteDC(_srcMemDC);
            _srcMemDC = IntPtr.Zero;
        }

        if (_dstMemDC != IntPtr.Zero && _dstOldBitmap != IntPtr.Zero)
        {
            SelectObject(_dstMemDC, _dstOldBitmap);
            _dstOldBitmap = IntPtr.Zero;
        }
        if (_dstBitmap != IntPtr.Zero)
        {
            DeleteObject(_dstBitmap);
            _dstBitmap = IntPtr.Zero;
            _bitsPtr = IntPtr.Zero;
        }
        if (_dstMemDC != IntPtr.Zero)
        {
            DeleteDC(_dstMemDC);
            _dstMemDC = IntPtr.Zero;
        }

        _allocatedSrcW = 0;
        _allocatedSrcH = 0;
        _allocatedDstW = 0;
        _allocatedDstH = 0;
    }

    public void Dispose() => ReleaseSurfaces();

    public static void ComputeTargetDimensions(int srcW, int srcH, int maxLongEdge, out int targetW, out int targetH)
    {
        int longEdge = Math.Max(srcW, srcH);
        double scale = longEdge > maxLongEdge ? (double)maxLongEdge / longEdge : 1.0;

        int w = (int)Math.Round(srcW * scale);
        int h = (int)Math.Round(srcH * scale);

        // Enforce even dimensions >= 16 and never upscale past source
        w = Math.Clamp(w & ~1, 16, srcW & ~1);
        h = Math.Clamp(h & ~1, 16, srcH & ~1);

        targetW = Math.Max(16, w);
        targetH = Math.Max(16, h);
    }

    private bool CreateCaptureSurfaces(int srcWidth, int srcHeight, int targetWidth, int targetHeight, bool needsScale)
    {
        IntPtr screenDC = GetDC(IntPtr.Zero);
        if (screenDC == IntPtr.Zero) return false;

        try
        {
            _dstMemDC = CreateCompatibleDC(screenDC);
            if (_dstMemDC == IntPtr.Zero) return false;

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = targetWidth,
                    biHeight = -targetHeight, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB
                }
            };

            _dstBitmap = CreateDIBSection(_dstMemDC, ref bmi, DIB_RGB_COLORS, out _bitsPtr, IntPtr.Zero, 0);
            if (_dstBitmap == IntPtr.Zero || _bitsPtr == IntPtr.Zero)
            {
                if (_dstBitmap != IntPtr.Zero) DeleteObject(_dstBitmap);
                DeleteDC(_dstMemDC);
                _dstMemDC = IntPtr.Zero;
                _dstBitmap = IntPtr.Zero;
                return false;
            }

            _dstOldBitmap = SelectObject(_dstMemDC, _dstBitmap);

            if (needsScale)
            {
                _srcMemDC = CreateCompatibleDC(screenDC);
                _srcBitmap = _srcMemDC != IntPtr.Zero ? CreateCompatibleBitmap(screenDC, srcWidth, srcHeight) : IntPtr.Zero;
                if (_srcMemDC == IntPtr.Zero || _srcBitmap == IntPtr.Zero)
                {
                    if (_srcBitmap != IntPtr.Zero) DeleteObject(_srcBitmap);
                    if (_srcMemDC != IntPtr.Zero) DeleteDC(_srcMemDC);
                    SelectObject(_dstMemDC, _dstOldBitmap);
                    DeleteObject(_dstBitmap);
                    DeleteDC(_dstMemDC);
                    _srcMemDC = IntPtr.Zero;
                    _srcBitmap = IntPtr.Zero;
                    _dstMemDC = IntPtr.Zero;
                    _dstBitmap = IntPtr.Zero;
                    _dstOldBitmap = IntPtr.Zero;
                    _bitsPtr = IntPtr.Zero;
                    return false;
                }
                _srcOldBitmap = SelectObject(_srcMemDC, _srcBitmap);
            }

            return true;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDC);
        }
    }

    private bool CaptureScreenToDib(int srcW, int srcH, int targetW, int targetH, bool fastScale, bool includeCursor, out int win32Error)
    {
        win32Error = 0;
        IntPtr screenDC = GetDC(IntPtr.Zero);
        if (screenDC == IntPtr.Zero)
        {
            win32Error = Marshal.GetLastWin32Error();
            return false;
        }

        try
        {
            bool bltOk;
            if ((targetW == srcW && targetH == srcH) || _srcMemDC == IntPtr.Zero)
            {
                bltOk = BitBlt(_dstMemDC, 0, 0, targetW, targetH, screenDC, 0, 0, SRCCOPY);
                if (!bltOk) win32Error = Marshal.GetLastWin32Error();
            }
            else
            {
                bltOk = BitBlt(_srcMemDC, 0, 0, srcW, srcH, screenDC, 0, 0, SRCCOPY);
                if (!bltOk)
                {
                    win32Error = Marshal.GetLastWin32Error();
                }
                else
                {
                    if (fastScale)
                    {
                        SetStretchBltMode(_dstMemDC, COLORONCOLOR);
                    }
                    else
                    {
                        SetStretchBltMode(_dstMemDC, HALFTONE);
                        SetBrushOrgEx(_dstMemDC, 0, 0, IntPtr.Zero);
                    }
                    bltOk = StretchBlt(_dstMemDC, 0, 0, targetW, targetH, _srcMemDC, 0, 0, srcW, srcH, SRCCOPY);
                    if (!bltOk) win32Error = Marshal.GetLastWin32Error();
                }
            }

            if (bltOk && includeCursor)
            {
                DrawScaledCursor(_dstMemDC, srcW, srcH, targetW, targetH);
            }
            return bltOk;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDC);
        }
    }

    /// <summary>
    /// Mengekstrak sprite kursor Windows (32x32 RGBA) hanya ketika handle/visibilitas kursor berubah.
    /// Mengembalikan true bila ada perubahan sehingga caller bisa mengirim CursorShapePacket ke pengendali.
    /// </summary>
    public static bool TryCaptureCursorShapeIfChanged(
        ref IntPtr lastHandle,
        ref bool lastVisible,
        out bool visible,
        out int width,
        out int height,
        out int hotX,
        out int hotY,
        out byte[] rgbaBytes)
    {
        visible = false;
        width = 0;
        height = 0;
        hotX = 0;
        hotY = 0;
        rgbaBytes = Array.Empty<byte>();

        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || ci.flags != CURSOR_SHOWING || ci.hCursor == IntPtr.Zero)
        {
            if (lastVisible || lastHandle != IntPtr.Zero)
            {
                lastVisible = false;
                lastHandle = IntPtr.Zero;
                return true;
            }
            return false;
        }

        if (lastVisible && lastHandle == ci.hCursor)
        {
            return false;
        }

        lastVisible = true;
        lastHandle = ci.hCursor;
        visible = true;

        if (GetIconInfo(ci.hCursor, out ICONINFO ii))
        {
            hotX = Math.Clamp(ii.xHotspot, 0, 31);
            hotY = Math.Clamp(ii.yHotspot, 0, 31);
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
        }

        const int size = 32;
        width = size;
        height = size;
        IntPtr screenDC = GetDC(IntPtr.Zero);
        if (screenDC == IntPtr.Zero)
        {
            rgbaBytes = Array.Empty<byte>();
            return true;
        }

        IntPtr memDC = IntPtr.Zero;
        IntPtr bmpBlack = IntPtr.Zero, bmpWhite = IntPtr.Zero;
        IntPtr oldBmp = IntPtr.Zero;
        try
        {
            memDC = CreateCompatibleDC(screenDC);
            if (memDC == IntPtr.Zero) return true;

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = size,
                    biHeight = -size,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB
                }
            };

            bmpBlack = CreateDIBSection(memDC, ref bmi, DIB_RGB_COLORS, out IntPtr bitsBlack, IntPtr.Zero, 0);
            bmpWhite = CreateDIBSection(memDC, ref bmi, DIB_RGB_COLORS, out IntPtr bitsWhite, IntPtr.Zero, 0);
            if (bmpBlack == IntPtr.Zero || bmpWhite == IntPtr.Zero || bitsBlack == IntPtr.Zero || bitsWhite == IntPtr.Zero)
                return true;

            int byteLen = size * size * 4;
            byte[] blackBuf = new byte[byteLen];
            byte[] whiteBuf = new byte[byteLen];
            Array.Fill(whiteBuf, (byte)255);

            oldBmp = SelectObject(memDC, bmpBlack);
            Marshal.Copy(blackBuf, 0, bitsBlack, byteLen);
            DrawIconEx(memDC, 0, 0, ci.hCursor, size, size, 0, IntPtr.Zero, DI_NORMAL);
            Marshal.Copy(bitsBlack, blackBuf, 0, byteLen);

            SelectObject(memDC, bmpWhite);
            Marshal.Copy(whiteBuf, 0, bitsWhite, byteLen);
            DrawIconEx(memDC, 0, 0, ci.hCursor, size, size, 0, IntPtr.Zero, DI_NORMAL);
            Marshal.Copy(bitsWhite, whiteBuf, 0, byteLen);

            rgbaBytes = new byte[byteLen];
            for (int p = 0; p < byteLen; p += 4)
            {
                byte bb = blackBuf[p];
                byte bg = blackBuf[p + 1];
                byte br = blackBuf[p + 2];
                byte ba = blackBuf[p + 3];

                byte wb = whiteBuf[p];
                byte wg = whiteBuf[p + 1];
                byte wr = whiteBuf[p + 2];

                int alpha;
                byte outR, outG, outB;
                if (ba > 0)
                {
                    alpha = ba;
                    outR = (byte)Math.Clamp(br * 255 / alpha, 0, 255);
                    outG = (byte)Math.Clamp(bg * 255 / alpha, 0, 255);
                    outB = (byte)Math.Clamp(bb * 255 / alpha, 0, 255);
                }
                else
                {
                    int diff = ((wr - br) + (wg - bg) + (wb - bb)) / 3;
                    if (diff < 0)
                    {
                        // Monochrome XOR cursor (seperti I-Beam teks): tampilkan gelap berbingkai agar selalu terbaca
                        alpha = 230;
                        outR = 255;
                        outG = 255;
                        outB = 255;
                    }
                    else
                    {
                        alpha = Math.Clamp(255 - diff, 0, 255);
                        if (alpha > 0)
                        {
                            outR = (byte)Math.Clamp(br * 255 / alpha, 0, 255);
                            outG = (byte)Math.Clamp(bg * 255 / alpha, 0, 255);
                            outB = (byte)Math.Clamp(bb * 255 / alpha, 0, 255);
                        }
                        else
                        {
                            outR = outG = outB = 0;
                        }
                    }
                }

                rgbaBytes[p] = outR;
                rgbaBytes[p + 1] = outG;
                rgbaBytes[p + 2] = outB;
                rgbaBytes[p + 3] = (byte)alpha;
            }
            return true;
        }
        finally
        {
            if (memDC != IntPtr.Zero && oldBmp != IntPtr.Zero) SelectObject(memDC, oldBmp);
            if (bmpBlack != IntPtr.Zero) DeleteObject(bmpBlack);
            if (bmpWhite != IntPtr.Zero) DeleteObject(bmpWhite);
            if (memDC != IntPtr.Zero) DeleteDC(memDC);
            ReleaseDC(IntPtr.Zero, screenDC);
        }
    }

    private static void DrawScaledCursor(IntPtr memDC, int srcW, int srcH, int targetW, int targetH)
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || ci.flags != CURSOR_SHOWING || ci.hCursor == IntPtr.Zero)
            return;

        int hotX = 0;
        int hotY = 0;
        if (GetIconInfo(ci.hCursor, out ICONINFO ii))
        {
            hotX = ii.xHotspot;
            hotY = ii.yHotspot;
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
        }

        double scaleX = (double)targetW / srcW;
        double scaleY = (double)targetH / srcH;
        int drawX = (int)Math.Round((ci.ptScreenPos.X - hotX) * scaleX);
        int drawY = (int)Math.Round((ci.ptScreenPos.Y - hotY) * scaleY);

        int cursorSizeX = Math.Max(12, (int)Math.Round(32 * scaleX));
        int cursorSizeY = Math.Max(12, (int)Math.Round(32 * scaleY));
        DrawIconEx(memDC, drawX, drawY, ci.hCursor, cursorSizeX, cursorSizeY, 0, IntPtr.Zero, DI_NORMAL);
    }

    /// <summary>Konversi top-down BGRA32 ke planar YUV I420 dengan BT.601 integer math dan rata-rata blok 2x2 untuk U/V.</summary>
    public static void ConvertBgraToI420(byte[] bgra, int width, int height, byte[] i420)
    {
        if (width <= 0 || height <= 0) return;

        int ySize = width * height;
        int uvStride = width >> 1;
        int fullRowPairs = height >> 1;
        int uOffset = ySize;
        int vOffset = ySize + uvStride * fullRowPairs;
        int bgraStride = width << 2;

        int strips = Math.Clamp(Environment.ProcessorCount, 1, 8);
        if (width >= 1280 && fullRowPairs >= strips * 2)
        {
            int pairsPerStrip = (fullRowPairs + strips - 1) / strips;
            Parallel.For(0, strips, strip =>
            {
                int start = strip * pairsPerStrip;
                int end = Math.Min(fullRowPairs, start + pairsPerStrip);
                if (start < end)
                {
                    ConvertRowPairRange(start, end, bgra, width, bgraStride, uvStride, uOffset, vOffset, i420);
                }
            });
        }
        else if (fullRowPairs > 0)
        {
            ConvertRowPairRange(0, fullRowPairs, bgra, width, bgraStride, uvStride, uOffset, vOffset, i420);
        }

        if ((height & 1) != 0)
        {
            int lastY = height - 1;
            int rowBase = lastY * bgraStride;
            int yRowBase = lastY * width;
            for (int x = 0; x < width; x++)
            {
                int px = rowBase + (x << 2);
                int b = bgra[px];
                int g = bgra[px + 1];
                int r = bgra[px + 2];
                i420[yRowBase + x] = (byte)(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
            }
        }
    }

    private static void ConvertRowPairRange(
        int startPair,
        int endPair,
        byte[] bgra,
        int width,
        int bgraStride,
        int uvStride,
        int uOffset,
        int vOffset,
        byte[] i420)
    {
        int evenPairWidth = width & ~1;
        bool hasOddCol = (width & 1) != 0;

        for (int rowPair = startPair; rowPair < endPair; rowPair++)
        {
            int evenY = rowPair << 1;
            int px0 = evenY * bgraStride;
            int px1 = px0 + bgraStride;
            int y0Idx = evenY * width;
            int y1Idx = y0Idx + width;
            int uvIdx = rowPair * uvStride;

            for (int x = 0; x < evenPairWidth; x += 2)
            {
                int b00 = bgra[px0];
                int g00 = bgra[px0 + 1];
                int r00 = bgra[px0 + 2];

                int b01 = bgra[px0 + 4];
                int g01 = bgra[px0 + 5];
                int r01 = bgra[px0 + 6];

                int b10 = bgra[px1];
                int g10 = bgra[px1 + 1];
                int r10 = bgra[px1 + 2];

                int b11 = bgra[px1 + 4];
                int g11 = bgra[px1 + 5];
                int r11 = bgra[px1 + 6];

                i420[y0Idx] = (byte)(((66 * r00 + 129 * g00 + 25 * b00 + 128) >> 8) + 16);
                i420[y0Idx + 1] = (byte)(((66 * r01 + 129 * g01 + 25 * b01 + 128) >> 8) + 16);
                i420[y1Idx] = (byte)(((66 * r10 + 129 * g10 + 25 * b10 + 128) >> 8) + 16);
                i420[y1Idx + 1] = (byte)(((66 * r11 + 129 * g11 + 25 * b11 + 128) >> 8) + 16);

                int bAvg = (b00 + b01 + b10 + b11) >> 2;
                int gAvg = (g00 + g01 + g10 + g11) >> 2;
                int rAvg = (r00 + r01 + r10 + r11) >> 2;

                i420[uOffset + uvIdx] = (byte)(((-38 * rAvg - 74 * gAvg + 112 * bAvg + 128) >> 8) + 128);
                i420[vOffset + uvIdx] = (byte)(((112 * rAvg - 94 * gAvg - 18 * bAvg + 128) >> 8) + 128);

                px0 += 8;
                px1 += 8;
                y0Idx += 2;
                y1Idx += 2;
                uvIdx++;
            }

            if (hasOddCol)
            {
                int b0 = bgra[px0];
                int g0 = bgra[px0 + 1];
                int r0 = bgra[px0 + 2];
                i420[y0Idx] = (byte)(((66 * r0 + 129 * g0 + 25 * b0 + 128) >> 8) + 16);

                int b1 = bgra[px1];
                int g1 = bgra[px1 + 1];
                int r1 = bgra[px1 + 2];
                i420[y1Idx] = (byte)(((66 * r1 + 129 * g1 + 25 * b1 + 128) >> 8) + 16);
            }
        }
    }

    // ── Win32 GDI P/Invoke ────────────────────────────────────────────────────

    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const uint SRCCOPY = 0x00CC0020;
    private const int COLORONCOLOR = 3;
    private const int HALFTONE = 4;
    private const uint DIB_RGB_COLORS = 0;
    private const uint BI_RGB = 0;
    private const uint CURSOR_SHOWING = 0x00000001;
    private const uint DI_NORMAL = 0x0003;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DrawIconEx(
        IntPtr hdc, int xLeft, int yTop, IntPtr hIcon,
        int cxWidth, int cyWidth, uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(
        IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr lppt);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StretchBlt(
        IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);
}
