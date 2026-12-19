namespace Yinwyr.Views;

internal static class MotionPrefs
{
    public static TimeSpan RootSwap(bool reduced) => Duration(reduced, 200);
    public static TimeSpan Panel(bool reduced) => Duration(reduced, 240);
    public static TimeSpan DialogIn(bool reduced) => Duration(reduced, 200);
    public static TimeSpan DialogOut(bool reduced) => Duration(reduced, 160);
    public static TimeSpan Focus(bool reduced) => Duration(reduced, 150);
    public static TimeSpan Hover(bool reduced) => Duration(reduced, 120);
    public static TimeSpan GalleryIn(bool reduced) => Duration(reduced, 180);
    public static TimeSpan GalleryOut(bool reduced) => Duration(reduced, 110);
    public static TimeSpan TabSwap(bool reduced) => Duration(reduced, 180);

    private static TimeSpan Duration(bool reduced, int milliseconds) =>
        reduced ? TimeSpan.Zero : TimeSpan.FromMilliseconds(milliseconds);
}
