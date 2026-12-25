using System.Runtime.InteropServices;
using Avalonia;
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
    private const uint SndLoop = 0x0008;
    private const int MaxToasts = 3;
    private readonly List<NotificationToastWindow> active = [];
    private readonly byte[] chime = NotificationChime.CreateWav();
    private readonly object soundGate = new();
    private GCHandle sound;
    private bool ringing;
    private bool playing;
    private bool contentHidden;
    private bool screenProtected;
    private bool reduceMotion;

    public void ShowMessage(string chatId, string? sender, int count, string? preview, bool playSound, Action open, Action<string>? reply = null)
    {
        if (contentHidden)
        {
            ShowToast(new NotificationToastWindow(null, 0, reduceMotion: reduceMotion), playSound, open, null);
            return;
        }
        ShowToast(new NotificationToastWindow(sender, count, preview: preview, showReply: reply is not null, reduceMotion: reduceMotion), playSound, open, reply);
    }

    public void ShowCall(string chatId, string? caller, bool playSound, Action open, Action? answer = null, Action? decline = null, string? callToken = null)
    {
        ClearCall();
        var toast = new NotificationToastWindow(contentHidden ? null : caller, 0, incomingCall: true, reduceMotion: reduceMotion);
        ShowToast(toast, playSound, open, null, contentHidden ? null : answer, contentHidden ? null : decline);
    }

    public void SetContentHidden(bool hidden)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetContentHidden(hidden));
            return;
        }
        contentHidden = hidden;
        if (hidden) ClearAll();
    }

    public void SetScreenProtected(bool protectedScreen)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetScreenProtected(protectedScreen));
            return;
        }
        screenProtected = protectedScreen;
        bool exclude = contentHidden || screenProtected;
        foreach (var toast in active)
            WindowsWindowSecurity.SetCaptureExclusion(toast, exclude);
    }

    public void SetReducedMotion(bool reduced)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetReducedMotion(reduced));
            return;
        }
        reduceMotion = reduced;
    }

    private void ShowToast(NotificationToastWindow toast, bool playSound, Action open, Action<string>? reply,
        Action? answer = null, Action? decline = null)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ShowToast(toast, playSound, open, reply, answer, decline));
            return;
        }
        while (active.Count >= MaxToasts)
        {
            var oldest = active.FirstOrDefault(t => !t.IsCall) ?? active[0];
            active.Remove(oldest);
            oldest.DismissAnimated();
        }
        toast.OpenRequested += open;
        toast.ReplyRequested += text =>
        {
            if (!contentHidden) reply?.Invoke(text);
        };
        if (answer is not null)
            toast.AnswerRequested += () => { if (!contentHidden) answer(); };
        if (decline is not null)
            toast.DeclineRequested += () => { if (!contentHidden) decline(); };
        toast.Closed += (_, _) =>
        {
            active.Remove(toast);
            Reposition(animate: !reduceMotion);
        };
        active.Add(toast);
        toast.Show();
        WindowsWindowSecurity.SetCaptureExclusion(toast, contentHidden || screenProtected);
        Reposition(animate: !reduceMotion);
        if (playSound) PlayChime();
    }

    private void Reposition(bool animate)
    {
        if (active.Count == 0) return;
        var screens = active[^1].Screens;
        var screen = screens.Primary ?? screens.All.FirstOrDefault();
        var area = screen?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
        double scaling = screen?.Scaling ?? 1.0;
        int gap = (int)Math.Ceiling(8 * scaling);
        int offset = 0;
        for (int i = active.Count - 1; i >= 0; i--)
        {
            // Newest sits closest to the corner; accumulate actual toast heights so mixed-height toasts never overlap.
            int slot = active.Count - 1 - i;
            active[i].Place(area, scaling, slot, animate, offset);
            offset += (int)Math.Ceiling(active[i].Height * scaling) + gap;
        }
    }

    public void ClearCall()
    {
        StopRinging();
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

    public void PlaySoundCue(SoundCue cue)
    {
        if (contentHidden || !CanPlayCue()) return;
        byte[] wav = cue == SoundCue.Message ? chime : SoundCueLibrary.GetWav(cue);
        lock (soundGate)
        {
            if (ringing && cue == SoundCue.Message) return;
            PlayBufferLocked(wav, loop: false);
        }
    }

    public void StartRinging(SoundCue cue)
    {
        if (contentHidden || !CanPlayCue()) return;
        lock (soundGate) PlayBufferLocked(SoundCueLibrary.GetWav(cue), loop: true);
    }

    private static bool CanPlayCue()
    {
        try
        {
            if (SHQueryUserNotificationState(out int state) == 0)
            {
                // QUNS_BUSY=2, QUNS_RUNNING_D3D_FULL_SCREEN=3, QUNS_PRESENTATION_MODE=4, QUNS_QUIET_TIME=6.
                if (state is 2 or 3 or 4 or 6) return false;
            }
        }
        catch (Exception) { }
        return true;
    }

    public void StopRinging()
    {
        lock (soundGate)
        {
            if (!ringing) return;
            StopChimeLocked();
        }
    }

    private void PlayChime()
    {
        if (!CanPlayCue()) return;
        lock (soundGate)
        {
            if (ringing) return;
            PlayBufferLocked(chime, loop: false);
        }
    }

    private void PlayBufferLocked(byte[] wav, bool loop)
    {
        StopChimeLocked();
        sound = GCHandle.Alloc(wav, GCHandleType.Pinned);
        playing = true;
        ringing = loop;
        uint flags = SndAsync | SndMemory | SndNoDefault | (loop ? SndLoop : 0u);
        if (!PlaySound(sound.AddrOfPinnedObject(), IntPtr.Zero, flags))
        {
            if (sound.IsAllocated) sound.Free();
            playing = false;
            ringing = false;
        }
    }

    private void StopChime()
    {
        lock (soundGate) StopChimeLocked();
    }

    private void StopChimeLocked()
    {
        if (playing) PlaySound(IntPtr.Zero, IntPtr.Zero, 0);
        if (sound.IsAllocated) sound.Free();
        playing = false;
        ringing = false;
    }

    public void Dispose() => StopChime();

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", SetLastError = true)]
    private static extern bool PlaySound(IntPtr data, IntPtr module, uint flags);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);
}
