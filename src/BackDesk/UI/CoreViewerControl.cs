using System.Buffers.Binary;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace BackDesk.UI;

internal sealed class CoreViewerControl : Control
{
    private const uint PointerMoveFlag = 0x0800;
    private const uint PointerDownFlag = 0x8000;
    private const uint PointerLeftFlag = 0x1000;
    private const uint PointerRightFlag = 0x2000;
    private const uint PointerMiddleFlag = 0x4000;
    private const uint PointerWheelFlag = 0x0200;
    private const uint MouseWheelNegative = 0x0100;
    private const uint KeyboardExtended = 0x0100;
    private const uint KeyboardRelease = 0x8000;

    private readonly object writeGate = new();
    private readonly object frameGate = new();
    private TcpClient? client;
    private NetworkStream? stream;
    private Thread? reader;
    private volatile bool stopping;
    private volatile bool inputEnabled;
    private Bitmap? frame;
    private int frameNoticeQueued;
    private bool disconnectNotified;

    internal event Action? RemoteDesktopSizeChanged;
    internal event Action? ConnectionLost;
    internal Size RemoteDesktopSize { get; private set; }
    internal bool Streaming { get; private set; }

    internal CoreViewerControl()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        BackColor = Color.Black;
        TabStop = true;
    }

    internal void Connect(int port, string key)
    {
        Disconnect();
        if (port <= 0 || port > 65535 || string.IsNullOrWhiteSpace(key)) throw new ArgumentException("Invalid Core viewer endpoint.");
        stopping = false;
        disconnectNotified = false;
        var connection = new TcpClient { NoDelay = true };
        connection.Connect(System.Net.IPAddress.Loopback, port);
        var network = connection.GetStream();
        client = connection;
        stream = network;
        reader = new Thread(() => ReadLoop(connection, network, key)) { IsBackground = true, Name = "BackDesk Core Viewer" };
        reader.Start();
    }

    internal void SetInput(bool enabled)
    {
        inputEnabled = enabled;
        if (enabled)
        {
            Focus();
            SendInput(4, 0, 0, 0);
        }
    }

    internal new void Focus()
    {
        if (!IsDisposed) base.Focus();
    }

    internal void Disconnect()
    {
        stopping = true;
        try { stream?.Close(); } catch { }
        try { client?.Close(); } catch { }
        stream = null;
        client = null;
        Streaming = false;
        lock (frameGate)
        {
            frame?.Dispose();
            frame = null;
        }
    }

    private void ReadLoop(TcpClient connection, NetworkStream network, string key)
    {
        var payloadBuffer = Array.Empty<byte>();
        try
        {
            var greeting = Encoding.ASCII.GetBytes("BDVIEW1 " + key + "\n");
            network.Write(greeting, 0, greeting.Length);
            var response = ReadExact(network, 6);
            if (Encoding.ASCII.GetString(response) != "BDOK1\n") throw new IOException("Core viewer authentication failed.");
            while (!stopping)
            {
                var header = ReadExact(network, 32);
                if (header[0] != 'B' || header[1] != 'D' || header[2] != 'F' || header[3] != 'R') throw new IOException("Core viewer frame magic mismatch.");
                var version = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4));
                var desktopWidth = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
                var desktopHeight = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12, 4));
                uint x = 0, y = 0, width = desktopWidth, height = desktopHeight;
                uint sourceStride, payloadLength;
                if (version == 1)
                {
                    sourceStride = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16, 4));
                    payloadLength = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20, 4));
                }
                else if (version == 2)
                {
                    x = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16, 4));
                    y = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20, 4));
                    width = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(24, 4));
                    height = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(28, 4));
                    var tail = ReadExact(network, 16);
                    sourceStride = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(0, 4));
                    payloadLength = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(4, 4));
                }
                else throw new IOException("Core viewer frame version is unsupported.");
                if (desktopWidth == 0 || desktopWidth > 8192 || desktopHeight == 0 || desktopHeight > 8192 || width == 0 || height == 0 ||
                    x >= desktopWidth || y >= desktopHeight || width > desktopWidth - x || height > desktopHeight - y ||
                    sourceStride < width * 4 || payloadLength != sourceStride * height || payloadLength > 128u * 1024u * 1024u)
                    throw new IOException("Core viewer frame is invalid.");
                var length = checked((int)payloadLength);
                if (payloadBuffer.Length < length) payloadBuffer = new byte[length];
                ReadExact(network, payloadBuffer, length);
                if (stopping) break;
                if (version == 1) StoreFrame(payloadBuffer, checked((int)width), checked((int)height), checked((int)sourceStride));
                else StoreFrameRect(payloadBuffer, checked((int)desktopWidth), checked((int)desktopHeight), checked((int)x), checked((int)y),
                    checked((int)width), checked((int)height), checked((int)sourceStride));
                if (Interlocked.Exchange(ref frameNoticeQueued, 1) == 0)
                {
                    try { BeginInvoke(PublishLatestFrame); }
                    catch (InvalidOperationException) { break; }
                }
            }
        }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
        finally
        {
            try { connection.Close(); } catch { }
            NotifyDisconnected();
        }
    }

    private static byte[] ReadExact(NetworkStream network, int length)
    {
        var output = new byte[length];
        ReadExact(network, output, length);
        return output;
    }

    private static void ReadExact(NetworkStream network, byte[] output, int length)
    {
        var offset = 0;
        while (offset < length)
        {
            var read = network.Read(output, offset, length - offset);
            if (read <= 0) throw new EndOfStreamException();
            offset += read;
        }
    }

    private unsafe void StoreFrame(byte[] payload, int width, int height, int sourceStride)
    {
        lock (frameGate)
        {
            if (frame is null || frame.Width != width || frame.Height != height)
            {
                frame?.Dispose();
                frame = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            }
            var data = frame.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                fixed (byte* source = payload)
                {
                    for (var y = 0; y < height; y++)
                    {
                        var src = source + (long)y * sourceStride;
                        var dst = (byte*)data.Scan0 + (long)y * data.Stride;
                        Buffer.MemoryCopy(src, dst, width * 4L, width * 4L);
                    }
                }
            }
            finally { frame.UnlockBits(data); }
        }
    }

    private unsafe void StoreFrameRect(byte[] payload, int desktopWidth, int desktopHeight, int x, int y, int width, int height, int sourceStride)
    {
        lock (frameGate)
        {
            if (frame is null || frame.Width != desktopWidth || frame.Height != desktopHeight)
            {
                frame?.Dispose();
                frame = new Bitmap(desktopWidth, desktopHeight, PixelFormat.Format32bppRgb);
            }
            var data = frame.LockBits(new Rectangle(x, y, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                fixed (byte* source = payload)
                {
                    for (var row = 0; row < height; row++)
                    {
                        var src = source + (long)row * sourceStride;
                        var dst = (byte*)data.Scan0 + (long)row * data.Stride;
                        Buffer.MemoryCopy(src, dst, width * 4L, width * 4L);
                    }
                }
            }
            finally { frame.UnlockBits(data); }
        }
    }

    private void PublishLatestFrame()
    {
        Interlocked.Exchange(ref frameNoticeQueued, 0);
        if (IsDisposed || stopping) return;
        Size size;
        lock (frameGate)
        {
            if (frame is null) return;
            size = frame.Size;
        }
        Streaming = true;
        if (RemoteDesktopSize != size)
        {
            RemoteDesktopSize = size;
            RemoteDesktopSizeChanged?.Invoke();
        }
        Invalidate();
    }

    private void NotifyDisconnected()
    {
        if (stopping || disconnectNotified) return;
        disconnectNotified = true;
        try { BeginInvoke(() => { Streaming = false; ConnectionLost?.Invoke(); }); }
        catch (InvalidOperationException) { }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.CompositingQuality = CompositingQuality.HighSpeed;
        e.Graphics.SmoothingMode = SmoothingMode.HighSpeed;
        lock (frameGate)
        {
            if (frame is not null)
            {
                var exactSize = frame.Width == ClientSize.Width && frame.Height == ClientSize.Height;
                e.Graphics.InterpolationMode = exactSize ? InterpolationMode.NearestNeighbor : InterpolationMode.Bilinear;
                e.Graphics.PixelOffsetMode = exactSize ? PixelOffsetMode.Default : PixelOffsetMode.Half;
                if (exactSize) e.Graphics.DrawImageUnscaled(frame, 0, 0);
                else e.Graphics.DrawImage(frame, ClientRectangle);
                return;
            }
        }
        using var brush = new SolidBrush(Color.Black);
        e.Graphics.FillRectangle(brush, ClientRectangle);
    }

    private Point RemotePoint(Point point)
    {
        if (ClientSize.Width <= 0 || ClientSize.Height <= 0 || RemoteDesktopSize.Width <= 0 || RemoteDesktopSize.Height <= 0) return Point.Empty;
        var x = (int)Math.Round(point.X * (RemoteDesktopSize.Width / (double)ClientSize.Width));
        var y = (int)Math.Round(point.Y * (RemoteDesktopSize.Height / (double)ClientSize.Height));
        return new Point(Math.Clamp(x, 0, RemoteDesktopSize.Width - 1), Math.Clamp(y, 0, RemoteDesktopSize.Height - 1));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!inputEnabled) return;
        var point = RemotePoint(e.Location);
        SendInput(1, PointerMoveFlag, (uint)point.X, (uint)point.Y);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (!inputEnabled) return;
        Capture = true;
        var point = RemotePoint(e.Location);
        var button = e.Button switch
        {
            MouseButtons.Left => PointerLeftFlag,
            MouseButtons.Right => PointerRightFlag,
            MouseButtons.Middle => PointerMiddleFlag,
            _ => 0u
        };
        if (button != 0) SendInput(1, PointerDownFlag | button, (uint)point.X, (uint)point.Y);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!inputEnabled) return;
        Capture = false;
        var point = RemotePoint(e.Location);
        var button = e.Button switch
        {
            MouseButtons.Left => PointerLeftFlag,
            MouseButtons.Right => PointerRightFlag,
            MouseButtons.Middle => PointerMiddleFlag,
            _ => 0u
        };
        if (button != 0) SendInput(1, button, (uint)point.X, (uint)point.Y);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!inputEnabled) return;
        var point = RemotePoint(e.Location);
        var delta = Math.Clamp(e.Delta, -127, 127);
        uint encoded = delta < 0 ? MouseWheelNegative | (uint)(0x100 + delta) : (uint)delta;
        SendInput(1, PointerWheelFlag | encoded, (uint)point.X, (uint)point.Y);
    }

    protected override bool IsInputKey(Keys keyData) => inputEnabled || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (inputEnabled)
        {
            SendKey(e.KeyCode, true);
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (inputEnabled)
        {
            SendKey(e.KeyCode, false);
            e.Handled = true;
            return;
        }
        base.OnKeyUp(e);
    }

    private static bool ExtendedKey(Keys key) => key is Keys.Right or Keys.Left or Keys.Up or Keys.Down or Keys.Insert or Keys.Delete
        or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown or Keys.Divide or Keys.RControlKey or Keys.RMenu
        or Keys.LWin or Keys.RWin or Keys.Apps;

    private void SendKey(Keys key, bool down)
    {
        var scan = MapVirtualKey((uint)key, 0);
        if (scan == 0 || scan > 0xff) return;
        var flags = ExtendedKey(key) ? KeyboardExtended : 0u;
        if (!down) flags |= KeyboardRelease;
        SendInput(2, flags, scan, 0);
    }

    private void SendInput(uint type, uint p1, uint p2, uint p3)
    {
        var network = stream;
        if (network is null || stopping) return;
        var message = new byte[24];
        message[0] = (byte)'B'; message[1] = (byte)'D'; message[2] = (byte)'I'; message[3] = (byte)'N';
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(4, 4), type);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(8, 4), p1);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(12, 4), p2);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(16, 4), p3);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(20, 4), 0);
        try
        {
            lock (writeGate) network.Write(message, 0, message.Length);
        }
        catch (IOException) { NotifyDisconnected(); }
        catch (ObjectDisposedException) { }
        catch (SocketException) { NotifyDisconnected(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Disconnect();
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint mapType);
}
