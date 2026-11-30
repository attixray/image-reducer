using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace ImageReducer.App;

internal static class SamplePanCursor
{
    public static Cursor Create()
    {
        var hand = Geometry.Parse("""
            M 12 28 C 11.3 25.8 9.7 23.6 7.4 21.1 L 4.1 17.5
            C 3.1 16.4 3.2 15.1 4.2 14.4 C 5.3 13.6 6.5 14.1 7.4 15 L 10.3 17.8
            L 8.1 8 C 7.8 6.6 8.4 5.5 9.5 5.3 C 10.7 5 11.7 5.7 12 7 L 13.8 13.8
            L 13.3 4.6 C 13.2 3.2 14 2.3 15.2 2.2 C 16.5 2.1 17.3 3 17.4 4.4 L 18.2 13.1
            L 19.3 5.2 C 19.5 3.8 20.5 3.1 21.7 3.3 C 22.9 3.4 23.6 4.5 23.4 5.8 L 22.4 13.8
            L 24.7 8.7 C 25.2 7.5 26.2 7.1 27.3 7.5 C 28.4 8 28.7 9.1 28.3 10.3
            L 25.8 17.5 C 25.3 18.8 25.1 20.2 25.1 21.6 C 25.1 24.4 23.6 26.3 23.1 28 Z
            """);
        using var bitmap = new RenderTargetBitmap(new PixelSize(32, 32));
        using (var drawing = bitmap.CreateDrawingContext())
            drawing.DrawGeometry(Brushes.White, new Pen(Brushes.Black, 1.5, lineJoin: PenLineJoin.Round), hand);

        return new Cursor(bitmap, new PixelPoint(17, 19));
    }
}
