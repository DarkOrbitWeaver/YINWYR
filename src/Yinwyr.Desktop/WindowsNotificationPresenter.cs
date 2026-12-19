using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Yinwyr.Views;

namespace Yinwyr.Desktop;

// Windows toasts are owned by the app process and stay out of the taskbar.
// They use a short stack at the bottom-right and close as soon as the workspace locks.
internal sealed class WindowsNotificationPresenter : INotificationPresenter, IDisposable
{
    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndMemory = 0x0004;
    private const int MaxToasts = 3;
    private readonly List<NotificationToastWindow> active = [];
    private readonly byte[] chime = NotificationChime.CreateWav();
    private GCHandle sound;
    private bool playing;

    public void ShowMessage(string chatId, string? sender, int count, string? preview, bool playSound, Action open, Action<string>? reply = null) =>
        ShowToast(new NotificationToastWindow(sender, count, preview: preview, showReply: reply is not null), playSound, open, reply);

    public void ShowCall(string chatId, string? caller, bool playSound, Action open) =>
        ShowToast(new NotificationToastWindow(caller, 0, incomingCall: true), playSound, open, null);

    private void ShowToast(NotificationToastWindow toast, bool playSound, Action open, Action<string>? reply)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ShowToast(toast, playSound, open, reply));
            return;
        }
        while (active.Count >= MaxToasts)
        {
            var oldest = active[0];
            active.RemoveAt(0);
            oldest.DismissAnimated();
        }
        toast.OpenRequested += open;
        toast.ReplyRequested += text => reply?.Invoke(text);
        toast.Closed += (_, _) =>
        {
            active.Remove(toast);
            Reposition(animate: true);
        };
        active.Add(toast);
        toast.Show();
        Reposition(animate: true);
        if (playSound) PlayChime();
    }

    private void Reposition(bool animate)
    {
        if (active.Count == 0) return;
        var screens = active[^1].Screens;
        var screen = screens.Primary ?? screens.All.FirstOrDefault();
        var area = screen?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
        double scaling = screen?.Scaling ?? 1.0;
        for (int i = 0; i < active.Count; i++)
        {
            // Newest sits closest to the corner; older toasts move upward as they age.
            int slot = active.Count - 1 - i;
            active[i].Place(area, scaling, slot, animate);
        }
    }

    public void ClearCall()
    {
        foreach (var toast in active.Where(t => t.IsCall).ToArray())
        {
            active.Remove(toast);
            toast.Close();
        }
        Reposition(animate: false);
    }

    public void ClearAll()
    {
        StopChime();
        var closing = active.ToArray();
        active.Clear();
        foreach (var toast in closing) toast.Close();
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
