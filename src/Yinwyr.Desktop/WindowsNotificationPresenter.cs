using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Yinwyr.Views;

namespace Yinwyr.Desktop;

// Monochrome toasts while the unlocked app is running. They never show message text
// and are closed when the workspace locks or signs out.
internal sealed class WindowsNotificationPresenter : INotificationPresenter, IDisposable
{
    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndMemory = 0x0004;
    private readonly List<NotificationToastWindow> active = [];
    private readonly byte[] chime = NotificationChime.CreateWav();
    private GCHandle sound;
    private bool playing;

    public void ShowMessage(string chatId, string? sender, int count, bool playSound, Action open) =>
        ShowToast(new NotificationToastWindow(sender, count), playSound, open);

    public void ShowCall(string chatId, string? caller, bool playSound, Action open) =>
        ShowToast(new NotificationToastWindow(caller, 0, incomingCall: true), playSound, open);

    private void ShowToast(NotificationToastWindow toast, bool playSound, Action open)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ShowToast(toast, playSound, open));
            return;
        }
        while (active.Count >= 3)
        {
            var oldest = active[0];
            active.RemoveAt(0);
            oldest.Close();
        }
        toast.OpenRequested += () =>
        {
            active.Remove(toast);
            open();
        };
        toast.Closed += (_, _) => active.Remove(toast);
        active.Add(toast);
        toast.Show();
        var screens = toast.Screens;
        var screen = screens.Primary ?? screens.All.FirstOrDefault();
        if (screen is not null) toast.Place(screen.WorkingArea, screen.Scaling, active.Count - 1);
        else toast.Place(new PixelRect(0, 0, 1920, 1080), 1.0, active.Count - 1);
        if (playSound) PlayChime();
    }

    public void ClearCall()
    {
        foreach (var toast in active.ToArray())
        {
            if (!toast.IsCall) continue;
            active.Remove(toast);
            toast.Close();
        }
    }

    public void ClearAll()
    {
        StopChime();
        foreach (var toast in active.ToArray()) toast.Close();
        active.Clear();
    }

    private void PlayChime()
    {
        StopChime();
        sound = GCHandle.Alloc(chime, GCHandleType.Pinned);
        playing = true;
        PlaySound(sound.AddrOfPinnedObject(), IntPtr.Zero, SndAsync | SndMemory | SndNoDefault);
    }

    private void StopChime()
    {
        if (playing) PlaySound(IntPtr.Zero, IntPtr.Zero, 0);
        if (sound.IsAllocated) sound.Free();
        playing = false;
    }

    public void Dispose() => StopChime();

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", SetLastError = true)]
    private static extern bool PlaySound(IntPtr data, IntPtr module, uint flags);
}
