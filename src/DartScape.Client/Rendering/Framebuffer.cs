using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DartScape.Client.Rendering
{
    /// <summary>
    /// A 32-bit ARGB software framebuffer with the handful of primitives the client needs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Everything is drawn into a plain <c>int[]</c> and then blitted to the window in one
    /// go. That is the same model the original client used, and it is the right one here:
    /// it works on any Windows XP driver, it has no dependency on OpenGL or Direct3D, and
    /// it makes the renderer trivially testable (compare two buffers).
    /// </para>
    /// <para>
    /// Pixels are stored as <c>0xAARRGGBB</c> in a managed array. The blit converts to the
    /// GDI+ layout once per frame with a single <see cref="Bitmap.LockBits"/> copy, which
    /// measured far faster than per-pixel <c>SetPixel</c> calls or drawing into a
    /// <c>Graphics</c> per primitive.
    /// </para>
    /// <para>
    /// Every primitive writes an opaque (<c>0xFF</c>) pixel: a translucent colour is blended
    /// over what is already in the buffer. The alternative — storing straight alpha and
    /// premultiplying on present — is what the code used to do implicitly, and it was wrong:
    /// the bitmap is <see cref="PixelFormat.Format32bppPArgb"/> (premultiplied), so writing
    /// straight translucent values produced dark halos and black shadows wherever the pixel
    /// was composited. Blending on write keeps the buffer opaque, makes PArgb and ARGB agree,
    /// and leaves the fully-opaque path as a plain array store.
    /// </para>
    /// </remarks>
    public sealed class Framebuffer : IDisposable
    {
        private readonly int[] _pixels;
        private readonly Bitmap _bitmap;
        private BitmapData _data;
        private IntPtr _scan0;
        private bool _locked;
        private bool _disposed;

        public Framebuffer(int width, int height)
        {
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException("width");

            Width = width;
            Height = height;
            _pixels = new int[width * height];

            _bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
            LockBitmap();

            ResetClip();
        }

        /// <summary>
        /// Locks the bitmap and refreshes both the descriptor and its scan pointer.
        /// </summary>
        /// <remarks>
        /// The pointer has to be taken from the lock that is actually current. Re-locking and
        /// discarding the returned <see cref="BitmapData"/> left <see cref="_scan0"/> pointing
        /// at the first lock; on Windows the address usually happens to stay put, but on
        /// Mono/libgdiplus it can move, turning every later frame into a write to freed
        /// memory. The bitmap is also unlocked before drawing/saving and re-locked afterwards,
        /// so it is never left locked across frames.
        /// </remarks>
        private void LockBitmap()
        {
            _data = _bitmap.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            _scan0 = _data.Scan0;
            _locked = true;
        }

        private void UnlockBitmap()
        {
            if (!_locked) return;
            _locked = false;
            try { _bitmap.UnlockBits(_data); } catch (Exception) { }
            _data = null;
            _scan0 = IntPtr.Zero;
        }

        public int Width { get; private set; }

        public int Height { get; private set; }

        // Clip rectangle, inclusive-exclusive. Everything respects it, so the world
        // renderer can draw a scene into its own viewport without spilling into the
        // chat box or the sidebar.
        private int _clipX;
        private int _clipY;
        private int _clipRight;
        private int _clipBottom;

        /// <summary>Restricts drawing to a rectangle. Values are clamped to the buffer.</summary>
        public void SetClip(int x, int y, int width, int height)
        {
            _clipX = Math.Max(0, x);
            _clipY = Math.Max(0, y);
            _clipRight = Math.Min(Width, x + width);
            _clipBottom = Math.Min(Height, y + height);
        }

        /// <summary>Removes the clip, allowing drawing over the whole buffer.</summary>
        public void ResetClip()
        {
            _clipX = 0;
            _clipY = 0;
            _clipRight = Width;
            _clipBottom = Height;
        }

        /// <summary>Fills one horizontal run, honouring the clip.</summary>
        public void FillSpan(int x0, int x1, int y, int argb)
        {
            if (y < _clipY || y >= _clipBottom) return;

            int from = Math.Max(x0, _clipX);
            int to = Math.Min(x1, _clipRight);
            if (to <= from) return;

            FillRow(y * Width, from, to, argb);
        }

        /// <summary>
        /// Writes an already-clipped horizontal run. Blends translucent colours; keeps the
        /// opaque case a bare store because it is the terrain hot path.
        /// </summary>
        private void FillRow(int row, int from, int to, int argb)
        {
            int alpha = (argb >> 24) & 0xFF;
            if (alpha == 0) return;

            if (alpha == 255)
            {
                for (int x = from; x < to; x++) _pixels[row + x] = argb;
                return;
            }

            // The destination is always opaque (see the class remarks), so a straight
            // source-over blend with an opaque result is all that is needed.
            int inverse = 255 - alpha;
            int sr = ((argb >> 16) & 0xFF) * alpha;
            int sg = ((argb >> 8) & 0xFF) * alpha;
            int sb = (argb & 0xFF) * alpha;

            for (int x = from; x < to; x++)
            {
                int index = row + x;
                int dst = _pixels[index];
                int r = (sr + ((dst >> 16) & 0xFF) * inverse) / 255;
                int g = (sg + ((dst >> 8) & 0xFF) * inverse) / 255;
                int b = (sb + (dst & 0xFF) * inverse) / 255;
                _pixels[index] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
            }
        }

        /// <summary>
        /// Fills a diamond, the shape of one isometric tile.
        /// </summary>
        /// <remarks>
        /// Scanline spans rather than per-pixel tests: a tile is a solid convex shape, so
        /// each row is one contiguous run. At roughly 700 tiles per frame this is the
        /// difference between 50 fps and a slideshow.
        /// </remarks>
        public void FillDiamond(int cx, int cy, int halfWidth, int halfHeight, int argb)
        {
            if (halfWidth <= 0 || halfHeight <= 0) return;

            for (int dy = -halfHeight; dy <= halfHeight; dy++)
            {
                int y = cy + dy;
                if (y < _clipY || y >= _clipBottom) continue;

                // Width shrinks linearly towards the top and bottom points.
                int span = (int)((long)halfWidth * (halfHeight - Math.Abs(dy)) / halfHeight);
                if (span <= 0) continue;

                FillSpan(cx - span, cx + span, y, argb);
            }
        }

        /// <summary>Fills a convex quad given four corner points.</summary>
        public void FillQuad(int x0, int y0, int x1, int y1, int x2, int y2, int x3, int y3, int argb)
        {
            int top = Math.Min(Math.Min(y0, y1), Math.Min(y2, y3));
            int bottom = Math.Max(Math.Max(y0, y1), Math.Max(y2, y3));

            if (top < _clipY) top = _clipY;
            if (bottom >= _clipBottom) bottom = _clipBottom - 1;

            for (int y = top; y <= bottom; y++)
            {
                int left = int.MaxValue;
                int right = int.MinValue;

                ScanEdge(x0, y0, x1, y1, y, ref left, ref right);
                ScanEdge(x1, y1, x2, y2, y, ref left, ref right);
                ScanEdge(x2, y2, x3, y3, y, ref left, ref right);
                ScanEdge(x3, y3, x0, y0, y, ref left, ref right);

                if (left > right) continue;
                FillSpan(left, right, y, argb);
            }
        }

        /// <summary>
        /// Fills a triangle with flat shading.
        /// </summary>
        /// <remarks>
        /// A terrain tile whose four corners are at different elevations is not planar, so
        /// it is split into two triangles. Each gets its own shade derived from its own
        /// slope, which is what produces the faceted, lit-from-one-side look of a heightfield
        /// rather than a smooth gradient that reads as a decal.
        /// </remarks>
        public void FillTriangle(int x0, int y0, int x1, int y1, int x2, int y2, int argb)
        {
            int top = Math.Min(y0, Math.Min(y1, y2));
            int bottom = Math.Max(y0, Math.Max(y1, y2));

            if (top < _clipY) top = _clipY;
            if (bottom >= _clipBottom) bottom = _clipBottom - 1;

            for (int y = top; y <= bottom; y++)
            {
                int left = int.MaxValue;
                int right = int.MinValue;

                ScanEdge(x0, y0, x1, y1, y, ref left, ref right);
                ScanEdge(x1, y1, x2, y2, y, ref left, ref right);
                ScanEdge(x2, y2, x0, y0, y, ref left, ref right);

                if (left > right) continue;
                FillSpan(left, right, y, argb);
            }
        }

        /// <summary>Intersects one quad edge with a scanline and widens the span.</summary>
        private static void ScanEdge(int ax, int ay, int bx, int by, int y, ref int left, ref int right)
        {
            if (ay == by)
            {
                // Horizontal edge: it contributes its whole extent on this row.
                if (y != ay) return;
                if (ax < left) left = ax;
                if (bx < left) left = bx;
                if (ax > right) right = ax;
                if (bx > right) right = bx;
                return;
            }

            // Normalise the endpoint order before interpolating. The two triangles of a
            // terrain tile walk their shared diagonal in opposite directions; with truncating
            // integer division they land on adjacent x values and leave a one-pixel crack that
            // shows the sky through the ground whenever the camera is rotated off-axis.
            if (ay > by)
            {
                int swapX = ax; ax = bx; bx = swapX;
                int swapY = ay; ay = by; by = swapY;
            }

            if (y < ay || y > by) return;

            int x = ax + (int)Math.Round((double)(bx - ax) * (y - ay) / (by - ay));

            if (x < left) left = x;
            if (x > right) right = x;
        }

        /// <summary>The raw pixel array. Direct access for the hot paths.</summary>
        public int[] Pixels
        {
            get { return _pixels; }
        }

        /// <summary>Fills the whole buffer.</summary>
        public void Clear(int argb)
        {
            if (((argb >> 24) & 0xFF) == 255)
            {
                for (int i = 0; i < _pixels.Length; i++) _pixels[i] = argb;
                return;
            }

            for (int y = 0; y < Height; y++) FillRow(y * Width, 0, Width, argb);
        }

        /// <summary>Fills a rectangle, clipped to the buffer and the current clip.</summary>
        public void FillRect(int x, int y, int width, int height, int argb)
        {
            int x0 = Math.Max(_clipX, x);
            int y0 = Math.Max(_clipY, y);
            int x1 = Math.Min(_clipRight, x + width);
            int y1 = Math.Min(_clipBottom, y + height);
            if (x1 <= x0 || y1 <= y0) return;

            for (int py = y0; py < y1; py++)
            {
                FillRow(py * Width, x0, x1, argb);
            }
        }

        /// <summary>Draws a rectangle outline.</summary>
        public void DrawRect(int x, int y, int width, int height, int argb)
        {
            FillRect(x, y, width, 1, argb);
            FillRect(x, y + height - 1, width, 1, argb);
            FillRect(x, y, 1, height, argb);
            FillRect(x + width - 1, y, 1, height, argb);
        }

        /// <summary>Draws a filled circle, used for minimap dots and shadows.</summary>
        public void FillCircle(int cx, int cy, int radius, int argb)
        {
            if (radius <= 0) return;

            int r2 = radius * radius;
            for (int dy = -radius; dy <= radius; dy++)
            {
                int y = cy + dy;
                if (y < _clipY || y >= _clipBottom) continue;

                int span = (int)Math.Sqrt(r2 - dy * dy);
                int x0 = Math.Max(_clipX, cx - span);
                int x1 = Math.Min(_clipRight - 1, cx + span);
                if (x1 < x0) continue;

                FillRow(y * Width, x0, x1 + 1, argb);
            }
        }

        /// <summary>
        /// Blends a colour over a pixel, honouring the alpha byte. Used for overlays so
        /// panels can be translucent without a separate compositing pass.
        /// </summary>
        public void BlendPixel(int x, int y, int argb)
        {
            if (x < _clipX || y < _clipY || x >= _clipRight || y >= _clipBottom) return;

            int alpha = (argb >> 24) & 0xFF;
            if (alpha == 255) { _pixels[y * Width + x] = argb; return; }
            if (alpha == 0) return;

            int index = y * Width + x;
            int dst = _pixels[index];

            int inverse = 255 - alpha;
            int r = (((argb >> 16) & 0xFF) * alpha + ((dst >> 16) & 0xFF) * inverse) / 255;
            int g = (((argb >> 8) & 0xFF) * alpha + ((dst >> 8) & 0xFF) * inverse) / 255;
            int b = ((argb & 0xFF) * alpha + (dst & 0xFF) * inverse) / 255;

            _pixels[index] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
        }

        /// <summary>Blends a translucent rectangle.</summary>
        public void BlendRect(int x, int y, int width, int height, int argb)
        {
            int alpha = (argb >> 24) & 0xFF;
            if (alpha == 0) return;
            if (alpha == 255) { FillRect(x, y, width, height, argb); return; }

            int x0 = Math.Max(_clipX, x);
            int y0 = Math.Max(_clipY, y);
            int x1 = Math.Min(_clipRight, x + width);
            int y1 = Math.Min(_clipBottom, y + height);

            for (int py = y0; py < y1; py++)
            {
                int row = py * Width;
                for (int px = x0; px < x1; px++)
                {
                    int dst = _pixels[row + px];
                    int inverse = 255 - alpha;
                    int r = (((argb >> 16) & 0xFF) * alpha + ((dst >> 16) & 0xFF) * inverse) / 255;
                    int g = (((argb >> 8) & 0xFF) * alpha + ((dst >> 8) & 0xFF) * inverse) / 255;
                    int b = ((argb & 0xFF) * alpha + (dst & 0xFF) * inverse) / 255;
                    _pixels[row + px] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
                }
            }
        }

        /// <summary>Draws a vertical gradient, used for the sky and panel headers.</summary>
        public void VerticalGradient(int x, int y, int width, int height, int topArgb, int bottomArgb)
        {
            if (height <= 0) return;

            for (int i = 0; i < height; i++)
            {
                int py = y + i;
                if (py < 0 || py >= Height) continue;

                double t = (double)i / height;
                int argb = Lerp(topArgb, bottomArgb, t);
                FillRect(x, py, width, 1, argb);
            }
        }

        /// <summary>Linear interpolation between two ARGB colours.</summary>
        public static int Lerp(int from, int to, double t)
        {
            if (t <= 0) return from;
            if (t >= 1) return to;

            int a = (int)(((from >> 24) & 0xFF) + (((to >> 24) & 0xFF) - ((from >> 24) & 0xFF)) * t);
            int r = (int)(((from >> 16) & 0xFF) + (((to >> 16) & 0xFF) - ((from >> 16) & 0xFF)) * t);
            int g = (int)(((from >> 8) & 0xFF) + (((to >> 8) & 0xFF) - ((from >> 8) & 0xFF)) * t);
            int b = (int)((from & 0xFF) + ((to & 0xFF) - (from & 0xFF)) * t);

            return (a << 24) | (r << 16) | (g << 8) | b;
        }

        /// <summary>Packs RGB into the framebuffer's ARGB layout.</summary>
        public static int Rgb(int r, int g, int b)
        {
            return unchecked((int)0xFF000000) | ((r & 0xFF) << 16) | ((g & 0xFF) << 8) | (b & 0xFF);
        }

        /// <summary>Packs ARGB.</summary>
        public static int Argb(int a, int r, int g, int b)
        {
            return ((a & 0xFF) << 24) | ((r & 0xFF) << 16) | ((g & 0xFF) << 8) | (b & 0xFF);
        }

        /// <summary>Draws a cached GDI+ bitmap, used for the title screen and sprites.</summary>
        public void DrawBitmap(Bitmap source, int x, int y)
        {
            if (source == null) return;

            int w = source.Width;
            int h = source.Height;

            BitmapData data = source.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var row = new int[w];
                for (int py = 0; py < h; py++)
                {
                    int dy = y + py;
                    if (dy < 0 || dy >= Height) continue;

                    Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)py * data.Stride), row, 0, w);
                    int destRow = dy * Width;

                    for (int px = 0; px < w; px++)
                    {
                        int dx = x + px;
                        if (dx < 0 || dx >= Width) continue;

                        int src = row[px];
                        int alpha = (src >> 24) & 0xFF;
                        if (alpha == 0) continue;
                        if (alpha == 255) { _pixels[destRow + dx] = src; continue; }

                        int dst = _pixels[destRow + dx];
                        int inverse = 255 - alpha;
                        int r = (((src >> 16) & 0xFF) * alpha + ((dst >> 16) & 0xFF) * inverse) / 255;
                        int g = (((src >> 8) & 0xFF) * alpha + ((dst >> 8) & 0xFF) * inverse) / 255;
                        int b = ((src & 0xFF) * alpha + (dst & 0xFF) * inverse) / 255;
                        _pixels[destRow + dx] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
                    }
                }
            }
            finally
            {
                source.UnlockBits(data);
            }
        }

        /// <summary>
        /// Copies the managed pixels into the locked bitmap.
        /// </summary>
        /// <remarks>
        /// Managed copy rather than a kernel32 <c>RtlMoveMemory</c> P/Invoke: that import is
        /// Windows-only, so the client could not even start under Mono/libgdiplus. It also
        /// declared the length as 64-bit <c>long</c> while <c>SIZE_T</c> is 32-bit on x86,
        /// misaligning the stack after every call. The bitmap is 32bpp, which is the same
        /// 4-byte little-endian layout as the int[].
        /// </remarks>
        private void CopyToBitmap()
        {
            if (!_locked) LockBitmap();

            int rowBytes = Width * 4;
            if (_data.Stride == rowBytes)
            {
                Marshal.Copy(_pixels, 0, _scan0, _pixels.Length);
                return;
            }

            // LockBits can pad rows to a stride; copy a row at a time in that case.
            for (int y = 0; y < Height; y++)
            {
                Marshal.Copy(_pixels, y * Width,
                    new IntPtr(_scan0.ToInt64() + (long)y * _data.Stride), Width);
            }
        }

        /// <summary>Copies the framebuffer into the bitmap and draws it to the target.</summary>
        public void Present(Graphics graphics, int destinationWidth, int destinationHeight)
        {
            if (graphics == null || _disposed) return;

            CopyToBitmap();
            UnlockBitmap();

            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            graphics.DrawImage(_bitmap, new Rectangle(0, 0, destinationWidth, destinationHeight));

            // Re-lock for the next frame through the helper so _data and _scan0 are updated
            // together; discarding the returned BitmapData was the native-use bug.
            if (!_disposed) LockBitmap();
        }

        /// <summary>Writes the framebuffer to a PNG, for the offline render mode and CI.</summary>
        public void SavePng(string path)
        {
            if (_disposed) return;

            CopyToBitmap();
            UnlockBitmap();
            _bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            if (!_disposed) LockBitmap();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            UnlockBitmap();
            _bitmap.Dispose();
        }
    }
}
