using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace CleanEvadus;

public partial class RegionSnipWindow : Window
{
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    private System.Windows.Point _startDip;
    private bool _dragging;

    public Bitmap? CapturedBitmap { get; private set; }

    public RegionSnipWindow()
    {
        InitializeComponent();

        // Cover the entire virtual desktop across multi-monitor setups
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
        };
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
        }
    }

    private void Canvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _startDip = e.GetPosition(SnipCanvas);
        _dragging = true;
        SelectionRect.Visibility = Visibility.Visible;
        Canvas.SetLeft(SelectionRect, _startDip.X);
        Canvas.SetTop(SelectionRect, _startDip.Y);
        SelectionRect.Width = 0;
        SelectionRect.Height = 0;
        SnipCanvas.CaptureMouse();
    }

    private void Canvas_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_dragging) return;
        var pos = e.GetPosition(SnipCanvas);
        double x = Math.Min(pos.X, _startDip.X);
        double y = Math.Min(pos.Y, _startDip.Y);
        double w = Math.Abs(pos.X - _startDip.X);
        double h = Math.Abs(pos.Y - _startDip.Y);

        Canvas.SetLeft(SelectionRect, x);
        Canvas.SetTop(SelectionRect, y);
        SelectionRect.Width = w;
        SelectionRect.Height = h;
    }

    private void Canvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        SnipCanvas.ReleaseMouseCapture();

        var endDip = e.GetPosition(SnipCanvas);
        var p1 = PointToScreen(_startDip);
        var p2 = PointToScreen(endDip);

        int x = (int)Math.Min(p1.X, p2.X);
        int y = (int)Math.Min(p1.Y, p2.Y);
        int w = (int)Math.Abs(p2.X - p1.X);
        int h = (int)Math.Abs(p2.Y - p1.Y);

        Hide();
        if (w >= 10 && h >= 10)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(x, y, 0, 0, new System.Drawing.Size(w, h), CopyPixelOperation.SourceCopy);
            }
            CapturedBitmap = bmp;
            DialogResult = true;
        }
        else
        {
            DialogResult = false;
        }
        Close();
    }
}
