using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Views;
using PathShape = Avalonia.Controls.Shapes.Path;

namespace Yinwyr.Controls;

internal static class Icons
{
    // Consistent 24x24 geometric strokes with rounded joins and caps.
    public const string Messages = "M4 5.5C4 4.67 4.67 4 5.5 4H18.5C19.33 4 20 4.67 20 5.5V15.5C20 16.33 19.33 17 18.5 17H9.5L5 20.5V17H5.5C4.67 17 4 16.33 4 15.5Z";
    public const string Friends = "M15.5 19.5V18C15.5 15.79 13.71 14 11.5 14H7.5C5.29 14 3.5 15.79 3.5 18V19.5 M9.5 11A3.5 3.5 0 1 0 9.5 4A3.5 3.5 0 1 0 9.5 11Z M17 14.5C18.93 14.95 20.5 16.58 20.5 18.7V19.5 M15.5 4.3A3.5 3.5 0 0 1 15.5 10.7";
    public const string Settings = "M4 7H20 M4 12H20 M4 17H20 M9 4.5V9.5 M15 9.5V14.5 M10 14.5V19.5";
    public const string Search = "M11 18A7 7 0 1 0 11 4A7 7 0 1 0 11 18Z M16.2 16.2L20 20";
    public const string Close = "M6 6L18 18 M18 6L6 18";
    public const string Plus = "M12 5V19 M5 12H19";
    public const string ChevronLeft = "M14.5 5.5L8 12L14.5 18.5";
    public const string ChevronRight = "M9.5 5.5L16 12L9.5 18.5";
    public const string ChevronUp = "M6 14.5L12 8.5L18 14.5";
    public const string ChevronDown = "M6 9.5L12 15.5L18 9.5";
    public const string Keyboard = "M3 6H21V18H3ZM6.5 10H7M10 10H10.5M13.5 10H14M17 10H17.5M7 14H17";
    public const string Grid = "M4 4H10V10H4ZM14 4H20V10H14ZM4 14H10V20H4ZM14 14H20V20H14Z";
    public const string More = "M6 12H6.01 M12 12H12.01 M18 12H18.01";
    public const string Send = "M4.5 12L20 4.5L15.5 20L12.5 13.5L4.5 12Z M12.5 13.5L20 4.5";
    public const string Play = "M8 5L19 12L8 19Z";
    public const string Previous = "M6 5V19 M18 5L8 12L18 19Z";
    public const string Next = "M18 5V19 M6 5L16 12L6 19Z";
    public const string Repeat = "M17 3L21 7L17 11 M3 11V9A3 3 0 0 1 6 6H21 M7 21L3 17L7 13 M21 13V15A3 3 0 0 1 18 18H3";
    public const string RepeatOne = "M17 3L21 7L17 11 M3 11V9A3 3 0 0 1 6 6H21 M7 21L3 17L7 13 M21 13V15A3 3 0 0 1 18 18H3 M12 10.2V13.8 M11.2 11L12 10.2";
    public const string Volume = "M4 9H8L13 5V19L8 15H4Z M16.5 9A4 4 0 0 1 16.5 15 M19 6.5A8 8 0 0 1 19 17.5";
    public const string Download = "M12 4V15 M7.5 10.5L12 15L16.5 10.5 M5 19H19";
    public const string Refresh = "M20 7V12H15 M4 17V12H9 M6.2 7.8A7 7 0 0 1 18.8 10 M17.8 16.2A7 7 0 0 1 5.2 14";
    public const string ZoomIn = "M11 18A7 7 0 1 0 11 4A7 7 0 1 0 11 18Z M16.2 16.2L20 20 M8 11H14 M11 8V14";
    public const string ZoomOut = "M11 18A7 7 0 1 0 11 4A7 7 0 1 0 11 18Z M16.2 16.2L20 20 M8 11H14";
    public const string Fit = "M4 9V4H9 M15 4H20V9 M20 15V20H15 M9 20H4V15";
    public const string Pause = "M9 5V19 M15 5V19";
    public const string Stop = "M6 6H18V18H6Z";
    public const string Mic = "M9 4.5A3 3 0 0 1 15 4.5V11A3 3 0 0 1 9 11Z M5.5 10.5V11.5A6.5 6.5 0 0 0 18.5 11.5V10.5 M12 18V21 M9 21H15";
    public const string Phone = "M6 3L10 3L12 8L9 10C10.5 13 12 14.5 15 16L17 13L21 15L21 19C21 20 20 21 19 21C10 20 4 14 3 5C3 4 4 3 6 3Z";
    public const string MicOff = "M9 4.5A3 3 0 0 1 15 4.5V11 M5.5 10.5V11.5A6.5 6.5 0 0 0 18.5 11.5V10.5 M12 18V21 M9 21H15 M3 3L21 21";
    public const string Headphones = "M4 13V11A8 8 0 0 1 20 11V13 M4 12H7V19H4Z M17 12H20V19H17Z";
    public const string Monitor = "M3 4H21V16H3Z M12 16V20 M8 20H16";
    public const string PhoneEnd = "M3 14V10C8 5 16 5 21 10V14L17 14L15 11H9L7 14Z";
    public const string HeadphonesOff = "M4 13V11A8 8 0 0 1 20 11V13 M4 12H7V19H4Z M17 12H20V19H17Z M3 3L21 21";
    public const string Unarchive = "M3.5 5.5H20.5V8.5H3.5Z M5 8.5V20H19V8.5 M12 17V10 M9 13L12 10L15 13";
    public const string Unpin = "M14.5 4.5L19.5 9.5L17 12L17 16L13 12L8 17L7 17L7 16L12 11L8 7L12 7Z M3 3L21 21";
    public const string BellOff = "M6 15.5H18L16.5 13.5V10A4.5 4.5 0 0 0 7.5 10V13.5L6 15.5Z M10.5 18.5A1.5 1.5 0 0 0 13.5 18.5 M3 3L21 21";
    public const string Reply = "M9 5L3 11L9 17V13H15C19 13 21 15 21 19V12C21 8 17 7 9 7Z";
    public const string Forward = "M4 12H20 M14 6L20 12L14 18";
    public const string Edit = "M4 16L15.5 4.5L19.5 8.5L8 20H4Z M13.5 6.5L17.5 10.5";
    public const string Camera = "M3 7H7L9 4H15L17 7H21V20H3Z M12 16A4 4 0 1 0 12 8A4 4 0 1 0 12 16Z";
    public const string UserMinus = "M14.5 19.5V18C14.5 15.79 12.71 14 10.5 14H6.5C4.29 14 2.5 15.79 2.5 18V19.5 M8.5 11A3.5 3.5 0 1 0 8.5 4A3.5 3.5 0 1 0 8.5 11Z M15.5 11H21.5";
    public const string Smile = "M12 21A9 9 0 1 0 12 3A9 9 0 1 0 12 21Z M8 14C10 17 14 17 16 14 M9 9H9.01 M15 9H15.01";
    public const string Sticker = "M13 21H6A3 3 0 0 1 3 18V6A3 3 0 0 1 6 3H18A3 3 0 0 1 21 6V13L13 21Z M13 21V16A3 3 0 0 1 16 13H21";
    public const string Bookmark = "M6 4H18V21L12 17L6 21Z";
    public const string Paperclip = "M16.5 7.5L9.5 14.5A2.5 2.5 0 0 0 13 18L19.5 11.5A4 4 0 0 0 13.8 5.8L6.8 12.8A5.5 5.5 0 0 0 14.6 20.6L20 15.2";
    public const string File = "M6 3.5H14L19 8.5V20.5H6Z M14 3.5V8.5H19";
    public const string FileText = "M6 3.5H14L19 8.5V20.5H6Z M14 3.5V8.5H19 M9 12H16 M9 15.5H16";
    public const string Image = "M4 5H20V19H4Z M4 16L9 11L13 15L16 12L20 16 M15 9H15.01";
    public const string Video = "M3.5 6H15.5V18H3.5Z M15.5 10L20.5 7V17L15.5 14Z";
    public const string Music = "M9 18A2.5 2.5 0 1 1 6.5 15.5H9V6L19 4V15A2.5 2.5 0 1 1 16.5 12.5H19 M9 9L19 7";
    public const string ListMusic = "M4 6H14 M4 12H14 M4 18H10 M18 18A2 2 0 1 0 18 14A2 2 0 1 0 18 18Z M19 17V5L13 6.5";
   public const string Pin = "M14.5 4.5L19.5 9.5L17 12L17 16L13 12L8 17L7 17L7 16L12 11L8 7L12 7Z";
    public const string Mute = "M11 5L6.5 9H3.5V15H6.5L11 19V5Z M16 9.5L20.5 14.5 M20.5 9.5L16 14.5";
    public const string Archive = "M3.5 5.5H20.5V8.5H3.5Z M5 8.5V18.5C5 19.33 5.67 20 6.5 20H17.5C18.33 20 19 19.33 19 18.5V8.5 M10 12.5H14";
    public const string Eye = "M3 12C5.7 7.5 8.7 3 12 3C15.3 3 18.3 7.5 21 12C18.3 16.5 15.3 21 12 21C8.7 21 5.7 16.5 3 12Z M12 15.5A3.5 3.5 0 1 0 12 8.5A3.5 3.5 0 1 0 12 15.5Z";
    public const string EyeOff = "M3 12C5.7 7.5 8.7 3 12 3C15.3 3 18.3 7.5 21 12C18.3 16.5 15.3 21 12 21C8.7 21 5.7 16.5 3 12Z M12 15.5A3.5 3.5 0 1 0 12 8.5A3.5 3.5 0 1 0 12 15.5Z M4 4L20 20";    public const string Lock = "M6.5 10.5H17.5C18.33 10.5 19 11.17 19 12V18.5C19 19.33 18.33 20 17.5 20H6.5C5.67 20 5 19.33 5 18.5V12C5 11.17 5.67 10.5 6.5 10.5Z M8.5 10.5V7.5A3.5 3.5 0 0 1 15.5 7.5V10.5";
    public const string SignOut = "M10 4.5H5.5V19.5H10 M14 8L18 12L14 16 M18 12H8.5";
    public const string ShieldCheck = "M12 3.5L19 6.5V12C19 16.2 16 19.4 12 20.5C8 19.4 5 16.2 5 12V6.5L12 3.5Z M9 12.2L11 14.2L15.2 10";
    public const string ShieldAlert = "M12 3.5L19 6.5V12C19 16.2 16 19.4 12 20.5C8 19.4 5 16.2 5 12V6.5L12 3.5Z M12 8.5V12.5 M12 15.5H12.01";
    public const string UserPlus = "M14.5 19.5V18C14.5 15.79 12.71 14 10.5 14H6.5C4.29 14 2.5 15.79 2.5 18V19.5 M8.5 11A3.5 3.5 0 1 0 8.5 4A3.5 3.5 0 1 0 8.5 11Z M18.5 8V14 M15.5 11H21.5";
    public const string Check = "M5.5 12.5L10 17L19 7.5";
    public const string CheckDouble = "M1.5 12.5L5 16L10.5 9.5 M10.5 12.5L14 16L21.5 7.5";
    public const string Select = "M4 4H20V20H4Z M8 12.5L11 15.5L16.5 9.5";
    public const string TextSelect = "M8 5H16 M12 5V19 M8 19H16";
    public const string Clock = "M12 20A8 8 0 1 0 12 4A8 8 0 1 0 12 20Z M12 7.5V12L15 14";
    public const string Alert = "M12 20A8 8 0 1 0 12 4A8 8 0 1 0 12 20Z M12 8.5V12.5 M12 15.5H12.01";
    public const string Trash = "M4.5 6.5H19.5 M9.5 6.5V4.5H14.5V6.5 M6.5 6.5L7.5 19.5H16.5L17.5 6.5";
    public const string Copy = "M9 9H19V19H9Z M5 15V5H15";
    public const string Info = "M12 20A8 8 0 1 0 12 4A8 8 0 1 0 12 20Z M12 11V16 M12 8H12.01";
    public const string Devices = "M3.5 5.5H15.5V15.5H3.5Z M7.5 18.5H11.5 M15.5 9H20.5V19.5H15.5Z";
    public const string Cloud = "M7 18H17.5A3.5 3.5 0 0 0 18 11.1A5.5 5.5 0 0 0 7.3 9.8A4 4 0 0 0 7 18Z";
    public const string Bell = "M6 15.5H18L16.5 13.5V10A4.5 4.5 0 0 0 7.5 10V13.5L6 15.5Z M10.5 18.5A1.5 1.5 0 0 0 13.5 18.5";
    public const string Sliders = "M4 6.5H20 M4 12H20 M4 17.5H20 M8 4.5V8.5 M16 10V14 M11 15.5V19.5";
    public const string Storage = "M4.5 6.5C4.5 5.4 7.86 4.5 12 4.5C16.14 4.5 19.5 5.4 19.5 6.5V17.5C19.5 18.6 16.14 19.5 12 19.5C7.86 19.5 4.5 18.6 4.5 17.5Z M4.5 10.5C4.5 11.6 7.86 12.5 12 12.5C16.14 12.5 19.5 11.6 19.5 10.5 M4.5 14.5C4.5 15.6 7.86 16.5 12 16.5C16.14 16.5 19.5 15.6 19.5 14.5";
    public const string Key = "M14 10A4 4 0 1 1 8.34 13.66L4 18V20H6.5V18.5H8V17H9.5L10.34 16.16A4 4 0 0 1 14 10Z";
    public const string QrCode = "M4 4H10V10H4Z M14 4H20V10H14Z M4 14H10V20H4Z M14 14H17V17H14Z M17 17H20V20H17Z";
    public const string User = "M5 19.5V18C5 15.79 6.79 14 9 14H15C17.21 14 19 15.79 19 18V19.5 M12 11A3.5 3.5 0 1 0 12 4A3.5 3.5 0 1 0 12 11Z";
    public const string Paw = "M8 9A1.5 1.5 0 1 0 8 6A1.5 1.5 0 1 0 8 9Z M12 7.5A1.5 1.5 0 1 0 12 4.5A1.5 1.5 0 1 0 12 7.5Z M16 9A1.5 1.5 0 1 0 16 6A1.5 1.5 0 1 0 16 9Z M6.5 16.5C6.5 13.5 9 11.5 12 11.5C15 11.5 17.5 13.5 17.5 16.5C17.5 18.2 15.8 19 14 18.5C12.7 18.1 11.3 18.1 10 18.5C8.2 19 6.5 18.2 6.5 16.5Z";
    public const string Cup = "M5 9H16V14.5A4.5 4.5 0 0 1 11.5 19H9.5A4.5 4.5 0 0 1 5 14.5Z M16 10.5H18A2 2 0 0 1 18 14.5H16 M8 5V6.5 M12 4.5V6.5";
    public const string Ball = "M12 20A8 8 0 1 0 12 4A8 8 0 1 0 12 20Z M12 4C9.5 7.5 9.5 16.5 12 20 M12 4C14.5 7.5 14.5 16.5 12 20 M4.5 12H19.5";
    public const string Car = "M4.5 13.5L6.5 8.5H17.5L19.5 13.5V17.5H17.5V16H6.5V17.5H4.5Z M7.5 13.5H7.51 M16.5 13.5H16.51";
    public const string Bulb = "M9 17.5H15 M10 20H14 M8.5 14.5C7 13.3 6.5 11.5 6.5 10A5.5 5.5 0 1 1 17.5 10C17.5 11.5 17 13.3 15.5 14.5L15 16H9Z";
    public const string Heart = "M12 19.5C12 19.5 4.5 14.5 4.5 9.5A4 4 0 0 1 12 7.2A4 4 0 0 1 19.5 9.5C19.5 14.5 12 19.5 12 19.5Z";
    public const string Flag = "M6 4.5V20 M6 5H17.5L15 9L17.5 13H6";

    public static Control Stroke(string data, double size = 18, IBrush? stroke = null, double thickness = 1.75)
    {
        var path = new PathShape
        {
            Data = Geometry.Parse(data),
            Stroke = stroke ?? Palette.Primary,
            // The dots are only as large as the stroke that draws them.
            StrokeThickness = data == More ? 3 : thickness,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Width = 24,
            Height = 24,
            UseLayoutRounding = false
        };

        var viewbox = new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Child = path
        };
        AutomationProperties.SetAccessibilityView(viewbox, AccessibilityView.Raw);
        return viewbox;
    }
}
